using System.Windows;
using System.Windows.Controls;
using AlexLV.WindowsUi;
using TrayKeeper.Discovery;

namespace TrayKeeper.Ui;

public enum TrayAppsFilter
{
    All,
    New,
    Shown,
    Hidden,
}

/// <summary>
/// Every tray app on this PC, grouped as New (waiting for an answer), In the tray and Hidden.
/// The same choice Windows offers in Settings › Personalization › Taskbar › Other system tray
/// icons, with new apps marked. Every change applies at once, after a backup.
/// </summary>
public partial class TrayAppsWindow : ThemedWindow
{
    private readonly TrayAppService _service;
    private IReadOnlyList<TrayAppRow> _rows = Array.Empty<TrayAppRow>();
    private TrayAppsFilter _filter;
    private bool _loading;

    public TrayAppsWindow(TrayAppService service, TrayAppsFilter filter)
    {
        InitializeComponent();
        _service = service;
        Title = "Tray apps";
        TitleVersion = $"v{Changelog.MarketingVersion}";
        _filter = filter;
        Reload();
        Loaded += (_, _) => SearchBox.Focus();
    }

    /// <summary>Raised after the window changes an app, so the tray icon's badge updates.</summary>
    public event Action? Changed;

    public void ShowFilter(TrayAppsFilter filter)
    {
        _filter = filter;
        Reload();
    }

    /// <summary>Reads the registry again and redraws the list.</summary>
    public void Reload()
    {
        try
        {
            _rows = _service.ListApps();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _rows = Array.Empty<TrayAppRow>();
            SetStatus($"Could not read the tray settings: {ex.Message}", "Danger");
        }

        _loading = true;
        FilterAll.Content = $"All {_rows.Count}";
        FilterNew.Content = $"New {_rows.Count(r => r.IsPending)}";
        FilterShown.Content = $"In tray {_rows.Count(r => r.IsShown && !r.IsPending)}";
        FilterHidden.Content = $"Hidden {_rows.Count(r => !r.IsShown && !r.IsPending)}";
        (_filter switch
        {
            TrayAppsFilter.New => FilterNew,
            TrayAppsFilter.Shown => FilterShown,
            TrayAppsFilter.Hidden => FilterHidden,
            _ => FilterAll,
        }).IsChecked = true;
        _loading = false;
        Render();
    }

    private void Render()
    {
        ListPanel.Children.Clear();
        var query = SearchBox.Text.Trim();
        bool Matches(TrayAppRow r) => query.Length == 0
            || r.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || (r.Publisher?.Contains(query, StringComparison.CurrentCultureIgnoreCase) ?? false)
            || r.ExecutablePath.Contains(query, StringComparison.OrdinalIgnoreCase);

        var sections = new List<(TrayAppsFilter Kind, string Title, Func<TrayAppRow, bool> Test, string Empty)>
        {
            (TrayAppsFilter.New, "NEW · WAITING FOR YOUR ANSWER", r => r.IsPending, "No new apps. Tray Keeper tells you when one appears."),
            (TrayAppsFilter.Shown, "IN THE TRAY", r => r.IsShown && !r.IsPending, "No apps show their icon in the tray."),
            (TrayAppsFilter.Hidden, "HIDDEN", r => !r.IsShown && !r.IsPending, "No hidden apps."),
        };

        var first = true;
        foreach (var (kind, title, test, empty) in sections)
        {
            if (_filter != TrayAppsFilter.All && _filter != kind) continue;
            var rows = _rows.Where(test).Where(Matches).ToList();
            // In All, an empty New section is noise.
            if (_filter == TrayAppsFilter.All && kind == TrayAppsFilter.New && rows.Count == 0) continue;

            var header = new TextBlock { Text = $"{title}  ({rows.Count})", Margin = new Thickness(0, first ? 0 : 18, 0, 8) };
            header.SetResourceReference(StyleProperty, "SectionHeader");
            ListPanel.Children.Add(header);
            first = false;

            var card = new Border();
            card.SetResourceReference(StyleProperty, "Card");
            var list = new StackPanel();
            if (rows.Count == 0)
            {
                var none = new TextBlock { Text = query.Length > 0 ? "No apps match your search." : empty, Margin = new Thickness(16, 16, 16, 16), HorizontalAlignment = HorizontalAlignment.Center };
                none.SetResourceReference(StyleProperty, "MutedText");
                list.Children.Add(none);
            }

            for (var i = 0; i < rows.Count; i++) list.Children.Add(BuildRow(rows[i], i == 0));
            card.Child = list;
            ListPanel.Children.Add(card);
        }
    }

    private Border BuildRow(TrayAppRow row, bool first)
    {
        var border = new Border();
        border.SetResourceReference(StyleProperty, first ? "FirstCardRow" : "CardRow");
        if (row.IsPending) border.SetResourceReference(Border.BackgroundProperty, "Selection");
        border.Padding = new Thickness(14, 10, 14, 10);

        var dock = new DockPanel();
        if (row.IsPending)
        {
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            var show = new Button { Content = "Show in tray" };
            show.SetResourceReference(StyleProperty, "PrimaryButton");
            show.Click += (_, _) => Apply(row, () => _service.Show(row.KeyNames), $"{row.DisplayName} is now in the tray.");
            var keep = new Button { Content = "Keep hidden", Margin = new Thickness(8, 0, 0, 0) };
            keep.Click += (_, _) => Apply(row, () => _service.KeepHidden(row.KeyNames), $"{row.DisplayName} stays hidden. Tray Keeper won't ask again.");
            actions.Children.Add(show);
            actions.Children.Add(keep);
            DockPanel.SetDock(actions, Dock.Right);
            dock.Children.Add(actions);
        }
        else
        {
            var toggle = new CheckBox { IsChecked = row.IsShown, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            toggle.SetResourceReference(StyleProperty, "ToggleSwitch");
            toggle.ToolTip = row.IsShown ? "In the tray" : "In the hidden icons menu";
            System.Windows.Automation.AutomationProperties.SetName(toggle, $"Show {row.DisplayName} in the tray");
            toggle.Click += (_, _) =>
            {
                var visible = toggle.IsChecked == true;
                Apply(row, () => _service.SetVisible(row, visible),
                    visible ? $"{row.DisplayName} is now in the tray." : $"{row.DisplayName} is now in the hidden icons menu.");
            };
            DockPanel.SetDock(toggle, Dock.Right);
            dock.Children.Add(toggle);
        }

        var icon = TrayAppVisuals.Icon(_service, row.IconKey, row.ExecutablePath, row.DisplayName, 28);
        icon.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(icon, Dock.Left);
        dock.Children.Add(icon);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var name = new WrapPanel();
        name.Children.Add(new TextBlock { Text = row.DisplayName, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        if (row.IsPending) name.Children.Add(TrayAppVisuals.Pill("New", solid: true));
        if (row.IsDeclined && !row.IsShown) name.Children.Add(TrayAppVisuals.Pill("You kept it hidden"));
        if (row.IsWindowsComponent) name.Children.Add(TrayAppVisuals.Pill("Windows"));
        text.Children.Add(name);

        var path = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(row.Publisher) ? row.ExecutablePath : $"{row.Publisher}  ·  {row.ExecutablePath}",
            Margin = new Thickness(0, 2, 0, 0),
            ToolTip = row.ExecutablePath,
        };
        path.SetResourceReference(StyleProperty, "MutedText");
        path.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        path.FontSize = 12;
        text.Children.Add(path);
        dock.Children.Add(text);

        border.Child = dock;
        return border;
    }

    private void Apply(TrayAppRow row, Func<TrayAppChange> change, string success)
    {
        TrayAppChange result;
        try
        {
            result = change();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            result = new TrayAppChange { Errors = new[] { ex.Message } };
        }

        Changed?.Invoke();
        Reload();
        if (result.Succeeded)
        {
            SetStatus(result.Writes.Count > 0 ? $"{success} Backup saved at {DateTime.Now:HH:mm}." : success, "Ok");
        }
        else
        {
            SetStatus($"{row.DisplayName} was not changed.", "Danger");
            MessageDialog.Show(string.Join("\n", result.Errors), MessageKind.Error, owner: this);
        }
    }

    private void SetStatus(string text, string brush)
    {
        StatusText.Text = text;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, brush);
    }

    private void Filter_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _filter = sender == FilterNew ? TrayAppsFilter.New
            : sender == FilterShown ? TrayAppsFilter.Shown
            : sender == FilterHidden ? TrayAppsFilter.Hidden
            : TrayAppsFilter.All;
        Render();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_loading && IsLoaded) Render();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
