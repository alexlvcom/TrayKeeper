using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms.Integration;
using System.Windows.Interop;
using System.Windows.Threading;
using AlexLV.WindowsUi;
using TrayKeeper.Discovery;

namespace TrayKeeper.Ui;

/// <summary>
/// Asks about new apps whose tray icon Windows hid: Show in tray or Keep hidden. It appears above
/// the clock without taking focus and stays until answered; the X means "not now" and leaves the
/// apps under New in Tray apps. After an answer it confirms with Undo, then closes by itself.
/// </summary>
public partial class NewAppNotice : ThemedWindow
{
    private static readonly TimeSpan ConfirmationTime = TimeSpan.FromSeconds(7);

    private readonly TrayAppService _service;
    private readonly List<PendingApp> _apps = new();
    private readonly Dictionary<string, CheckBox> _choices = new(StringComparer.Ordinal);
    private DispatcherTimer? _closeTimer;
    private bool _answered;

    public NewAppNotice(TrayAppService service)
    {
        InitializeComponent();
        _service = service;
        Title = "New tray apps";
        AppLogo.Source = ThemeManager.WindowIcon;
        SizeChanged += (_, _) => PlaceAboveClock();
    }

    /// <summary>Raised after every answer or undo, so the tray icon and Tray apps window update.</summary>
    public event Action? Changed;

    /// <summary>The apps currently waiting for an answer in this notice.</summary>
    public IReadOnlyList<PendingApp> Apps => _apps;

    /// <summary>Shows the notice, adding to the apps it already asks about.</summary>
    public void Ask(IReadOnlyList<PendingApp> apps)
    {
        if (_answered) _apps.Clear();
        foreach (var app in apps.Where(a => _apps.All(x => x.KeyName != a.KeyName))) _apps.Add(app);
        _answered = false;
        _closeTimer?.Stop();
        CloseButton.ToolTip = "Not now";
        Body.Content = _apps.Count == 1 ? BuildSingle(_apps[0]) : BuildGroup(_apps);

        if (!IsVisible)
        {
            ElementHost.EnableModelessKeyboardInterop(this);
            Show();
        }

        PlaceAboveClock();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ThemeManager.RoundCorners(new WindowInteropHelper(this).Handle);
    }

    private void PlaceAboveClock()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - ActualWidth - 12;
        Top = area.Bottom - ActualHeight - 12;
    }

    private UIElement BuildSingle(PendingApp app)
    {
        var panel = new StackPanel();
        var row = new DockPanel { Margin = new Thickness(16, 10, 16, 2) };
        var icon = TrayAppVisuals.Icon(_service, app.KeyName, app.ExecutablePath, app.DisplayName, 40);
        icon.Margin = new Thickness(0, 2, 14, 0);
        icon.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);

        var text = new StackPanel();
        text.Children.Add(Strong($"{app.DisplayName}'s tray icon is hidden"));
        text.Children.Add(Muted("Windows put this new app's icon in the hidden icons menu (^). Show it in the tray next to the clock?", 13, 4));
        var meta = string.Join("  ·  ", new[] { app.Publisher, $"First seen {app.FirstSeenUtc.ToLocalTime():HH:mm}" }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        text.Children.Add(Muted(meta, 12, 6));
        row.Children.Add(text);
        panel.Children.Add(row);

        panel.Children.Add(Actions(
            ("Show in tray", true, () => Answer(show: new[] { app.KeyName }, keep: Array.Empty<string>())),
            ("Keep hidden", false, () => Answer(show: Array.Empty<string>(), keep: new[] { app.KeyName }))));
        return panel;
    }

    private UIElement BuildGroup(IReadOnlyList<PendingApp> apps)
    {
        _choices.Clear();
        var panel = new StackPanel();
        var head = new StackPanel { Margin = new Thickness(16, 10, 16, 0) };
        head.Children.Add(Strong($"{apps.Count} new apps have hidden tray icons"));
        head.Children.Add(Muted("Windows put their icons in the hidden icons menu (^). Choose which ones to show in the tray next to the clock.", 13, 4));
        panel.Children.Add(head);

        var list = new StackPanel();
        Button? showButton = null;
        for (var i = 0; i < apps.Count; i++)
        {
            var app = apps[i];
            var line = new Border();
            line.SetResourceReference(StyleProperty, i == 0 ? "FirstCardRow" : "CardRow");
            line.Padding = new Thickness(10, 6, 10, 6);
            line.MinHeight = 0;
            var dock = new DockPanel();
            var toggle = new CheckBox { IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
            toggle.SetResourceReference(StyleProperty, "ToggleSwitch");
            AutomationName(toggle, $"Show {app.DisplayName} in the tray");
            toggle.Checked += (_, _) => UpdateShowButton(showButton);
            toggle.Unchecked += (_, _) => UpdateShowButton(showButton);
            _choices[app.KeyName] = toggle;
            DockPanel.SetDock(toggle, Dock.Right);
            dock.Children.Add(toggle);
            var icon = TrayAppVisuals.Icon(_service, app.KeyName, app.ExecutablePath, app.DisplayName, 28);
            icon.Margin = new Thickness(0, 0, 10, 0);
            DockPanel.SetDock(icon, Dock.Left);
            dock.Children.Add(icon);
            var who = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            who.Children.Add(new TextBlock { Text = app.DisplayName, TextTrimming = TextTrimming.CharacterEllipsis });
            if (!string.IsNullOrWhiteSpace(app.Publisher)) who.Children.Add(Muted(app.Publisher, 12, 0));
            dock.Children.Add(who);
            line.Child = dock;
            line.MouseLeftButtonUp += (_, e) =>
            {
                if (e.OriginalSource is DependencyObject source && IsInside(source, toggle)) return;
                toggle.IsChecked = toggle.IsChecked != true;
            };
            line.Background = System.Windows.Media.Brushes.Transparent;
            list.Children.Add(line);
        }

        var card = new Border { Margin = new Thickness(12, 10, 12, 0), Child = list };
        card.SetResourceReference(StyleProperty, "Card");
        panel.Children.Add(new ScrollViewer
        {
            Content = card,
            MaxHeight = 260,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Focusable = false,
        });

        var actions = Actions(
            ("", true, () => Answer(
                show: _choices.Where(c => c.Value.IsChecked == true).Select(c => c.Key).ToList(),
                keep: _choices.Where(c => c.Value.IsChecked != true).Select(c => c.Key).ToList())),
            ("Keep all hidden", false, () => Answer(show: Array.Empty<string>(), keep: apps.Select(a => a.KeyName).ToList())));
        showButton = (Button)((Grid)actions).Children[0];
        UpdateShowButton(showButton);
        panel.Children.Add(actions);
        return panel;
    }

    private void UpdateShowButton(Button? button)
    {
        if (button is null) return;
        var count = _choices.Values.Count(c => c.IsChecked == true);
        button.Content = count == 0 ? "Show in tray" : $"Show {count} in tray";
        button.IsEnabled = count > 0;
    }

    private void Answer(IReadOnlyList<string> show, IReadOnlyList<string> keep)
    {
        var names = _apps.ToDictionary(a => a.KeyName, a => a.DisplayName, StringComparer.Ordinal);
        var changes = new List<TrayAppChange>();
        if (show.Count > 0) changes.Add(_service.Show(show));
        if (keep.Count > 0) changes.Add(_service.KeepHidden(keep));
        // Answered before Changed runs, so Prune leaves the confirmation alone.
        _answered = true;
        Changed?.Invoke();

        var errors = changes.SelectMany(c => c.Errors).ToList();
        if (errors.Count > 0)
        {
            ShowResult("Tray Keeper could not change every icon", string.Join("\n", errors), null, failed: true);
            return;
        }

        string title, detail;
        if (keep.Count == 0)
        {
            title = show.Count == 1 ? $"{names[show[0]]} is now in the tray" : $"{show.Count} apps are now in the tray";
            detail = "You can drag the icon to reorder it, like any tray icon.";
        }
        else if (show.Count == 0)
        {
            title = keep.Count == 1 ? $"{names[keep[0]]} stays hidden" : $"{keep.Count} apps stay hidden";
            detail = "Tray Keeper won't ask again. You can change this in Tray apps.";
        }
        else
        {
            title = $"{show.Count} shown in the tray, {keep.Count} kept hidden";
            detail = "Tray Keeper won't ask again about the hidden ones.";
        }

        ShowResult(title, detail, changes, failed: false);
    }

    private void ShowResult(string title, string detail, IReadOnlyList<TrayAppChange>? changes, bool failed)
    {
        _answered = true;
        CloseButton.ToolTip = "Close";
        var row = new DockPanel { Margin = new Thickness(16, 8, 12, 14) };
        var glyph = new TextBlock { Text = failed ? "" : "", FontSize = 22, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Top };
        glyph.SetResourceReference(StyleProperty, "Glyph");
        glyph.FontSize = 22;
        glyph.SetResourceReference(TextBlock.ForegroundProperty, failed ? "Danger" : "Ok");
        DockPanel.SetDock(glyph, Dock.Left);
        row.Children.Add(glyph);

        if (changes is not null)
        {
            var undo = new Button { Content = "Undo", MinWidth = 64, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            undo.Click += (_, _) =>
            {
                var errors = changes.Reverse().SelectMany(c => _service.Undo(c)).ToList();
                Changed?.Invoke();
                if (errors.Count > 0)
                {
                    ShowResult("Undo did not finish", string.Join("\n", errors), null, failed: true);
                    return;
                }

                // Ask again about the same apps, as if the answer had never been given.
                var restored = _service.Pending.Where(p => _apps.Any(a => a.KeyName == p.KeyName)).ToList();
                _apps.Clear();
                _apps.AddRange(restored);
                _answered = false;
                if (_apps.Count == 0)
                {
                    Close();
                    return;
                }

                Ask(Array.Empty<PendingApp>());
            };
            DockPanel.SetDock(undo, Dock.Right);
            row.Children.Add(undo);
        }

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Strong(title, 14));
        text.Children.Add(Muted(detail, 12.5, 2));
        row.Children.Add(text);
        Body.Content = row;

        _closeTimer?.Stop();
        _closeTimer = new DispatcherTimer { Interval = failed ? TimeSpan.FromSeconds(20) : ConfirmationTime };
        _closeTimer.Tick += (_, _) =>
        {
            _closeTimer?.Stop();
            if (!IsMouseOver) Close();
            else _closeTimer?.Start();
        };
        _closeTimer.Start();
    }

    /// <summary>
    /// Drops apps answered elsewhere (Tray apps, Windows Settings) from an open question, and
    /// closes the notice when none are left.
    /// </summary>
    public void Prune()
    {
        if (_answered) return;
        var before = _apps.Count;
        _apps.RemoveAll(a => !_service.Pending.Any(p => p.KeyName == a.KeyName));
        if (_apps.Count == before) return;
        if (_apps.Count == 0)
        {
            Close();
            return;
        }

        Ask(Array.Empty<PendingApp>());
    }

    private void NotNow_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        _closeTimer?.Stop();
        base.OnClosed(e);
    }

    private static UIElement Actions(params (string Label, bool Primary, Action Click)[] buttons)
    {
        var grid = new Grid { Margin = new Thickness(16, 14, 16, 16) };
        for (var i = 0; i < buttons.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var (label, primary, click) = buttons[i];
            var button = new Button { Content = label, Margin = new Thickness(i == 0 ? 0 : 4, 0, i == buttons.Length - 1 ? 0 : 4, 0) };
            if (primary) button.SetResourceReference(StyleProperty, "PrimaryButton");
            button.Click += (_, _) => click();
            Grid.SetColumn(button, i);
            grid.Children.Add(button);
        }

        return grid;
    }

    private static TextBlock Strong(string text, double size = 15)
    {
        var block = new TextBlock { Text = text, FontSize = size };
        block.SetResourceReference(StyleProperty, "StrongText");
        return block;
    }

    private static TextBlock Muted(string text, double size, double top)
    {
        var block = new TextBlock { Text = text, Margin = new Thickness(0, top, 0, 0) };
        block.SetResourceReference(StyleProperty, "MutedText");
        block.FontSize = size;
        return block;
    }

    private static void AutomationName(DependencyObject element, string name) =>
        System.Windows.Automation.AutomationProperties.SetName(element, name);

    private static bool IsInside(DependencyObject node, DependencyObject ancestor)
    {
        for (var current = node; current is not null; current = System.Windows.Media.VisualTreeHelper.GetParent(current))
        {
            if (current == ancestor) return true;
        }

        return false;
    }

    /// <summary>
    /// False while Windows would hold back notifications: a full-screen game or video, a
    /// presentation, Focus, or a locked screen. The notice then waits for a later scan.
    /// </summary>
    public static bool WindowsAcceptsNotifications()
    {
        try
        {
            return SHQueryUserNotificationState(out var state) != 0 || state == QunsAcceptsNotifications;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return true;
        }
    }

    private const int QunsAcceptsNotifications = 5;

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);
}
