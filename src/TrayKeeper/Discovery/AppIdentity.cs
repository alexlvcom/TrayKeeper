using TrayKeeper.Matching;
using TrayKeeper.Model;

namespace TrayKeeper.Discovery;

/// <summary>
/// A version-independent key for "the same app", so an answer given for one version still applies
/// after the app updates into a new folder.
/// </summary>
public static class AppIdentity
{
    public static string For(NotifyIconEntry entry) => For(entry.ResolvedExecutablePath);

    public static string For(string executablePath)
    {
        var file = PathUtilities.GetFileNameSafe(executablePath).ToLowerInvariant();
        var family = PathNormalizer.TryGetPackageFamilyName(executablePath);
        if (family is not null) return $"pkg:{family}|{file}";

        var directory = PathNormalizer.NormalizeDirectory(PathUtilities.GetDirectoryNameSafe(executablePath));
        return $"dir:{directory}|{file}";
    }

    /// <summary>
    /// The name people know the app by. Windows' own executables report the operating system as
    /// their product, so for those the tooltip or file description reads better.
    /// </summary>
    public static string DisplayName(NotifyIconEntry entry)
    {
        var product = entry.File.ProductName?.Trim();
        if (!string.IsNullOrEmpty(product) && !IsOperatingSystemProduct(product)) return product;
        if (!string.IsNullOrWhiteSpace(entry.InitialTooltip)) return FirstLine(entry.InitialTooltip);
        if (!string.IsNullOrWhiteSpace(entry.File.FileDescription)) return entry.File.FileDescription.Trim();
        var name = Path.GetFileNameWithoutExtension(entry.FileName);
        return string.IsNullOrEmpty(name) ? entry.KeyName : name;
    }

    /// <summary>The publisher to show: what Explorer recorded, otherwise the file's company.</summary>
    public static string? Publisher(NotifyIconEntry entry) =>
        !string.IsNullOrWhiteSpace(entry.Publisher) ? entry.Publisher.Trim()
        : !string.IsNullOrWhiteSpace(entry.File.CompanyName) ? entry.File.CompanyName.Trim()
        : null;

    /// <summary>Icons that belong to Windows itself (Explorer, Security, volume, network).</summary>
    public static bool IsWindowsComponent(NotifyIconEntry entry, string? windowsDirectory)
    {
        if (string.Equals(entry.Publisher?.Trim(), "Microsoft Windows", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.IsNullOrWhiteSpace(windowsDirectory)) return false;
        var root = windowsDirectory.TrimEnd('\\') + "\\";
        return entry.ResolvedExecutablePath.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsOperatingSystemProduct(string product) =>
        product.Contains("Windows", StringComparison.OrdinalIgnoreCase)
        && product.Contains("Operating System", StringComparison.OrdinalIgnoreCase);

    private static string FirstLine(string text)
    {
        var line = text.Trim();
        var end = line.IndexOfAny(new[] { '\r', '\n' });
        return end > 0 ? line[..end].Trim() : line;
    }
}
