using TrayKeeper.Matching;
using TrayKeeper.Model;

namespace TrayKeeper.Discovery;

public sealed record DiscoveryOptions
{
    /// <summary>Ask about new apps at all. When off, new keys are still recorded as known.</summary>
    public bool Ask { get; init; } = true;

    /// <summary>Never ask about icons that belong to Windows itself.</summary>
    public bool SkipWindowsComponents { get; init; } = true;

    /// <summary>Ask only while the app is running, so an installer's brief icon is ignored.</summary>
    public bool RequireRunning { get; init; } = true;

    /// <summary>
    /// True while auto-refresh runs: a new version of an app already shown is then fixed silently,
    /// so it is never asked about.
    /// </summary>
    public bool UpdatesHandledByRefresh { get; init; } = true;

    /// <summary>How long a new entry waits before Tray Keeper decides.</summary>
    public TimeSpan SettleTime { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a new entry whose app is not running stays a candidate.</summary>
    public TimeSpan CandidateLifetime { get; init; } = TimeSpan.FromDays(7);

    /// <summary>Tray Keeper's own executable, which never asks about itself.</summary>
    public string? OwnExecutablePath { get; init; }

    public string? WindowsDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
}

/// <summary>Why a new entry was not asked about, for the log and for tests.</summary>
public enum DiscoveryVerdict
{
    Ask,
    Wait,
    Gone,
    AlreadyShown,
    UpdateOfShownApp,
    TrayKeeperItself,
    WindowsComponent,
    ExecutableMissing,
    KeptHiddenBefore,
    AlreadyPending,
    NotRunning,
}

/// <summary>
/// Decides which tray entries are new apps worth asking about. Pure: the registry, clock and
/// process list are passed in, so every rule is testable.
/// </summary>
public static class NewAppDetector
{
    /// <summary>
    /// Records key names. The first call takes a baseline and asks about nothing, so existing
    /// hidden icons never arrive as a flood of questions. Returns whether the state changed.
    /// </summary>
    public static bool Track(DiscoveryState state, IReadOnlyCollection<string> keyNames, DateTime nowUtc, bool ask)
    {
        if (!state.Initialized)
        {
            state.KnownKeys = new HashSet<string>(keyNames, StringComparer.Ordinal);
            state.Initialized = true;
            return true;
        }

        var changed = false;
        foreach (var name in keyNames)
        {
            if (!state.KnownKeys.Add(name)) continue;
            changed = true;
            if (ask) state.Candidates.Add(new DiscoveryCandidate(name, nowUtc));
        }

        // Forget keys Windows removed, so the set does not grow forever.
        var present = new HashSet<string>(keyNames, StringComparer.Ordinal);
        if (state.KnownKeys.RemoveWhere(k => !present.Contains(k)) > 0) changed = true;
        if (state.Candidates.RemoveAll(c => !present.Contains(c.KeyName)) > 0) changed = true;
        if (state.Pending.RemoveAll(p => !present.Contains(p.KeyName)) > 0) changed = true;

        return changed;
    }

    /// <summary>True when a candidate has waited out the settle time and needs a full read.</summary>
    public static bool HasSettledCandidates(DiscoveryState state, DateTime nowUtc, TimeSpan settleTime) =>
        state.Candidates.Any(c => nowUtc - c.FirstSeenUtc >= settleTime);

    /// <summary>
    /// Moves settled candidates to pending or drops them, and prunes pending apps that no longer
    /// need an answer. Returns the verdict for every candidate it looked at.
    /// </summary>
    public static IReadOnlyList<(string KeyName, DiscoveryVerdict Verdict)> Evaluate(
        DiscoveryState state,
        IReadOnlyList<NotifyIconEntry> entries,
        DiscoveryOptions options,
        DateTime nowUtc,
        Func<string, bool> isRunning)
    {
        var byKey = entries.ToDictionary(e => e.KeyName, StringComparer.Ordinal);

        // Shown in the meantime (here or in Windows Settings), removed, or answered for another version.
        state.Pending.RemoveAll(p =>
            !byKey.TryGetValue(p.KeyName, out var entry) || entry.IsEnabled || state.IsDeclined(p.Identity));

        var updates = options.UpdatesHandledByRefresh
            ? new DuplicateMatcher().Analyze(entries).Matches.Select(m => m.Target.KeyName).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        var verdicts = new List<(string, DiscoveryVerdict)>();
        foreach (var candidate in state.Candidates.ToList())
        {
            var verdict = byKey.TryGetValue(candidate.KeyName, out var entry)
                ? Classify(state, entry, candidate, options, nowUtc, updates, isRunning)
                : DiscoveryVerdict.Gone;

            verdicts.Add((candidate.KeyName, verdict));
            if (verdict == DiscoveryVerdict.Wait) continue;

            state.Candidates.Remove(candidate);
            if (verdict != DiscoveryVerdict.Ask) continue;

            state.Pending.Add(new PendingApp
            {
                KeyName = entry!.KeyName,
                Identity = AppIdentity.For(entry),
                DisplayName = AppIdentity.DisplayName(entry),
                Publisher = AppIdentity.Publisher(entry),
                ExecutablePath = entry.ResolvedExecutablePath,
                FirstSeenUtc = candidate.FirstSeenUtc,
            });
        }

        return verdicts;
    }

    private static DiscoveryVerdict Classify(
        DiscoveryState state,
        NotifyIconEntry entry,
        DiscoveryCandidate candidate,
        DiscoveryOptions options,
        DateTime nowUtc,
        HashSet<string> updates,
        Func<string, bool> isRunning)
    {
        if (nowUtc - candidate.FirstSeenUtc < options.SettleTime) return DiscoveryVerdict.Wait;

        // A new key is hidden whether IsPromoted is absent or 0: nobody has answered for it yet.
        if (entry.IsEnabled) return DiscoveryVerdict.AlreadyShown;
        if (updates.Contains(entry.KeyName)) return DiscoveryVerdict.UpdateOfShownApp;
        if (IsSamePath(entry.ResolvedExecutablePath, options.OwnExecutablePath)) return DiscoveryVerdict.TrayKeeperItself;
        if (options.SkipWindowsComponents && AppIdentity.IsWindowsComponent(entry, options.WindowsDirectory))
            return DiscoveryVerdict.WindowsComponent;
        if (entry.File.Exists == false) return DiscoveryVerdict.ExecutableMissing;

        var identity = AppIdentity.For(entry);
        if (state.IsDeclined(identity)) return DiscoveryVerdict.KeptHiddenBefore;
        // An app that registers a second icon is asked about once.
        if (state.Pending.Any(p => p.Identity == identity)) return DiscoveryVerdict.AlreadyPending;

        if (options.RequireRunning && !isRunning(entry.ResolvedExecutablePath))
        {
            return nowUtc - candidate.FirstSeenUtc < options.CandidateLifetime ? DiscoveryVerdict.Wait : DiscoveryVerdict.NotRunning;
        }

        return DiscoveryVerdict.Ask;
    }

    private static bool IsSamePath(string path, string? other)
    {
        if (string.IsNullOrWhiteSpace(other) || string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(path).TrimEnd('\\'), Path.GetFullPath(other).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Equals(path, other, StringComparison.OrdinalIgnoreCase);
        }
    }
}
