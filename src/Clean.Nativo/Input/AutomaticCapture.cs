using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Clean.Desktop.Input;

internal sealed record AutomaticCaptureSettings(bool Enabled = false, string ProcessName = "");

internal sealed class AutomaticCapture
{
    private const int EnterDelayMs = 130;
    private const int ReturnDelayMs = 45; // na janela que já foi capturada, só falta o menu fechar
    private const int ExitDelayMs = 65;
    private nint observedWindow;
    private bool matchingProcess;
    private bool candidate;
    private bool active;
    private bool captured;
    private long candidateSince;
    private const long NoMotion = long.MinValue / 2;
    private long lastMotion = NoMotion; // escrito também pela thread de entrada
    private System.Drawing.Point? lastPosition;
    private int looseMotionSamples;

    public void Reset()
    {
        observedWindow = 0;
        matchingProcess = false;
        ResetSignals();
    }

    public nint Target(string name)
    {
        if (string.IsNullOrEmpty(name))
            return 0;
        nint window = RawInput.GetForegroundWindow();
        if (window != observedWindow)
        {
            observedWindow = window;
            matchingProcess = ProcessMatches(window, name);
            ResetSignals();
        }
        return matchingProcess ? window : 0;
    }

    public void RelativeMotion(long now) => Volatile.Write(ref lastMotion, now);

    public bool Sample(nint window, long now)
    {
        if (window == 0)
            return false;

        var cursor = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref cursor))
            return Observe(false, false, false, now);

        bool hidden = cursor.Flags == 0;
        var position = new System.Drawing.Point(cursor.X, cursor.Y);
        bool confined = GetClipCursor(out var clip) && clip.Right - clip.Left <= 48 && clip.Bottom - clip.Top <= 48;
        var screen = Screen.FromHandle(window).Bounds;
        bool centered = NearCenter(position, screen.Left + screen.Width / 2, screen.Top + screen.Height / 2);
        if (GetClientRect(window, out var client))
        {
            var center = new NativePoint { X = client.Right / 2, Y = client.Bottom / 2 };
            if (ClientToScreen(window, ref center))
                centered |= NearCenter(position, center.X, center.Y);
        }
        bool moved = lastPosition is { } previous && previous != position;
        lastPosition = position;
        return Observe(hidden, centered || confined, moved, now);
    }

    internal bool Observe(bool hidden, bool centeredOrConfined, bool pointerMoved, long now)
    {
        if (!hidden || centeredOrConfined)
            looseMotionSamples = 0;
        else if (pointerMoved)
            looseMotionSamples = Math.Min(looseMotionSamples + 1, 2);

        bool recentMotion = now - Volatile.Read(ref lastMotion) <= 650;
        bool wantsCapture = hidden && (centeredOrConfined ||
            (looseMotionSamples < 2 && (active || (recentMotion && !pointerMoved))));
        if (wantsCapture != candidate)
        {
            candidate = wantsCapture;
            candidateSince = now;
        }
        if (candidate != active && now - candidateSince >= (!candidate ? ExitDelayMs : captured ? ReturnDelayMs : EnterDelayMs))
            active = candidate;
        captured |= active;
        return active;
    }

    private void ResetSignals()
    {
        candidate = active = captured = false;
        candidateSince = 0;
        Volatile.Write(ref lastMotion, NoMotion);
        lastPosition = null;
        looseMotionSamples = 0;
    }

    private static bool ProcessMatches(nint window, string name)
    {
        if (window == 0 || RawInput.GetWindowThreadProcessId(window, out uint pid) == 0 || pid == Environment.ProcessId)
            return false;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return string.Equals(process.ProcessName, name, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public static object[] Applications()
    {
        var options = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id == Environment.ProcessId || process.MainWindowHandle == 0) continue;
                    string title = process.MainWindowTitle.Trim();
                    if (title.Length != 0) options.TryAdd(process.ProcessName, title);
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        return options.OrderBy(pair => pair.Value, StringComparer.CurrentCultureIgnoreCase)
            .Select(pair => (object)new { processName = pair.Key, title = pair.Value }).ToArray();
    }

    private static bool NearCenter(System.Drawing.Point position, int x, int y) =>
        Math.Abs(position.X - x) <= 14 && Math.Abs(position.Y - y) <= 14;

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo { public int Size, Flags; public nint Cursor; public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Area { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CursorInfo cursor);
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint window, out Area area);
    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint window, ref NativePoint point);
    [DllImport("user32.dll")]
    private static extern bool GetClipCursor(out Area area);
}
