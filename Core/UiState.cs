namespace SharpAgent.Core;

internal enum VoiceRecognitionMode { Auto, Russian, English, Groq }

public sealed class WindowPlacement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
}

public sealed class UsageDay
{
    public long Cost { get; set; }
}

public sealed class UsageCache
{
    public string? KeyId { get; set; }
    public Dictionary<string, UsageDay> Days { get; set; } = new();
    public string? CoveredFrom { get; set; }
    public DateTime? RefreshedUtc { get; set; }
    public long? LastBalance { get; set; }
    public long? FullBalance { get; set; }
    public Dictionary<string, double> Rates { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record ModelCatalogCache(string Connection, List<ModelInfo> Models, DateTimeOffset? UpdatedUtc = null);

public sealed class UiState
{
    static readonly JsonSerializerOptions Options =
        new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    public WindowPlacement? Window { get; set; }
    public string? Theme { get; set; }
    public bool LargeChatText { get; set; }
    public double VoiceSpeed { get; set; } = 1;
    public bool DuckOtherApps { get; set; } = true;
    public bool RussianVoiceInput { get; set; }
    public bool EnglishVoiceInput { get; set; }
    public bool MixedVoiceInput { get; set; }
    public bool GroqVoiceInput { get; set; }
    internal VoiceRecognitionMode VoiceInputMode
    {
        get => GroqVoiceInput ? VoiceRecognitionMode.Groq : MixedVoiceInput ? VoiceRecognitionMode.Auto : RussianVoiceInput ? VoiceRecognitionMode.Russian
            : EnglishVoiceInput ? VoiceRecognitionMode.English : VoiceRecognitionMode.Auto;
        set
        {
            RussianVoiceInput = value == VoiceRecognitionMode.Russian;
            EnglishVoiceInput = value == VoiceRecognitionMode.English;
            MixedVoiceInput = value == VoiceRecognitionMode.Auto;
            GroqVoiceInput = value == VoiceRecognitionMode.Groq;
        }
    }
    public string? RussianVoice { get; set; }
    public string? EnglishVoice { get; set; }
    public bool FastMode { get; set; }
    public Dictionary<AgentProvider, string>? EconomyModels { get; set; }
    public bool SidebarCollapsed { get; set; }
    public double? SidebarWidth { get; set; }
    public double? SubagentsWidth { get; set; }
    public string? CurrentChat { get; set; }
    public Dictionary<string, string>? ChatFolders { get; set; }
    public string? Draft { get; set; }
    public UsageCache? Usage { get; set; }
    public string? LimitOverrideDay { get; set; }
    public Guid? SubscriptionDeviceId { get; set; }
    public Dictionary<AgentProvider, ModelCatalogCache>? ModelCatalogs { get; set; }

    internal void RememberChatFolder(AgentRunner agent)
    {
        if (!agent.WorkMode || agent.ChatPath == null) return;
        var folder = agent.Context.WorkingDirectory;
        (ChatFolders ??= [])[Path.GetFileName(agent.ChatPath)] =
            PathHelper.IsInside(folder, AppPaths.AppFolder) ? Path.GetRelativePath(AppPaths.AppFolder, folder) : folder;
    }

    internal bool RestoreChatFolder(AgentRunner agent)
    {
        if (!agent.WorkMode || agent.ChatPath == null) return true;
        if (ChatFolders?.GetValueOrDefault(Path.GetFileName(agent.ChatPath)) is not { Length: > 0 } saved)
        {
            RememberChatFolder(agent);
            return true;
        }
        var context = agent.Context;
        try
        {
            var folder = AppPaths.Relocate(Path.GetFullPath(saved, AppPaths.AppFolder));
            if (!context.WithinSandbox(folder) || context.IsSecretPath(PathHelper.FinalPath(folder))) return false;
            context.WorkingDirectory = folder;
            return true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException) { return false; }
    }

    public static UiState Load()
    {
        try
        {
            if (File.Exists(AppPaths.StatePath) &&
                JsonSerializer.Deserialize<UiState>(File.ReadAllText(AppPaths.StatePath, Encoding.UTF8), Options) is { } state)
            {
                if (state.Usage is { } usage)
                {
                    usage.Days ??= new();
                    var rates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (model, rate) in usage.Rates ?? new()) rates[model] = rate;
                    usage.Rates = rates;
                }
                return state;
            }
        }
        catch { }
        return new();
    }

    public bool Save()
    {
        try
        {
            var temp = AppPaths.StatePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Options), new UTF8Encoding(false));
            File.Move(temp, AppPaths.StatePath, true);
            return true;
        }
        catch { return false; }
    }
}
