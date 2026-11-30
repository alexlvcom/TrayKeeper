using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AlexLV.WindowsUi;
using TrayKeeper.Discovery;

namespace TrayKeeper.Ui;

/// <summary>Shared pieces of the new-app notice and the Tray apps window.</summary>
internal static class TrayAppVisuals
{
    /// <summary>
    /// The app's tray icon as Explorer last drew it, else the executable's own icon, else a
    /// lettered tile, so every row has a recognisable picture.
    /// </summary>
    public static FrameworkElement Icon(TrayAppService service, string iconKey, string executablePath, string name, double size)
    {
        var source = FromSnapshot(service.IconSnapshot(iconKey)) ?? FromExecutable(executablePath);
        if (source is not null)
        {
            var image = new Image { Source = source, Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            return image;
        }

        var tile = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 4.5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = Initials(name),
                FontWeight = FontWeights.SemiBold,
                FontSize = size * 0.38,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        tile.SetResourceReference(Border.BackgroundProperty, "Accent");
        ((TextBlock)tile.Child).SetResourceReference(TextBlock.ForegroundProperty, "OnAccent");
        return tile;
    }

    /// <summary>A small rounded label, for example "New" or "Windows".</summary>
    public static Border Pill(string text, bool solid = false)
    {
        var label = new TextBlock { Text = text, FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        var pill = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(8, 1, 8, 2),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label,
        };
        if (solid)
        {
            pill.SetResourceReference(Border.BackgroundProperty, "Accent");
            label.SetResourceReference(TextBlock.ForegroundProperty, "OnAccent");
        }
        else
        {
            pill.SetResourceReference(Border.BackgroundProperty, "Selection");
            label.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        }

        return pill;
    }

    private static ImageSource? FromSnapshot(byte[]? png)
    {
        if (png is not { Length: > 0 }) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(png);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or ArgumentException or InvalidOperationException
                                       or System.Runtime.InteropServices.COMException or FileFormatException)
        {
            return null;
        }
    }

    private static ImageSource? FromExecutable(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            return icon is null ? null : WinFormsHosting.ToImageSource(icon);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
                                       or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException)
        {
            return null;
        }
    }

    private static string Initials(string name)
    {
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return "?";
        return words.Length == 1
            ? words[0][..Math.Min(2, words[0].Length)]
            : $"{char.ToUpperInvariant(words[0][0])}{char.ToUpperInvariant(words[1][0])}";
    }
}
