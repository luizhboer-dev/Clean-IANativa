using System.Runtime.InteropServices;

namespace Clean.Desktop;

// Chamadas Win32 da janela sem borda (arrastar pela barra HTML e recortar cantos arredondados).
internal static class WindowChrome
{
    [DllImport("user32.dll")]
    internal static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    internal static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

    [DllImport("gdi32.dll")]
    internal static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);

    [DllImport("gdi32.dll")]
    internal static extern bool DeleteObject(nint handle);
}
