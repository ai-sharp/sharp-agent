using System.Windows.Data;
using System.Windows.Documents;

namespace SharpAgent;

public partial class MainWindow
{
    static readonly (double Value, string Label)[] VoiceSpeeds = [(0.75, "0.75×"), (1, "1×"), (1.25, "1.25×"), (1.5, "1.5×")];
    static readonly (string Value, string Label)[] RussianVoices = [("xenia", "Ксения"), ("kseniya", "Ксения (kseniya)"),
        ("baya", "Бая"), ("aidar", "Айдар"), ("eugene", "Евгений"), ("denis", "Денис (Piper)")];
    static readonly (string Value, string Label)[] EnglishVoices = [("lessac", "Lessac"), ("ryan", "Ryan")];
    double _settingsVoiceSpeed;
    VoiceRecognitionMode _settingsVoiceInputMode;
    string _settingsRussianVoice = "xenia", _settingsEnglishVoice = "lessac";
    Style? _readAloudStyle;
    Button? _readingButton;
    CancellationTokenSource? _localPlaybackStop;
    Task _localPlayback = Task.CompletedTask;
    Task _playbackWork = Task.CompletedTask;
    LocalVoice? _playbackVoice;
    (string Russian, string English, bool Silero, bool Ryan) _playbackVoices;
    readonly DispatcherTimer _playbackIdle = new() { Interval = TimeSpan.FromMinutes(2) };
    readonly AudioDucking _voiceDucking = new();

    void VoiceSpeed_Click(object sender, RoutedEventArgs e) => PickChoice(VoiceSpeedButton, VoiceSpeeds, _settingsVoiceSpeed, speed =>
    {
        _settingsVoiceSpeed = speed;
        ShowChoice(VoiceSpeedButton, VoiceSpeeds, speed);
    });

    static (VoiceRecognitionMode Value, string Label)[] VoiceInputModes() =>
        [(VoiceRecognitionMode.Auto, Tr("Авто (GigaAM)", "Auto (GigaAM)")), (VoiceRecognitionMode.Russian, Tr("Русский", "Russian")),
            (VoiceRecognitionMode.English, Tr("Английский", "English")),
            (VoiceRecognitionMode.Groq, Tr("API-ключ Groq", "Groq API key"))];

    static (string Value, string Label)[] RussianVoiceChoices() => RussianVoices.Select(voice =>
        (voice.Value, Tr(voice.Label, voice.Value == "denis" ? "Denis (Piper)" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(voice.Value)))).ToArray();

    void ShowVoiceOptions()
    {
        ShowChoice(VoiceRecognitionButton, VoiceInputModes(), _settingsVoiceInputMode);
        ShowChoice(RussianVoiceButton, RussianVoiceChoices(), _settingsRussianVoice);
        ShowChoice(EnglishVoiceButton, EnglishVoices, _settingsEnglishVoice);
    }

    void VoiceOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender == VoiceRecognitionButton) PickChoice(VoiceRecognitionButton, VoiceInputModes(), _settingsVoiceInputMode, choice =>
        {
            _settingsVoiceInputMode = choice;
            ShowVoiceOptions();
            ShowVoicePackageStatus();
        });
        else if (sender == RussianVoiceButton) PickChoice(RussianVoiceButton, RussianVoiceChoices(), _settingsRussianVoice, choice =>
        {
            _settingsRussianVoice = choice;
            ShowVoiceOptions();
        });
        else PickChoice(EnglishVoiceButton, EnglishVoices, _settingsEnglishVoice, choice =>
        {
            _settingsEnglishVoice = choice;
            ShowVoiceOptions();
        });
    }

    void PreviewVoice_Click(object sender, RoutedEventArgs e)
    {
        if (_readingButton == PreviewVoiceButton)
        {
            _localPlaybackStop?.Cancel();
            SetReadingButton(null);
            return;
        }
        if (_settingsRussianVoice != "denis" && !VoicePackage.SileroReady || _settingsEnglishVoice == "ryan" && !VoicePackage.RyanReady)
        {
            ShowToast(Tr("Скачайте голосовой пакет для выбранных голосов.", "Download the voice package for the selected voices."), ToastKind.Info);
            return;
        }
        PlayLocalVoice([("Привет! Вот как звучит голос агента.", ReplyLanguage.Russian),
            ("Hello! This is how the agent sounds.", ReplyLanguage.English)], _settingsVoiceSpeed, _settingsRussianVoice, _settingsEnglishVoice, PreviewVoiceButton);
    }

    Button ReadAloudButton(RichTextBox answer)
    {
        if (_readAloudStyle == null)
        {
            _readAloudStyle = new(typeof(Button), Theme.Style("QuietIconButton"));
            var hidden = new DataTrigger { Binding = new Binding(nameof(Visibility)) { Source = TalkPanel }, Value = Visibility.Visible };
            hidden.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
            _readAloudStyle.Triggers.Add(hidden);
        }
        var button = Theme.IconButton("\uE767", Tr("Озвучить ответ", "Read response aloud"), 28);
        button.Style = _readAloudStyle;
        button.Click += (_, _) =>
        {
            if (_readingButton == button)
            {
                _localPlaybackStop?.Cancel();
                SetReadingButton(null);
                return;
            }
            var text = string.Join("\n", answer.Document.Blocks.Where(block => block is not BlockUIContainer { Child: CodeBlockView })
                .Select(block => new TextRange(block.ContentStart, block.ContentEnd).Text));
            text = Regex.Replace(text, @"[\uE000-\uF8FF\uFFFC]", "").Trim();
            if (text.Length == 0) return;
            PlayLocalVoice([(text, _agent.ReplyLanguageFor(text))], _state.VoiceSpeed, _state.RussianVoice, _state.EnglishVoice, button);
        };
        return button;
    }

    void SetReadingButton(Button? button, bool loading = false)
    {
        if (_readingButton == PreviewVoiceButton)
            PreviewVoiceButton.SetCurrentValue(ContentControl.ContentProperty, Tr("Прослушать", "Preview voices"));
        else if (_readingButton is { } previous)
        {
            previous.Content = "\uE767";
            var read = Tr("Озвучить ответ", "Read response aloud");
            previous.ToolTip = read;
            AutomationProperties.SetName(previous, read);
        }
        _readingButton = button;
        if (button == null) return;
        if (button == PreviewVoiceButton)
        {
            button.SetCurrentValue(ContentControl.ContentProperty, Tr("Остановить", "Stop"));
            return;
        }
        var stop = loading ? Tr("Готовлю озвучку… Нажмите для отмены", "Preparing audio… Select to cancel") :
            Tr("Остановить озвучку", "Stop reading aloud");
        button.Content = loading ? MakeSpinner(14, alwaysAnimate: true) : new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("F0 M7,0 A7,7 0 1 1 7,14 A7,7 0 1 1 7,0 Z M5,5 H9 V9 H5 Z"),
            Fill = button.Foreground,
        };
        button.ToolTip = stop;
        AutomationProperties.SetName(button, stop);
    }

    void PlayLocalVoice((string Text, ReplyLanguage Language)[] phrases, double speed, string? russianVoice, string? englishVoice, Button? button = null)
    {
        if (_talk != null || _talkClosing || VoiceShown || !MicButton.IsEnabled) return;
        if (!VoicePackage.SpeechReady)
        {
            ShowToast(Tr("Для озвучки нужен локальный голосовой пакет.", "Read aloud needs the local voice package."),
                ToastKind.Info, Tr("Настройки", "Settings"), () => OpenSettings(VoicePackageButton));
            return;
        }
        _playbackIdle.Stop();
        _localPlaybackStop?.Cancel();
        var stop = _localPlaybackStop = new();
        SetReadingButton(button, loading: true);
        _localPlayback = PlayLocalVoiceAsync(_localPlayback, stop, phrases, speed, russianVoice, englishVoice, button);
    }

    void WarmReadAloud(string? text = null)
    {
        if (!IsVisible || _talk != null || _talkClosing || VoiceShown || !MicButton.IsEnabled || !_localPlayback.IsCompleted || !VoicePackage.SpeechReady) return;
        _playbackIdle.Stop();
        _localPlayback = WarmReadAloudAsync(_agent.ReplyLanguageFor(text));
    }

    async Task WarmReadAloudAsync(ReplyLanguage language)
    {
        try
        {
            var voice = PlaybackVoice(_state.RussianVoice, _state.EnglishVoice);
            await (_playbackWork = Task.Run(() => voice.PrepareSpeech(language)));
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            ReleasePlaybackVoice();
        }
        if (_localPlaybackStop == null && _playbackVoice != null) _playbackIdle.Start();
    }

    LocalVoice PlaybackVoice(string? russianVoice, string? englishVoice)
    {
        var russian = LocalVoice.RussianVoice(russianVoice);
        var english = LocalVoice.EnglishVoice(englishVoice);
        var voices = (russian, english, russian != "denis" && VoicePackage.SileroReady, english == "ryan" && VoicePackage.RyanReady);
        if (_playbackVoice != null && _playbackVoices == voices) return _playbackVoice;
        ReleasePlaybackVoice();
        _playbackVoices = voices;
        return _playbackVoice = new(russianVoice: russian, englishVoice: english);
    }

    void ReleasePlaybackVoice()
    {
        _playbackIdle.Stop();
        if (_playbackVoice is not { } voice) return;
        _playbackVoice = null;
        _ = _playbackWork.ContinueWith(_ =>
        {
            try { voice.Dispose(); }
            catch (Exception ex) { App.LogError(ex); }
        }, TaskScheduler.Default);
    }

    async Task PlayLocalVoiceAsync(Task previous, CancellationTokenSource stop, (string Text, ReplyLanguage Language)[] phrases, double speed,
        string? russianVoice, string? englishVoice, Button? button)
    {
        bool duck = _state.DuckOtherApps && button != PreviewVoiceButton;
        using (stop)
        {
            try
            {
                await previous;
                stop.Token.ThrowIfCancellationRequested();
                var voice = PlaybackVoice(russianVoice, englishVoice);
                Action? playbackStarted = null;
                if (duck || button != null && button != PreviewVoiceButton) playbackStarted = () =>
                {
                    playbackStarted = null;
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        if (_localPlaybackStop != stop || stop.IsCancellationRequested) return;
                        if (duck) _voiceDucking.Start();
                        SetReadingButton(button);
                    });
                };
                await (_playbackWork = Task.Run(async () =>
                {
                    foreach (var (text, language) in phrases)
                        await voice.SpeakAsync(text, language, speed, stop.Token, playbackStarted: playbackStarted).ConfigureAwait(false);
                }, stop.Token));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex)
            {
                App.LogError(ex);
                ReleasePlaybackVoice();
                ShowToast(Tr("Не удалось озвучить текст.", "Could not read the text aloud."), ToastKind.Error);
            }
            finally
            {
                if (duck) _voiceDucking.Stop();
                if (_localPlaybackStop == stop)
                {
                    _localPlaybackStop = null;
                    if (_playbackVoice != null) _playbackIdle.Start();
                    SetReadingButton(null);
                }
            }
        }
    }
}
