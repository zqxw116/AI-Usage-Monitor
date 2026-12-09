using System.Text.Json;

namespace UsageMonitor;

[Flags]
internal enum CharacterDisplay { None = 0, Inside = 1, Outside = 2, Both = Inside | Outside, FreeRoam = 4, FollowMouse = 8 }

internal sealed class MonitorSettings
{
    public bool CodexEnabled { get; set; } = true;
    public bool ClaudeEnabled { get; set; } = true;
    public bool GeminiEnabled { get; set; }
    public bool VisualEffects { get; set; } = true;
    public CharacterDisplay CharacterDisplay { get; set; } = CharacterDisplay.Inside;
    public CharacterDisplay CharacterDesktopMovement { get; set; } = CharacterDisplay.FreeRoam;
    public double CharacterTrackDistance { get; set; }
    public float? CharacterDesktopX { get; set; }
    public float? CharacterDesktopY { get; set; }
    public bool CharacterFacingLeft { get; set; }
    internal bool IsEnabled(ServiceKind kind) => kind switch
    {
        ServiceKind.Codex => CodexEnabled,
        ServiceKind.Claude => ClaudeEnabled,
        _ => GeminiEnabled
    };
    internal void SetEnabled(ServiceKind kind, bool enabled)
    {
        if (kind == ServiceKind.Codex) CodexEnabled = enabled;
        else if (kind == ServiceKind.Claude) ClaudeEnabled = enabled;
        else GeminiEnabled = enabled;
    }
    /// <summary>Per-folder Claude account toggles used only when several accounts are shown. A missing key follows ClaudeEnabled.</summary>
    public Dictionary<string, bool>? ClaudeAccounts { get; set; }
    internal bool IsClaudeAccountEnabled(string key) => ClaudeAccounts?.TryGetValue(key, out bool enabled) == true ? enabled : ClaudeEnabled;
    internal bool? ClaudeAccountSetting(string key) => ClaudeAccounts?.TryGetValue(key, out bool enabled) == true ? enabled : null;
    internal void SetClaudeAccountEnabled(string key, bool? enabled)
    {
        if (enabled is { } value) (ClaudeAccounts ??= new())[key] = value;
        else ClaudeAccounts?.Remove(key);
    }
    internal bool IsEnabled(UsageSource source) =>
        source.Claude && source.AccountKey is { } key ? IsClaudeAccountEnabled(key) : IsEnabled(source.Kind);
    internal static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIUsageMonitor", "settings.json");

    internal static MonitorSettings Load(string? path = null)
    {
        try
        {
            using var stream = File.OpenRead(path ?? FilePath);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return new();
            var settings = document.RootElement.Deserialize<MonitorSettings>() ?? new();
            if (!document.RootElement.TryGetProperty(nameof(CharacterDesktopMovement), out _))
                settings.CharacterDesktopMovement = settings.CharacterDisplay == CharacterDisplay.FollowMouse
                    ? CharacterDisplay.FollowMouse : CharacterDisplay.FreeRoam;
            if (settings.CharacterDesktopMovement is not (CharacterDisplay.FreeRoam or CharacterDisplay.FollowMouse))
                settings.CharacterDesktopMovement = CharacterDisplay.FreeRoam;
            if (settings.CharacterDisplay == CharacterDisplay.Both) settings.CharacterDisplay = CharacterDisplay.Inside;
            return settings;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    internal void Save(string? path = null)
    {
        path ??= FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this));
        File.Move(temporary, path, true);
    }
}
