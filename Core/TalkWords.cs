namespace SharpAgent.Core;

enum VoiceRoute { Conversation, Work, Chat, Subagents }

static partial class TalkWords
{
    internal static string Normalize(string text) => Subagent().Replace(Postgres().Replace(text, "PostgreSQL"), "субагент");

    internal static VoiceRoute Route(string text)
    {
        var match = DirectRequest().Match(text);
        if (!match.Success || Reference().IsMatch(text)) return VoiceRoute.Conversation;
        if (match.Groups["chat"].Success) return VoiceRoute.Chat;
        return match.Groups["worker"].Success ? VoiceRoute.Subagents : VoiceRoute.Work;
    }

    internal static string[] Assignments(string text)
    {
        if (text.Length > 6000 || Reference().IsMatch(text)) return [];
        var match = DirectRequest().Match(text);
        if (!match.Groups["worker"].Success) return [];
        var job = text[match.Length..].TrimStart(' ', ',', ':', '-', '—');
        if (SingleWorker().IsMatch(match.Value)) return Inspection().IsMatch(job) ? [job] : [];
        var pair = TwoJobs().Match(job);
        var first = pair.Groups["first"].Value;
        var second = pair.Groups["second"].Value;
        return Inspection().IsMatch(first) && Inspection().IsMatch(second) ? [first, second] : [];
    }

    internal static string? Choice(string text, IReadOnlyList<string> choices)
    {
        var answer = ChoiceNumber().Match(text.Trim()).Groups["id"].Value.ToLowerInvariant();
        int index = answer switch
        {
            "1" or "один" or "первый" or "one" or "first" => 0,
            "2" or "два" or "второй" or "two" or "second" => 1,
            "3" or "три" or "третий" or "three" or "third" => 2,
            "4" or "четыре" or "четвёртый" or "четвертый" or "four" or "fourth" => 3,
            "5" or "пять" or "пятый" or "five" or "fifth" => 4,
            _ => -1,
        };
        return index >= 0 && index < choices.Count ? choices[index] : null;
    }

    [GeneratedRegex(@"(?i)\bс[уа]б[ -]?агент(?=(?:а|у|ом|е|ы|ов|ам|ами|ах)?\b)")]
    private static partial Regex Subagent();

    [GeneratedRegex("""
        (?ix) \A \s* (?:(?:пожалуйста|слушай|давай|please)[,\s]+)* (?: (?:
            (?<worker> (?:поручи|попроси|передай|отдай|дай|поставь|делегируй|подключи|запусти|используй) \s+
                (?:(?:задачу|задание)\s+)? (?:(?:двум|двух|тр[её]м|тр[её]х|\d+)\s+)? субагент(?:у|а|ам|ов)
              | (?:use|ask|have|spawn|delegate\s+to) \s+ (?:(?:a|the|one|two|\d+)\s+)? sub[\x20-]?agents? )
          | (?<chat> (?:передай|отправь|поставь) \s+ (?:задачу\s+)? в\s+чат | (?:send|pass)\s+(?:the\s+task\s+)?to\s+(?:the\s+)?chat )
        ) (?=[\s,:—-]+\p{L}) |
            (?:проверь|проанализируй|изучи|посмотри|собери|исправь)\s+(?:этот\s+|текущий\s+)?(?:проект|код|сборку|тесты|изменения|ошибки|файл|папку)
          | (?:запусти|выполни|прогони)\s+(?:тесты|сборку|dotnet|git)
          | (?:inspect|review|build|check|fix|run)\s+(?:the\s+)?(?:project|code|build|tests|changes|file|dotnet|git)
        ) \b
        """)]
    private static partial Regex DirectRequest();

    [GeneratedRegex(@"(?i)\b(?:это|этими?|этого|выше|предыдущ\w+|ту же|то же|обсуждали|ему|е[её]|их|this|that|it|previous|same|above|earlier)\b")]
    private static partial Regex Reference();

    [GeneratedRegex(@"(?i)\b(?:субагенту|субагента|sub[ -]?agent)$")]
    private static partial Regex SingleWorker();

    [GeneratedRegex(@"(?i)^(?:первому|первый|first)[\s,:—-]+(?<first>.+?)[\s,.;]+(?:(?:и|and)\s+)?(?:второму|второй|second)[\s,:—-]+(?<second>.+)$")]
    private static partial Regex TwoJobs();

    [GeneratedRegex(@"(?i)^(?:проверить|проверь|изучить|изучи|сравнить|сравни|найти|найди|проанализировать|проанализируй|посмотреть|посмотри|(?:to\s+)?(?:check|review|inspect|find|compare|analyze))\s+\S")]
    private static partial Regex Inspection();

    [GeneratedRegex(@"(?i)^(?:(?:выбираю|выбери|choose|select)\s+)?(?:(?:вариант|ответ|option|choice)\s+(?:(?:номер|number)\s+)?(?<id>\w+)|(?<id>\w+)\s+(?:вариант|ответ|option|choice))[.!]*$")]
    private static partial Regex ChoiceNumber();

    static readonly string[] LatinSounds = ["а", "б", "к", "д", "е", "ф", "г", "х", "и", "дж", "к", "л", "м", "н", "о", "п", "к", "р", "с", "т", "у", "в", "в", "кс", "й", "з"];
    static readonly string[] LatinNames = ["эй", "би", "си", "ди", "и", "эф", "джи", "эйч", "ай", "джей", "кей", "эл", "эм", "эн", "оу", "пи", "кью", "ар", "эс", "ти", "ю", "ви", "дабл ю", "экс", "уай", "зи"];

    internal static string RussianPlaybackText(string text) =>
        RussianSpeechNumbers.Expand(LatinWord().Replace(Postgres().Replace(text, "Постгрес"), match =>
        {
            var word = match.Value.ToLowerInvariant();
            return match.Value.Length == 1 || match.Value.All(char.IsAsciiLetterUpper)
                ? string.Join(' ', word.Select(letter => LatinNames[letter - 'a']))
                : LatinSound().Replace(word, sound => sound.Value switch
                {
                    "ch" => "ч", "sh" => "ш", "th" => "т", "ph" => "ф", "ck" => "к", "oo" => "у", "ee" => "и",
                    _ => LatinSounds[sound.Value[0] - 'a'],
                });
        }));

    internal static bool IsStop(string text) => Stop().IsMatch(text);

    [GeneratedRegex(@"\A\s*(?:(?:заверши|закончи|прекрати)\s+(?:голосовой\s+)?разговор|(?:выключи|отключи)\s+(?:голосовой режим|микрофон)|(?:end|stop)\s+(?:the\s+)?voice (?:chat|conversation))[\s.!…]*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    internal static partial Regex EndConversation();

    internal static bool IsTaskStop(string text) => TaskStop().IsMatch(text);

    internal static bool IsRecheck(string text) => Recheck().IsMatch(text);

    internal static string? Summary(string report, ReplyLanguage language)
    {
        var text = SpokenReply(report).Replace("**", "").TrimStart('#', '*', '-', ' ');
        var first = Regex.Match(text, @"^.{1,190}?(?:[.!?](?=\s|$)|$)").Value;
        if (first.Length == 0 || first.IndexOfAny(['`', '|', '[', ']', '\\', '/', '{', '}', '=']) >= 0 ||
            LanguageDetector.IsForeignReply(first, language)) return null;
        return first;
    }

    internal static string SpokenReply(string text)
    {
        var prose = new StringBuilder();
        string? fence = null;
        foreach (var raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (fence != null)
            {
                if (line.StartsWith(fence, StringComparison.Ordinal)) fence = null;
                continue;
            }
            if (line.StartsWith("```") || line.StartsWith("~~~")) fence = line[..3];
            else if (line.Length > 0 && !ScriptLine().IsMatch(line) && !PrivateLine().IsMatch(line))
            {
                if (prose.Length > 0) prose.Append(' ');
                prose.Append(line);
            }
        }
        return prose.ToString();
    }

    [GeneratedRegex(@"(?i)\[redacted\]|\.env\b|\bauth[\\/]|https?://[^\s/]+@|\b(?:пароль|токен|authorization|bearer|password|passwd|token|secret|api[_ -]?key|private[_ -]?key)\b|\b(?:sk-|gh[pousr]_|github_pat_)[a-z0-9_-]{10,}")]
    internal static partial Regex PrivateLine();

    [GeneratedRegex(@"^(?:[|@{}]|#!|\$?\w+\s*=(?!=)|(?:import|Get-Content|Set-Content|Write-Host|Write-Output)\s+|from\s+[\w.]+\s+import\s+|(?:function|def|class)\s+\w+\s*[({:]|param\s*\()", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScriptLine();

    [GeneratedRegex(@"(?<![\p{L}\p{N}_])(?:postgres(?:ql)?|пост[ -]?гр[еэ]сс?(?:[ -]?(?:эс[ -]?к[уью][ -]?эль|к[уью][ -]?эль|sql))?)(?![\p{L}\p{N}_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Postgres();

    [GeneratedRegex("[A-Za-z]+")]
    private static partial Regex LatinWord();

    [GeneratedRegex("ch|sh|th|ph|ck|oo|ee|[a-z]")]
    private static partial Regex LatinSound();

    [GeneratedRegex(@"\A\s*(?:стоп|остановись|погоди|подожди|секунду|stop|wait|hold on|one second)[\s.!?,…]*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Stop();

    const string StopVerb = @"(?:останови|отмени|заверши|прерви|прекрати)(?:те)?";

    [GeneratedRegex(@"\A\s*(?:(?:слушай|ну|давай|пожалуйста|агент|please|(?:can|could) you)[\s,]+)*(?:" + StopVerb + @"(?:\s+или\s+" + StopVerb +
        @")?(?:\s+(?:выполнение\s+(?:(?:этой|текущей|активной)\s+)?задачи|(?:(?:эту|текущую|активную)\s+)?задачу(?:\s+(?:текущую|активную))?))?|(?:stop|cancel|end|abort|finish)\s+(?:(?:the|this)\s+)?(?:(?:current|active|running)\s+)?task)(?:[\s,]+(?:пожалуйста|please))?[\s.!?,…]*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TaskStop();

    [GeneratedRegex(@"\A\s*(?:(?:смотри|слушай|ну|давай|пожалуйста|please)[\s,]+)*(?:(?:ещ[её]\s+раз\s+)?перепроверь(?:те)?|(?:ещ[её]\s+раз\s+проверь(?:те)?|проверь(?:те)?\s+(?:(?:эту|текущую|прошлую)\s+)?задачу\s+ещ[её]\s+раз|проверь(?:те)?\s+ещ[её]\s+раз)|recheck|check\s+(?:the\s+task\s+)?again)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Recheck();
}
