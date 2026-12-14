namespace SharpAgent.Agent;

partial class AgentRunner
{
    sealed record ReadKey(string Identity, string? Path = null, string? RelatedPaths = null);
    sealed record ToolExecution(Task<ToolOutcome> Task, ReadKey? Key, string? PreviousId = null, List<ReadKey?>? Parts = null, int Skipped = 0);
    readonly Dictionary<ReadKey, (string Id, string Output)> _batchReads = [];
    readonly HashSet<string> _staleReads = [];
    (Guid Session, long Revision)? _readStamp;

    List<ToolExecution> PrepareCalls(List<ToolCallEvent> calls, CancellationToken ct)
    {
        var scheduled = new Dictionary<ReadKey, (string Id, Task<ToolOutcome> Task)>();
        var executions = new List<ToolExecution>();
        bool readOnly = CurrentDiagnosis() is { Repair: false };
        foreach (var call in calls)
        {
            List<ReadKey?>? parts = WorkMode && call.Name == "local_batch" ? [] : null;
            var key = WorkMode ? ReadKeyOf(call, parts) : null;
            if (CompletedWriteOf(call) is { } completed)
                executions.Add(new(Task.FromResult(new ToolOutcome(completed.Output, false)), null, completed.Id));
            else if (key != null && _reads.TryGetValue(key, out var earlier)) executions.Add(new(Task.FromResult(earlier.Outcome), key, earlier.Id));
            else if (key != null && scheduled.TryGetValue(key, out var current)) executions.Add(new(current.Task, key, current.Id));
            else
            {
                var actual = call;
                int skipped = 0;
                if (parts is { Count: > 0 } && _batchReads.Count > 0)
                {
                    var operations = ToolRegistry.BatchOperations(ArgsOf(call)?["operations"])!;
                    string? previous = null;
                    for (int i = parts.Count - 1; i >= 0; i--)
                        if (parts[i] is { } part && _batchReads.TryGetValue(part, out var saved) && ResultInContext(saved.Id, saved.Output))
                        {
                            previous = saved.Id;
                            operations.RemoveAt(i);
                            parts.RemoveAt(i);
                            skipped++;
                        }
                    if (operations.Count == 0)
                    {
                        executions.Add(new(Task.FromResult(new ToolOutcome(AlreadySent, false)), null, previous));
                        continue;
                    }
                    if (skipped > 0) actual = call with { ArgumentsJson = new JsonObject
                        { ["operations"] = new JsonArray([.. operations.Select(op => op.DeepClone())]) }.ToJsonString() };
                }
                ToolCallStarted?.Invoke(actual);
                var task = readOnly && (!ToolRegistry.IsReadOnly(call.Name) || call.Name == "use_plugin") &&
                    call.Name != "ask_user" && call.Name != BrowserTools.Name
                    ? Task.FromResult(new ToolOutcome("Ошибка: диагностика доступна только для чтения.", true)) : ExecuteCallAsync(actual, ct);
                if (key != null) scheduled[key] = (call.Id, task);
                executions.Add(new(task, key, Parts: parts, Skipped: skipped));
            }
        }
        return executions;
    }

    ReadKey? ReadKeyOf(ToolCallEvent call, List<ReadKey?>? parts = null)
    {
        if (call.Name == "use_plugin" && PluginName(call) is { } plugin) return new("use_plugin " + plugin.ToUpperInvariant());
        if (call.Name is not ("exec_command" or "local_batch" or "list_directory" or "search_files" or "get_file_info") ||
            ArgsOf(call) is not { } parameters || tools.ExternalPaths(call.Name, parameters).Length > 0) return null;
        try
        {
            if (call.Name is "list_directory" or "search_files") return WorkspaceRead(call.Name, parameters);
            if (call.Name == "get_file_info")
            {
                var path = tools.Context.Resolve(new ToolArgs(parameters).Required("path"));
                var file = new FileInfo(path);
                if (!file.Exists) return Directory.Exists(path) ? WorkspaceRead(call.Name, parameters) : null;
                var full = PathHelper.FinalPath(path);
                if (!PathHelper.IsInside(full, tools.Context.WorkingDirectory) || tools.Context.IsSecretPath(full)) return null;
                return new($"info {path}|{file.Length}|{file.CreationTimeUtc.Ticks}|{file.LastWriteTimeUtc.Ticks}|{file.Attributes}", Path: full);
            }
            if (call.Name == "exec_command")
            {
                var shell = new ToolArgs(parameters);
                if (tools.Context.SandboxRoot != null || tools.PendingCommandOutput != null || CurrentDiagnosis() is { Repair: false }) return null;
                var folder = PathHelper.FinalPath(tools.Context.Resolve(shell.Optional("working_directory")));
                if (ShellTools.FileInspectionOf(shell) is { } fileName)
                {
                    var candidate = tools.Context.Resolve(Path.Combine(folder, fileName));
                    if (!PathHelper.IsInside(candidate, folder)) return null;
                    var path = PathHelper.FinalPath(candidate);
                    if (!PathHelper.IsInside(path, folder) || tools.Context.IsForeignShare(path) || !File.Exists(path)) return null;
                    tools.Context.GuardSecrets(path);
                    tools.Context.GuardAppFiles(path);
                    long revision = PathHelper.Revision(path);
                    return revision == 0 ? null : new($"shell-read {folder}|{path}|{revision}|{shell.Required("command")}", Path: path);
                }
                return ShellTools.GitInspectionOf(shell) is { } command && Directory.Exists(Path.Combine(folder, ".git")) &&
                    tools.Context.ProjectWatcher.InspectionStamp(folder) is { } gitStamp
                    ? new($"git {folder}|{gitStamp}|{ShellTools.ShellOf(shell)}|{command}", Path: folder) : null;
            }
            if (ToolRegistry.BatchOperations(parameters["operations"]) is not { } operations) return null;
            parts ??= [];
            foreach (var op in operations) parts.Add(OperationKey(op));
            if (parts.Contains(null)) return null;
            var paths = string.Join("\n", parts.Select(p => p!.RelatedPaths).OfType<string>());
            return new("local_batch " + string.Join("\u001f", parts.Select(p => p!.Identity)),
                parts.FirstOrDefault(p => p!.Path != null)?.Path, paths.Length == 0 ? null : paths);
        }
        catch (Exception ex) when (ex is ToolException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            parts?.Clear();
            return null;
        }
    }

    ReadKey? OperationKey(JsonObject operation)
    {
        if (operation.TryGetPropertyValue("arguments", out var options) && options is not JsonObject) return null;
        var name = Str(operation["name"]);
        var args = options as JsonObject ?? [];
        if (name is "git_status" or "git_diff" or "grep" or "search_files") return WorkspaceRead(name, args);
        IEnumerable<JsonNode?> requests;
        if (name == "read") requests = [args];
        else if (name == "ranges" && args["files"] is JsonArray { Count: > 0 and <= 8 } files) requests = files;
        else return null;
        List<string> identity = [name], paths = [];
        foreach (var entry in requests)
        {
            if (entry is not JsonObject request) return null;
            var input = new ToolArgs(request);
            var path = PathHelper.FinalPath(tools.Context.Resolve(input.Required("path")));
            if (!PathHelper.IsInside(path, tools.Context.WorkingDirectory) || !File.Exists(path)) return null;
            tools.Context.GuardSecrets(path);
            tools.Context.GuardAppFiles(path);
            long revision = PathHelper.Revision(path);
            if (revision == 0) return null;
            var (offset, limit) = FileTools.ReadRange(input, name == "ranges" ? 60 : 250);
            identity.Add($"{path}|{offset}|{limit}|{new FileInfo(path).Length}|{revision}");
            paths.Add(path);
        }
        return new(string.Join("\u001f", identity), RelatedPaths: string.Join("\n", paths));
    }

    ReadKey? WorkspaceRead(string name, JsonObject options)
    {
        var root = PathHelper.FinalPath(tools.Context.Resolve(null));
        if (tools.Context.ProjectWatcher.InspectionStamp(root) is not { } stamp ||
            name is ("git_status" or "git_diff") && !Directory.Exists(Path.Combine(root, ".git"))) return null;
        var path = new ToolArgs(options).Optional(name is "list_directory" or "get_file_info" ? "path" : "directory");
        var folder = path == null ? root : PathHelper.FinalPath(tools.Context.Resolve(path));
        if (!PathHelper.IsInside(folder, root) || tools.Context.IsForeignShare(folder)) return null;
        tools.Context.GuardSecrets(folder);
        tools.Context.GuardAppFiles(folder);
        return new($"{name}|{root}|{folder}|{stamp}|{OrderedArguments(options)}", Path: root);
    }

    string ResultForModel(ToolCallEvent call, ToolOutcome outcome, int index, List<ToolExecution> batch)
    {
        var execution = batch[index];
        if (execution.Parts is { Count: > 0 } parts && outcome.SavedOutput == null)
            for (int i = 0; i < parts.Count && _batchReads.Count < 128; i++)
                if (parts[i] is { } part && (outcome.CompletedOperations & (1 << i)) != 0)
                    _batchReads[part] = (call.Id, outcome.Output);
        if (execution.Skipped > 0) return outcome.Output + $"\nРанее передано операций: {execution.Skipped}.";
        if (outcome.IsError || outcome.IsWarning || call.Name == "exec_command" && CommandLog.ResultOf(outcome.Output) != "код 0")
            return outcome.Output;
        bool duplicate = ToolOutputStore.Applies(call.Name) && (ResultAlreadySent(outcome.Output) ||
            batch.Take(index).Any(previous => previous.Task.IsCompletedSuccessfully &&
                !previous.Task.Result.IsError && previous.Task.Result.Output == outcome.Output));
        if (execution.Key is { } key && (!duplicate || execution.PreviousId == null))
        {
            if (call.Name == "use_plugin" && PluginName(call) is { } name)
            {
                _activePlugins[name] = outcome.Output;
                if (execution.PreviousId != null)
                    return $"Плагин «{name}» уже открыт. Сразу выполни действие по приложенной инструкции через run_plugin.";
            }
            if (execution.PreviousId is { } id && (batch.Take(index).Any(previous => previous.Key == key) || ResultInContext(id, outcome.Output)))
                return AlreadySent + " Используй его и переходи к следующему шагу.";
            if (_reads.Count < 128 || _reads.ContainsKey(key)) _reads[key] = (call.Id, outcome);
        }
        return duplicate ? AlreadySent + " " + (ToolOutputStore.ReferenceOf(outcome.Output) ?? "Используй недавний результат.") : outcome.Output;
    }

    bool ResultInContext(string id, string output) => _sent.Any(node => Str(node["tool_call_id"]) == id &&
        Str(node["content"])?.StartsWith(output, StringComparison.Ordinal) == true);

    bool ResultAlreadySent(string output) => _sent.Any(node => Str(node["content"]) is { } sent &&
        (sent == output || sent.Length == output.Length + RepeatReply.Length &&
            sent.StartsWith(output, StringComparison.Ordinal) && sent.EndsWith(RepeatReply, StringComparison.Ordinal)));

    HashSet<string> StaleReads()
    {
        var stamp = tools.Context.ProjectWatcher.InspectionStamp(tools.Context.WorkingDirectory);
        if (stamp != null && stamp == _readStamp) return _staleReads;
        _staleReads.Clear();
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (call, result, _) in CurrentActions().Reverse())
        {
            foreach (var edit in ChangesOf(result)) changed.Add(edit.Path);
            if (Str(MetaOf(result)?["read_identity"]) is { } identity && ReadKeyOf(call)?.Identity != identity)
            {
                _staleReads.Add(call.Id);
                continue;
            }
            if (changed.Count == 0 || ArgsOf(call) is not { } args) continue;
            var paths = call.Name switch
            {
                "read_file" => new[] { Str(args["path"]) },
                "read_many" => (args["files"] as JsonArray)?.OfType<JsonObject>().Select(item => Str(item["path"])) ?? [],
                _ => [],
            };
            foreach (var path in paths.OfType<string>())
                try
                {
                    if (changed.Contains(PathHelper.FinalPath(tools.Context.Resolve(path)))) { _staleReads.Add(call.Id); break; }
                }
                catch (ToolException) { }
        }
        _readStamp = stamp;
        return _staleReads;
    }

    void InvalidateReads(ToolCallEvent call, string? changedPath)
    {
        bool unknown = changedPath == null && call.Name is ("exec_command" or "run_plugin" or "create_directory" or "move_path" or "copy_path" or "delete_path");
        if (unknown || changedPath != null)
        {
            var path = unknown ? null : PathHelper.FinalPath(changedPath!);
            _readStamp = null;
            tools.Context.Snapshots.Invalidate(path);
            bool Affected(ReadKey key) => key.Path != null && (path == null || PathHelper.IsInside(key.Path, path) || PathHelper.IsInside(path, key.Path)) ||
                key.RelatedPaths != null && (path == null || key.RelatedPaths.Split('\n').Any(file => PathHelper.IsInside(file, path)));
            foreach (var key in _reads.Keys.Where(Affected).ToArray()) _reads.Remove(key);
            foreach (var key in _batchReads.Keys.Where(Affected).ToArray()) _batchReads.Remove(key);
        }
        if (call.Name == "exec_command") (_systemMessage, _plugins) = (null, null);
    }
}
