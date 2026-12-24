using System.Runtime.InteropServices;

namespace Clean.Desktop.Input;

internal sealed class ApostropheShortcut
{
    private readonly HashSet<ushort> held = [];

    public bool Pressed(RawInput.Keyboard key)
    {
        if (!key.Down)
        {
            held.Remove(key.VirtualKey);
            return false;
        }

        // Resolve the character using the foreground application's keyboard layout.
        uint thread = RawInput.GetWindowThreadProcessId(RawInput.GetForegroundWindow(), out _);
        short binding = VkKeyScanEx('\'', GetKeyboardLayout(thread));
        int modifiers = Modifier(0x10, 1) | Modifier(0x11, 2) | Modifier(0x12, 4);
        return binding != -1 && (binding & 0xff) == key.VirtualKey
            && (binding >> 8) == modifiers && held.Add(key.VirtualKey);
    }

    public void Clear() => held.Clear();

    private static int Modifier(int key, int flag) => GetAsyncKeyState(key) < 0 ? flag : 0;

    [DllImport("user32.dll")]
    private static extern nint GetKeyboardLayout(uint thread);

    [DllImport("user32.dll", EntryPoint = "VkKeyScanExW", CharSet = CharSet.Unicode)]
    private static extern short VkKeyScanEx(char character, nint layout);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
