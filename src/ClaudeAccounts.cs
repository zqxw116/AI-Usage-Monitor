using System.Text.Json;

namespace UsageMonitor;

/// <summary>A Claude Code configuration folder. Key is folder-based so toggles survive account switches.</summary>
internal sealed record ClaudeAccount(string Directory, string FallbackLabel, string Key, string ConfigFile);

/// <summary>Only the oauthAccount fields needed for labels and the desktop organization match. Never logged.</summary>
internal sealed record ClaudeAccountInfo(string? OrganizationName, string? DisplayName, string? AccountUuid, string? OrganizationUuid)
{
    internal static readonly ClaudeAccountInfo Empty = new(null, null, null, null);
}

internal static class ClaudeAccounts
{
    internal const int MaxLabelLength = 12;

    internal static string Normalize(string path)
    {
        try { path = Path.GetFullPath(path); } catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    internal static bool SamePath(string a, string b) => string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Candidates: ~/.claude (팀), ~/.claude-sky (개인), then CLAUDE_CONFIG_DIR when it is a different folder.
    /// An account is found when its .credentials.json exists. With none found, one account on the old default folder is returned.
    /// </summary>
    internal static IReadOnlyList<ClaudeAccount> Discover(string home, string? envConfigDir)
    {
        string team = Path.Combine(home, ".claude");
        var candidates = new List<ClaudeAccount>
        {
            Create(home, team, "팀", "team"),
            Create(home, Path.Combine(home, ".claude-sky"), "개인", "personal")
        };
        if (!string.IsNullOrWhiteSpace(envConfigDir) && !candidates.Any(candidate => SamePath(candidate.Directory, envConfigDir)))
        {
            string normalized = Normalize(envConfigDir);
            string name = Path.GetFileName(normalized);
            candidates.Add(Create(home, envConfigDir, string.IsNullOrWhiteSpace(name) ? normalized : name, "dir:" + normalized.ToLowerInvariant()));
        }
        var found = candidates.Where(candidate => File.Exists(Path.Combine(candidate.Directory, ".credentials.json"))).ToList();
        if (found.Count > 0) return found;
        string fallback = string.IsNullOrWhiteSpace(envConfigDir) ? team : envConfigDir;
        return new[] { candidates.FirstOrDefault(candidate => SamePath(candidate.Directory, fallback)) ?? Create(home, fallback, Path.GetFileName(Normalize(fallback)), "dir:" + Normalize(fallback).ToLowerInvariant()) };
    }

    private static ClaudeAccount Create(string home, string directory, string label, string key) =>
        new(directory, label, key, ConfigFileFor(home, directory));

    /// <summary>~/.claude uses ~/.claude.json (Claude Code's default without CLAUDE_CONFIG_DIR); any other folder uses its own .claude.json.</summary>
    internal static string ConfigFileFor(string home, string directory) =>
        SamePath(directory, Path.Combine(home, ".claude")) ? Path.Combine(home, ".claude.json") : Path.Combine(directory, ".claude.json");

    /// <summary>
    /// Streams the (large) global config and returns only oauthAccount's four fields.
    /// Returns null when the file is missing, locked or partially written so callers keep the last good value,
    /// and <see cref="ClaudeAccountInfo.Empty"/> when the file parses but holds no account (logged out).
    /// </summary>
    internal static ClaudeAccountInfo? ReadInfo(string configFile)
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(configFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
        try { return Parse(bytes); }
        catch (JsonException) { return null; }
    }

    internal static ClaudeAccountInfo Parse(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
        ClaudeAccountInfo result = ClaudeAccountInfo.Empty;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) return result;
            if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException();
            bool account = reader.ValueTextEquals("oauthAccount");
            if (!reader.Read()) throw new JsonException();
            if (!account || reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); continue; }
            string? organizationName = null, displayName = null, accountUuid = null, organizationUuid = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string? name = reader.GetString();
                if (!reader.Read()) throw new JsonException();
                if (reader.TokenType != JsonTokenType.String) { reader.Skip(); continue; }
                switch (name)
                {
                    case "organizationName": organizationName = reader.GetString(); break;
                    case "displayName": displayName = reader.GetString(); break;
                    case "accountUuid": accountUuid = reader.GetString(); break;
                    case "organizationUuid": organizationUuid = reader.GetString(); break;
                }
            }
            if (reader.TokenType != JsonTokenType.EndObject) throw new JsonException();
            result = new ClaudeAccountInfo(organizationName, displayName, accountUuid, organizationUuid);
        }
        throw new JsonException();
    }

    /// <summary>Organization name, else display name, else the folder label. Never contains '@' (email-shaped names are ignored).</summary>
    internal static string Label(ClaudeAccountInfo? info, string fallback)
    {
        static string? Clean(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Contains('@')) return null;
            return string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
        string? organization = Clean(info?.OrganizationName);
        if (organization is not null && (organization.EndsWith("'s Organization", StringComparison.OrdinalIgnoreCase) ||
            organization.EndsWith("’s Organization", StringComparison.OrdinalIgnoreCase))) organization = null;
        string label = organization ?? Clean(info?.DisplayName) ?? Clean(fallback) ?? "Claude";
        label = label.Replace("@", "");
        return label.Length <= MaxLabelLength ? label : label[..(MaxLabelLength - 1)].TrimEnd() + "…";
    }

    /// <summary>Labels for all accounts; folders logged into the same account get their folder label appended.</summary>
    internal static string[] Labels(IReadOnlyList<ClaudeAccount> accounts, IReadOnlyList<ClaudeAccountInfo?> infos)
    {
        var labels = new string[accounts.Count];
        for (int i = 0; i < accounts.Count; i++)
        {
            labels[i] = Label(infos[i], accounts[i].FallbackLabel);
            string? uuid = infos[i]?.AccountUuid;
            bool shared = !string.IsNullOrWhiteSpace(uuid) && Enumerable.Range(0, accounts.Count)
                .Any(j => j != i && string.Equals(infos[j]?.AccountUuid, uuid, StringComparison.OrdinalIgnoreCase));
            if (shared && labels[i] != Label(null, accounts[i].FallbackLabel))
                labels[i] += " (" + Label(null, accounts[i].FallbackLabel) + ")";
        }
        return labels;
    }

    /// <summary>
    /// The desktop app is logged into one account. It is used only by the single account whose organizationUuid
    /// matches the desktop organization; with no organization, no match or several matches no account uses it.
    /// </summary>
    internal static bool DesktopBelongsTo(int index, IReadOnlyList<ClaudeAccountInfo?> infos, string? desktopOrganization)
    {
        if (string.IsNullOrWhiteSpace(desktopOrganization)) return false;
        bool Matches(ClaudeAccountInfo? info) => !string.IsNullOrWhiteSpace(info?.OrganizationUuid) &&
            string.Equals(info.OrganizationUuid.Trim(), desktopOrganization.Trim(), StringComparison.OrdinalIgnoreCase);
        return Matches(infos[index]) && infos.Count(Matches) == 1;
    }

    /// <summary>Creates one Claude source per discovered account. A single account behaves exactly as before.</summary>
    internal static (UsageSource[] Sources, ClaudeAccountSet? Set) CreateSources(IReadOnlyList<ClaudeAccount> accounts,
        Func<ClaudeDesktopCredential?>? desktopReader = null, HttpClient? http = null,
        Func<string, CancellationToken, Task>? renewal = null, Func<string, ClaudeAccountInfo?>? infoReader = null, TimeSpan? debounce = null)
    {
        if (accounts.Count <= 1)
            return (new[] { new UsageSource(true, http, accounts.Count == 1 ? accounts[0].Directory : null, desktopReader, claudeRenewal: renewal) }, null);
        var set = new ClaudeAccountSet(accounts, infoReader, debounce);
        var reader = desktopReader ?? ClaudeDesktopAuth.Read;
        var sources = accounts.Select((account, index) =>
            new UsageSource(true, http, account.Directory, set.DesktopFor(index, reader), claudeRenewal: renewal) { AccountKey = account.Key }).ToArray();
        set.Attach(sources);
        return (sources, set);
    }
}

/// <summary>
/// Shared state of several Claude accounts: cached oauthAccount info, labels, and the desktop-credential owner.
/// Each config file is watched; changes are debounced and re-read off the UI thread from the sources' tick path.
/// </summary>
internal sealed class ClaudeAccountSet : IDisposable
{
    private readonly IReadOnlyList<ClaudeAccount> accounts;
    private readonly Func<string, ClaudeAccountInfo?> reader;
    private readonly TimeSpan debounce;
    private readonly List<FileSystemWatcher> watchers = new();
    private ClaudeAccountInfo?[] infos;
    private UsageSource[] sources = Array.Empty<UsageSource>();
    private int dirty;
    private long lastEvent;
    private Task? running;

    internal ClaudeAccountSet(IReadOnlyList<ClaudeAccount> accounts, Func<string, ClaudeAccountInfo?>? reader = null, TimeSpan? debounce = null)
    {
        this.accounts = accounts;
        this.reader = reader ?? ClaudeAccounts.ReadInfo;
        this.debounce = debounce ?? TimeSpan.FromSeconds(1);
        infos = accounts.Select(account => this.reader(account.ConfigFile)).ToArray();
        foreach (var directory in accounts.Select(account => Path.GetDirectoryName(account.ConfigFile)!).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(directory)) continue;
            var watcher = new FileSystemWatcher(directory, ".claude.json")
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
            };
            FileSystemEventHandler changed = (_, _) => MarkDirty();
            watcher.Changed += changed;
            watcher.Created += changed;
            watcher.Deleted += changed;
            watcher.Renamed += (_, _) => MarkDirty();
            watcher.Error += (_, _) => MarkDirty();
            watcher.EnableRaisingEvents = true;
            watchers.Add(watcher);
        }
    }

    internal IReadOnlyList<ClaudeAccount> Accounts => accounts;
    internal bool Dirty => Volatile.Read(ref dirty) != 0;
    internal string[] Labels => ClaudeAccounts.Labels(accounts, Volatile.Read(ref infos));

    private void MarkDirty()
    {
        Interlocked.Exchange(ref lastEvent, Environment.TickCount64);
        Interlocked.Exchange(ref dirty, 1);
    }

    internal void Attach(UsageSource[] attached)
    {
        sources = attached;
        var labels = Labels;
        for (int i = 0; i < sources.Length; i++)
        {
            sources[i].SetAccountLabel(labels[i]);
            sources[i].AccountRefresh = RefreshIfDirtyAsync;
        }
    }

    internal Func<ClaudeDesktopCredential?> DesktopFor(int index, Func<ClaudeDesktopCredential?> desktopReader) => () =>
    {
        var current = Volatile.Read(ref infos);
        if (string.IsNullOrWhiteSpace(current[index]?.OrganizationUuid)) return null;
        ClaudeDesktopCredential? desktop;
        // The owner of a failed read is unknown, so no account inherits its error; each keeps its Code login.
        try { desktop = desktopReader(); }
        catch (InvalidOperationException) { return null; }
        return desktop is not null && ClaudeAccounts.DesktopBelongsTo(index, current, desktop.Organization) ? desktop : null;
    };

    internal Task RefreshIfDirtyAsync()
    {
        if (running is { IsCompleted: false }) return running;
        if (!Dirty || Environment.TickCount64 - Interlocked.Read(ref lastEvent) < debounce.TotalMilliseconds) return Task.CompletedTask;
        running = RefreshCoreAsync();
        return running;
    }

    private async Task RefreshCoreAsync()
    {
        Interlocked.Exchange(ref dirty, 0);
        ClaudeAccountInfo?[] read;
        try { read = await Task.Run(() => accounts.Select(account => reader(account.ConfigFile)).ToArray()); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { MarkDirty(); return; }
        var current = Volatile.Read(ref infos);
        // Missing, locked or partially written files keep the last good value.
        Volatile.Write(ref infos, read.Select((info, i) => info ?? current[i]).ToArray());
        var labels = Labels;
        for (int i = 0; i < sources.Length; i++) sources[i].SetAccountLabel(labels[i]);
    }

    public void Dispose()
    {
        foreach (var watcher in watchers) watcher.Dispose();
        watchers.Clear();
        foreach (var source in sources) source.AccountRefresh = null;
    }
}
