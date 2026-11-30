using System.Text.Json;
using TrayKeeper.Logging;
using TrayKeeper.Model;
using TrayKeeper.Services;

namespace TrayKeeper.Discovery;

/// <summary>
/// What new-app discovery remembers on this PC. Kept apart from settings.json: these are facts
/// about this machine's tray, not preferences.
/// </summary>
public sealed class DiscoveryState
{
    /// <summary>False until the first scan has recorded every existing entry as known.</summary>
    public bool Initialized { get; set; }

    /// <summary>Registry key names already seen. A key outside this set is a new tray app.</summary>
    public HashSet<string> KnownKeys { get; set; } = new(StringComparer.Ordinal);

    /// <summary>New entries waiting out the settle time before Tray Keeper decides whether to ask.</summary>
    public List<DiscoveryCandidate> Candidates { get; set; } = new();

    /// <summary>New apps waiting for an answer.</summary>
    public List<PendingApp> Pending { get; set; } = new();

    /// <summary>Apps the person chose to keep hidden. Matched by identity, so it survives updates.</summary>
    public List<DeclinedApp> Declined { get; set; } = new();

    public bool IsDeclined(string identity) =>
        Declined.Any(d => string.Equals(d.Identity, identity, StringComparison.Ordinal));
}

public sealed record DiscoveryCandidate(string KeyName, DateTime FirstSeenUtc);

public sealed record PendingApp
{
    public required string KeyName { get; init; }
    public required string Identity { get; init; }
    public required string DisplayName { get; init; }
    public string? Publisher { get; init; }
    public required string ExecutablePath { get; init; }
    public DateTime FirstSeenUtc { get; init; }

    /// <summary>True once a notice has shown this app, so it is not announced again.</summary>
    public bool Notified { get; set; }
}

public sealed record DeclinedApp
{
    public required string Identity { get; init; }
    public required string DisplayName { get; init; }
    public string? ExecutablePath { get; init; }
    public DateTime DeclinedUtc { get; init; }
}

/// <summary>Reads and writes <c>tray-apps.json</c>. Failures are logged; discovery never takes the app down.</summary>
public sealed class DiscoveryStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private readonly ILog _log;
    private readonly string _path;

    public DiscoveryStore(ILog log, string? path = null)
    {
        _log = log;
        _path = string.IsNullOrWhiteSpace(path) ? AppPaths.TrayAppsFile : path;
    }

    public DiscoveryState Load()
    {
        try
        {
            if (!File.Exists(_path)) return new DiscoveryState();
            var state = JsonSerializer.Deserialize<DiscoveryState>(File.ReadAllText(_path), Options) ?? new DiscoveryState();
            state.KnownKeys = new HashSet<string>(state.KnownKeys ?? new HashSet<string>(), StringComparer.Ordinal);
            state.Candidates ??= new();
            state.Pending ??= new();
            state.Declined ??= new();
            return state;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Starting over only re-records the baseline: nothing is asked about existing entries.
            _log.Warn($"Could not read {PathUtilities.GetFileNameSafe(_path)}; starting a new baseline. {ex.Message}");
            return new DiscoveryState();
        }
    }

    public void Save(DiscoveryState state)
    {
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state, Options));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log.Warn($"Could not write {PathUtilities.GetFileNameSafe(_path)}. {ex.Message}");
        }
    }
}
