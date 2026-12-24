namespace Clean.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        PreloadDirectML();
        ApplicationConfiguration.Initialize();
        Application.Run(new MainWindow());
    }

    // O onnxruntime.dll faz LoadLibrary("DirectML.dll") e, dependendo de como o app é iniciado, acaba
    // pegando a DirectML velha do C:\Windows\System32 (incompatível com o ORT novo -> erro 887A0004).
    // Pré-carregar a DirectML.dll do próprio bin garante que a versão correta (1.15.x) seja usada.
    private static void PreloadDirectML()
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "DirectML.dll");
            if (File.Exists(path))
            {
                System.Runtime.InteropServices.NativeLibrary.Load(path);
                Vision.VisionProfiler.Log("DirectML.dll pré-carregada do bin: " + path);
            }
            else
            {
                Vision.VisionProfiler.Log("DirectML.dll não encontrada no bin: " + AppContext.BaseDirectory);
            }
        }
        catch (Exception e)
        {
            Vision.VisionProfiler.Log("Falha ao pré-carregar DirectML.dll: " + e.Message);
        }
    }
}
