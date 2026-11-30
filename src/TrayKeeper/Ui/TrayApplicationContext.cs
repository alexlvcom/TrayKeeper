using System.Drawing;
using System.Windows.Forms;
using AlexLV.WindowsUi;
using TrayKeeper.Discovery;
using TrayKeeper.Logging;
using TrayKeeper.Services;
using TrayKeeper.Settings;

namespace TrayKeeper.Ui;

/// <summary>
/// Owns the notification-area icon and its menu. There is no main window; work happens on a menu
/// command, a double-click, a second launch, or — when auto-refresh is on — a timer tick. The tray
/// stays WinForms (NotifyIcon and its message loop); every window is WPF with the shared kit.
/// </summary>
public sealed class TrayApplicationContext : ApplicationContext
{
    /// <summary>Tray Keeper's accent, the Windows blue of its icon.</summary>
    public static readonly AccentColors Accent = AccentColors.FromHex("#0067B8", "#6CB8F6", onDark: "#0B1A26");

    private readonly RefreshService _refreshService;
    private readonly ResultStore _resultStore;
    private readonly ExplorerRestarter _explorerRestarter;
    private readonly StartupManager _startupManager;
    private readonly SettingsStore _settingsStore;
    private readonly TrayAppService _trayApps;
    private readonly ILog _log;
    private readonly Icon _icon;
    private readonly Icon _badgeIcon;

    /// <summary>How often new-app discovery lists the tray entries. Listing key names is cheap.</summary>
    private static readonly TimeSpan DiscoveryInterval = TimeSpan.FromSeconds(10);
    private readonly System.Windows.Forms.Timer _discoveryTimer = new();
    private readonly ToolStripMenuItem _trayAppsItem;
    private NewAppNotice? _notice;
    private TrayAppsWindow? _trayAppsWindow;

    private readonly NotifyIcon _notifyIcon;
    private readonly TrayMenuStyler _menuStyler;
    private readonly System.Windows.Forms.Timer _autoRefreshTimer;

    private AppSettings _settings;
    private ResultsWindow? _resultsWindow;
    private SettingsWindow? _settingsWindow;
    private readonly ShutdownListenerWindow _shutdownListener;
    private readonly UpdateService _updates = new();
    private readonly CancellationTokenSource _updateCancellation = new();
    private readonly System.Windows.Forms.Timer _updateTimer = new();
    private DateTime _updateRetryAfterUtc;
    private readonly SharedCheck<AppUpdate?> _updateCheck = new();
    private UpdateWindow? _updateWindow;
    private Version? _lastOfferedUpdate;
    // The last finished check's outcome this session, so Settings opens on what it actually found.
    private UpdateStatus? _lastUpdateResult;
    private AppUpdate? _lastFoundUpdate;

    /// <summary>True while a refresh runs.</summary>
    private bool _busy;

    public TrayApplicationContext(
        RefreshService refreshService,
        ResultStore resultStore,
        ExplorerRestarter explorerRestarter,
        StartupManager startupManager,
        SettingsStore settingsStore,
        TrayAppService trayApps,
        ILog log)
    {
        _trayApps = trayApps;
        _refreshService = refreshService;
        _resultStore = resultStore;
        _explorerRestarter = explorerRestarter;
        _startupManager = startupManager;
        _settingsStore = settingsStore;
        _log = log;
        _settings = settingsStore.Load();
        _icon = AppIcon.Load();
        _badgeIcon = AppIcon.WithBadge(_icon);

        ThemeManager.Initialize(AppInfo.DisplayName, Accent, _settings.Theme);
        // A pin made from an old portable copy keeps launching it; point pins at this installed EXE.
        _ = Task.Run(() => ShortcutRepair.RepairTaskbarPins());
        ThemeManager.WindowIcon = WinFormsHosting.ToImageSource(_icon);

        // A WinForms timer ticks on the UI thread, so a refresh needs no marshalling and cannot
        // overlap the message pump's other work.
        _autoRefreshTimer = new System.Windows.Forms.Timer
        {
            Interval = (int)_settings.AutoRefreshInterval.TotalMilliseconds,
        };
        _autoRefreshTimer.Tick += (_, _) => OnAutoRefreshTick();
        _autoRefreshTimer.Enabled = _settings.AutoRefreshEnabled;

        var refreshItem = new ToolStripMenuItem("&Refresh tray icons", null, (_, _) => RunRefresh(RefreshTrigger.Manual));
        var showResultsItem = new ToolStripMenuItem("&Show last results", null, (_, _) => ShowResults());
        _trayAppsItem = new ToolStripMenuItem("Tray &apps…", null, (_, _) => ShowTrayApps(null));
        var settingsItem = new ToolStripMenuItem("Se&ttings…", null, (_, _) => ShowSettings());
        var exitItem = new ToolStripMenuItem("E&xit", null, (_, _) => ExitApplication());

        var menu = new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[]
        {
            refreshItem,
            showResultsItem,
            _trayAppsItem,
            new ToolStripSeparator(),
            settingsItem,
            exitItem,
        });

        _menuStyler = new TrayMenuStyler(menu);
        _menuStyler.SetGlyph(refreshItem, "");
        _menuStyler.SetGlyph(showResultsItem, "");
        _menuStyler.SetGlyph(settingsItem, "");
        _menuStyler.SetGlyph(exitItem, "");
        _menuStyler.SetGlyph(_trayAppsItem, "");
        // Double-clicking the icon runs this item, so it is drawn as the default.
        refreshItem.Font = new Font(menu.Font, System.Drawing.FontStyle.Bold);

        _notifyIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = TooltipText(),
            Visible = true,
            ContextMenuStrip = menu,
        };

        _notifyIcon.DoubleClick += (_, _) => RunRefresh(RefreshTrigger.Manual);
        _notifyIcon.BalloonTipClicked += (_, _) => ShowResults();

        _log.Info(_settings.AutoRefreshEnabled
            ? $"Auto-refresh is on, every {DescribeInterval()}."
            : "Auto-refresh is off.");

        if (_settings.RunRefreshOnStartup)
        {
            _log.Info("Running the startup refresh.");
            RunRefresh(RefreshTrigger.Manual);
        }

        _shutdownListener = new ShutdownListenerWindow(Shutdown);
        _shutdownListener.Show();
        WhatsNewWindow.Schedule();

        // The first scan records every existing entry as known, so nothing old is asked about.
        _discoveryTimer.Interval = (int)DiscoveryInterval.TotalMilliseconds;
        _discoveryTimer.Tick += (_, _) => OnDiscoveryTick();
        _discoveryTimer.Start();
        OnDiscoveryTick();

        _updateTimer.Interval = (int)TimeSpan.FromMinutes(1).TotalMilliseconds;
        _updateTimer.Tick += async (_, _) =>
        {
            if (UpdateDue()) await CheckForUpdatesAsync(manual: false);
        };

        ApplyUpdateSchedule();
        if (_settings.CheckFrequency != UpdateCheckFrequency.Never)
        {
            _ = CheckForUpdatesAsync(manual: false);
        }
    }

    /// <summary>Entry point for the single-instance listener; marshals onto the UI thread.</summary>
    public void RefreshFromOtherInstance()
    {
        if (_notifyIcon.ContextMenuStrip is { } menu && menu.InvokeRequired)
        {
            menu.BeginInvoke(() => RunRefresh(RefreshTrigger.Manual));
            return;
        }

        RunRefresh(RefreshTrigger.Manual);
    }

    /// <summary>
    /// Skips the tick when a refresh is already running or a dialog is open. Modal dialogs pump
    /// messages, so without this a tick could fire while the user is confirming a restore.
    /// </summary>
    private void OnAutoRefreshTick()
    {
        if (_busy || _resultsWindow is { IsBusy: true }) return;

        RunRefresh(RefreshTrigger.Automatic);
    }

    private void RunRefresh(RefreshTrigger trigger)
    {
        RefreshResult result;
        _busy = true;

        try
        {
            result = _refreshService.Refresh(trigger);
        }
        catch (Exception ex)
        {
            _log.Error("Unhandled failure during refresh.", ex);
            if (trigger == RefreshTrigger.Manual)
            {
                ShowBalloon(AppInfo.DisplayName, "Refresh failed. See the log for details.", ToolTipIcon.Error);
            }

            return;
        }
        finally
        {
            _busy = false;
        }

        if (_settings.ShowBalloonNotifications && ShouldShowBalloon(trigger, result))
        {
            var iconKind = result.Outcome switch
            {
                RefreshOutcome.Failed => ToolTipIcon.Error,
                RefreshOutcome.ChangesApplied => ToolTipIcon.Info,
                _ => ToolTipIcon.None,
            };

            ShowBalloon(AppInfo.DisplayName, result.Summary, iconKind);
        }

        if (_resultsWindow is { IsVisible: true }) _resultsWindow.LoadReport();
    }

    /// <summary>
    /// A manual refresh always reports back. An automatic one speaks up only when it actually
    /// enabled something — a balloon every minute saying "nothing to do" would be noise.
    /// </summary>
    private static bool ShouldShowBalloon(RefreshTrigger trigger, RefreshResult result) =>
        trigger == RefreshTrigger.Manual || result.Outcome == RefreshOutcome.ChangesApplied;

    private void ShowBalloon(string title, string message, ToolTipIcon iconKind) =>
        _notifyIcon.ShowBalloonTip(5000, title, message, iconKind);

    private void ShowResults()
    {
        if (_resultsWindow is not null)
        {
            _resultsWindow.LoadReport();
            WinFormsHosting.ShowModeless(_resultsWindow);
            return;
        }

        _resultsWindow = new ResultsWindow(_refreshService, _resultStore, _explorerRestarter);
        _resultsWindow.Closed += (_, _) => _resultsWindow = null;
        WinFormsHosting.ShowModeless(_resultsWindow);
    }

    private void ShowSettings(string? initialTab = null)
    {
        if (_settingsWindow is not null)
        {
            if (initialTab != null) _settingsWindow.SelectTab(initialTab);
            WinFormsHosting.ShowModeless(_settingsWindow);
            return;
        }

        // A copy, so Cancel really cancels.
        var draft = _settings.Clone();

        _settingsWindow = new SettingsWindow(
            draft,
            saved =>
            {
                // Keep background state written since the dialog opened.
                saved.LastUpdateCheckUtc = _settings.LastUpdateCheckUtc;
                if (!_settingsStore.Save(saved, out var error)) return error;

                _settings = saved;
                ApplyUpdateSchedule();
                // Saving never pushes the next check out: run it now if it is already due.
                if (UpdateDue()) _ = CheckForUpdatesAsync(manual: false);
                _autoRefreshTimer.Interval = (int)_settings.AutoRefreshInterval.TotalMilliseconds;
                _autoRefreshTimer.Enabled = _settings.AutoRefreshEnabled;
                ThemeManager.Apply(_settings.Theme);
                UpdateTrayIndicator();
                return null;
            },
            () => CheckForUpdatesAsync(manual: true),
            _startupManager,
            _lastUpdateResult,
            () => { if (_lastFoundUpdate is { } found) ShowUpdateDialog(found); },
            filter => ShowTrayApps(filter),
            DeclinedNames());
        if (initialTab != null) _settingsWindow.SelectTab(initialTab);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        WinFormsHosting.ShowModeless(_settingsWindow);
    }

    /// <summary>
    /// One new-app discovery pass. A new app is announced once, and only while Windows would show a
    /// notification (not over a full-screen game or a presentation); otherwise a later pass retries.
    /// </summary>
    private void OnDiscoveryTick()
    {
        if (_busy) return;

        IReadOnlyList<PendingApp> unannounced;
        try
        {
            unannounced = _trayApps.Scan(_settings);
        }
        catch (Exception ex)
        {
            _log.Error("New-app discovery failed.", ex);
            return;
        }

        if (_trayApps.Pending.Count != _shownPendingCount) OnTrayAppsChanged();
        if (unannounced.Count == 0 || !_settings.AskAboutNewApps) return;
        if (!NewAppNotice.WindowsAcceptsNotifications()) return;

        if (_notice is null)
        {
            _notice = new NewAppNotice(_trayApps);
            _notice.Changed += OnTrayAppsChanged;
            _notice.Closed += (_, _) => _notice = null;
        }

        _notice.Ask(unannounced);
        _trayApps.MarkNotified(unannounced.Select(a => a.KeyName));
    }

    private int _shownPendingCount = -1;

    /// <summary>Brings the badge, the menu, Tray apps and Settings up to date after any answer.</summary>
    private void OnTrayAppsChanged()
    {
        UpdateTrayIndicator();
        _notice?.Prune();
        if (_trayAppsWindow is { IsVisible: true }) _trayAppsWindow.Reload();
        _settingsWindow?.ShowDeclined(DeclinedNames());
    }

    private IReadOnlyList<string> DeclinedNames() =>
        _trayApps.State.Declined.Select(d => d.DisplayName).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>A dot on the tray icon and a count in the menu while new apps wait for an answer.</summary>
    private void UpdateTrayIndicator()
    {
        var count = _settings.AskAboutNewApps ? _trayApps.Pending.Count : 0;
        _shownPendingCount = _trayApps.Pending.Count;
        _notifyIcon.Icon = count > 0 ? _badgeIcon : _icon;
        _trayAppsItem.Text = count > 0 ? $"Tray &apps… ({count} new)" : "Tray &apps…";
        _notifyIcon.Text = count > 0
            ? $"{AppInfo.DisplayName} — {count} new tray app{(count == 1 ? "" : "s")} hidden"
            : TooltipText();
    }

    private void ShowTrayApps(TrayAppsFilter? filter)
    {
        var wanted = filter ?? (_trayApps.Pending.Count > 0 ? TrayAppsFilter.New : TrayAppsFilter.All);
        if (_trayAppsWindow is not null)
        {
            _trayAppsWindow.ShowFilter(wanted);
            WinFormsHosting.ShowModeless(_trayAppsWindow);
            return;
        }

        _trayAppsWindow = new TrayAppsWindow(_trayApps, wanted);
        _trayAppsWindow.Changed += OnTrayAppsChanged;
        _trayAppsWindow.Closed += (_, _) => _trayAppsWindow = null;
        WinFormsHosting.ShowModeless(_trayAppsWindow);
    }

    /// <summary>"minute" or "N minutes", from the clamped interval the timer actually uses.</summary>
    private string DescribeInterval()
    {
        var minutes = (int)_settings.AutoRefreshInterval.TotalMinutes;
        return minutes == 1 ? "minute" : $"{minutes} minutes";
    }

    private string TooltipText()
    {
        var text = $"{AppInfo.DisplayName} v{Changelog.MarketingVersion}";
        if (!_settings.AutoRefreshEnabled) return text;

        var withInterval = $"{text} — auto-refresh every {DescribeInterval()}";

        // NotifyIcon.Text rejects anything longer than 63 characters.
        return withInterval.Length <= 63 ? withInterval : text;
    }

    public void Shutdown()
    {
        _log.Info("Shutdown requested by listener.");
        ExitApplication();
    }

    private void ApplyUpdateSchedule()
    {
        _settings.CheckFrequency = UpdateSchedule.Normalize(_settings.CheckFrequency);
        _updateTimer.Stop();
        if (_settings.CheckFrequency != UpdateCheckFrequency.Never) _updateTimer.Start();
    }

    private bool UpdateDue() =>
        !_updateCheck.IsRunning && DateTime.UtcNow >= _updateRetryAfterUtc
        && UpdateSchedule.IsDue(_settings.CheckFrequency, _settings.LastUpdateCheckUtc, DateTime.UtcNow);

    /// <summary>
    /// Only a newer release opens the Update dialog: a manual check offers it every time, an automatic
    /// one once per version. Being current or failing never opens a dialog; the Updates card says so.
    /// </summary>
    internal static bool OffersUpdateDialog(Version? available, bool manual, Version? lastOffered) =>
        available is not null && (manual || available != lastOffered);

    /// <summary>Checks GitHub. Manual checks (Settings → Updates) report every outcome in the status card.</summary>
    private async Task<UpdateStatus> CheckForUpdatesAsync(bool manual)
    {
        var current = Changelog.MarketingVersion;
        if (!manual && _updateCheck.IsRunning) return new UpdateStatus(UpdateState.Checking, "Checking for updates…", "A check is already running");
        if (!manual && _settings.CheckFrequency == UpdateCheckFrequency.Never)
        {
            return new UpdateStatus(UpdateState.NotChecked, "Automatic checks are off", $"Version {current}");
        }

        try
        {
            // A manual check joins a check already in flight and reports its result instead of being refused.
            var update = await _updateCheck.RunAsync(RunUpdateCheckAsync);
            var checkedAt = DateTime.Now;

            if (update is null) return _lastUpdateResult = UpdateStatus.Latest(current, checkedAt);

            var available = _lastUpdateResult = UpdateStatus.Newer(current, update.Version, checkedAt);
            if (!OffersUpdateDialog(update.Version, manual, _lastOfferedUpdate)) return available;
            _lastOfferedUpdate = update.Version;
            ShowUpdateDialog(update);
            return available;
        }
        catch (OperationCanceledException)
        {
            return new UpdateStatus(UpdateState.Failed, "Update check stopped", $"Running v{current}");
        }
        catch (Exception ex)
        {
            return _lastUpdateResult = UpdateStatus.CheckFailed(current, ex.Message);
        }
    }

    /// <summary>The network check alone; the shared guard covers only this, never the Update/Later window.</summary>
    private async Task<AppUpdate?> RunUpdateCheckAsync()
    {
        try
        {
            var update = await _updates.CheckAsync(Version.Parse(Changelog.MarketingVersion), _updateCancellation.Token);
            _settings.LastUpdateCheckUtc = DateTime.UtcNow;
            _settingsStore.Save(_settings);
            _lastFoundUpdate = update;
            return update;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error("Update check failed.", ex);
            _lastFoundUpdate = null;
            // A failed check (for example the network is not back yet after sleep) must not silence updates for a whole period.
            _updateRetryAfterUtc = DateTime.UtcNow.AddMinutes(10);
            throw;
        }
    }

    /// <summary>
    /// Modeless, so an unanswered offer never blocks later checks. An open offer refreshes to the latest release when
    /// Update is clicked, so it is brought to the front instead of stacking another.
    /// </summary>
    private void ShowUpdateDialog(AppUpdate update)
    {
        if (_updateWindow is { } open)
        {
            WinFormsHosting.ShowModeless(open);
            return;
        }

        var window = new UpdateWindow(update, _updates, _updateCancellation.Token);
        window.Closed += (_, _) => { if (_updateWindow == window) _updateWindow = null; };
        _updateWindow = window;
        WinFormsHosting.ShowModeless(window);
    }

    private void ExitApplication()
    {
        _log.Info("Exiting.");
        _autoRefreshTimer.Stop();
        _discoveryTimer.Stop();
        _notifyIcon.Visible = false;
        _settingsWindow?.Close();
        _resultsWindow?.Close();
        _updateWindow?.Close();
        _notice?.Close();
        _trayAppsWindow?.Close();
        ExitThread();
    }

    private bool _disposed;

    protected override void Dispose(bool disposing)
    {
        // A crash path can dispose twice (ExitThread, then Program.Main); cancelling a disposed source throws.
        if (_disposed) return;
        _disposed = true;
        if (disposing)
        {
            _updateTimer.Stop();
            _updateTimer.Dispose();
            _updateCancellation.Cancel();
            _updateCancellation.Dispose();
            _updates.Dispose();
            _shutdownListener.Dispose();
            _autoRefreshTimer.Stop();
            _autoRefreshTimer.Dispose();
            _notifyIcon.Visible = false;
            _menuStyler.Dispose();
            _notifyIcon.ContextMenuStrip?.Dispose();
            _notifyIcon.Dispose();
            _discoveryTimer.Stop();
            _discoveryTimer.Dispose();
            _badgeIcon.Dispose();
            _icon.Dispose();
        }

        base.Dispose(disposing);
    }
}
