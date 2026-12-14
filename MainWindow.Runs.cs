namespace SharpAgent;

public partial class MainWindow
{
    sealed class ChatRun(AgentRunner agent, Action prepare)
    {
        public readonly SemaphoreSlim Confirmations = new(1, 1);
        public readonly CancellationTokenSource Cancellation = new();
        public readonly ChatHistory.View History = agent.HistoryView;
        public readonly List<Action> Events = [];
        public readonly Action Prepare = prepare;
        public Action? Progress;
        public StringBuilder? Delta;
        public bool DeltaUsesTools;
        public TaskCompletionSource? Activated;
        public FrameworkElement? Question, QuestionFocus;
        public (Clarification Question, TaskCompletionSource<string> Reply)? VoiceQuestion;
        public TalkTaskStatus Voice { get; init; } = new();
        public ExtraTask? Extra { get; init; }
        public AgentRunner Owner => Extra?.Owner ?? agent;
        public ConfirmRequest? VoicePermission;
        public bool VoicePermissionAnnounced;
        public bool LimitDeclined;
        public ComputerRun? Computer;
    }

    sealed class ComputerRun
    {
        public string Status = "";
        public ComputerUseOverlay.ToolActivity? Activity;
        public string? Detail, Reasoning, ToolId;
        public StringBuilder? Draft;
        public object? Stream;
    }

    readonly Dictionary<AgentRunner, ChatRun> _runs = [];
    readonly Dictionary<string, (string Message, ErrorFix Fix)> _chatErrors = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, (string Text, Attachment[] Files)> _chatDrafts = new(StringComparer.OrdinalIgnoreCase);
    ComputerUseOverlay? _computerOverlay;
    ChatRun? _computerRun;
    ChatRun? CurrentRun => _agent != null ? _runs.GetValueOrDefault(_agent) : null;
    CancellationTokenSource? _cts => CurrentRun?.Cancellation;
    bool AnyRunning => _runs.Count > 0;

    AgentRunner CreateAgent(bool temporary = false)
    {
        var context = _agent == null ? _toolContext : _toolContext.ForChat();
        var agent = new AgentRunner(new ToolRegistry(context), new ChatStore(AppPaths.HistoryFolder, AppPaths.LogsFolder))
        {
            Api = _provider, Provider = _config.Provider, MaxTokens = _config.MaxTokens,
            AutoChatTitles = _config.AutoChatTitles,
            SuggestNextActions = _config.SuggestNextActions,
            IsTemporary = temporary,
            RussianLanguage = _config.RussianLanguage,
            FastMode = _state.FastMode, UseSubagents = _config.UseSubagents, ReasoningEffort = _agent?.ReasoningEffort,
            ModelSupportsVision = id => _models.GetValueOrDefault(id)?.Vision, ModelContextTokens = id => _models.GetValueOrDefault(id)?.ContextTokens,
            EconomyModel = () => _state.EconomyModels?.GetValueOrDefault(_config.Provider) is { } candidate &&
                _models.GetValueOrDefault(candidate)?.Chat == true &&
                (_usage.RateOf(candidate) is not { } rate || CurrentModel() is not { } model || _usage.RateOf(model) is not { } current || rate <= current) ? candidate : null,
            LocalModel = () => _config.LocalModel,
        };
        agent.ConfirmAsync = request => Dispatcher.CheckAccess() ? ConfirmTaskAsync(agent, request)
            : Dispatcher.InvokeAsync(() => ConfirmTaskAsync(agent, request)).Task.Unwrap();
        agent.ClarifyAsync = (question, ct) => AskClarificationAsync(agent, question, ct);
        agent.CanSpendAsync = () => CheckLimitsAsync(agent);
        agent.AssistantText += (text, elapsed, sentAt) =>
        {
            if (_runs.TryGetValue(agent, out var run))
            {
                if (elapsed != null)
                    run.Voice.Report = agent.History.Count > 0 && AgentRunner.MetaOf(agent.History[^1])?["local_command"] != null
                        ? run.Voice.Finished.LastOrDefault()?.Reply(_talk?.SpokenLanguage ?? agent.ReplyLanguageFor()) ??
                            Tr("Результат команды в чате.", "The command result is in chat.")
                        : VoiceDetail(text, 700);
                if (run.Computer is { } computer && VoiceDetail(text) is { } detail)
                    SetComputerProgress(run, computer.Draft == null ? Tr("Сообщение агента", "Agent message") : computer.Status,
                        detail, streaming: true);
            }
            var actions = elapsed != null && agent.History.Count > 0 ? AgentRunner.NextActionsOf(agent.History[^1]) : [];
            Publish(agent, () => OnAssistantText(text, elapsed, sentAt, actions));
        };
        agent.AssistantDelta += (text, usesTools) => PublishDelta(agent, text, usesTools);
        agent.ProgressReported += progress =>
        {
            if (_runs.TryGetValue(agent, out var run))
            {
                if (progress.Commentary is { Length: > 0 } commentary) run.Voice.Finding = VoiceDetail(commentary, 400);
                if (run.Computer is { } computer)
                {
                    if (!string.IsNullOrWhiteSpace(progress.Reasoning)) computer.Reasoning = ComputerStreamPreview(progress.Reasoning);
                    if (!string.IsNullOrWhiteSpace(progress.Commentary))
                    {
                        var message = ComputerStreamPreview(progress.Commentary);
                        var detail = computer.Reasoning == null ? message : message == null ? computer.Reasoning : computer.Reasoning + "\n\n" + message;
                        SetComputerProgress(run, Tr("Сообщение агента", "Agent message"), detail, streaming: true);
                    }
                    else if (computer.Draft == null && !string.IsNullOrWhiteSpace(progress.Reasoning))
                        SetComputerProgress(run, Tr("Рассуждаю…", "Reasoning…"), computer.Reasoning, streaming: true);
                }
            }
            Publish(agent, () => OnModelProgress(progress), progress: true);
        };
        agent.ToolCallStarted += call =>
        {
            if (_runs.TryGetValue(agent, out var run))
            {
                if (call.Name is "exec_command" or "run_command" or "run_plugin")
                    run.Voice.Running[call.Id] = ArgumentOf(call.ArgumentsJson, "session_id") is { } session &&
                        run.Voice.Running.Remove(session, out var pending) ? pending : VoiceDetail(CommandText(call.ArgumentsJson) ??
                        ArgumentOf(call.ArgumentsJson, "name") ?? call.Name, 260) ?? call.Name;
                else if (call.Name == "update_plan")
                    run.Voice.PendingPlans[call.Id] = AgentRunner.PlanItems(ParseObject(call.ArgumentsJson));
                if (run.Computer != null && !ComputerTools.IsControl(call.Name)) ShowComputerTool(run, call);
            }
            Publish(agent, () => OnToolCallStarted(call));
        };
        agent.ToolCallFinished += result =>
        {
            if (_runs.TryGetValue(agent, out var run))
            {
                if (run.Voice.Running.Remove(result.Id, out var command))
                {
                    if (result.Name == "exec_command" && ShellTools.Sessions.RunningId(result.Output) is { } session)
                        run.Voice.Running[session] = command;
                    else RecordTalkCommand(run.Voice, result, command);
                }
                if (run.Voice.PendingPlans.Remove(result.Id, out var plan) && !result.IsError)
                {
                    UpdateTalkPlan(agent, run.Voice, plan);
                    if (run.Extra is { } extra) SetExtraPlan(extra, plan);
                }
                if (run.Computer is { ToolId: { } id } computer && id == result.Id)
                {
                    computer.ToolId = null;
                    SetComputerProgress(run, Tr("Действие завершено", "Action finished"), computer.Detail, activity: computer.Activity);
                }
            }
            long finishedAt = Environment.TickCount64;
            Publish(agent, () => OnToolCallFinished(result, finishedAt));
        };
        agent.CompactionStarted += () =>
        {
            SetComputerPhase(agent, Tr("Сжатие контекста…", "Compacting context…"));
            Publish(agent, ShowCompacting);
        };
        agent.PreparingContext += status =>
        {
            SetComputerPhase(agent, status);
            Publish(agent, () => ShowPreparingContext(status), progress: true);
        };
        agent.ThinkingStarted += () =>
        {
            SetComputerPhase(agent, Tr("Думаю…", "Thinking…"));
            Publish(agent, ShowThinking);
        };
        agent.SubagentChanged += update =>
        {
            if (_runs.TryGetValue(agent, out var run) && (update.Started == null || update.Elapsed != null))
                run.Voice.Workers[update.Id] = update.Elapsed == null ? null : !update.Failed;
            Publish(agent, () => OnSubagentChanged(update));
        };
        agent.ComputerUseStarted += call =>
        {
            if (!_runs.TryGetValue(agent, out var run)) return;
            run.Computer ??= new();
            ShowComputerTool(run, call);
            UpdateComputerUseOverlay(run);
        };
        agent.UsageReported += (model, usage) =>
        {
            if (_config.Provider == AgentProvider.Tooken) _usage.AddLocal(model, usage.PromptTokens + usage.CompletionTokens);
            if (_agent == agent) UpdateContextBanner();
            else UpdateUsageFlyout();
        };
        agent.Warning += text => Publish(agent, () => AddNotice(text, true));
        agent.Stopped += text =>
        {
            if (_runs.TryGetValue(agent, out var run)) run.Voice.Failure = VoiceDetail(text, 350) ?? Tr("Работа прервана.", "The task was interrupted.");
            Publish(agent, () => ShowStop(text));
        };
        agent.Notice += text => Publish(agent, () => AddNotice(text));
        agent.Retrying += (attempt, total) =>
        {
            SetComputerPhase(agent, Tr($"Переподключение {attempt}/{total}", $"Reconnecting {attempt}/{total}"));
            Publish(agent, () => ShowReconnect(attempt, total));
        };
        agent.ChatTitleChanged += () => SyncChat(agent, touched: false);
        agent.ChatCreated += () =>
        {
            if (_agent == agent) _state.CurrentChat = Path.GetFileName(agent.ChatPath);
            _state.RememberChatFolder(agent);
            _state.Save();
            SyncChat(agent, touched: true);
        };
        return agent;
    }

    async Task<bool> ConfirmTaskAsync(AgentRunner agent, ConfirmRequest request)
    {
        if (!request.RequiresPrompt(_confirmationMode)) return true;
        var run = _runs[agent];
        await run.Confirmations.WaitAsync(run.Cancellation.Token);
        try
        {
            run.VoicePermission = request;
            run.VoicePermissionAnnounced = false;
            RefreshComputerProgress(run);
            await WaitForActiveChatAsync(run);
            return await ConfirmAsync(request, run.Cancellation.Token);
        }
        finally
        {
            run.VoicePermission = null;
            run.Confirmations.Release();
            RefreshComputerProgress(run);
        }
    }

    ChatRun? RunningChat(string path) =>
        _runs.Values.FirstOrDefault(run => run.Owner.ChatPath is { } file && PathHelper.SamePath(path, file));

    void UpdateComputerUseOverlay(ChatRun? preferred = null)
    {
        var previous = _computerRun;
        _computerRun = preferred ?? _runs.Values.FirstOrDefault(run => run.Computer != null);
        if (_computerRun is { } active)
        {
            _computerOverlay ??= new(Dispatcher, () =>
            {
                if (_computerRun is not { } run || run.Cancellation.IsCancellationRequested) return;
                if (CurrentRun == run) StopAgent();
                else run.Cancellation.Cancel();
            });
            RefreshComputerProgress(active, immediately: active != previous);
        }
        else
        {
            _computerOverlay?.Dispose();
            _computerOverlay = null;
        }
    }

    string? ComputerStreamPreview(string? text) => VoiceDetail(text) is { Length: >= 8 } preview ? preview : null;

    void ShowComputerTool(ChatRun run, ToolCallEvent call)
    {
        var computer = run.Computer!;
        computer.ToolId = call.Id;
        computer.Draft = null;
        var name = call.Name == "run_command" ? "exec_command" : call.Name;
        var (glyph, label) = Describe(name, call.ArgumentsJson);
        var command = name == "exec_command" ? VoiceDetail(CommandText(call.ArgumentsJson)) : null;
        var subject = DescribeToolSubject(name, call.ArgumentsJson, command, forOverlay: true);
        SetComputerProgress(run, ToolStatus(call) ?? label, computer.Reasoning ?? computer.Detail,
            activity: new(glyph, label, subject.Text, subject.File != null));
    }

    void SetComputerPhase(AgentRunner agent, string status)
    {
        if (!_runs.TryGetValue(agent, out var run) || run.Computer is not { } computer) return;
        computer.ToolId = null;
        computer.Draft = null;
        computer.Reasoning = null;
        SetComputerProgress(run, status);
    }

    void SetComputerProgress(ChatRun run, string status, string? detail = null, bool streaming = false, ComputerUseOverlay.ToolActivity? activity = null)
    {
        var computer = run.Computer!;
        if (status != computer.Status || !streaming) computer.Stream = null;
        if (streaming) computer.Stream ??= new();
        computer.Status = status;
        computer.Activity = activity;
        computer.Detail = detail;
        RefreshComputerProgress(run);
    }

    void RefreshComputerProgress(ChatRun run, bool immediately = false)
    {
        if (_computerRun != run || run.Computer is not { } computer || _computerOverlay is not { } overlay) return;
        if (run.VoicePermission is { } request)
            overlay.SetProgress(Tr("Ожидаю подтверждения…", "Waiting for confirmation…"), text: VoiceDetail(request.Title), immediately: true);
        else if (run.Question != null)
            overlay.SetProgress(Tr("Ожидаю ответа…", "Waiting for your reply…"), computer.Activity, immediately: true);
        else overlay.SetProgress(computer.Status, computer.Activity, computer.Detail, immediately, computer.Stream);
    }

    void SelectChat(AgentRunner agent)
    {
        if (_agent != agent)
        {
            _extraTaskWindow?.Close();
            EndTalk();
            _localPlaybackStop?.Cancel();
        }
        bool leavingTemporary = _agent.IsTemporary && _agent != agent;
        if (leavingTemporary)
        {
            _talkTasks.Remove(_agent);
            foreach (var run in _runs.Values.Where(run => run.Owner == _agent).ToArray()) run.Cancellation.Cancel();
        }
        if (!_agent.IsTemporary)
        {
            var previous = _agent.ChatPath ?? "";
            var text = ComposerDraft;
            if (text.Length > 0 || _pendingAttachments.Count > 0)
                _chatDrafts[previous] = (text.ReplaceLineEndings("\n"), _pendingAttachments.ToArray());
            else _chatDrafts.Remove(previous);
        }
        _agent = agent;
        _toolContext = agent.Context;
        ShowWorkDir();
        if (leavingTemporary && VoiceShown) CancelVoice();
        var draft = agent.IsTemporary ? default : _chatDrafts.GetValueOrDefault(agent.ChatPath ?? "");
        ComposerDraft = draft.Text ?? "";
        _pendingAttachments.Clear();
        if (draft.Files != null) _pendingAttachments.AddRange(draft.Files);
        RenderPendingAttachments();
        _state.CurrentChat = Path.GetFileName(agent.ChatPath);
        RenderCurrentChat();
        if (_talkTasks.ContainsKey(agent)) _ = Dispatcher.InvokeAsync(StartQueuedTalkTask);
    }

    void PublishDelta(AgentRunner agent, string? text, bool usesTools)
    {
        if (!_runs.TryGetValue(agent, out var run)) return;
        if (run.Computer is { } computer)
        {
            if (text == null) computer.Draft = null;
            else if (text.Length > 0)
            {
                var draft = (computer.Draft ??= new()).Append(text);
                SetComputerProgress(run, Tr("Пишу…", "Writing…"), ComputerStreamPreview(draft.ToString()), streaming: true);
            }
        }
        if (run.Extra != null) return;
        if (text == null)
        {
            Publish(agent, () => OnAssistantDelta(null, false));
            return;
        }
        else
        {
            if (run.Progress is { } latest) run.Events.Add(latest);
            run.Progress = null;
            (run.Delta ??= new()).Append(text);
            run.DeltaUsesTools |= usesTools;
        }
        if (_agent == agent) OnAssistantDelta(text, usesTools);
    }

    void FlushDelta(ChatRun run)
    {
        if (run.Delta is not { } delta) return;
        var text = delta.ToString();
        bool usesTools = run.DeltaUsesTools;
        run.Events.Add(() => OnAssistantDelta(text, usesTools));
        run.Delta = null;
        run.DeltaUsesTools = false;
    }

    void Publish(AgentRunner agent, Action action, bool progress = false)
    {
        if (!_runs.TryGetValue(agent, out var run) || run.Extra != null) return;
        FlushDelta(run);
        if (progress) run.Progress = action;
        else
        {
            if (run.Progress is { } latest) run.Events.Add(latest);
            run.Progress = null;
            run.Events.Add(action);
        }
        if (_agent == agent) action();
    }

    void RestoreRunningChat()
    {
        ResumeChatRequests();
        if (CurrentRun is not { } run) return;
        _suppressAnimation = true;
        try
        {
            run.Prepare();
            StartProgress();
            foreach (var action in run.Events) action();
            run.Progress?.Invoke();
            if (run.Delta is { } delta) OnAssistantDelta(delta.ToString(), run.DeltaUsesTools);
            _draftTimer?.Stop();
            if (_draftText.Length > 0) RenderDraft();
        }
        finally { _suppressAnimation = false; }
        UpdateWorkStatus();
    }

    void ResumeChatRequests()
    {
        foreach (var run in _runs.Values)
            if (run.Owner == _agent && run.Activated is { } ready)
            {
                run.Activated = null;
                ready.TrySetResult();
            }
    }

    async Task WaitForActiveChatAsync(ChatRun run)
    {
        var ct = run.Cancellation.Token;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_agent == run.Owner && ActiveChatWindow.IsVisible)
            {
                if (_chatOperation is not { IsCompleted: false } operation) return;
                await operation.WaitAsync(ct);
                continue;
            }
            var ready = run.Activated ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            RenderChatList();
            await ready.Task.WaitAsync(ct);
        }
    }

    void ReportRunError(AgentRunner agent, string message, ErrorFix fix)
    {
        if (_runs.TryGetValue(agent, out var run)) run.Voice.Failure = VoiceDetail(message, 350) ?? Tr("Ошибка выполнения.", "The task encountered an error.");
        if (agent.ChatPath is { } path) _chatErrors[path] = (message, fix);
        if (_agent == agent) AddError(message, fix);
    }
}
