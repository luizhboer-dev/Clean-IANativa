using System.Runtime.InteropServices;
using Clean.Desktop;

namespace Clean.Desktop.Input;

/// <summary>
/// Injeta movimentos de mouse e cliques no nível do driver (Interception) ou via SendInput.
/// Hot path (InjectMouseDelta) é lock-free, zero-alloc.
/// </summary>
internal sealed class NativeMouseInjector : INativeMouseInjector, IDisposable
{
    private readonly nint context;
    private readonly int mouseDevice;

    public bool InterceptionAvailable { get; }

    public NativeMouseInjector()
    {
        if (!InterceptionBindings.TryLoad())
            return;

        try
        {
            context = InterceptionBindings.CreateContext();
            if (context == 0)
                return;
            mouseDevice = InterceptionBindings.FindFirstMouse(context);
            if (mouseDevice == 0)
            {
                InterceptionBindings.DestroyContext(context);
                context = 0;
                return;
            }
            InterceptionAvailable = true;
        }
        catch
        {
            if (context != 0)
                InterceptionBindings.DestroyContext(context);
            context = 0;
        }
    }

    /// <summary>
    /// Injeta delta de mouse relativo. Hot path: chamado da thread de AI a cada frame.
    /// </summary>
    public void InjectMouseDelta(int dx, int dy)
    {
        if (dx == 0 && dy == 0)
            return;

        if (InterceptionAvailable)
        {
            var stroke = new InterceptionBindings.Stroke
            {
                MouseFlags = InterceptionBindings.MouseMoveRelative,
                X = dx,
                Y = dy
            };
            InterceptionBindings.Send(context, mouseDevice, ref stroke, 1);
        }
        else
        {
            SendInputMove(dx, dy);
        }
    }

    /// <summary>
    /// Injeta clique de mouse (down/up).
    /// buttonFlag: use as constantes MouseButton*.
    /// </summary>
    public void InjectClick(uint buttonFlag, bool down)
    {
        uint flag = down ? buttonFlag : buttonFlag << 1;
        var input = new SendInputApi.INPUT
        {
            type = SendInputApi.INPUT_MOUSE,
            mi = new SendInputApi.MOUSEINPUT { dwFlags = flag }
        };
        SendInputApi.SendInput(1, ref input, SendInputApi.InputSize);
    }

    public const uint MouseButtonLeft = 0x0002;   // MOUSEEVENTF_LEFTDOWN
    public const uint MouseButtonRight = 0x0008;   // MOUSEEVENTF_RIGHTDOWN
    public const uint MouseButtonMiddle = 0x0020;  // MOUSEEVENTF_MIDDLEDOWN

    private static void SendInputMove(int dx, int dy)
    {
        var input = new SendInputApi.INPUT
        {
            type = SendInputApi.INPUT_MOUSE,
            mi = new SendInputApi.MOUSEINPUT
            {
                dx = dx,
                dy = dy,
                dwFlags = SendInputApi.MOUSEEVENTF_MOVE
            }
        };
        SendInputApi.SendInput(1, ref input, SendInputApi.InputSize);
    }

    private bool _disposed;
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (context != 0)
            InterceptionBindings.DestroyContext(context);
    }
}

internal static class SendInputApi
{
    internal const uint INPUT_MOUSE = 0;
    internal const uint INPUT_KEYBOARD = 1;
    internal const uint MOUSEEVENTF_MOVE = 0x0001;

    internal static readonly int InputSize = Marshal.SizeOf<INPUT>();

    [StructLayout(LayoutKind.Sequential)]
    internal struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    // Union: mouse and keyboard share the same offset after type.
    [StructLayout(LayoutKind.Explicit)]
    internal struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public MOUSEINPUT mi;
        [FieldOffset(8)] public KEYBDINPUT ki;
    }

    internal const uint KEYEVENTF_KEYDOWN = 0x0000;
    internal const uint KEYEVENTF_KEYUP = 0x0002;
    internal const uint KEYEVENTF_SCANCODE = 0x0008;
    internal const uint KEYEVENTF_EXTENDEDKEY = 0x0001;

    [DllImport("user32.dll")]
    internal static extern uint SendInput(uint nInputs, ref INPUT pInputs, int cbSize);
}
