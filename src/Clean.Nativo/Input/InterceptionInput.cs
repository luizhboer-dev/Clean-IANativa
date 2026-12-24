using System.Runtime.InteropServices;

namespace Clean.Desktop.Input;

internal sealed class InterceptionInput : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Thread thread;

    private InterceptionInput(nint context, nint target, Action<int, RawInput.Keyboard> onKey,
        Action<int, RawInput.Mouse> onMouse, Action<string> onFailure, Func<string?, bool> isNativeKey,
        Action<int, RawInput.Keyboard>? onNativeKey)
    {
        thread = new Thread(() => Listen(context, target, onKey, onMouse, onFailure, isNativeKey, onNativeKey))
        {
            IsBackground = true,
            Name = "Clean Interception",
            Priority = ThreadPriority.Highest
        };
        thread.Start();
    }

    public static InterceptionInput Start(nint target, Action<int, RawInput.Keyboard> onKey,
        Action<int, RawInput.Mouse> onMouse, Action<string> onFailure, Func<string?, bool>? isNativeKey = null,
        Action<int, RawInput.Keyboard>? onNativeKey = null)
    {
        Native.VerifyLibrary();
        nint context = Native.Create();
        if (context == 0)
            throw new InvalidOperationException("Interception não conseguiu abrir o driver. Confira a instalação.");

        try
        {
            Native.SetFilter(context, Native.IsInputDevice, ushort.MaxValue);
            if (!HasDevice(context, 1, 10) || !HasDevice(context, 11, 20))
                throw new InvalidOperationException("O Interception não encontrou teclado e mouse. Reinicie o Windows após instalar o driver.");
            return new InterceptionInput(context, target, onKey, onMouse, onFailure, isNativeKey ?? (_ => false), onNativeKey);
        }
        catch
        {
            Release(context);
            throw;
        }
    }

    private static bool HasDevice(nint context, int first, int last)
    {
        var hardwareId = new byte[1024];
        for (int device = first; device <= last; device++)
            if (Native.GetHardwareId(context, device, hardwareId, (uint)hardwareId.Length) != 0)
                return true;
        return false;
    }

    private void Listen(nint context, nint target, Action<int, RawInput.Keyboard> onKey,
        Action<int, RawInput.Mouse> onMouse, Action<string> onFailure, Func<string?, bool> isNativeKey,
        Action<int, RawInput.Keyboard>? onNativeKey)
    {
        try
        {
            var heldByWindows = Enumerable.Range(1, 254)
                .Where(code => GetAsyncKeyState(code) < 0)
                .Select(code => (ushort)code)
                .ToHashSet();
            while (!stop.IsCancellationRequested)
            {
                int device = Native.Wait(context, 20);
                if (device == 0 || Native.Receive(context, device, out var stroke, 1) != 1)
                    continue;

                if (!ShouldConsume(target, RawInput.GetForegroundWindow(), stop.IsCancellationRequested))
                {
                    if (Native.Send(context, device, ref stroke, 1) != 1)
                    {
                        onFailure("O Interception não conseguiu devolver a entrada física.");
                        break;
                    }
                    continue;
                }

                if (device <= 10)
                {
                    var key = MapKeyboard(target, stroke);
                    bool native = isNativeKey(key.MappedKey);
                    if (native || (!key.Down && heldByWindows.Remove(key.VirtualKey)))
                    {
                        if (Native.Send(context, device, ref stroke, 1) != 1)
                        {
                            onFailure("O Interception não conseguiu devolver uma tecla física.");
                            break;
                        }
                    }
                    if (native)
                        onNativeKey?.Invoke(device, key);
                    else
                        onKey(device, key);
                }
                else
                {
                    ushort nativeButtons = NativeMouseButtons(stroke.MouseState, isNativeKey);
                    var forwarded = new Stroke { MouseState = nativeButtons, MouseInformation = stroke.MouseInformation };
                    foreach (var (key, mask) in MouseReleases)
                    {
                        if ((stroke.MouseState & mask) != 0 && heldByWindows.Remove(key))
                            forwarded.MouseState |= mask;
                    }
                    if (forwarded.MouseState != 0 && Native.Send(context, device, ref forwarded, 1) != 1)
                    {
                        onFailure("O Interception não conseguiu devolver um botão físico.");
                        break;
                    }
                    onMouse(device, new RawInput.Mouse
                    {
                        Flags = stroke.MouseFlags,
                        ButtonFlags = (ushort)(stroke.MouseState & ~nativeButtons),
                        WheelDelta = stroke.MouseWheel,
                        X = stroke.X,
                        Y = stroke.Y
                    });
                }
            }
        }
        finally
        {
            Release(context);
        }
    }

    internal static bool ShouldConsume(nint target, nint foreground, bool stopping) =>
        !stopping && target != 0 && target == foreground;

    private static readonly (ushort Key, ushort Mask)[] MouseReleases =
        [(1, 0x002), (2, 0x008), (4, 0x020), (5, 0x080), (6, 0x200)];

    private static readonly (string Key, ushort Mask)[] MouseButtonPairs =
        [("MouseLeft", 0x003), ("MouseRight", 0x00C), ("MouseMiddle", 0x030),
         ("MouseBack", 0x0C0), ("MouseForward", 0x300)];

    internal static ushort NativeMouseButtons(ushort state, Func<string?, bool> isNativeKey)
    {
        ushort native = 0;
        foreach (var (key, mask) in MouseButtonPairs)
            if ((state & mask) != 0 && isNativeKey(key))
                native |= (ushort)(state & mask);
        return native;
    }

    private static RawInput.Keyboard MapKeyboard(nint target, Stroke stroke)
    {
        uint scan = stroke.KeyCode;
        if ((stroke.KeyState & 2) != 0)
            scan |= 0xe000;
        if ((stroke.KeyState & 4) != 0)
            scan |= 0xe100;
        uint thread = RawInput.GetWindowThreadProcessId(target, out _);
        return new RawInput.Keyboard
        {
            Code = stroke.KeyCode,
            Flags = stroke.KeyState,
            VirtualKey = (ushort)MapVirtualKeyEx(scan, 3, GetKeyboardLayout(thread))
        };
    }

    private static void Release(nint context)
    {
        try { Native.SetFilter(context, Native.IsInputDevice, 0); }
        finally { Native.Destroy(context); }
    }

    public void Dispose()
    {
        stop.Cancel();
        thread.Join();
        stop.Dispose();
    }

    [StructLayout(LayoutKind.Explicit, Size = 20)]
    private struct Stroke
    {
        [FieldOffset(0)] public ushort KeyCode;
        [FieldOffset(2)] public ushort KeyState;
        [FieldOffset(0)] public ushort MouseState;
        [FieldOffset(2)] public ushort MouseFlags;
        [FieldOffset(4)] public short MouseWheel;
        [FieldOffset(8)] public int X;
        [FieldOffset(12)] public int Y;
        [FieldOffset(16)] public uint MouseInformation;
    }

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyExW")]
    private static extern uint MapVirtualKeyEx(uint code, uint operation, nint layout);

    [DllImport("user32.dll")]
    private static extern nint GetKeyboardLayout(uint thread);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    private static class Native
    {
        private static readonly string[] Exports =
        [
            "interception_create_context", "interception_destroy_context", "interception_set_filter",
            "interception_get_hardware_id", "interception_wait_with_timeout", "interception_receive", "interception_send"
        ];

        internal static void VerifyLibrary()
        {
            nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "interception.dll"));
            try
            {
                foreach (var export in Exports)
                    _ = NativeLibrary.GetExport(library, export);
            }
            finally
            {
                NativeLibrary.Free(library);
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int DevicePredicate(int device);

        internal static readonly DevicePredicate IsInputDevice = device => device is >= 1 and <= 20 ? 1 : 0;

        [DllImport("interception.dll", EntryPoint = "interception_create_context", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        internal static extern nint Create();

        [DllImport("interception.dll", EntryPoint = "interception_destroy_context", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        internal static extern void Destroy(nint context);

        [DllImport("interception.dll", EntryPoint = "interception_set_filter", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        internal static extern void SetFilter(nint context, DevicePredicate predicate, ushort filter);

        [DllImport("interception.dll", EntryPoint = "interception_get_hardware_id", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        internal static extern uint GetHardwareId(nint context, int device, [Out] byte[] buffer, uint size);

        [DllImport("interception.dll", EntryPoint = "interception_wait_with_timeout", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        internal static extern int Wait(nint context, uint milliseconds);

        [DllImport("interception.dll", EntryPoint = "interception_receive", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        internal static extern int Receive(nint context, int device, out Stroke stroke, uint count);

        [DllImport("interception.dll", EntryPoint = "interception_send", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        internal static extern int Send(nint context, int device, ref Stroke stroke, uint count);
    }
}
