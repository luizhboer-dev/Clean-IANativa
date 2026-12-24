namespace Clean.Desktop.Vision;

// Log de diagnóstico pontual da IA (boot/provider/adaptadores) em %LocalAppData%\Clean Emulador\ai-profile.log.
internal static class VisionProfiler
{
    private static readonly object Gate = new();
    private static readonly string Path = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Clean Emulador", "ai-profile.log");

    public static void Log(string line)
    {
        lock (Gate)
        {
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                System.IO.File.AppendAllText(Path, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + line + Environment.NewLine);
            }
            catch { /* diagnóstico não pode derrubar a IA */ }
        }
    }
}
