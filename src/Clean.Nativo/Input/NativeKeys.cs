namespace Clean.Desktop.Input;

internal static class NativeKeys
{
    public static string[] Normalize(IEnumerable<string?>? keys) =>
        keys?.Where(k => !string.IsNullOrWhiteSpace(k)).OfType<string>().Distinct(StringComparer.Ordinal).ToArray() ?? [];
}
