using System.Drawing;

namespace TrayKeeper.Ui;

/// <summary>
/// Loads the application icon from the executable itself, so the tray icon and the window icon
/// always match the icon compiled into the binary. Falls back to a drawn placeholder if the
/// embedded icon cannot be extracted.
/// </summary>
public static class AppIcon
{
    public static Icon Load()
    {
        try
        {
            // Environment.ProcessPath is the only reliable source here: Assembly.Location is
            // empty in a single-file publish.
            var path = Environment.ProcessPath;

            if (!string.IsNullOrEmpty(path))
            {
                var extracted = Icon.ExtractAssociatedIcon(path);
                if (extracted is not null) return extracted;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // Fall through to the drawn placeholder.
        }

        return CreatePlaceholder();
    }

    /// <summary>
    /// The app icon with a blue dot at the top right: new tray apps are waiting for an answer.
    /// The returned icon owns its handle, so disposing it is enough.
    /// </summary>
    public static Icon WithBadge(Icon icon)
    {
        using var source = icon.ToBitmap();
        using var bitmap = new Bitmap(source, 32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var ring = new SolidBrush(Color.White);
            using var dot = new SolidBrush(Color.FromArgb(0x00, 0x67, 0xB8));
            graphics.FillEllipse(ring, 17, 0, 15, 15);
            graphics.FillEllipse(dot, 19, 2, 11, 11);
        }

        var handle = bitmap.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    private static Icon CreatePlaceholder()
    {
        using var bitmap = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);

            using var background = new SolidBrush(Color.FromArgb(0, 120, 212));
            graphics.FillEllipse(background, 1, 1, 30, 30);

            using var pen = new Pen(Color.White, 3f);
            graphics.DrawLine(pen, 9, 17, 14, 22);
            graphics.DrawLine(pen, 14, 22, 23, 11);
        }

        return Icon.FromHandle(bitmap.GetHicon());
    }
}
