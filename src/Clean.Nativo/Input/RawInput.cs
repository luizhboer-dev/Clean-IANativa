using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Clean.Desktop.Input;

internal static class RawInput
{
    public const int Message = 0x00FF;
    public const int DeviceChangeMessage = 0x00FE;

    private const uint Input = 0x10000003;
    private const uint Remove = 0x0001;
    private const uint InputSink = 0x0100;
    private const uint DeviceNotify = 0x2000;
    private static readonly uint HeaderSize = (uint)Marshal.SizeOf<Header>();
    private static readonly uint DeviceSize = (uint)Marshal.SizeOf<Device>();
    private static readonly uint MouseSize = (uint)Marshal.SizeOf<Mouse>();
    private static readonly uint KeyboardSize = (uint)Marshal.SizeOf<Keyboard>();

    public static void Register(nint window)
    {
        if (!RegisterRawInputDevices(Devices(window, InputSink | DeviceNotify), 2, DeviceSize))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Não foi possível registrar o Raw Input.");
    }

    // O Windows entrega cada dispositivo a uma única janela por processo.
    public static void RegisterMouse(nint window)
    {
        if (!RegisterRawInputDevices([new(1, 2, InputSink | DeviceNotify, window)], 1, DeviceSize))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Não foi possível registrar o Raw Input do mouse.");
    }

    public static void Unregister()
    {
        _ = RegisterRawInputDevices(Devices(0, Remove), 2, DeviceSize);
    }

    private static Device[] Devices(nint window, uint flags) =>
        [new(1, 2, flags, window), new(1, 6, flags, window)];

    public static void Read(nint handle, Action<nint, Keyboard> key, Action<nint, Mouse> mouse)
    {
        // Registramos somente teclado e mouse, que cabem nesse buffer fixo no x64.
        Span<byte> packet = stackalloc byte[64];
        uint size = (uint)packet.Length;
        uint read = GetRawInputData(handle, Input, ref MemoryMarshal.GetReference(packet), ref size, HeaderSize);
        if (read < HeaderSize || read > (uint)packet.Length)
            return;

        var header = MemoryMarshal.Read<Header>(packet);
        var data = packet[(int)HeaderSize..(int)read];
        if (header.Type == 1 && data.Length >= KeyboardSize)
        {
            key(header.DeviceHandle, MemoryMarshal.Read<Keyboard>(data));
        }
        else if (header.Type == 0 && data.Length >= MouseSize)
        {
            mouse(header.DeviceHandle, MemoryMarshal.Read<Mouse>(data));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Device(ushort UsagePage, ushort Usage, uint Flags, nint Window);

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public uint Type;
        public uint Size;
        public nint DeviceHandle;
        public nint Param;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Keyboard
    {
        public ushort Code, Flags, Reserved, VirtualKey;
        public uint Message, ExtraInformation;
        public readonly bool Down => (Flags & 1) == 0;
        public readonly string? MappedKey => (Flags & 4) != 0 ? null : ScanCodes.GetKeyCode(Code, (Flags & 2) != 0);
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct Mouse
    {
        public const ushort VerticalWheel = 0x0400;
        [FieldOffset(0)] public ushort Flags;
        [FieldOffset(4)] public ushort ButtonFlags;
        [FieldOffset(6)] public short WheelDelta;
        [FieldOffset(12)] public int X;
        [FieldOffset(16)] public int Y;
        public readonly bool IsRelative => (Flags & 1) == 0;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(Device[] devices, uint count, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(nint input, uint command, ref byte data, ref uint size, uint headerSize);

    [DllImport("user32.dll")]
    internal static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    internal static extern uint GetWindowThreadProcessId(nint window, out uint process);
}
