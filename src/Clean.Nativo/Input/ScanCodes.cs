namespace Clean.Desktop.Input;

internal static class ScanCodes
{
    private static readonly string?[] Keys = Table(false), ExtendedKeys = Table(true);
    private static readonly Dictionary<string, ushort> Reverse = BuildReverse();

    internal static string? GetKeyCode(ushort scan, bool extended)
    {
        var table = extended ? ExtendedKeys : Keys;
        return scan < table.Length ? table[scan] : null;
    }

    internal static ushort FromKeyName(string? keyName)
    {
        if (string.IsNullOrEmpty(keyName)) return 0;
        return Reverse.TryGetValue(keyName, out ushort code) ? code : (ushort)0;
    }

    private static Dictionary<string, ushort> BuildReverse()
    {
        var map = new Dictionary<string, ushort>(StringComparer.Ordinal);
        for (ushort i = 0; i < Keys.Length; i++)
            if (Keys[i] is { } name) map.TryAdd(name, i);
        for (ushort i = 0; i < ExtendedKeys.Length; i++)
            if (ExtendedKeys[i] is { } name) map.TryAdd(name, (ushort)(i | 0xE000));
        return map;
    }

    private static string?[] Table(bool extended) =>
        Enumerable.Range(0, 0x60).Select(scan => Name((ushort)scan, extended)).ToArray();

    private static string? Name(ushort scan, bool extended)
    {
        if (extended)
        {
            return scan switch
            {
                0x1D => "ControlRight", 0x38 => "AltRight", 0x48 => "ArrowUp", 0x4B => "ArrowLeft",
                0x4D => "ArrowRight", 0x50 => "ArrowDown", _ => null
            };
        }

        return scan switch
        {
            >= 0x02 and <= 0x0B => $"Digit{(scan - 1) % 10}",
            >= 0x10 and <= 0x19 => $"Key{"QWERTYUIOP"[scan - 0x10]}",
            >= 0x1E and <= 0x26 => $"Key{"ASDFGHJKL"[scan - 0x1E]}",
            >= 0x2C and <= 0x32 => $"Key{"ZXCVBNM"[scan - 0x2C]}",
            0x01 => "Escape", 0x0E => "Backspace", 0x0F => "Tab", 0x1C => "Enter", 0x1D => "ControlLeft",
            0x2A => "ShiftLeft", 0x36 => "ShiftRight", 0x38 => "AltLeft", 0x39 => "Space", 0x52 => "Numpad0", _ => null
        };
    }
}
