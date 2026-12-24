using System.Diagnostics;
using Clean.Desktop.Input;
using Clean.Desktop.Vision;

namespace Clean.Desktop;

internal sealed class NativeSession : IDisposable
{
    private static readonly (ushort Down, string Key)[] MouseButtons =
    [
        (0x0001, "MouseLeft"), (0x0004, "MouseRight"), (0x0010, "MouseMiddle"),
        (0x0040, "MouseBack"), (0x0100, "MouseForward")
    ];

    private readonly INativeMouseInjector mouseInjector;
    private readonly INativeKeyInjector keyInjector;
    private readonly NativeMacros macros = new();
    private readonly AimAssist? aim;
    private readonly HeldKeys held = new();
    private readonly PreciseTimer macroTimer;
    private nint target;
    private uint targetProcess;
    private uint targetThread;
    private volatile bool disposed;
    private volatile nint cachedForeground;

    public bool HasTarget => target != 0;
    public nint Target => target;
    public bool IsCapturing { get; private set; }

    public NativeSession(INativeMouseInjector mouseInjector, INativeKeyInjector keyInjector,
        Action<NativeSession, Exception> onFailure, NativeMacroSettings? macroSettings = null,
        AimAssist? aim = null)
    {
        this.mouseInjector = mouseInjector;
        this.keyInjector = keyInjector;
        this.aim = aim;
        macros.Settings = macroSettings ?? NativeMacroSettings.Default;
        macroTimer = new PreciseTimer(4.0, MacroTick, error => onFailure(this, error));
    }

    public void Arm(nint window)
    {
        uint thread = RawInput.GetWindowThreadProcessId(window, out uint process);
        if (thread == 0 || process == Environment.ProcessId)
            throw new InvalidOperationException("Coloque a janela que deseja controlar em primeiro plano.");

        target = window;
        targetProcess = process;
        targetThread = thread;
        UpdateFocus();
    }

    public void Disarm()
    {
        target = 0;
        UpdateFocus();
    }

    public void ToggleTarget()
    {
        if (HasTarget) Disarm();
        else Arm(RawInput.GetForegroundWindow());
    }

    public bool UpdateFocus()
    {
        nint foreground = RawInput.GetForegroundWindow();
        cachedForeground = foreground;
        held.Observe(foreground);
        bool hadTarget = HasTarget;
        if (hadTarget && (RawInput.GetWindowThreadProcessId(target, out uint process) != targetThread || process != targetProcess))
            target = 0;

        bool focused = HasTarget && foreground == target;
        bool capture = focused;
        if (capture == IsCapturing)
            return hadTarget != HasTarget;

        IsCapturing = capture;
        if (!capture)
        {
            macros.Clear();
            aim?.Reset();
        }
        return true;
    }

    public void Track(string code, bool down) => held.Track(RawInput.GetForegroundWindow(), code, down);

    public void Track(RawInput.Mouse packet)
    {
        if (packet.ButtonFlags == 0)
            return;
        foreach (var (down, key) in MouseButtons)
        {
            if ((packet.ButtonFlags & down) != 0)
                Track(key, true);
            if ((packet.ButtonFlags & (down << 1)) != 0)
                Track(key, false);
        }
    }

    public bool Key(nint device, string code, bool down)
    {
        if (!IsCapturing)
            return false;
        if (cachedForeground != target || target == 0)
            return false;
        if (down)
            macros.NoteKeyActivity(NowMs());
        return macros.Key(device, code, down);
    }

    public void Mouse(nint device, RawInput.Mouse packet)
    {
        if (!IsCapturing)
            return;
        if (packet.IsRelative && (packet.X != 0 || packet.Y != 0))
            macros.NoteMouseMotion(NowMs());
        if (packet.ButtonFlags != 0)
            Buttons(device, packet);
    }

    private void Buttons(nint device, RawInput.Mouse packet)
    {
        foreach (var (down, key) in MouseButtons)
        {
            if ((packet.ButtonFlags & down) != 0)
            {
                Key(device, key, true);
                if (key == "MouseRight") macros.IsAiming = true;
                else if (key == "MouseLeft") macros.IsShooting = true;
            }
            if ((packet.ButtonFlags & (down << 1)) != 0)
            {
                Key(device, key, false);
                if (key == "MouseRight") macros.IsAiming = false;
                else if (key == "MouseLeft") macros.IsShooting = false;
            }
        }
    }

    public void OnAiCorrection(int dx, int dy)
    {
        if (!IsCapturing || disposed)
            return;
        mouseInjector.InjectMouseDelta(dx, dy);
    }

    public void ConfigureMacros(NativeMacroSettings settings) => macros.Settings = settings;

    public void DeviceRemoved(nint device)
    {
        held.Clear();
        macros.ReleaseDevice(device);
    }

    private void MacroTick()
    {
        if (!IsCapturing || disposed)
            return;
        if (cachedForeground != target)
            return;

        long now = NowMs();
        bool aiming = macros.IsAiming;
        bool shooting = macros.IsShooting;
        macros.Tick(now, aiming, shooting, mouseInjector, keyInjector);

        if (aim is not null)
        {
            var (dx, dy) = aim.NudgeMouse(aiming, shooting);
            if (dx != 0 || dy != 0)
                mouseInjector.InjectMouseDelta(dx, dy);
        }
    }

    private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;
    private static long NowMs() => (long)(Stopwatch.GetTimestamp() * TicksToMs);

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        macroTimer.Dispose();
        RawInput.Unregister();
        (mouseInjector as IDisposable)?.Dispose();
        (keyInjector as IDisposable)?.Dispose();
    }
}
