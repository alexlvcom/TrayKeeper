using Microsoft.Win32;
using TrayKeeper.Logging;
using TrayKeeper.Services;
using Xunit;

/// <summary>
/// Runs against a scratch HKCU key and temp folder, never the real Run key or Startup folder.
/// </summary>
public sealed class StartupManagerTests : IDisposable
{
    private const string ScratchRoot = @"Software\TrayKeeper.Tests";
    private readonly string _runKey = $@"{ScratchRoot}\Run-{Guid.NewGuid():N}";
    private readonly string _folder = Directory.CreateTempSubdirectory("traykeeper-startup-").FullName;

    private StartupManager Create() => new(NullLog.Instance, _runKey, _folder);

    [Fact]
    public void ShortcutFromOlderSetupCountsAsEnabled()
    {
        File.WriteAllText(Path.Combine(_folder, "Tray Keeper.lnk"), "");

        Assert.True(Create().IsEnabled);
    }

    [Fact]
    public void TurningOffRemovesRunValueAndShortcuts()
    {
        var manager = Create();
        Assert.True(manager.TrySetEnabled(true));
        foreach (var name in StartupManager.LegacyShortcutNames)
            File.WriteAllText(Path.Combine(_folder, name), "");

        Assert.True(manager.TrySetEnabled(false));

        Assert.False(manager.IsEnabled);
        Assert.Empty(Directory.GetFiles(_folder));
        using var key = Registry.CurrentUser.OpenSubKey(_runKey);
        Assert.Null(key?.GetValue(StartupManager.ValueName));
    }

    [Fact]
    public void TurningOnReplacesShortcutWithRunValue()
    {
        File.WriteAllText(Path.Combine(_folder, "Tray Keeper.lnk"), "");
        var manager = Create();

        Assert.True(manager.TrySetEnabled(true));

        Assert.True(manager.IsEnabled);
        Assert.Empty(Directory.GetFiles(_folder));
        using var key = Registry.CurrentUser.OpenSubKey(_runKey);
        Assert.Equal($"\"{Environment.ProcessPath}\"", key?.GetValue(StartupManager.ValueName));
    }

    [Fact]
    public void NothingRegisteredIsDisabled() => Assert.False(Create().IsEnabled);

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(ScratchRoot, throwOnMissingSubKey: false);
        Directory.Delete(_folder, recursive: true);
    }
}
