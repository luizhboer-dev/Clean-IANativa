using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Clean.Desktop.Input;

internal sealed class WindowsExclusiveInput : IDisposable
{
    private readonly nint target;
    private readonly Action<RawInput.Keyboard> onKey;
    private readonly Action<RawInput.Mouse> onButton;
    private readonly Func<string?, bool> isNativeKey;
    private readonly Action<RawInput.Keyboard>? onNativeKey;
    private readonly bool keyboardOnly;
    private readonly Action<RawInput.Mouse>? onMotion;
    private readonly HookProc keyboardProc;
    private readonly HookProc mouseProc;
    private readonly HashSet<int> previouslyHeld = [];
    private readonly Thread thread;
    private readonly ManualResetEventSlim ready = new();
    private uint threadId;
    private Win32Exception? startError;
    private nint keyboard;
    private nint mouse;

    public WindowsExclusiveInput(nint target, Action<RawInput.Keyboard> onKey, Action<RawInput.Mouse> onButton,
        Func<string?, bool>? isNativeKey = null, Action<RawInput.Keyboard>? onNativeKey = null, bool keyboardOnly = false,
        Action<RawInput.Mouse>? onMotion = null)
    {
        this.target = target;
        this.onKey = onKey;
        this.onButton = onButton;
        this.isNativeKey = isNativeKey ?? (_ => false);
        this.onNativeKey = onNativeKey;
        this.keyboardOnly = keyboardOnly;
        this.onMotion = onMotion;
        keyboardProc = Keyboard;
        mouseProc = Mouse;
        for (int key = 1; key < 255; key++)
            if (GetAsyncKeyState(key) < 0)
                previouslyHeld.Add(key);

        thread = new Thread(Run) { IsBackground = true, Name = "Clean Windows Hooks", Priority = ThreadPriority.Highest };
        thread.Start();
        ready.Wait();
        if (startError is not null)
        {
            thread.Join();
            throw startError;
        }
    }

    private void Run()
    {
        threadId = GetCurrentThreadId();
        _ = PeekMessage(out _, 0, 0, 0, 0);
        var motion = onMotion is null ? null : new NativeWindow();
        try
        {
            nint module = GetModuleHandle(null);
            keyboard = SetWindowsHookEx(13, keyboardProc, module, 0);
            if (keyboard == 0)
                startError = HookError("teclado");
            else if (!keyboardOnly && (mouse = SetWindowsHookEx(14, mouseProc, module, 0)) == 0)
                startError = HookError("mouse");
            else if (motion is not null)
            {
                try
                {
                    motion.CreateHandle(new CreateParams { Parent = -3 });
                    RawInput.RegisterMouse(motion.Handle);
                }
                catch (Win32Exception error) { startError = error; }
            }
            ready.Set();
            if (startError is null)
                while (GetMessage(out var message, 0, 0, 0) > 0)
                {
                    if (message.Id == RawInput.Message && onMotion is not null)
                        RawInput.Read(message.LParam, IgnoreKey, Motion);
                    if (message.Window != 0)
                        _ = DispatchMessage(ref message);
                }
        }
        finally
        {
            if (mouse != 0)
                _ = UnhookWindowsHookEx(mouse);
            if (keyboard != 0)
                _ = UnhookWindowsHookEx(keyboard);
            motion?.DestroyHandle();
        }
    }

    private static readonly Action<nint, RawInput.Keyboard> IgnoreKey = (_, _) => { };

    private void Motion(nint device, RawInput.Mouse packet)
    {
        packet.ButtonFlags = 0;
        onMotion!(packet);
    }

    private static Win32Exception HookError(string device) =>
        new(Marshal.GetLastWin32Error(), $"O Windows não ativou o bloqueio de {device}.");

    private nint Keyboard(int code, nint message, nint data)
    {
        if (code != 0 || RawInput.GetForegroundWindow() != target)
            return CallNextHookEx(0, code, message, data);

        int vk = Marshal.ReadInt32(data);
        int scan = Marshal.ReadInt32(data, 4);
        int flags = Marshal.ReadInt32(data, 8);
        bool up = (flags & 0x80) != 0;
        bool wasHeld = previouslyHeld.Contains(vk);
        var key = new RawInput.Keyboard
        {
            VirtualKey = (ushort)vk,
            Code = (ushort)scan,
            Flags = (ushort)((up ? 1 : 0) | ((flags & 1) != 0 ? 2 : 0))
        };
        if (isNativeKey(key.MappedKey))
        {
            onNativeKey?.Invoke(key);
            return CallNextHookEx(0, code, message, data);
        }
        onKey(key);
        return up && wasHeld && previouslyHeld.Remove(vk) ? CallNextHookEx(0, code, message, data) : 1;
    }

    private nint Mouse(int code, nint message, nint data)
    {
        if (code != 0 || RawInput.GetForegroundWindow() != target)
            return CallNextHookEx(0, code, message, data);

        if (message == 0x0200)
            return 1;

        if (message == 0x020A)
        {
            onButton(new RawInput.Mouse
            {
                ButtonFlags = RawInput.Mouse.VerticalWheel,
                WheelDelta = (short)(Marshal.ReadInt32(data, 8) >> 16)
            });
            return 1;
        }

        bool back = (message == 0x020B || message == 0x020C) && (Marshal.ReadInt32(data, 8) >> 16) == 1;
        var (button, mask, up) = ClassifyMouseMessage((int)message, back);
        if (mask != 0 && isNativeKey(MouseKey(button)))
            return CallNextHookEx(0, code, message, data);
        if (mask != 0)
            onButton(new RawInput.Mouse { ButtonFlags = mask });

        return up && previouslyHeld.Remove(button) ? CallNextHookEx(0, code, message, data) : 1;
    }

    internal static (int Button, ushort Mask, bool Up) ClassifyMouseMessage(int message, bool back) => message switch
    {
        0x0201 => (1, 0x001, false), 0x0202 => (1, 0x002, true),
        0x0204 => (2, 0x004, false), 0x0205 => (2, 0x008, true),
        0x0207 => (4, 0x010, false), 0x0208 => (4, 0x020, true),
        0x020B when back => (5, 0x040, false),
        0x020C when back => (5, 0x080, true),
        0x020B => (6, 0x100, false),
        0x020C => (6, 0x200, true),
        _ => default
    };

    private static string? MouseKey(int button) => button switch
    {
        1 => "MouseLeft", 2 => "MouseRight", 4 => "MouseMiddle",
        5 => "MouseBack", 6 => "MouseForward", _ => null
    };

    public void Dispose()
    {
        if (!thread.IsAlive)
            return;
        _ = PostThreadMessage(threadId, 0x0012, 0, 0);
        thread.Join();
        ready.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadMessage { public nint Window; public uint Id; public nint WParam, LParam; public uint Time; public int X, Y; }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint HookProc(int code, nint message, nint data);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int id, HookProc callback, nint module, uint thread);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll", EntryPoint = "GetMessageW")]
    private static extern int GetMessage(out ThreadMessage message, nint window, uint first, uint last);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern nint DispatchMessage(ref ThreadMessage message);

    [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out ThreadMessage message, nint window, uint first, uint last, uint remove);

    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint thread, uint message, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? name);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
