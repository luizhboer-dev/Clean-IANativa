using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Clean.Desktop.Vision;

// Captura um quadrado central da tela primária via GDI BitBlt (funciona em janela/borderless).
internal sealed class ScreenCapture : IDisposable
{
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;

    private Bitmap? bitmap;
    private Graphics? graphics;
    private int size;

    public Rectangle Region { get; private set; }

    public Bitmap Capture(int captureSize)
    {
        int screenW = GetSystemMetrics(SmCxScreen);
        int screenH = GetSystemMetrics(SmCyScreen);
        captureSize = Math.Min(captureSize, Math.Min(screenW, screenH));
        int left = (screenW - captureSize) / 2;
        int top = (screenH - captureSize) / 2;
        Region = new Rectangle(left, top, captureSize, captureSize);

        if (bitmap is null || size != captureSize)
        {
            bitmap?.Dispose();
            graphics?.Dispose();
            bitmap = new Bitmap(captureSize, captureSize, PixelFormat.Format24bppRgb);
            graphics = Graphics.FromImage(bitmap);
            size = captureSize;
        }

        graphics!.CopyFromScreen(left, top, 0, 0, new Size(captureSize, captureSize), CopyPixelOperation.SourceCopy);
        return bitmap!;
    }

    public void Dispose()
    {
        graphics?.Dispose();
        bitmap?.Dispose();
        graphics = null;
        bitmap = null;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
