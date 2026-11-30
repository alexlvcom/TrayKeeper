using TrayKeeper.Discovery;
using TrayKeeper.Logging;
using TrayKeeper.Model;
using TrayKeeper.Services;
using TrayKeeper.Settings;
using static TrayKeeper.Tests.EntryBuilder;

namespace TrayKeeper.Tests;

public sealed class NewAppDetectorTests
{
    private static readonly DateTime Start = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DiscoveryOptions Options = new() { OwnExecutablePath = @"C:\Programs\Tray Keeper\TrayKeeper.exe", WindowsDirectory = @"C:\Windows" };

    private static DiscoveryState Baseline(params NotifyIconEntry[] existing)
    {
        var state = new DiscoveryState();
        NewAppDetector.Track(state, existing.Select(e => e.KeyName).ToList(), Start, ask: true);
        return state;
    }

    /// <summary>Records the new entries, waits out the settle time, then evaluates.</summary>
    private static IReadOnlyList<(string KeyName, DiscoveryVerdict Verdict)> Discover(
        DiscoveryState state, NotifyIconEntry[] entries, DiscoveryOptions? options = null, Func<string, bool>? running = null)
    {
        options ??= Options;
        NewAppDetector.Track(state, entries.Select(e => e.KeyName).ToList(), Start, options.Ask);
        return NewAppDetector.Evaluate(state, entries, options, Start + options.SettleTime, running ?? (_ => true));
    }

    [Fact]
    public void TheFirstScanRecordsExistingEntriesAndAsksAboutNone()
    {
        var hidden = Unset(@"C:\Apps\Old\Old.exe");
        var state = new DiscoveryState();

        NewAppDetector.Track(state, new[] { hidden.KeyName }, Start, ask: true);
        NewAppDetector.Evaluate(state, new[] { hidden }, Options, Start.AddHours(1), _ => true);

        Assert.True(state.Initialized);
        Assert.Contains(hidden.KeyName, state.KnownKeys);
        Assert.Empty(state.Candidates);
        Assert.Empty(state.Pending);
    }

    [Fact]
    public void ANewHiddenAppIsAskedAboutOnlyAfterTheSettleTime()
    {
        var old = Unset(@"C:\Apps\Old\Old.exe");
        var state = Baseline(old);
        var lm = Unset(@"C:\Users\me\AppData\Local\Programs\LM Studio\LM Studio.exe", product: "LM Studio", company: "Element Labs");
        var entries = new[] { old, lm };

        NewAppDetector.Track(state, entries.Select(e => e.KeyName).ToList(), Start, ask: true);
        NewAppDetector.Evaluate(state, entries, Options, Start.AddSeconds(10), _ => true);
        Assert.Empty(state.Pending);

        NewAppDetector.Evaluate(state, entries, Options, Start.AddSeconds(30), _ => true);
        var pending = Assert.Single(state.Pending);
        Assert.Equal("LM Studio", pending.DisplayName);
        Assert.Equal("Element Labs", pending.Publisher);
        Assert.False(pending.Notified);
    }

    [Fact]
    public void AnExplicitZeroOnANewEntryStillCountsAsHidden()
    {
        var state = Baseline();
        var app = Disabled(@"C:\Apps\Chat\Chat.exe");

        Discover(state, new[] { app });

        Assert.Single(state.Pending);
    }

    [Fact]
    public void ANewAppAlreadyInTheTrayIsNotAsked()
    {
        var state = Baseline();
        var app = Enabled(@"C:\Apps\Chat\Chat.exe");

        var verdict = Assert.Single(Discover(state, new[] { app }));

        Assert.Equal(DiscoveryVerdict.AlreadyShown, verdict.Verdict);
        Assert.Empty(state.Pending);
    }

    [Fact]
    public void ANewVersionOfAShownAppIsLeftToAutoRefresh()
    {
        var shown = Enabled(@"C:\Apps\Flow\app-1.0.0\Flow.exe", product: "Flow", company: "Vendor");
        var state = Baseline(shown);
        var update = Unset(@"C:\Apps\Flow\app-1.1.0\Flow.exe", product: "Flow", company: "Vendor");

        var verdict = Discover(state, new[] { shown, update }).Single(v => v.KeyName == update.KeyName);

        Assert.Equal(DiscoveryVerdict.UpdateOfShownApp, verdict.Verdict);
        Assert.Empty(state.Pending);
    }

    [Fact]
    public void ANewVersionOfAShownAppIsAskedAboutWhenAutoRefreshIsOff()
    {
        var shown = Enabled(@"C:\Apps\Flow\app-1.0.0\Flow.exe", product: "Flow", company: "Vendor");
        var state = Baseline(shown);
        var update = Unset(@"C:\Apps\Flow\app-1.1.0\Flow.exe", product: "Flow", company: "Vendor");

        Discover(state, new[] { shown, update }, Options with { UpdatesHandledByRefresh = false });

        Assert.Equal(update.KeyName, Assert.Single(state.Pending).KeyName);
    }

    [Fact]
    public void TrayKeeperNeverAsksAboutItself()
    {
        var state = Baseline();
        var self = Unset(@"C:\Programs\Tray Keeper\TrayKeeper.exe");

        Assert.Equal(DiscoveryVerdict.TrayKeeperItself, Assert.Single(Discover(state, new[] { self })).Verdict);
    }

    [Fact]
    public void WindowsComponentsAreSkippedUnlessTheSettingIsOff()
    {
        var byPublisher = Unset(@"C:\Program Files\Windows Defender\MSASCuiL.exe", publisher: "Microsoft Windows");
        var byFolder = Unset(@"C:\Windows\System32\SecurityHealthSystray.exe");

        var state = Baseline();
        Assert.All(Discover(state, new[] { byPublisher, byFolder }), v => Assert.Equal(DiscoveryVerdict.WindowsComponent, v.Verdict));

        state = Baseline();
        Discover(state, new[] { byPublisher }, Options with { SkipWindowsComponents = false });
        Assert.Single(state.Pending);
    }

    [Fact]
    public void AnEntryWhoseExecutableIsGoneIsNotAsked()
    {
        var state = Baseline();
        var gone = Unset(@"C:\Temp\setup-tmp\Installer.exe", exists: false);

        Assert.Equal(DiscoveryVerdict.ExecutableMissing, Assert.Single(Discover(state, new[] { gone })).Verdict);
    }

    [Fact]
    public void AnAppThatIsNotRunningWaitsAndIsAskedOnceItRuns()
    {
        var state = Baseline();
        var app = Unset(@"C:\Apps\Sync\Sync.exe");
        var running = false;

        Assert.Equal(DiscoveryVerdict.Wait, Assert.Single(Discover(state, new[] { app }, running: _ => running)).Verdict);
        Assert.Single(state.Candidates);

        running = true;
        NewAppDetector.Evaluate(state, new[] { app }, Options, Start.AddMinutes(5), _ => running);
        Assert.Single(state.Pending);
        Assert.Empty(state.Candidates);
    }

    [Fact]
    public void AnAppThatNeverRunsAgainIsDroppedAfterAWeek()
    {
        var state = Baseline();
        var app = Unset(@"C:\Users\me\Downloads\Tool.exe");
        Discover(state, new[] { app }, running: _ => false);

        var verdict = NewAppDetector.Evaluate(state, new[] { app }, Options, Start.AddDays(8), _ => false);

        Assert.Equal(DiscoveryVerdict.NotRunning, Assert.Single(verdict).Verdict);
        Assert.Empty(state.Candidates);
        Assert.Empty(state.Pending);
    }

    [Fact]
    public void ARunningRequirementCanBeTurnedOff()
    {
        var state = Baseline();
        var app = Unset(@"C:\Apps\Sync\Sync.exe");

        Discover(state, new[] { app }, Options with { RequireRunning = false }, running: _ => false);

        Assert.Single(state.Pending);
    }

    [Fact]
    public void KeepHiddenFollowsTheAppIntoItsNextVersion()
    {
        var v1 = Unset(@"C:\Apps\Flow\app-1.0.0\Flow.exe");
        var state = Baseline(v1);
        state.Declined.Add(new DeclinedApp { Identity = AppIdentity.For(v1), DisplayName = "Flow" });
        var v2 = Unset(@"C:\Apps\Flow\app-1.1.0\Flow.exe");

        var verdict = Discover(state, new[] { v1, v2 }).Single(v => v.KeyName == v2.KeyName);

        Assert.Equal(DiscoveryVerdict.KeptHiddenBefore, verdict.Verdict);
    }

    [Fact]
    public void AnAppWithTwoNewIconsIsAskedAboutOnce()
    {
        var state = Baseline();
        var main = Unset(@"C:\Apps\Mail\Mail.exe", uid: 1);
        var unread = Unset(@"C:\Apps\Mail\Mail.exe", uid: 2);

        Discover(state, new[] { main, unread });

        Assert.Single(state.Pending);
    }

    [Fact]
    public void APendingAppShownInWindowsSettingsOrUninstalledIsDropped()
    {
        var state = Baseline();
        var a = Unset(@"C:\Apps\A\A.exe");
        var b = Unset(@"C:\Apps\B\B.exe");
        Discover(state, new[] { a, b });
        Assert.Equal(2, state.Pending.Count);

        var shownElsewhere = a with { IsPromoted = true };
        NewAppDetector.Track(state, new[] { a.KeyName }, Start.AddMinutes(2), ask: true);
        NewAppDetector.Evaluate(state, new[] { shownElsewhere }, Options, Start.AddMinutes(2), _ => true);

        Assert.Empty(state.Pending);
        Assert.DoesNotContain(b.KeyName, state.KnownKeys);
    }

    [Fact]
    public void WithAskingOffNewAppsAreRecordedButNeverAskedLater()
    {
        var state = Baseline();
        var app = Unset(@"C:\Apps\Chat\Chat.exe");

        Discover(state, new[] { app }, Options with { Ask = false });
        Discover(state, new[] { app });

        Assert.Contains(app.KeyName, state.KnownKeys);
        Assert.Empty(state.Pending);
    }
}

public sealed class ProcessProbeTests
{
    [Fact]
    public void TheRunningTestHostIsFound() => Assert.True(ProcessProbe.IsRunning(Environment.ProcessPath!));

    [Fact]
    public void AShortPathExpandsToTheLongPathWindowsRecords()
    {
        // %TEMP% is often an 8.3 path (C:\Users\FIRSTN~1.LAS\...); Explorer records the long one.
        var expanded = ProcessProbe.LongPath(Path.GetTempPath());

        Assert.DoesNotContain('~', expanded);
        Assert.Equal(expanded, ProcessProbe.LongPath(expanded));
    }

    [Fact]
    public void APathThatDoesNotExistIsLeftAsIs() =>
        Assert.Equal(@"C:\No\Such~1\App.exe", ProcessProbe.LongPath(@"C:\No\Such~1\App.exe"));
}

public sealed class AppIdentityTests
{
    [Fact]
    public void VersionedFoldersShareOneIdentity() =>
        Assert.Equal(
            AppIdentity.For(@"C:\Users\me\AppData\Local\Flow\app-1.6.182\Flow.exe"),
            AppIdentity.For(@"C:\Users\me\AppData\Local\Flow\app-1.6.224\Flow.exe"));

    [Fact]
    public void PackagedAppsAreIdentifiedByPackageFamily() =>
        Assert.Equal(
            AppIdentity.For(@"C:\Program Files\WindowsApps\OpenAI.ChatGPT_1.2.0.0_x64__abc123\app\ChatGPT.exe"),
            AppIdentity.For(@"C:\Program Files\WindowsApps\OpenAI.ChatGPT_1.3.5.0_x64__abc123\app\ChatGPT.exe"));

    [Fact]
    public void DifferentAppsHaveDifferentIdentities() =>
        Assert.NotEqual(AppIdentity.For(@"C:\Apps\A\Tray.exe"), AppIdentity.For(@"C:\Apps\B\Tray.exe"));

    [Fact]
    public void WindowsExecutablesAreNamedByTheirTooltip()
    {
        var entry = Unset(@"C:\Windows\explorer.exe", product: "Microsoft® Windows® Operating System", tooltip: "Safely Remove Hardware");

        Assert.Equal("Safely Remove Hardware", AppIdentity.DisplayName(entry));
    }

    [Fact]
    public void AppsAreNamedByTheirProduct() =>
        Assert.Equal("LM Studio", AppIdentity.DisplayName(Unset(@"C:\Apps\LM Studio.exe", product: "LM Studio", tooltip: "LM Studio - idle")));
}

public sealed class TrayAppServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "TrayKeeperTests", Guid.NewGuid().ToString("N"));
    private DateTime _now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
        catch (IOException) { }
    }

    private TrayAppService Create(FakeNotifyIconRegistry registry)
    {
        Directory.CreateDirectory(_directory);
        return new TrayAppService(
            registry,
            new BackupService(registry, NullLog.Instance, Path.Combine(_directory, "Backups")),
            new DiscoveryStore(NullLog.Instance, Path.Combine(_directory, "tray-apps.json")),
            NullLog.Instance,
            () => _now,
            _ => true,
            @"C:\Programs\Tray Keeper\TrayKeeper.exe");
    }

    private static readonly AppSettings Settings = new();

    /// <summary>A service that has taken its baseline and found one new hidden app.</summary>
    private TrayAppService WithNewApp(FakeNotifyIconRegistry registry, NotifyIconEntry existing, NotifyIconEntry app)
    {
        registry.SetEntries(existing);
        var service = Create(registry);
        service.Scan(Settings);
        registry.SetEntries(existing, app);
        service.Scan(Settings);
        _now = _now.AddSeconds(31);
        Assert.Single(service.Scan(Settings));
        return service;
    }

    [Fact]
    public void ScanAnnouncesANewAppOnceAndRemembersThatAcrossRestarts()
    {
        var registry = new FakeNotifyIconRegistry();
        var app = Unset(@"C:\Apps\Chat\Chat.exe", product: "Chat");
        var service = WithNewApp(registry, Unset(@"C:\Apps\Old\Old.exe"), app);

        service.MarkNotified(new[] { app.KeyName });

        Assert.Empty(service.Scan(Settings));
        var restarted = Create(registry);
        Assert.Empty(restarted.Scan(Settings));
        Assert.Equal(app.KeyName, Assert.Single(restarted.Pending).KeyName);
    }

    [Fact]
    public void ShowBacksUpThenPromotesAndUndoRestoresTheAbsentValue()
    {
        var registry = new FakeNotifyIconRegistry();
        var app = Unset(@"C:\Apps\Chat\Chat.exe", product: "Chat");
        var service = WithNewApp(registry, Unset(@"C:\Apps\Old\Old.exe"), app);

        var change = service.Show(new[] { app.KeyName });

        Assert.True(change.Succeeded);
        Assert.Equal(1, registry.BackupReads);
        Assert.Equal((app.KeyName, (bool?)true), Assert.Single(registry.Writes));
        Assert.Empty(service.Pending);

        Assert.Empty(service.Undo(change));
        Assert.Equal((app.KeyName, (bool?)null), registry.Writes[^1]);
        Assert.Equal(app.KeyName, Assert.Single(service.Pending).KeyName);
    }

    [Fact]
    public void KeepHiddenWritesNothingAndIsRemembered()
    {
        var registry = new FakeNotifyIconRegistry();
        var app = Unset(@"C:\Apps\Chat\Chat.exe", product: "Chat");
        var service = WithNewApp(registry, Unset(@"C:\Apps\Old\Old.exe"), app);

        var change = service.KeepHidden(new[] { app.KeyName });

        Assert.Empty(registry.Writes);
        Assert.Equal(0, registry.BackupReads);
        Assert.Empty(service.Pending);
        Assert.Equal("Chat", Assert.Single(service.State.Declined).DisplayName);

        service.Undo(change);
        Assert.Empty(service.State.Declined);
        Assert.Single(service.Pending);
    }

    [Fact]
    public void ShowingAnAppForgetsAnEarlierKeepHidden()
    {
        var registry = new FakeNotifyIconRegistry();
        var app = Unset(@"C:\Apps\Chat\Chat.exe", product: "Chat");
        var service = WithNewApp(registry, Unset(@"C:\Apps\Old\Old.exe"), app);
        service.KeepHidden(new[] { app.KeyName });

        var row = service.ListApps(@"C:\Windows").Single(r => r.KeyNames.Contains(app.KeyName));
        service.SetVisible(row, visible: true);

        Assert.Empty(service.State.Declined);
        Assert.Equal((app.KeyName, (bool?)true), registry.Writes[^1]);
    }

    [Fact]
    public void HidingAShownAppWritesZeroAndStopsQuestionsAboutIt()
    {
        var shown = Enabled(@"C:\Apps\Chat\Chat.exe", product: "Chat");
        var registry = new FakeNotifyIconRegistry(shown);
        var service = Create(registry);

        service.SetVisible(service.ListApps(@"C:\Windows").Single(), visible: false);

        Assert.Equal((shown.KeyName, (bool?)false), Assert.Single(registry.Writes));
        Assert.True(service.State.IsDeclined(AppIdentity.For(shown)));
    }

    [Fact]
    public void TheListFoldsVersionsAndLeavesOutDeletedOnes()
    {
        var registry = new FakeNotifyIconRegistry(
            Unset(@"C:\Apps\Flow\app-1.0.0\Flow.exe", product: "Flow", exists: false),
            Enabled(@"C:\Apps\Flow\app-1.1.0\Flow.exe", product: "Flow"),
            Unset(@"C:\Apps\Flow\app-1.2.0\Flow.exe", product: "Flow"),
            Unset(@"C:\Windows\explorer.exe", tooltip: "Safely Remove Hardware", publisher: "Microsoft Windows"));
        var service = Create(registry);

        var rows = service.ListApps(@"C:\Windows");

        Assert.Equal(2, rows.Count);
        var flow = rows.Single(r => r.DisplayName == "Flow");
        Assert.Equal(2, flow.KeyNames.Count);
        Assert.True(flow.IsShown);
        Assert.True(rows.Single(r => r.DisplayName == "Safely Remove Hardware").IsWindowsComponent);
    }
}
