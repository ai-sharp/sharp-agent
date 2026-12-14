using System.Windows.Shell;

namespace SharpAgent;

public partial class MainWindow
{
    static readonly Dictionary<string, (string Russian, string English, string RussianHint, string EnglishHint)> EffortNames = new()
    {
        ["minimal"] = ("Минимальное", "Minimal", "почти без рассуждений", "Very little reasoning"),
        ["low"] = ("Низкое", "Low", "быстрее и дешевле", "Faster and cheaper"),
        ["medium"] = ("Среднее", "Medium", "баланс скорости и тщательности", "Balances speed and thoroughness"),
        ["high"] = ("Высокое", "High", "тщательнее, но дольше и дороже", "More thorough, slower and more costly"),
        ["xhigh"] = ("Очень высокое", "Very high", "для сложных задач, ещё дольше", "Takes longer for complex tasks"),
        ["max"] = ("Максимальное", "Maximum", "почти предельная тщательность", "Near maximum thoroughness"),
        ["ultra"] = ("Ультра", "Ultra", "предельная тщательность, дольше всего", "Most thorough and slowest"),
    };

    ToolContext _toolContext = new()
    {
        AppFolder = AppPaths.AppFolder,
        InstallationFolder = !PathHelper.IsInside(AppPaths.AppFolder, AppContext.BaseDirectory) ? Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) : null,
        LogsFolder = AppPaths.LogsFolder,
    };
    readonly UiState _state = UiState.Load();
    readonly PathRefs _paths;
    readonly ChatLinks _links;
    readonly MarkdownRenderer _markdown;
    readonly UsageTracker _usage;
    readonly ChatGptAuth _chatGpt = new(AppPaths.ChatGptAuthPath);
    readonly Dictionary<AgentProvider, List<string>> _modelLists = [];
    readonly DispatcherTimer _subagentTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer _cacheTimer = new() { Interval = TimeSpan.FromHours(6) };
    Dictionary<string, ModelInfo> _models = new(StringComparer.OrdinalIgnoreCase);
    List<string>? _imageModels;
    AppConfig _config = null!;
    AgentRunner _agent = null!;
    ChatApiClient? _tooken;
    IChatProvider? _provider;
    ConfirmationMode _confirmationMode;
    bool _startupChatReady;

    public MainWindow()
    {
        ApplyTheme();
        InitializeComponent();
        RuntimeStatus.Text = $".NET {Environment.Version.ToString(3)}";
        PlatformStatus.Text = $"Windows-{RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}";
        ChatTextSize.Extra = _state.LargeChatText ? 1 : 0;
        InputBox.FontSize = 14 + ChatTextSize.Extra;
        _paths = new(() => _agent?.WorkMode == true ? _toolContext.WorkingDirectory : null);
        _links = new(this, _paths, OpenInApp);
        _toolContext.OpenUrl = OpenBrowserUrl;
        _toolContext.BrowserWindow = () => Dispatcher.Invoke(BrowserWindowHandle);
        _toolContext.ReadBrowser = ReadBrowserAsync;
        _markdown = new(_links.Markdown);
        _usage = new(_state);
        ChatScroll.PreviewMouseWheel += ChatScroll_PreviewMouseWheel;
        Action<string, bool> notice = (text, error) => ShowToast(text, error ? ToastKind.Error : ToastKind.Info);
        FileActions.Notify += notice;
        Closed += (_, _) =>
        {
            foreach (var extra in _runs.Values.Where(run => run.Extra != null).ToArray()) extra.Cancellation.Cancel();
            EndTalk();
            StopAppUpdates();
            _localPlaybackStop?.Cancel();
            ReleasePlaybackVoice();
            _voiceDucking.Dispose();
            _voiceInstall?.Cancel();
            foreach (var watcher in _projectWatchers.Values) watcher.Dispose();
            _projectWatchers.Clear();
            _cacheTimer.Stop();
            _recorder?.Cancel();
            CloseOfficePreview();
            _computerOverlay?.Dispose();
            _computerOverlay = null;
            _computerRun = null;
            ResetBrowserNetwork(closing: true);
            FileActions.Notify -= notice;
            var compact = _compactChat;
            _compactChat = null;
            compact?.Close();
        };
        _subagentTimer.Tick += (_, _) => UpdateSubagentTimes();
        _cacheTimer.Tick += (_, _) => _ = Task.Run(AppCache.Maintain);
        _playbackIdle.Tick += (_, _) => ReleasePlaybackVoice();
        _voiceTimer.Tick += (_, _) => OnVoiceTick();
        _talkTimer.Tick += (_, _) => OnTalkTick();
        RestoreWindowPlacement();
    }

    // The installed build keeps its data in %LOCALAPPDATA%, not next to the program.
    static string FolderKind => AppPaths.IsInstalled ? Tr("данных", "data") : Tr("программы", "application");

    static Visibility VisibleIf(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    static bool IsShown(UIElement element) => element.Visibility == Visibility.Visible;

    static void SetHint(FrameworkElement element, string hint)
    {
        element.ToolTip = hint;
        AutomationProperties.SetName(element, hint);
    }

    async void Window_Loaded(object s, RoutedEventArgs e)
    {
        if (_agent != null) return;
        _config = AppConfig.Load();
        _agent = CreateAgent();
        ApplyConfig();
        UpdateConfirmationMode();
        ApplySidebar();
        var startupChat = OpenStartupChatAsync();
        _ = LoadChatsAsync();
        _ = Task.Run(AppCache.Maintain);
        _cacheTimer.Start();
        if (_config.LoadError != null)
            FolderBanner("env", Tr("Не удалось прочитать файл настроек .env", "Could not read the .env settings file"), Tr("Пока действуют настройки по умолчанию, а сеть отключена, чтобы запросы не прошли мимо выбранного VPN или прокси. Причина: ", "Default settings are in effect. Networking is disabled to keep requests from bypassing your VPN or proxy. Reason: ") + _config.LoadError);
        if (!AppPaths.IsWritable(AppPaths.AppFolder))
            FolderBanner("readonly", Tr($"Папка {FolderKind} недоступна для записи", $"The {FolderKind} folder is read-only"), Tr("Настройки и переписка не сохранятся. ", "Settings and conversations cannot be saved. ") +
                (AppPaths.IsInstalled ? Tr("Проверьте права доступа к этой папке.", "Check the permissions for this folder.") : Tr("Перенесите папку Sharp Agent, например, на Рабочий стол.", "Move the Sharp Agent folder to a location you can write to, such as the Desktop.")));
        UpdateSendButton();
        if (_provider != null) InputBox.Focus();
        await startupChat;
        _startupChatReady = true;
        UpdateProjectWatcher();
        UpdateSendButton();
        if (_provider == null) ShowSettings();
        _ = CheckAppUpdateAsync();
        void FolderBanner(string key, string title, string text) =>
            ShowBanner(key, Glyphs.Warning, title, text, Tr("Открыть папку", "Open folder"), () => FileActions.OpenFolder(AppPaths.AppFolder), true);
    }

    void Window_Closing(object? s, CancelEventArgs e)
    {
        if (_installingUpdate) return;
        e.Cancel = true;
        SaveState();
        _updateOffered = false;
        ArmAppUpdateOffer();
        Dispatcher.InvokeAsync(() => { if (IsVisible) Hide(); });
    }

    void SaveState()
    {
        _state.Window = CapturePlacement();
        _state.Draft = _agent?.IsTemporary != true && ComposerDraft is { Length: > 0 } draft ? draft.ReplaceLineEndings("\n") : null;
        _state.CurrentChat = Path.GetFileName(_agent?.ChatPath);
        _state.Save();
    }

    void ApplyConfig()
    {
        UiLanguage.Current.Value.Apply(_config.RussianLanguage);
        bool routeChanged = _browserNetwork != _config.Network;
        if (routeChanged) ResetBrowserNetwork();
        AppNetwork.Apply(_config.Network);
        _browserNetwork = _config.Network;
        if (routeChanged && _browserTab != null && IsShown(BrowserPane)) SelectBrowserTab(_browserTab);
        _agent.MaxTokens = _config.MaxTokens;
        _agent.AutoChatTitles = _config.AutoChatTitles;
        _agent.SuggestNextActions = _config.SuggestNextActions;
        _agent.RussianLanguage = _config.RussianLanguage;
        _toolContext.SandboxRoot = _config.Sandbox ? AppPaths.AppFolder : null;
        _toolContext.ComputerUse = _config.ComputerUse;
        if (!_startupChatReady || !_toolContext.WithinSandbox(_toolContext.WorkingDirectory))
            _toolContext.WorkingDirectory = _config.WorkingDirectory;
        ShowWorkDir();
        UpdateProjectWatcher();
        ApplyProvider();
        ApplyFastMode();
        ModeText.Text = _config.Sandbox ? Tr("Песочница", "Sandbox") : Tr("Весь ПК", "Full computer access");
        ModeIcon.Text = _config.Sandbox ? Glyphs.Lock : Glyphs.Laptop;
        ModePill.ToolTip = _config.Sandbox
            ? Tr($"Агент работает только внутри папки {FolderKind}:\n{AppPaths.AppFolder}\nКоманды PowerShell и cmd отключены.",
                $"The agent can only work in the {FolderKind} folder:\n{AppPaths.AppFolder}\nPowerShell and cmd commands are disabled.")
            : Tr("Агент работает с любыми файлами пользователя, без прав администратора.", "The agent can access your files using your current account permissions.");
        AutomationProperties.SetName(ModePill, Tr($"Режим: {ModeText.Text}. Открыть настройки", $"Mode: {ModeText.Text}. Open settings"));
        UpdateSendButton();
    }

    public void ApplyTheme()
    {
        if (!Theme.Apply(Application.Current.Resources, _state.Theme)) return;
        WindowEffects.ApplyFrame(this, ((SolidColorBrush)Theme.Line).Color);
    }

    string? SaveEnv(Dictionary<string, string?> values)
    {
        try
        {
            if (!File.Exists(AppPaths.EnvPath)) File.WriteAllText(AppPaths.EnvPath, AppConfig.EnvTemplate);
            DotEnv.Save(AppPaths.EnvPath, values, AppPaths.ProtectSecrets);
            _config = AppConfig.Load();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ex.Message; }
    }

    void ShowWorkDir()
    {
        var folder = _toolContext.WorkingDirectory;
        var dir = Path.TrimEndingDirectorySeparator(folder);
        FolderText.Text = Path.GetFileName(dir) is { Length: > 0 } name ? name : dir;
        FolderButton.ToolTip = folder + Tr("\nОткрыть в Проводнике (Ctrl+Shift+O)", "\nOpen in File Explorer (Ctrl+Shift+O)");
        AutomationProperties.SetName(FolderButton, Tr($"Рабочая папка {FolderText.Text}. Выбрать другую", $"Working folder: {FolderText.Text}. Choose another folder"));
    }

    void FolderButton_Click(object s, RoutedEventArgs e)
    {
        if (WaitForChatFile(ChatFileBusy)) return;
        if (!CanChangeWorkDir()) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = Tr("Рабочая папка агента", "Agent working folder") };
        if (Directory.Exists(_toolContext.WorkingDirectory)) dialog.InitialDirectory = _toolContext.WorkingDirectory;
        if (dialog.ShowDialog(this) != true) return;
        TrySetWorkDir(dialog.FolderName);
    }

    bool CanChangeWorkDir()
    {
        if (!_runs.Values.Any(run => run.Owner == _agent)) return true;
        ShowToast(Tr("В этом чате идёт работа. Выберите другую папку в новом чате.", "This chat is busy. Choose a different folder in a new chat."), ToastKind.Warning);
        return false;
    }

    bool TrySetWorkDir(string folder)
    {
        if (!CanChangeWorkDir()) return false;
        bool inside = PathHelper.IsInside(folder, AppPaths.AppFolder);
        if (!_toolContext.WithinSandbox(folder))
        {
            ShowToast(Tr($"В песочнице агенту доступна только папка {FolderKind}. Выберите папку внутри неё или выключите песочницу в настройках.", $"Sandbox access is limited to the {FolderKind} folder. Choose a folder within it or turn off sandbox mode in settings."),
                ToastKind.Warning);
            return false;
        }
        if (_toolContext.IsSecretPath(PathHelper.FinalPath(folder)))
        {
            ShowToast(Tr("Служебную папку с секретами нельзя выбрать для работы.", "Select a folder outside the protected application data."), ToastKind.Warning);
            return false;
        }
        try { Directory.CreateDirectory(folder); }
        catch (Exception ex)
        {
            ShowToast(Tr("Эта папка недоступна: ", "This folder is unavailable: ") + ex.Message, ToastKind.Warning);
            return false;
        }
        if (SaveEnv(new() { ["AGENT_WORKDIR"] = inside ? Path.GetRelativePath(AppPaths.AppFolder, folder) : folder }) is { } error)
        {
            ShowToast(Tr("Не удалось сохранить выбор в .env: ", "Could not save the selection to .env: ") + error, ToastKind.Error);
            return false;
        }
        _toolContext.WorkingDirectory = _config.WorkingDirectory;
        _state.RememberChatFolder(_agent);
        ShowWorkDir();
        UpdateProjectWatcher();
        UpdateSendButton();
        if (_state.Save()) ShowToast(Tr("Агент работает в папке ", "Working folder: ") + _toolContext.WorkingDirectory, ToastKind.Success);
        else ShowToast(Tr("Не удалось сохранить папку чата.", "Could not save this chat's folder."), ToastKind.Warning);
        return true;
    }

    bool ConfirmRequestedWorkspace(string text)
    {
        if (!_agent.WorkMode || _paths.FindWorkspace(text) is not { } folder || PathHelper.SamePath(folder, _toolContext.WorkingDirectory)) return true;
        if (!CanChangeWorkDir() || !DarkDialog.Ask(ActiveChatWindow, Tr("Сменить рабочую папку?", "Change working folder?"),
                Tr("Агент сделает эту папку рабочей и продолжит с вашим запросом.", "The agent will use this folder as its working folder and continue with your request."),
                Tr("Сменить и отправить", "Switch and send"), code: folder, delayed: true)) return false;
        try
        {
            folder = _toolContext.Resolve(folder);
            _toolContext.Resolve(PathHelper.FinalPath(folder));
            _toolContext.GuardSecrets(folder);
            _toolContext.GuardAppFiles(folder);
        }
        catch (ToolException ex)
        {
            ShowToast(ex.Message, ToastKind.Warning);
            return false;
        }
        if (!Directory.Exists(folder))
        {
            ShowToast(Tr("Эта папка больше недоступна.", "This folder is no longer available."), ToastKind.Warning);
            return false;
        }
        return TrySetWorkDir(folder);
    }

    void OpenWorkDir_Click(object s, RoutedEventArgs e)
    {
        try { Directory.CreateDirectory(_toolContext.WorkingDirectory); }
        catch (Exception ex)
        {
            ShowToast(Tr("Не удалось создать рабочую папку: ", "Could not create working folder: ") + ex.Message, ToastKind.Error);
            return;
        }
        FileActions.OpenFolder(_toolContext.WorkingDirectory);
    }

    void ModePill_Click(object s, RoutedEventArgs e) => ShowSettings();

    static string ConfirmationLabel(ConfirmationMode mode) => mode switch
    {
        ConfirmationMode.AutoApprove => Tr("Подтверждать за меня", "Approve for me"),
        ConfirmationMode.FullAccess => Tr("Полный доступ", "Full access"),
        _ => Tr("Спрашивать меня", "Ask me"),
    };

    void ConfirmationButton_Click(object s, RoutedEventArgs e) => PickChoice(ConfirmationButton,
        Enum.GetValues<ConfirmationMode>().Select(mode => (mode, ConfirmationLabel(mode))).ToArray(), _confirmationMode, mode =>
        {
            if (mode == _confirmationMode) return;
            if (mode == ConfirmationMode.FullAccess && !DarkDialog.Ask(this, Tr("Включить полный доступ?", "Enable full access?"),
                    Tr("Агент сможет выполнять команды и работать с файлами без запросов на разрешение. При следующем запуске программы запросы снова включатся.",
                        "The agent can run commands and work with files without asking for permission. Prompts return when you restart the app."),
                    Tr("Включить", "Enable"), danger: true)) return;
            _confirmationMode = mode;
            UpdateConfirmationMode();
        });

    void UpdateConfirmationMode()
    {
        bool full = _confirmationMode == ConfirmationMode.FullAccess;
        ConfirmIcon.Text = full ? Glyphs.Warning : Glyphs.Shield;
        ConfirmLabel.Text = ConfirmationLabel(_confirmationMode);
        ConfirmLabel.Paint(ForegroundProperty, full ? "Warning" : "TextDim");
        ConfirmIcon.Paint(ForegroundProperty, full ? "Warning" : "TextDim");
        ConfirmationButton.ToolTip = _confirmationMode switch
        {
            ConfirmationMode.AutoApprove => Tr("Обычные действия подтверждаются автоматически. Для доступа вне проекта и управления компьютером агент спросит разрешение.",
                "Routine actions are approved automatically. The agent asks before accessing paths outside the project or using the computer."),
            ConfirmationMode.FullAccess => Tr("Действия агента выполняются без запросов на разрешение.", "Agent actions run without permission prompts."),
            _ => Tr("Агент показывает запросы на разрешение.", "The agent shows permission prompts."),
        };
        AutomationProperties.SetName(ConfirmationButton, Tr($"Режим подтверждений: {ConfirmLabel.Text}", $"Confirmation mode: {ConfirmLabel.Text}"));
    }

    Task<bool> ConfirmAsync(ConfirmRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SetTaskbar(TaskbarItemProgressState.Paused);
        var owner = ActiveChatWindow;
        WindowEffects.Flash(owner);
        bool allowed = DarkDialog.Ask(owner, request.Title, request.Note ?? "", request.Action, request.CancelAction ?? Tr("Отклонить", "Decline"), request.Danger, request.Subject, true, ct);
        SetTaskbar(TaskbarItemProgressState.Indeterminate);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(allowed);
    }

    enum ComposerAction { Send, Resume, StartTalk, EndTalk }
    ComposerAction _composerAction;

    void Send_Click(object s, RoutedEventArgs e) => UseComposerAction();

    void UseComposerAction()
    {
        if (_composerAction == ComposerAction.EndTalk) EndTalk();
        else if (_composerAction == ComposerAction.StartTalk) _ = StartTalkAsync();
        else _ = SendAsync();
    }

    void Stop_Click(object s, RoutedEventArgs e) => StopAgent();

    void StopAgent()
    {
        _talkTasks.Remove(_agent, out var tasks);
        if (_talk is { } session)
        {
            session.Turn?.Cancel();
            ClearTalkRetry(session);
        }
        RestoreQueuedTalkDrafts(_talk, tasks);
        CancelCurrentRun();
    }

    void CancelCurrentRun()
    {
        _cts?.Cancel();
        StopButton.IsEnabled = false;
        UpdateChangesPill();
        UpdateCompactAction();
    }

    void InputBox_PreviewKeyDown(object s, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        e.Handled = true;
        _ = SendAsync();
    }

    void InputBox_TextChanged(object s, TextChangedEventArgs e)
    {
        UpdateInputHint();
        if (_compactChat == null) ComposerDraftChanged();
    }

    void UpdateInputHint() => InputHint.Visibility = VisibleIf(InputBox.Text.Length == 0 && IsShown(InputBox));

    bool _composerHasText;

    void ComposerDraftChanged()
    {
        bool hasText = !string.IsNullOrWhiteSpace(ComposerDraft);
        if (_composerHasText != hasText) UpdateSendButton();
    }

    void UpdateSendButton()
    {
        var loading = UpdateComposerLoading();
        _composerHasText = !string.IsNullOrWhiteSpace(ComposerDraft);
        bool running = _cts != null, hasDraft = _composerHasText || _pendingAttachments.Count > 0;
        bool resume = !hasDraft && !running && _talk == null && _agent?.CanContinue == true;
        bool endTalk = _talk != null && !hasDraft;
        bool startTalk = !hasDraft && !endTalk && !resume;
        bool showSend = !VoiceShown && (!running || startTalk || _talk != null);
        SendButton.Visibility = VisibleIf(showSend);
        StopButton.Margin = running && showSend ? new(0, 0, 4, 0) : new(0);
        SendButton.IsEnabled = endTalk || (startTalk ? !_talkClosing && MicButton.IsEnabled
            : (loading == null || _talk != null && !ChatFileBusy) && (hasDraft || resume));
        _composerAction = endTalk ? ComposerAction.EndTalk : resume ? ComposerAction.Resume : startTalk ? ComposerAction.StartTalk : ComposerAction.Send;
        SendButton.Content = resume ? Glyphs.Play : Glyphs.Send;
        SendButton.ContentTemplate = _composerAction switch
        {
            ComposerAction.StartTalk => (DataTemplate)FindResource("TalkStartIcon"),
            ComposerAction.EndTalk => (DataTemplate)FindResource("TalkEndIcon"),
            _ => null,
        };
        var label = endTalk ? Tr("Закончить голосовой разговор", "End voice conversation")
            : resume ? Tr("Продолжить задачу", "Resume task") : startTalk ? Tr("Говорить", "Talk") : Tr("Отправить", "Send");
        SendButton.ToolTip = endTalk ? label + " (Esc)" : startTalk ? label : loading ?? (resume ? Tr("Продолжить задачу (Enter)", "Resume task (Enter)") : Tr("Отправить (Enter). Новая строка — Shift+Enter", "Send (Enter). New line: Shift+Enter"));
        AutomationProperties.SetName(SendButton, label);
        NextActionPanel.Visibility = VisibleIf(_agent?.WorkMode == true && _config.SuggestNextActions && _cts == null && !hasDraft && !VoiceShown && NextActionPanel.Children.Count > 0);
        UpdateCompactAction();
    }

    void UpdateComposerButtons()
    {
        bool voice = VoiceShown, running = _cts != null;
        StopButton.Visibility = VisibleIf(running);
        StopButton.ToolTip = voice || _talk != null ? Tr("Остановить агента", "Stop agent") : Tr("Остановить агента (Esc)", "Stop agent (Esc)");
        MicButton.Visibility = VisibleIf(!voice && !running && _talk == null && !_talkClosing);
        UpdateSendButton();
    }

    async Task SendAsync()
    {
        if (_talk is { } talk)
        {
            if (ChatFileBusy) return;
            var draft = ComposerDraft.Trim().ReplaceLineEndings("\n");
            if (draft.Length == 0 && _pendingAttachments.Count == 0) return;
            if (!talk.Input.Writer.TryWrite(new(draft, _pendingAttachments.ToArray(), true))) return;
            ComposerDraft = "";
            ClearPendingAttachments();
            return;
        }
        if (ChatSubmitBusy) return;
        if (_cts != null)
        {
            ShowToast(Tr("Агент ещё работает. Дождитесь ответа или остановите его (Esc)", "The agent is still working. Wait for the response or stop it (Esc)."), ToastKind.Warning);
            return;
        }
        var text = ComposerDraft.Trim().ReplaceLineEndings("\n");
        var attachments = _pendingAttachments.ToList();
        if (text.Length == 0 && attachments.Count == 0)
        {
            await RetryAsync();
            return;
        }
        bool canRunLocally = attachments.Count == 0 && (_agent.WorkMode
            ? LocalActionRouter.Match(text) != null || LocalActionRouter.Diagnosis(text) != null
            : !_config.Sandbox && _config.LocalModel != null && AdaptiveModelRouter.IsSimple(text));
        if ((canRunLocally ? CurrentModel() ?? "" : ModelForRequest()) is not { } model) return;
        if (!ConfirmRequestedWorkspace(text)) return;
        ComposerDraft = "";
        ClearPendingAttachments();
        await SubmitTaskAsync(text, attachments, model);
    }

    Task SubmitTaskAsync(string text, IReadOnlyList<Attachment> attachments, string model, bool fromVoice = false, ReplyLanguage? replyLanguage = null)
    {
        var history = _agent.HistoryView;
        if (Enumerable.Range(_renderedHistory.Count, Math.Max(0, history.Count - _renderedHistory.Count)).Count(history.IsUser) >= HistoryPageSize)
            RenderCurrentChat();
        ClearSubagents();
        ScrollToLatest();
        var sentAt = DateTimeOffset.UtcNow;
        return RunAgentAsync((agent, ct) => agent.RunAsync(text, attachments, model, ct, sentAt, useSelectedModel: fromVoice, replyLanguage: replyLanguage, fromVoice: fromVoice),
            () => AddUserBubble(text, attachments, fromVoice));
    }

    string? ModelForRequest(bool openSettings = true)
    {
        if (_config.Provider == AgentProvider.ChatGpt && (_signIn != null || _chatGptSigningOut))
        {
            ShowToast(Tr("Дождитесь завершения входа или выхода из ChatGPT.", "Wait for ChatGPT sign-in or sign-out to finish."), ToastKind.Warning);
            return null;
        }
        if (_provider == null)
        {
            ShowToast(NotReadyText(), ToastKind.Warning, openSettings ? null : Tr("Настройки", "Settings"), openSettings ? null : ShowKeySettings);
            if (openSettings && _compactChat == null) ShowSettings();
            return null;
        }
        if (CurrentModel() is { } model) return model;
        ShowToast(_loadingModelCatalog ? Tr("Подождите, загружается список моделей.", "Wait for the model list to load.")
            : Tr("Откройте меню модели и выберите «Обновить список моделей».", "Open the model menu and select Refresh model list."), ToastKind.Warning);
        return null;
    }

    async Task RetryAsync()
    {
        if (ChatSubmitBusy || _cts != null || !_agent.CanContinue ||
            (_agent.PendingLocalCommand != null || _agent.PendingDiagnosis != null ? CurrentModel() ?? "" : ModelForRequest()) is not { } model) return;
        ScrollToLatest();
        await RunAgentAsync((agent, ct) => agent.ContinueAsync(model, ct), () =>
        {
            RemoveErrorCard();
            HideChangeCards();
            if (_chatView.LastStopNotice != null) ChatPanel.Children.Remove(_chatView.LastStopNotice);
            _chatView.LastStopNotice = null;
        });
    }

    Task RunAgentAsync(Func<AgentRunner, CancellationToken, Task> run, Action prepare)
    {
        var agent = _agent;
        if (agent.ChatPath is { } path) _chatErrors.Remove(path);
        var session = new ChatRun(agent, prepare);
        _runs.Add(agent, session);
        return ExecuteRunAsync(agent, session, run);
    }

    async Task ExecuteRunAsync(AgentRunner agent, ChatRun session, Func<AgentRunner, CancellationToken, Task> run)
    {
        var cts = session.Cancellation;
        using var access = agent.Context.FileAccess.Begin();
        try
        {
            session.Prepare();
            SetRunning(true);
            RenderChatList();
            StartProgress();
            var task = run(agent, cts.Token);
            SyncCompactChat();
            await task;
            if (!ActiveChatWindow.IsActive && _talk == null) WindowEffects.CompletionSound();
            WindowEffects.Flash(ActiveChatWindow);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || session.LimitDeclined)
        {
            await agent.RecordStopAsync(cts.IsCancellationRequested ? Tr("Агент остановлен.", "Agent stopped.") : Tr("Агент остановлен: исчерпан ваш лимит расхода.", "Agent stopped. Your usage limit has been reached."));
        }
        catch (OperationCanceledException)
        {
            ReportRunError(agent, Tr("Сервер не ответил за отведённое время. Проверьте подключение к интернету и повторите.", "The server did not respond in time. Check your connection and retry."), ErrorFix.Retry);
        }
        catch (ApiException ex)
        {
            if (_provider is ChatGptClient) App.LogError(ex);
            ReportRunError(agent, ex.Message, FixFor(ex));
        }
        catch (NetworkRouteException ex)
        {
            ReportRunError(agent, ex.Message, ErrorFix.Retry);
        }
        catch (HttpRequestException ex)
        {
            ReportRunError(agent, Tr("Нет связи с сервером. Проверьте подключение к интернету и адрес API в настройках.\n",
                "Could not reach the server. Check your internet connection and API address in settings.\n") + ex.Message, ErrorFix.Retry);
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            ReportRunError(agent, Tr("Не удалось выполнить запрос: ", "Could not complete the request: ") + ex.Message, ErrorFix.Retry);
        }
        finally
        {
            FinishTalkTask(agent, session.Voice, cts.IsCancellationRequested);
            cts.Dispose();
            _runs.Remove(agent);
            if (_computerRun == session) UpdateComputerUseOverlay();
            if (_agent == agent)
            {
                ClearDraft(interrupted: true);
                MarkUnfinishedToolRows();
                FinishProgress(Tr("Выполнение прервано", "Interrupted"));
                FlushTurnFiles();
                SyncCompactChat();
                SetRunning(false);
                if (_compactChat == null && (!IsKeyboardFocusWithin || Keyboard.FocusedElement is not TextBoxBase)) ComposerFocus.Focus();
            }
            SyncChat(agent, touched: true);
            ReleaseIdleWatchers();
            if (_agent == agent) _ = RefreshGitBranchAsync();
            if (_provider is not ChatGptClient)
            {
                _ = RefreshUsageAsync();
                _ = _chatGpt.RenewAsync();
            }
            else if (!AnyRunning && !_chatGpt.PlanAllowed) ApplyProvider();
            if (_agent == agent && _talkTasks.ContainsKey(agent)) _ = Dispatcher.InvokeAsync(StartQueuedTalkTask);
        }
    }

    void SetRunning(bool running)
    {
        UpdateChangesPill();
        RenderNextActions();
        UpdateComposerButtons();
        StopButton.IsEnabled = _cts?.IsCancellationRequested != true;
        ModelButton.IsEnabled = !running;
        ConversationModeButton.IsEnabled = WorkModeButton.IsEnabled = !running;
        _subagentTimer.IsEnabled = running;
        if (running) SetTaskbar(TaskbarItemProgressState.Indeterminate);
        else if (Taskbar.ProgressState != TaskbarItemProgressState.Error) SetTaskbar(TaskbarItemProgressState.None);
    }

    void SetTaskbar(TaskbarItemProgressState state)
    {
        bool pauseChanged = (Taskbar.ProgressState == TaskbarItemProgressState.Paused) != (state == TaskbarItemProgressState.Paused);
        Taskbar.ProgressState = state;
        Taskbar.ProgressValue = state is TaskbarItemProgressState.Paused or TaskbarItemProgressState.Error ? 1 : 0;
        if (pauseChanged)
        {
            UpdateChangesPill();
            UpdateWorkStatus();
        }
    }

    void Window_PreviewKeyDown(object s, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (IsShown(SearchLayer)) return;
        if (IsShown(PictureOverlay) && Keyboard.Modifiers == ModifierKeys.None && key is Key.Left or Key.Right)
        {
            MovePicture(key == Key.Left ? -1 : 1);
            e.Handled = true;
            return;
        }
        if (key == Key.Escape)
        {
            if (Keyboard.FocusedElement is TextBox box && ChatList.IsAncestorOf(box)) return;
            if (IsShown(PictureOverlay)) ClosePicture();
            else if (SettingsOpen) CloseSettings();
            else if (IsShown(FlyoutLayer)) CloseFlyout();
            else if (_overlayOpen) CloseOverlay();
            else if (VoiceShown) CancelVoice();
            else if (_talk != null) EndTalk();
            else if (IsShown(SubagentsWorkspace)) CloseSubagents();
            else if (IsShown(BrowserPane) && (_browserExpanded || BrowserPane.IsKeyboardFocusWithin)) CloseBrowser();
            else if (IsShown(QuestionHost)) StopAgent();
            else if (IsShown(PreviewPane)) ClosePreview();
            else if (_cts != null) StopAgent();
            else return;
            e.Handled = true;
            return;
        }
        if (SettingsOpen) return;
        const ModifierKeys ctrl = ModifierKeys.Control, ctrlShift = ModifierKeys.Control | ModifierKeys.Shift, none = ModifierKeys.None;
        Action? action = (Keyboard.Modifiers, key) switch
        {
            (ctrl, Key.N) => StartNewChat,
            (ctrl, Key.H) => ToggleSidebar,
            (ctrl, Key.K) => OpenSearch,
            (ctrl, Key.O) => () => Attach_Click(this, e),
            (ctrlShift, Key.O) => () => OpenWorkDir_Click(this, e),
            (ctrlShift, Key.C) => () => CopyLastAnswer_Click(this, e),
            (ctrl, Key.B) => () => Context_Click(this, e),
            (ctrl, Key.OemComma) => ShowSettings,
            (ctrl, Key.L) => () => InputBox.Focus(),
            (none, Key.F1) => ShowShortcuts,
            (none, Key.F10) => () => More_Click(this, e),
            (none, Key.PageUp or Key.PageDown) when InputBox.LineCount <= 1 && !IsShown(SubagentsWorkspace) &&
                (ReferenceEquals(Keyboard.FocusedElement, InputBox) || Keyboard.FocusedElement is not TextBoxBase) =>
                () => ScrollChatBy((key == Key.PageDown ? 1 : -1) * ChatScroll.ViewportHeight * 0.85),
            _ => null,
        };
        if (action == null) return;
        action();
        e.Handled = true;
    }

    void More_Click(object s, RoutedEventArgs e)
    {
        MoreMenu.PlacementTarget = MoreButton;
        MoreMenu.IsOpen = true;
    }

    void ShowShortcuts()
    {
        (string Keys, string Action)[] rows =
        [
            ("Enter", Tr("отправить сообщение", "send message")), ("Shift+Enter", Tr("новая строка", "new line")),
            ("Esc", Tr("отменить голосовой ввод, остановить агента, закрыть панель", "cancel voice input, stop the agent, or close the panel")),
            ("Ctrl+N", Tr("новый чат", "new chat")), ("Ctrl+H", Tr("показать или скрыть список чатов", "toggle chat list")), ("F2, Delete", Tr("переименовать, удалить чат в списке", "rename or delete the selected chat")),
            ("Ctrl+K", Tr("поиск по чатам и рабочей папке", "search chats and the working folder")),
            ("Ctrl+O", Tr("прикрепить файлы", "attach files")), ("Ctrl+V", Tr("вставить файлы или скриншот из буфера", "paste files or a screenshot")),
            ("Ctrl+Shift+O", Tr("открыть рабочую папку", "open working folder")), ("Ctrl+Shift+C", Tr("скопировать последний ответ", "copy latest response")), ("Ctrl+B", Tr("контекст и расход токенов", "context and token usage")),
            ("Ctrl+,", Tr("настройки", "settings")), ("Ctrl+L", Tr("перейти в поле ввода", "focus the message box")), ("PageUp, PageDown", Tr("листать переписку", "scroll chat")), ("F10", Tr("другие команды", "more actions")),
        ];
        var grid = new Grid { ColumnDefinitions = { new() { Width = GridLength.Auto }, new() } };
        for (int i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var keys = Theme.KeyBadge(rows[i].Keys);
            keys.Margin = new(0, 0, 16, 8);
            keys.HorizontalAlignment = HorizontalAlignment.Left;
            keys.VerticalAlignment = VerticalAlignment.Top;
            var action = new TextBlock { Text = rows[i].Action, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) }.Paint(TextBlock.ForegroundProperty, "TextSoft");
            Grid.SetRow(keys, i);
            Grid.SetRow(action, i);
            Grid.SetColumn(action, 1);
            grid.Children.Add(keys);
            grid.Children.Add(action);
        }
        DarkDialog.Show(this, Tr("Сочетания клавиш", "Keyboard shortcuts"), grid);
    }
}
