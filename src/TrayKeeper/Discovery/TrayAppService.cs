using TrayKeeper.Logging;
using TrayKeeper.Model;
using TrayKeeper.Registry;
using TrayKeeper.Services;
using TrayKeeper.Settings;

namespace TrayKeeper.Discovery;

/// <summary>One app as the Tray apps window lists it: every entry of the same app and icon, folded together.</summary>
public sealed record TrayAppRow
{
    public required IReadOnlyList<string> KeyNames { get; init; }
    public required string IconKey { get; init; }
    public required string Identity { get; init; }
    public required string DisplayName { get; init; }
    public string? Publisher { get; init; }
    public required string ExecutablePath { get; init; }
    public bool IsShown { get; init; }
    public bool IsPending { get; init; }
    public bool IsDeclined { get; init; }
    public bool IsWindowsComponent { get; init; }
}

/// <summary>What one change did, so it can be undone exactly.</summary>
public sealed record TrayAppChange
{
    public IReadOnlyList<(string KeyName, bool? OriginalIsPromoted)> Writes { get; init; } = Array.Empty<(string, bool?)>();
    public IReadOnlyList<PendingApp> RemovedPending { get; init; } = Array.Empty<PendingApp>();
    public IReadOnlyList<DeclinedApp> AddedDeclined { get; init; } = Array.Empty<DeclinedApp>();
    public IReadOnlyList<DeclinedApp> RemovedDeclined { get; init; } = Array.Empty<DeclinedApp>();
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
    public bool Succeeded => Errors.Count == 0;
}

/// <summary>
/// New-app discovery and the Tray apps window's changes. Writes only <c>IsPromoted</c>, always
/// after a backup, and only for an entry Explorer created.
/// </summary>
public sealed class TrayAppService
{
    /// <summary>How often pending apps are rechecked (shown in Windows Settings, uninstalled).</summary>
    private static readonly TimeSpan PendingRecheck = TimeSpan.FromMinutes(1);

    private readonly INotifyIconRegistry _registry;
    private readonly BackupService _backup;
    private readonly DiscoveryStore _store;
    private readonly ILog _log;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<string, bool> _isRunning;
    private readonly string? _ownExecutable;
    private DateTime _lastPendingCheckUtc = DateTime.MinValue;

    public TrayAppService(
        INotifyIconRegistry registry,
        BackupService backup,
        DiscoveryStore store,
        ILog log,
        Func<DateTime>? utcNow = null,
        Func<string, bool>? isRunning = null,
        string? ownExecutable = null)
    {
        _registry = registry;
        _backup = backup;
        _store = store;
        _log = log;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _isRunning = isRunning ?? ProcessProbe.IsRunning;
        _ownExecutable = ownExecutable ?? Environment.ProcessPath;
        State = store.Load();
    }

    public DiscoveryState State { get; }

    public IReadOnlyList<PendingApp> Pending => State.Pending;

    public int DeclinedCount => State.Declined.Count;

    /// <summary>
    /// One discovery pass. Lists key names every time (cheap) and reads entries only when a new
    /// one has settled or pending apps are due a recheck. Returns the apps not yet announced.
    /// </summary>
    public IReadOnlyList<PendingApp> Scan(AppSettings settings)
    {
        var now = _utcNow();
        var options = new DiscoveryOptions
        {
            Ask = settings.AskAboutNewApps,
            SkipWindowsComponents = settings.SkipWindowsComponents,
            RequireRunning = settings.AskOnlyForRunningApps,
            UpdatesHandledByRefresh = settings.AutoRefreshEnabled,
            OwnExecutablePath = _ownExecutable,
        };

        var names = _registry.ReadKeyNames();
        if (names.Count == 0) return Unannounced();

        var wasInitialized = State.Initialized;
        var changed = NewAppDetector.Track(State, names, now, options.Ask);
        if (!wasInitialized) _log.Info($"New-app discovery recorded {State.KnownKeys.Count} existing tray entries as known.");

        var settled = NewAppDetector.HasSettledCandidates(State, now, options.SettleTime);
        var recheck = State.Pending.Count > 0 && now - _lastPendingCheckUtc >= PendingRecheck;
        if (settled || recheck)
        {
            _lastPendingCheckUtc = now;
            var before = State.Pending.Count;
            var verdicts = NewAppDetector.Evaluate(State, _registry.Read(), options, now, _isRunning);
            foreach (var (key, verdict) in verdicts.Where(v => v.Verdict != DiscoveryVerdict.Wait))
            {
                var name = State.Pending.FirstOrDefault(p => p.KeyName == key)?.DisplayName ?? key;
                _log.Info(verdict == DiscoveryVerdict.Ask
                    ? $"New tray app with a hidden icon: {name}."
                    : $"New tray entry {key} not asked about: {verdict}.");
            }

            changed |= verdicts.Any(v => v.Verdict != DiscoveryVerdict.Wait) || State.Pending.Count != before;
        }

        if (changed) _store.Save(State);
        return Unannounced();
    }

    private IReadOnlyList<PendingApp> Unannounced() => State.Pending.Where(p => !p.Notified).ToList();

    public void MarkNotified(IEnumerable<string> keyNames)
    {
        var keys = keyNames.ToHashSet(StringComparer.Ordinal);
        foreach (var app in State.Pending.Where(p => keys.Contains(p.KeyName))) app.Notified = true;
        _store.Save(State);
    }

    /// <summary>Shows the icons of these entries in the tray and clears any earlier "keep hidden" answer.</summary>
    public TrayAppChange Show(IReadOnlyCollection<string> keyNames) => Apply(keyNames, visible: true, remember: false);

    /// <summary>Keeps these apps hidden and remembers the answer. Writes nothing to the registry.</summary>
    public TrayAppChange KeepHidden(IReadOnlyCollection<string> keyNames) => Apply(keyNames, visible: false, remember: true);

    /// <summary>The Tray apps window's switch: hiding an app also stops future questions about it.</summary>
    public TrayAppChange SetVisible(TrayAppRow row, bool visible) => Apply(row.KeyNames, visible, remember: !visible);

    private TrayAppChange Apply(IReadOnlyCollection<string> keyNames, bool visible, bool remember)
    {
        var keys = keyNames.ToHashSet(StringComparer.Ordinal);
        var entries = _registry.Read().Where(e => keys.Contains(e.KeyName)).ToList();
        var now = _utcNow();

        var removedPending = State.Pending.Where(p => keys.Contains(p.KeyName)).ToList();
        var identities = entries.Select(AppIdentity.For)
            .Concat(removedPending.Select(p => p.Identity))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // Only entries not already in the wanted state: "keep hidden" for a new app writes nothing.
        var toWrite = entries.Where(e => e.IsEnabled != visible).ToList();
        var writes = new List<(string, bool?)>();
        var errors = new List<string>();

        if (toWrite.Count > 0 && _backup.Create(DateTimeOffset.Now) is null)
        {
            return new TrayAppChange { Errors = new[] { "Could not back up the notification-area settings, so nothing was changed." } };
        }

        foreach (var entry in toWrite)
        {
            try
            {
                _registry.SetPromoted(entry.KeyName, visible);
                writes.Add((entry.KeyName, entry.IsPromoted));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException
                                           or InvalidOperationException or IOException)
            {
                _log.Error($"Could not change '{AppIdentity.DisplayName(entry)}' ({entry.KeyName}).", ex);
                errors.Add($"Could not change {AppIdentity.DisplayName(entry)}: {ex.Message}");
            }
        }

        if (errors.Count > 0 && writes.Count == 0)
        {
            return new TrayAppChange { Errors = errors };
        }

        State.Pending.RemoveAll(p => keys.Contains(p.KeyName));
        var removedDeclined = State.Declined.Where(d => identities.Contains(d.Identity)).ToList();
        var addedDeclined = new List<DeclinedApp>();
        if (remember)
        {
            foreach (var identity in identities.Where(i => !State.IsDeclined(i)))
            {
                var entry = entries.FirstOrDefault(e => AppIdentity.For(e) == identity);
                var pending = removedPending.FirstOrDefault(p => p.Identity == identity);
                var declined = new DeclinedApp
                {
                    Identity = identity,
                    DisplayName = pending?.DisplayName ?? (entry is null ? identity : AppIdentity.DisplayName(entry)),
                    ExecutablePath = pending?.ExecutablePath ?? entry?.ResolvedExecutablePath,
                    DeclinedUtc = now,
                };
                State.Declined.Add(declined);
                addedDeclined.Add(declined);
            }

            removedDeclined.Clear();
        }
        else
        {
            State.Declined.RemoveAll(d => identities.Contains(d.Identity));
        }

        _store.Save(State);
        var names = string.Join(", ", removedPending.Count > 0
            ? removedPending.Select(p => p.DisplayName)
            : entries.Select(AppIdentity.DisplayName).Distinct());
        _log.Info(visible ? $"Shown in the tray: {names}." : $"Kept hidden: {names}.");

        return new TrayAppChange
        {
            Writes = writes,
            RemovedPending = removedPending,
            AddedDeclined = addedDeclined,
            RemovedDeclined = removedDeclined,
            Errors = errors,
        };
    }

    /// <summary>Restores the registry values and answers a change replaced.</summary>
    public IReadOnlyList<string> Undo(TrayAppChange change)
    {
        var errors = new List<string>();
        foreach (var (key, original) in change.Writes)
        {
            try
            {
                if (original is null) _registry.RemovePromoted(key);
                else _registry.SetPromoted(key, original.Value);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException
                                           or InvalidOperationException or IOException)
            {
                _log.Error($"Could not undo the change to {key}.", ex);
                errors.Add(ex.Message);
            }
        }

        foreach (var pending in change.RemovedPending)
        {
            if (!State.Pending.Any(p => p.KeyName == pending.KeyName)) State.Pending.Add(pending with { Notified = true });
        }

        State.Declined.RemoveAll(d => change.AddedDeclined.Any(a => a.Identity == d.Identity));
        foreach (var declined in change.RemovedDeclined)
        {
            if (!State.IsDeclined(declined.Identity)) State.Declined.Add(declined);
        }

        _store.Save(State);
        _log.Info("Undid the last tray app change.");
        return errors;
    }

    /// <summary>
    /// Every tray app on this PC with an executable that still exists, one row per app and icon.
    /// Leftover entries from versions that are gone are left out: they can never show an icon.
    /// </summary>
    public IReadOnlyList<TrayAppRow> ListApps(string? windowsDirectory = null)
    {
        windowsDirectory ??= Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var pending = State.Pending.Select(p => p.KeyName).ToHashSet(StringComparer.Ordinal);

        return _registry.Read()
            .Where(e => e.File.Exists != false && e.ResolvedExecutablePath.Length > 0)
            .GroupBy(e => $"{AppIdentity.For(e)}|{e.Uid}|{e.IconGuid?.Trim().ToLowerInvariant()}")
            .Select(group =>
            {
                var lead = group.FirstOrDefault(e => pending.Contains(e.KeyName))
                           ?? group.FirstOrDefault(e => e.IsEnabled)
                           ?? group.First();
                var identity = AppIdentity.For(lead);
                return new TrayAppRow
                {
                    KeyNames = group.Select(e => e.KeyName).ToList(),
                    IconKey = lead.KeyName,
                    Identity = identity,
                    DisplayName = AppIdentity.DisplayName(lead),
                    Publisher = AppIdentity.Publisher(lead),
                    ExecutablePath = lead.ResolvedExecutablePath,
                    IsShown = lead.IsEnabled,
                    IsPending = group.Any(e => pending.Contains(e.KeyName)),
                    IsDeclined = State.IsDeclined(identity),
                    IsWindowsComponent = AppIdentity.IsWindowsComponent(lead, windowsDirectory),
                };
            })
            .OrderBy(r => r.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>Icon bytes Explorer stored for an entry, for display only.</summary>
    public byte[]? IconSnapshot(string keyName) => _registry.ReadIconSnapshot(keyName);
}
