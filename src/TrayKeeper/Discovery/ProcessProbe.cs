using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace TrayKeeper.Discovery;

/// <summary>Whether an executable currently runs, matched by full path where Windows allows reading it.</summary>
public static class ProcessProbe
{
    public static bool IsRunning(string executablePath)
    {
        var name = Path.GetFileNameWithoutExtension(executablePath);
        if (string.IsNullOrEmpty(name)) return false;

        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(name);
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        try
        {
            var wanted = LongPath(executablePath);
            foreach (var process in processes)
            {
                var path = TryGetPath(process.Id);
                // A process whose path cannot be read (elevated, protected) still counts by name.
                // A process started through an 8.3 short path reports that path, so both are expanded.
                if (path is null || string.Equals(LongPath(path), wanted, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    private static string? TryGetPath(int processId)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new StringBuilder(1024);
            var size = buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString(0, size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>Expands 8.3 segments such as <c>PROGRA~1</c>; returns the input when Windows cannot.</summary>
    internal static string LongPath(string path)
    {
        var buffer = new StringBuilder(1024);
        var length = GetLongPathName(path, buffer, buffer.Capacity);
        return length > 0 && length < buffer.Capacity ? buffer.ToString(0, length) : path;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int GetLongPathName(string shortPath, StringBuilder longPath, int bufferLength);

    private const int ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
