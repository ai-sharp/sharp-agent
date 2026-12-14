namespace SharpAgent.Agent;

partial class AgentRunner
{
    const string ReviewField = "review", AlreadySent = "Полный результат этого действия уже передан.", PlanUpdated = "План обновлён:";
    // Standalone scripts are not pushed toward a check: the only check is to run them, and that may change data.
    static readonly string[] Scripts = [".ps1", ".sql", ".py"];

    static readonly JsonNode PlanDefinition = JsonNode.Parse("""
        {"type":"function","function":{"name":"update_plan","description":"Записать или обновить план многошаговой задачи: весь список пунктов с их состоянием. Держи план актуальным: отмечай выполненное и добавляй найденную работу. Программа напомнит о невыполненных пунктах перед завершением.","parameters":{"type":"object","properties":{"items":{"type":"array","minItems":1,"maxItems":20,"items":{"type":"object","properties":{"step":{"type":"string"},"status":{"type":"string","enum":["pending","in_progress","done"]}},"required":["step","status"]}}},"required":["items"]}}}
        """)!;

    internal static string? ReviewOf(JsonNode? message) => Str(MetaOf(message)?[ReviewField]);

    static ToolOutcome UpdatePlan(JsonObject args)
    {
        var items = PlanItems(args);
        return items.Count == 0 ? new("Ошибка: укажи пункты плана со статусами pending, in_progress или done.", true)
            : new($"{PlanUpdated} выполнено {items.Count(item => item.Done)} из {items.Count}.", false);
    }

    internal readonly record struct PlanItem(string Step, string? Status)
    {
        public bool Done => Status == "done";
    }

    internal static List<PlanItem> PlanItems(JsonObject? args) =>
        (args?["items"] as JsonArray)?.OfType<JsonObject>().Select(item => new PlanItem(TextArg(item["step"]) ?? "", Str(item["status"])))
        .Where(item => item.Step.Length > 0).Take(20).ToList() ?? [];

    List<PlanItem>? CurrentPlan() => CurrentActions().LastOrDefault(action => action.Call.Name == "update_plan" &&
        Str(action.Result["content"])?.StartsWith(PlanUpdated, StringComparison.Ordinal) == true).Call is { } plan
        ? PlanItems(ArgsOf(plan)) : null;

    string? PlanNote() => CurrentPlan() is { Count: > 0 } plan
        ? PromptText("Текущий план:\n", "Current plan:\n") + string.Join("\n", plan.Select(item => (item.Done ? "[x] " : "[ ] ") + item.Step)) : null;

    // A local check before the model finishes: one cheap extra step only when work is visibly unfinished or unverified.
    async Task<(string? Review, string? Verification, string? Incomplete)> ReviewAsync(ContextRun context, CancellationToken ct)
    {
        int start = _history.LastIndex(ChatJournal.Flags.User);
        if (!WorkMode || delegated || start < 0) return (null, null, null);
        if (tools.PendingCommandOutput != null)
            return ContinueReview(PromptText("Команда ещё выполняется. Получи её итог по session_id.",
                "A command is still running. Poll its session_id before completing the task."), null, _history.LastIndex(ChatJournal.Flags.Tool));
        int lastChange = -1, lastCheck = -1, lastTest = -1, lastRecovery = -1;
        var task = ExtractText(LastUser()?["content"]) ?? "";
        var changed = new List<string>();
        var failed = new Dictionary<string, ToolCallEvent>();
        var failures = new Dictionary<string, int>();
        var actions = CurrentActions().ToArray();
        var checks = actions.Where(action => action.Call.Name == LocalContractEngine.Name).SelectMany(action =>
        {
            try { return ArgsOf(action.Call) is { } arguments ? LocalContractEngine.Parse(new(arguments)) : []; }
            catch (ToolException) { return []; }
        }).Distinct().Take(48).ToArray();
        foreach (var (call, result, at) in actions)
        {
            var sourceChanges = ChangesOf(result).Select(change => change.Path)
                .Concat([Str(MetaOf(result)?["written_path"])]).OfType<string>()
                .Where(path => ProjectSourceIndex.IsSource(path) && !Scripts.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)).ToArray();
            if (sourceChanges.Length > 0)
            {
                lastChange = at;
                failed.Clear();
                foreach (var path in sourceChanges)
                    if (!changed.Contains(path, StringComparer.OrdinalIgnoreCase)) changed.Add(path);
            }
            else if (call.Name == "exec_command" && (VerificationCommand(call) ||
                task.Contains("dotnet run", StringComparison.OrdinalIgnoreCase) &&
                Regex.IsMatch(Str(ArgsOf(call)?["command"]) ?? "", @"(?i)^\s*dotnet\s+run\b[^\r\n;|&]*$")) ||
                ComputerTools.IsControl(call.Name) && Str(ArgsOf(call)?["action"]) == "launch")
            {
                lastCheck = at;
                var key = call.Name == "exec_command" ? Str(ArgsOf(call)?["command"])!.Trim() : call.ArgumentsJson;
                if (call.Name == "exec_command" && ProjectVerification.Tests(key)) lastTest = at;
                var output = Str(result["content"]) ?? "";
                if (call.Name == "exec_command" && CommandLog.ResultOf(output) is { } exit)
                {
                    var identity = CallKey(call);
                    if (exit != "код 0") failures[identity] = at;
                    else if (failures.TryGetValue(identity, out var before) && before < lastChange) lastRecovery = at;
                }
                if (MetaOf(result)?["command_restricted"] != null || ToolRegistry.IsErrorOutput(output) || ToolRegistry.CommandFailed(output)) failed[key] = call;
                else foreach (var covered in failed.Keys.Where(earlier => Covers(key, earlier)).ToList()) failed.Remove(covered);
            }
        }
        var notes = new List<string>();
        string? verification = null;
        if (CurrentPlan() is { } plan && plan.Where(item => !item.Done).Select(item => item.Step).ToList() is { Count: > 0 } open)
            notes.Add(PromptText("В плане остались невыполненные пункты: ", "The plan has unfinished steps: ") + string.Join("; ", open) +
                      PromptText(". Выполни их или обнови план, если они не нужны.", ". Complete them or update the plan if they are unnecessary."));
        bool needsBrowserScreenshots = !ToolDefinitionSelection.BrowserProhibited(task) &&
            (ToolDefinitionSelection.BrowserScreenshotDocument(task) || actions.Any(action =>
                action.Call.Name == "enable_tools" && Str(ArgsOf(action.Call)?["group"]) == "browser_capture"));
        if (needsBrowserScreenshots && !actions.Any(action =>
                action.Call.Name == ComputerTools.Name && ArgsOf(action.Call) is { } args &&
                Str(args["action"]) == "screenshot" && string.Equals(Str(args["window"]), "browser", StringComparison.OrdinalIgnoreCase) &&
                Str(action.Result["content"])?.StartsWith(ComputerTools.ShotPrefix, StringComparison.Ordinal) == true))
        {
            var missing = PromptText("Пока нет сохранённых скриншотов результата из встроенного браузера.",
                "There are no saved screenshots of the result from the built-in browser yet.");
            notes.Add(missing + (tools.Context.SandboxRoot != null || tools.Context.ReadBrowser == null || !tools.Context.ComputerUse
                ? PromptText(" Браузер или управление компьютером недоступны в текущем режиме. Укажи, какие шаги остались невыполненными.",
                    "The browser or Computer Use is unavailable in this mode. Explain which steps remain incomplete.")
                : PromptText(" Подключи browser_capture при необходимости, выполни работу на указанных сайтах и сохрани снимки через computer с window=\"browser\". Используй снимки в результате, как просил пользователь. Если это не удалось, укажи точную причину.",
                    "Enable browser_capture if needed, complete the requested work on the sites, and save screenshots with computer and window=\"browser\". Use the screenshots in the deliverable as requested. If blocked, report the exact cause.")));
        }
        bool skipChecks = Regex.IsMatch(task, @"(?i)\b(?:без\s+(?:сборки|тестов|проверок)|не\s+(?:запускай|выполняй|проверяй|собирай|прогоняй)|(?:do\s+not|don['’]t|never)\s+(?:run|build|test)|no\s+tests)\b");
        bool automatic = !skipChecks && tools.Context.SandboxRoot == null;
        if (!skipChecks && Regex.IsMatch(task, @"(?i)(?:запусти|выполни|прогони)\s+(?:(?:unit|авто|модульные)\s*)?тест[ыа]|\brun\s+(?:the\s+)?(?:unit\s+)?tests\b") &&
            !checks.Any(check => check.Kind == "unit_tests")) checks = [.. checks, new("unit_tests", "", "", "", false)];
        if (failed.Count > 0)
            notes.Add(PromptText("Остались ошибки проверки: ", "Verification failures remain: ") +
                      string.Join(", ", failed.Values.TakeLast(4).Select(call => HistoryCompressor.Describe(call.Name, call.ArgumentsJson))) +
                      PromptText(". Исправь причину и проверь снова либо объясни, что помешало.", ". Fix the cause and check again, or explain what blocked verification."));
        else if (automatic && context.LastVerifiedChange != lastChange)
        {
            bool Missing(string kind) => checks.Any(check => check.Kind == kind && ContractEvidence(check, actions) == null);
            bool checkChanges = lastChange > lastTest && lastChange > lastRecovery;
            bool needsBuild = Missing("build");
            bool testsOnly = !needsBuild && (!checkChanges || lastCheck > lastChange);
            if ((checkChanges || needsBuild || Missing("unit_tests")) && ApplicableRecipe(changed.LastOrDefault(), testsOnly) is { } recipe)
            {
                context.LastVerifiedChange = lastChange;
                var outcome = await VerifyAsync(recipe, ct);
                verification = Clip(outcome.Report, 3000);
                if (checks.Length > 0) actions = CurrentActions().ToArray();
                if (!outcome.Success)
                    notes.Add(PromptText("Локальная проверка завершилась без успеха. Учти результат и исправь причину, если она относится к задаче:\n",
                        "Local verification did not pass. Consider the result and fix causes relevant to the task:\n") + verification);
            }
            else if (checkChanges)
                notes.Add(PromptText("После последних изменений кода не было проверки: ", "The latest code changes were not verified: ") +
                    string.Join(", ", changed.TakeLast(6).Select(Path.GetFileName)) +
                    PromptText(". Проверь изменения или укажи причину.", ". Verify the changes or explain why verification was unavailable."));
        }
        string? incomplete = null;
        if (checks.Length > 0)
        {
            foreach (var check in checks.Where(check => check.Kind == "ui_tests" && !check.Optional && check.Key.Length > 0).Take(3))
                if (automatic && ContractEvidence(check, actions) == null)
                {
                    await RunLocalToolAsync(LocalTestTools.Name, new() { ["action"] = "run", ["id"] = check.Key }, ct);
                    actions = CurrentActions().ToArray();
                }
            var results = await Task.Run(() => LocalContractEngine.Assess(checks, tools.Context, ct,
                check => ContractEvidence(check, actions)), ct);
            var report = LocalContractEngine.Report(results);
            verification = verification == null ? report : verification + "\n\n" + report;
            if (results.Any(LocalContractEngine.Unmet))
            {
                if (results.Where(LocalContractEngine.Unmet).All(result => result.State == LocalContractEngine.State.Blocked))
                    incomplete = PromptText("Выполнение задачи не подтверждено.\n\n", "Task completion could not be verified.\n\n") + report;
                else notes.Add(report);
            }
        }
        if (incomplete != null) return (null, verification, incomplete);
        return notes.Count == 0 ? (null, verification, null) : ContinueReview(string.Join("\n", notes), verification, lastChange, checks.Length > 0);

        (string? Review, string? Verification, string? Incomplete) ContinueReview(string notes, string? verification, int revision, bool contract = false)
        {
            if (context.LastReview is { } previous && previous.Revision == revision && (previous.Notes == notes || ReviewOf(_history[^1]) != null))
                return (null, verification, (contract
                    ? PromptText("Выполнение задачи не подтверждено.\n\n", "Task completion could not be verified.\n\n")
                    : PromptText("Задача не завершена.\n\n", "The task is incomplete.\n\n")) + notes);
            context.LastReview = (revision, notes);
            return (PromptText("[Программа: проверка перед завершением] ", "[Application: pre-completion check] ") + notes +
                PromptText("\nСверь результат с запросом пользователя. Если всё уже сделано и проверено, повтори итоговый ответ полностью: пользователь увидит только его.",
                    "\nCompare the result with the user's request. If everything is complete and verified, repeat the final answer in full. The user sees only that version."), verification, null);
        }
    }

    LocalContractEngine.Result? ContractEvidence(LocalContractEngine.Check check,
        (ToolCallEvent Call, JsonObject Result, int At)[] actions)
    {
        var path = check.Path.Length == 0 ? null : tools.Context.Resolve(check.Path);
        if (path != null) tools.Context.GuardSecrets(path);
        int changed = actions.Where(action => ChangesOf(action.Result).Any() || Str(MetaOf(action.Result)?["written_path"]) != null)
            .Select(action => action.At).DefaultIfEmpty(-1).Max();
        foreach (var (call, result, at) in actions.Reverse())
        {
            if (at < changed || ArgsOf(call) is not { } args || Str(result["content"]) is not { } output) continue;
            var command = Str(args["command"]) ?? "";
            var id = Str(args["id"]) ?? "";
            bool matches = check.Kind switch
            {
                "build" => call.Name == "exec_command" && Regex.IsMatch(command, @"(?i)^\s*(?:dotnet|cargo|go)\s+build\b") &&
                    ProjectVerification.Command(command),
                "unit_tests" => call.Name == "exec_command" && ProjectVerification.Tests(command) ||
                    call.Name == LocalTestTools.Name && Str(args["action"]) == "run" && check.Key == id && !LocalTestTools.IsUiResult(output),
                "ui_tests" => call.Name == LocalTestTools.Name && Str(args["action"]) == "run" && check.Key == id,
                _ => call.Name == "exec_command" && check.Key.Length > 0 && command.Trim() == check.Key.Trim(),
            };
            if (!matches) continue;
            if (path != null && call.Name == "exec_command" &&
                !PathHelper.SamePath(path, tools.Context.Resolve(Str(args["working_directory"])))) continue;
            var state = MetaOf(result)?["command_restricted"] != null || output.StartsWith("Пользователь отклонил", StringComparison.Ordinal) ||
                result["content"]?.ToString().Contains(CommandRestriction.Prefix, StringComparison.Ordinal) == true
                ? LocalContractEngine.State.Blocked : ToolRegistry.IsErrorOutput(output) || ToolRegistry.CommandFailed(output)
                    ? LocalContractEngine.State.Failed : LocalContractEngine.State.Passed;
            if (state == LocalContractEngine.State.Passed)
            {
                var transcript = ProjectVerification.Transcript(tools.Context, output);
                state = check.Kind switch
                {
                    "unit_tests" when !ProjectVerification.TestsExecuted(transcript) && !Regex.IsMatch(transcript, @"(?m)^Passed [1-9]\d*/[1-9]\d*$") =>
                        LocalContractEngine.State.NotVerified,
                    "ui_tests" when !LocalTestTools.IsUiResult(output) => LocalContractEngine.State.NotVerified,
                    "command_result" when CommandLog.ResultOf(output) != "код 0" => LocalContractEngine.State.NotVerified,
                    "command_result" when check.Expected.Length > 0 && !transcript.Contains(check.Expected, StringComparison.Ordinal) =>
                        LocalContractEngine.State.Failed,
                    _ => state,
                };
            }
            return new(check, state, PromptText("Результат текущего запуска: ", "Result from this run: ") + LocalContractEngine.Status(state));
        }
        return null;
    }

    ProjectVerification.Recipe? ApplicableRecipe(string? path = null, bool testsOnly = false)
    {
        try { return ProjectVerification.Detect(tools.Context, path, testsOnly); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ToolException) { return null; }
    }

    // A passing check also settles narrower ones (`dotnet build` after `dotnet build App.csproj`) and tests settle builds.
    static bool Covers(string check, string failed) => check.Equals(failed, StringComparison.OrdinalIgnoreCase) ||
        !check.Contains("--no-build", StringComparison.OrdinalIgnoreCase) && failed.StartsWith("dotnet build", StringComparison.OrdinalIgnoreCase) &&
        check.Equals("dotnet test" + failed["dotnet build".Length..], StringComparison.OrdinalIgnoreCase);

    HashSet<string> SupersededResults(int currentUser)
    {
        var keys = new Dictionary<string, string>();
        var latest = new Dictionary<string, (string Id, bool Failed)>();
        var superseded = new HashSet<string>();
        foreach (var message in _history.Range(currentUser + 1, _history.Count - currentUser - 1))
        {
            foreach (var call in (message["tool_calls"] as JsonArray)?.OfType<JsonObject>().Select(ParseCall) ?? [])
                if (call.Name is ("read_file" or "read_many" or "search_text" or "search_files" or "list_directory") ||
                    call.Name == "exec_command" && VerificationCommand(call)) keys[call.Id] = CallKey(call);
            if (Role(message) != "tool" || Str(message["tool_call_id"]) is not { } id || !keys.TryGetValue(id, out var key) ||
                Str(message["content"]) is not { } content || content.StartsWith(AlreadySent, StringComparison.Ordinal)) continue;
            bool failed = ToolRegistry.IsErrorOutput(content) || ToolRegistry.CommandFailed(content);
            if (!failed && latest.TryGetValue(key, out var earlier) && !earlier.Failed) superseded.Add(earlier.Id);
            latest[key] = (id, failed);
        }
        return superseded;
    }
}
