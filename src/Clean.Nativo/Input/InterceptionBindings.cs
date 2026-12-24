using System.Runtime.InteropServices;

namespace Clean.Desktop.Input;

internal static class InterceptionBindings
{
    private const string Dll = "interception.dll";

    // Devices 1-10 = keyboards, 11-20 = mice (Interception convention).
    internal const int FirstKeyboard = 1;
    internal const int LastKeyboard = 10;
    internal const int FirstMouse = 11;
    internal const int LastMouse = 20;

    [StructLayout(LayoutKind.Explicit, Size = 20)]
    internal struct Stroke
    {
        // Keyboard overlay
        [FieldOffset(0)] public ushort KeyCode;
        [FieldOffset(2)] public ushort KeyState;

        // Mouse overlay
        [FieldOffset(0)] public ushort MouseState;
        [FieldOffset(2)] public ushort MouseFlags;
        [FieldOffset(4)] public short MouseWheel;
        [FieldOffset(8)] public int X;
        [FieldOffset(12)] public int Y;
        [FieldOffset(16)] public uint MouseInformation;
    }

    internal const ushort MouseMoveRelative = 0x0000;
    internal const ushort KeyDown = 0x00;
    internal const ushort KeyUp = 0x01;
    internal const ushort KeyE0 = 0x02;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int DevicePredicate(int device);

    [DllImport(Dll, EntryPoint = "interception_create_context", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
    internal static extern nint CreateContext();

    [DllImport(Dll, EntryPoint = "interception_destroy_context", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
    internal static extern void DestroyContext(nint context);

    [DllImport(Dll, EntryPoint = "interception_set_filter", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
    internal static extern void SetFilter(nint context, DevicePredicate predicate, ushort filter);

    [DllImport(Dll, EntryPoint = "interception_get_hardware_id", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
    internal static extern uint GetHardwareId(nint context, int device, [Out] byte[] buffer, uint size);

    [DllImport(Dll, EntryPoint = "interception_send", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
    internal static extern int Send(nint context, int device, ref Stroke stroke, uint count);

    internal static bool IsMouse(int device) => device >= FirstMouse && device <= LastMouse;
    internal static bool IsKeyboard(int device) => device >= FirstKeyboard && device <= LastKeyboard;

    internal static int FindFirstMouse(nint context)
    {
        var buf = new byte[512];
        for (int d = FirstMouse; d <= LastMouse; d++)
            if (GetHardwareId(context, d, buf, (uint)buf.Length) != 0)
                return d;
        return 0;
    }

    internal static int FindFirstKeyboard(nint context)
    {
        var buf = new byte[512];
        for (int d = FirstKeyboard; d <= LastKeyboard; d++)
            if (GetHardwareId(context, d, buf, (uint)buf.Length) != 0)
                return d;
        return 0;
    }

    internal static bool TryLoad()
    {
        try
        {
            NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, Dll));
            return true;
        }
        catch { return false; }
    }
}
