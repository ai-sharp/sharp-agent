using SherpaOnnx;

namespace SharpAgent.Core;

sealed class LocalVoice : IDisposable
{
    const int MaxSegmentSeconds = 20;
    OfflineRecognizer? _recognizer;
    VoiceRecognitionMode _recognitionMode;
    readonly string _russianVoice, _englishVoice;
    readonly SileroSpeech? _silero;
    OfflineTts? _russian, _english;

    internal LocalVoice(string? russianVoice = null, string? englishVoice = null)
    {
        _russianVoice = RussianVoice(russianVoice);
        _englishVoice = EnglishVoice(englishVoice);
        if (_russianVoice != "denis" && VoicePackage.SileroReady) _silero = new(Path.Combine(VoicePackage.Root, VoicePackage.Silero, VoicePackage.SileroModel));
    }

    internal void PrepareRecognition(VoiceRecognitionMode mode)
    {
        if (_recognizer != null && mode == _recognitionMode) return;
        _recognizer?.Dispose();
        _recognizer = null;
        _recognitionMode = mode;
        var config = new OfflineRecognizerConfig();
        var folder = Path.Combine(VoicePackage.Root, VoicePackage.RecognizerFolder(mode));
        if (mode == VoiceRecognitionMode.Russian)
        {
            config.ModelConfig.ModelType = "nemo_transducer";
            config.ModelConfig.Transducer.Encoder = Path.Combine(folder, "encoder.int8.onnx");
            config.ModelConfig.Transducer.Decoder = Path.Combine(folder, "decoder.onnx");
            config.ModelConfig.Transducer.Joiner = Path.Combine(folder, "joiner.onnx");
            config.ModelConfig.Tokens = Path.Combine(folder, "tokens.txt");
        }
        else if (mode == VoiceRecognitionMode.Auto)
        {
            config.ModelConfig.ModelType = "nemo_ctc";
            config.ModelConfig.NeMoCtc.Model = Path.Combine(folder, VoicePackage.MultilingualModel);
            config.ModelConfig.Tokens = Path.Combine(folder, "tokens.txt");
        }
        else
        {
            config.ModelConfig.Whisper.Encoder = Path.Combine(folder, "base-encoder.int8.onnx");
            config.ModelConfig.Whisper.Decoder = Path.Combine(folder, "base-decoder.int8.onnx");
            config.ModelConfig.Whisper.Task = "transcribe";
            if (mode == VoiceRecognitionMode.English) config.ModelConfig.Whisper.Language = "en";
            config.ModelConfig.Tokens = Path.Combine(folder, "base-tokens.txt");
        }
        config.ModelConfig.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        _recognizer = new(config);
    }

    internal static string RussianVoice(string? voice) => voice is "aidar" or "baya" or "kseniya" or "eugene" or "denis" ? voice : "xenia";
    internal static string EnglishVoice(string? voice) => voice == "ryan" ? voice : "lessac";

    internal static VoiceActivityDetector Detector(bool dictation = false)
    {
        var config = new VadModelConfig();
        config.SileroVad.Model = Path.Combine(VoicePackage.Root, VoicePackage.Vad);
        config.SileroVad.MinSilenceDuration = dictation ? 0.55f : 0.38f;
        if (!dictation) config.SileroVad.MinSpeechDuration = 0.16f;
        config.SileroVad.MaxSpeechDuration = MaxSegmentSeconds;
        return new(config, 30);
    }

    internal string Recognize(float[] samples)
    {
        var recognizer = _recognizer ?? throw new InvalidOperationException();
        using var stream = recognizer.CreateStream();
        stream.AcceptWaveform(VoiceRecorder.SampleRate, samples);
        recognizer.Decode(stream);
        return stream.Result.Text.Trim();
    }

    internal string RecognizeRecording(byte[] wav, CancellationToken ct)
    {
        const int rate = VoiceRecorder.SampleRate;
        int length = (wav.Length - VoiceRecorder.WavHeaderBytes) / sizeof(short);
        ct.ThrowIfCancellationRequested();
        if (length <= rate * MaxSegmentSeconds) return Recognize(ReadSamples(0, length));
        using var vad = Detector(dictation: true);
        var phrases = new List<string>();
        int previousEnd = 0;
        for (int at = 0; at < length; at += rate)
        {
            ct.ThrowIfCancellationRequested();
            vad.AcceptWaveform(ReadSamples(at, Math.Min(rate, length - at)));
            DecodeSegments();
        }
        vad.Flush();
        DecodeSegments();
        return string.Join(' ', phrases);

        void DecodeSegments()
        {
            while (!vad.IsEmpty())
            {
                ct.ThrowIfCancellationRequested();
                var segment = vad.Front();
                vad.Pop();
                int start = Math.Max(previousEnd, segment.Start - rate);
                int end = Math.Min(length, segment.Start + segment.Samples.Length);
                if (end <= start) continue;
                previousEnd = end;
                var text = Recognize(ReadSamples(start, end - start));
                if (text.Length > 0) phrases.Add(text);
            }
        }

        float[] ReadSamples(int start, int count)
        {
            var pcm = MemoryMarshal.Cast<byte, short>(wav.AsSpan(VoiceRecorder.WavHeaderBytes + start * sizeof(short), count * sizeof(short)));
            var samples = new float[count];
            for (int i = 0; i < samples.Length; i++) samples[i] = pcm[i] / 32768f;
            return samples;
        }
    }

    internal async Task SpeakAsync(string text, ReplyLanguage language, double speed, CancellationToken ct, TalkAudio? capture = null, Action? playbackStarted = null)
    {
        using var chunks = SpeechChunks(text).GetEnumerator();
        if (!chunks.MoveNext()) return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var audio = await SynthesizeAsync(chunks.Current, language, speed, stop.Token).ConfigureAwait(false);
        while (true)
        {
            var playing = PlayAsync(audio, stop.Token, capture, playbackStarted);
            if (audio.Pcm.Length > 0) playbackStarted = null;
            if (!chunks.MoveNext())
            {
                await playing.ConfigureAwait(false);
                return;
            }
            var next = SynthesizeAsync(chunks.Current, language, speed, stop.Token);
            if (await Task.WhenAny(playing, next).ConfigureAwait(false) == playing && !playing.IsCompletedSuccessfully) stop.Cancel();
            await Task.WhenAll(playing, next).ConfigureAwait(false);
            audio = await next.ConfigureAwait(false);
        }
    }

    internal static IEnumerable<string> SpeechChunks(string text)
    {
        bool first = true;
        for (int at = 0; at < text.Length;)
        {
            int length = Math.Min(first ? 120 : 500, text.Length - at);
            if (at + length < text.Length)
            {
                int end = text.LastIndexOfAny(['\n', '.', '!', '?'], at + length - 1, length);
                int minimum = at + (first ? 24 : 100);
                if (end < minimum) end = text.LastIndexOf(' ', at + length - 1, length);
                if (end >= minimum) length = end + 1 - at;
            }
            var chunk = text.Substring(at, length).Trim();
            at += length;
            if (!chunk.Any(char.IsLetterOrDigit)) continue;
            first = false;
            yield return chunk;
        }
    }

    internal async Task<(short[] Pcm, int Rate)> SynthesizeAsync(string text, ReplyLanguage language, double speed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (language == ReplyLanguage.Russian) text = TalkWords.RussianPlaybackText(text);
        if (!text.Any(char.IsLetterOrDigit)) return ([], 0);
        int rate;
        short[] pcm;
        if (language == ReplyLanguage.Russian && _silero != null)
        {
            var bytes = await _silero.GenerateAsync(text, _russianVoice, speed, ct).ConfigureAwait(false);
            rate = SileroSpeech.SampleRate;
            pcm = MemoryMarshal.Cast<byte, short>(bytes).ToArray();
        }
        else (rate, pcm) = await Task.Run(() =>
        {
            var audio = SpeechEngine(language).Generate(text, (float)speed, 0);
            try
            {
                var samples = audio.Samples;
                return (audio.SampleRate, Array.ConvertAll(samples, sample => (short)(Math.Clamp(sample, -1, 1) * short.MaxValue)));
            }
            finally { audio.Dispose(); }
        }, ct).ConfigureAwait(false);
        return (pcm, rate);
    }

    internal static Task PlayAsync((short[] Pcm, int Rate) audio, CancellationToken ct, TalkAudio? capture, Action? playbackStarted) =>
        audio.Rate > 0 && audio.Pcm.Length > 0
            ? Task.Run(() => SpeechPlayback.Play(audio.Pcm, audio.Rate, ct, capture, playbackStarted), ct) : Task.CompletedTask;

    internal void PrepareSpeech(ReplyLanguage language)
    {
        if (language == ReplyLanguage.Russian && _silero != null) _silero.Prepare();
        else SpeechEngine(language);
    }

    OfflineTts SpeechEngine(ReplyLanguage language) => language == ReplyLanguage.Russian
        ? _russian ??= CreateVoice(VoicePackage.Denis)
        : _english ??= CreateVoice(_englishVoice == "ryan" && VoicePackage.RyanReady ? VoicePackage.Ryan : VoicePackage.Lessac);

    static OfflineTts CreateVoice(string name)
    {
        var folder = Path.Combine(VoicePackage.Root, name);
        var config = new OfflineTtsConfig();
        config.Model.Vits.Model = Path.Combine(folder, VoicePackage.VoiceModel(name));
        config.Model.Vits.Tokens = Path.Combine(folder, "tokens.txt");
        config.Model.Vits.DataDir = Path.Combine(folder, "espeak-ng-data");
        config.Model.NumThreads = 2;
        return new(config);
    }

    public void Dispose()
    {
        _recognizer?.Dispose();
        _silero?.Dispose();
        _russian?.Dispose();
        _english?.Dispose();
    }
}
