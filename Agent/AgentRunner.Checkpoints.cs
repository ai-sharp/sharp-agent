namespace SharpAgent.Agent;

partial class AgentRunner
{
    sealed record CompletedWrite(string Id, string Path, string Hash, string Output);
    readonly Dictionary<string, CompletedWrite> _completedWrites = new();

    void RecordChange(ToolCallEvent call, JsonObject message, FileChange? change)
    {
        if (change != null)
            EnsureMeta(message)["file_change"] = ChangeJson(change);
        if (call.Name is not ("write_file" or "edit_file" or "run_plugin" or AgentKnowledge.Name or WordEdits.Name) || (change?.Path ?? WriteTarget(call)) is not { } path ||
            (change?.AfterHash ?? FileChanges.CurrentHash(path)) is not { } hash) return;
        var meta = EnsureMeta(message);
        meta["written_path"] = path;
        meta["written_hash"] = hash;
    }

    void RestoreCompletedWrites()
    {
        _completedWrites.Clear();
        foreach (var (call, result, _) in CurrentActions())
            if (MetaOf(result) is { } meta && Str(meta["written_path"]) is { } path && Str(meta["written_hash"]) is { } hash)
                _completedWrites[CallKey(call)] = new(call.Id, AppPaths.Relocate(path), hash,
                    $"Действие уже успешно выполнено до остановки. Файл {path} сохранил записанное содержимое. " +
                    $"Переходи к оставшимся шагам. Предыдущий результат: {Str(result["content"])?.Split('\n', 2)[0]}");
    }

    CompletedWrite? CompletedWriteOf(ToolCallEvent call) =>
        _completedWrites.Count > 0 && _completedWrites.TryGetValue(CallKey(call), out var completed) &&
        WriteTarget(call) is { } path && PathHelper.SamePath(path, completed.Path) && FileChanges.CurrentHash(path) == completed.Hash
            ? completed : null;

    string? WriteTarget(ToolCallEvent call)
    {
        if (call.Name is not ("write_file" or "edit_file" or "run_plugin" or WordEdits.Name) || ArgsOf(call) is not { } args) return null;
        try
        {
            var raw = call.Name == "run_plugin" ? PluginTools.TargetOf(new ToolArgs(args), tools.Context) : Str(args["path"]);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var path = PathHelper.FinalPath(tools.Context.Resolve(raw));
            tools.Context.GuardSecrets(path);
            tools.Context.GuardAppFiles(path);
            return path;
        }
        catch (Exception ex) when (ex is ToolException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    static JsonObject? FileChangeMeta(JsonNode message) => MetaOf(message)?["file_change"] as JsonObject;

    static JsonObject ChangeJson(FileChange change) => new()
    {
        ["path"] = change.Path, ["before"] = change.BeforeHash, ["after"] = change.AfterHash, ["backup"] = change.Backup,
    };

    static FileChange? ParseChange(JsonNode? info) =>
        info is JsonObject && Str(info["path"]) is { } path && Str(info["after"]) is { } after
            ? new FileChange(AppPaths.Relocate(path), Str(info["before"]), after, Str(info["backup"]))
            : null;

    internal static FileChange? FileChangeOf(JsonNode message) => ParseChange(FileChangeMeta(message));

    internal static IEnumerable<(FileChange Change, bool Undone)> PatchChangesOf(JsonNode message) =>
        (MetaOf(message)?["patch_changes"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(info => (Change: ParseChange(info), Undone: Bool(info["undone"]) == true))
            .Where(item => item.Change != null).Select(item => (item.Change!, item.Undone));

    internal static IEnumerable<FileChange> ChangesOf(JsonNode message) =>
        FileChangeOf(message) is { } change ? [change] : PatchChangesOf(message).Select(item => item.Change);

    internal static bool FileChangeUndone(JsonNode message) => Bool(FileChangeMeta(message)?["undone"]) == true;

    internal async Task MarkFileChangeUndoneAsync(IEnumerable<(FileChange Change, int Steps)> changes)
    {
        foreach (var (change, steps) in changes)
        {
            string? after = change.AfterHash;
            for (int i = _history.Count - 1, left = steps; i >= 0 && left > 0; i--)
            {
                if (PatchChangesOf(_history[i]).Any(item => !item.Undone && item.Change.AfterHash == after && PathHelper.SamePath(item.Change.Path, change.Path)) &&
                    MetaOf(_history.Edit(i))?["patch_changes"] is JsonArray patch)
                {
                    var entry = patch.OfType<JsonObject>().First(info => ParseChange(info) is { } item && item.AfterHash == after &&
                        PathHelper.SamePath(item.Path, change.Path) && Bool(info["undone"]) != true);
                    entry["undone"] = true;
                    after = Str(entry["before"]);
                    left--;
                    continue;
                }
                if (FileChangeOf(_history[i]) is { } step && step.AfterHash == after && !FileChangeUndone(_history[i]) &&
                    PathHelper.SamePath(step.Path, change.Path))
                {
                    FileChangeMeta(_history.Edit(i))!["undone"] = true;
                    after = step.BeforeHash;
                    left--;
                }
            }
        }
        InvalidateProjectContext();
        await SaveAsync();
    }
}
