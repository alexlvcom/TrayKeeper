using System.Text.Json;
using AlexLV.WindowsUi;
using TrayKeeper.Logging;
using TrayKeeper.Services;

namespace TrayKeeper.Settings;

public sealed class AppSettings
{
    public const int DefaultAutoRefreshIntervalMinutes = 1;
    public const int MinAutoRefreshIntervalMinutes = 1;
    public const int MaxAutoRefreshIntervalMinutes = 24 * 60;

    /// <summary>Run one refresh automatically when TrayKeeper starts.</summary>
    public bool RunRefreshOnStartup { get; set; }

    /// <summary>Re-scan on a timer while TrayKeeper runs, so hidden icons return without a manual refresh.</summary>
    public bool AutoRefreshEnabled { get; set; } = true;

    /// <summary>Minutes between automatic refreshes. Read it through <see cref="AutoRefreshInterval"/>.</summary>
    public int AutoRefreshIntervalMinutes { get; set; } = DefaultAutoRefreshIntervalMinutes;

    /// <summary>Show a balloon tip after each refresh.</summary>
    public bool ShowBalloonNotifications { get; set; } = true;

    /// <summary>Leave entries alone when their executable is confirmed missing.</summary>
    public bool SkipMissingExecutables { get; set; } = true;

    /// <summary>New apps → ask when a newly installed app's tray icon is hidden.</summary>
    public bool AskAboutNewApps { get; set; } = true;

    /// <summary>New apps → never ask about icons that belong to Windows itself.</summary>
    public bool SkipWindowsComponents { get; set; } = true;

    /// <summary>New apps → ask only about apps still running after the settle time.</summary>
    public bool AskOnlyForRunningApps { get; set; } = true;

    /// <summary>Appearance → Theme. System follows the Windows app mode.</summary>
    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>How often Tray Keeper checks GitHub for releases.</summary>
    public UpdateCheckFrequency CheckFrequency { get; set; } = UpdateCheckFrequency.Daily;

    /// <summary>Last time an update check was performed in UTC.</summary>
    public DateTime? LastUpdateCheckUtc { get; set; }

    /// <summary>A release version the user chose to skip for background notifications.</summary>
    public string? SkippedUpdateVersion { get; set; }

    /// <summary>
    /// The interval the timer actually uses. settings.json is hand-editable, so the stored value is
    /// clamped — zero or a negative number would throw when assigned to a timer.
    /// </summary>
    public TimeSpan AutoRefreshInterval => TimeSpan.FromMinutes(Math.Clamp(
        AutoRefreshIntervalMinutes, MinAutoRefreshIntervalMinutes, MaxAutoRefreshIntervalMinutes));

    /// <summary>An independent copy for the Settings draft, so Cancel leaves the running settings untouched.</summary>
    public AppSettings Clone() => (AppSettings)MemberwiseClone();
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private readonly string _path;
    private readonly ILog _log;

    public SettingsStore(ILog log, string? path = null)
    {
        _log = log;
        _path = string.IsNullOrWhiteSpace(path) ? AppPaths.SettingsFile : path;
    }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(_path)) return new AppSettings();

            var json = File.ReadAllText(_path);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, Options) ?? new AppSettings();
            // settings.json is hand-editable; an unknown theme falls back to System.
            settings.Theme = ThemeManager.Normalize(settings.Theme);
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log.Warn($"Could not read settings; using defaults. {ex.Message}");
            return new AppSettings();
        }
    }

    /// <summary>Writes atomically. Returns false and sets <paramref name="error"/> when the write fails.</summary>
    public bool Save(AppSettings settings, out string? error)
    {
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, Options));
            File.Move(temp, _path, overwrite: true);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                      or ArgumentException or NotSupportedException)
        {
            _log.Warn($"Could not save settings. {ex.Message}");
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Best-effort save for background state such as the last update check time.</summary>
    public void Save(AppSettings settings) => Save(settings, out _);
}
