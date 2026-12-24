using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Clean.Desktop.Vision;

// Janela topmost e click-through que desenha as caixas da IA e o anel de FOV sobre a tela.
// Usa transparência POR PIXEL (UpdateLayeredWindow com alfa pré-multiplicado): a borda suavizada da
// linha se mistura de verdade com o jogo. A cor-chave antiga (TransparencyKey) deixava os pixels da
// borda misturados com a cor-chave -> linha serrilhada com pontos escuros.
// A janela cobre só um quadrado em volta da mira (anel + caixas), não a tela inteira: redesenhar
// fica barato mesmo a 60 FPS.
internal sealed class DetectionOverlayForm : Form
{
    private const int WsExTransparent = 0x20;
    private const int WsExLayered = 0x80000;
    private const int WsExToolWindow = 0x80;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExTopmost = 0x08;
    private const int EdgePad = 28;
    private const int SizeStep = 64;

    private IReadOnlyList<Detection> detections = Array.Empty<Detection>();
    private Point fovCenter;
    private int fovRadius;
    private bool showBoxes = true;
    private bool showFov = true;
    private Color fovColor = Color.FromArgb(90, 200, 255);
    private bool drewSomething = true;
    private static readonly Pen Shadow = new(Color.FromArgb(70, 0, 0, 0), 3f), Box = new(Color.FromArgb(230, 80, 240, 120), 1.6f);
    private static readonly Font LabelFont = new("Segoe UI", 9f, FontStyle.Bold);
    private static readonly SolidBrush LabelBrush = new(Color.FromArgb(235, 230, 255, 230));
    private readonly Pen glow = new(Color.Transparent, 4.5f), line = new(Color.Transparent, 1.4f);

    // Superfície de desenho (DIB 32 bpp top-down) reaproveitada entre frames.
    private IntPtr memDc, dib, oldBitmap, bits;
    private Bitmap? surface;
    private int surfW, surfH;

    public DetectionOverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(0, 0, 1, 1);
    }

    protected override bool ShowWithoutActivation => true;

    // A captura DXGI pega a tela JÁ composta: sem isto a IA enxergava o próprio anel/caixas desenhados
    // por cima do inimigo. WDA_EXCLUDEFROMCAPTURE (Windows 10 2004+): você vê o overlay, a captura não.
    private const uint WdaExcludeFromCapture = 0x11;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint affinity);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int index, int value);
    private const int GwlExStyle = -20;

    public bool ExcludedFromCapture { get; private set; }
    public int LastUpdateError { get; private set; } // 0 = último UpdateLayeredWindow ok

    // O Windows recusa a exclusão (erro 8) numa janela que JÁ nasce layered. Por isso a janela nasce normal,
    // pede a exclusão e só então vira layered (a exclusão continua valendo). Se mesmo assim falhar, o overlay NÃO desenha nada (a IA nunca pode ver o anel/caixas: ela "travava" no anel, que
    // não se mexe com a câmera, aprendia que o jogo quase não gira e jogava a mira pra fora).
    private long lastExcludeTry;
    private bool layeredReady;
    private bool exclusionLogged;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        TryExclude();
        layeredReady = true;
        int ex = GetWindowLong(Handle, GwlExStyle);
        SetWindowLong(Handle, GwlExStyle, ex | WsExLayered);
        PushEmpty();
        if (ExcludedFromCapture && GetWindowDisplayAffinity(Handle, out uint aff) && aff != WdaExcludeFromCapture)
        {
            ExcludedFromCapture = false;
            VisionProfiler.Log("Overlay: a exclusão da captura caiu ao virar layered; overlay escondido.");
        }
    }

    private void TryExclude()
    {
        if (ExcludedFromCapture || !IsHandleCreated)
            return;
        lastExcludeTry = Environment.TickCount64;
        ExcludedFromCapture = SetWindowDisplayAffinity(Handle, WdaExcludeFromCapture);
        int error = ExcludedFromCapture ? 0 : Marshal.GetLastWin32Error();
        if (ExcludedFromCapture || !exclusionLogged)
            VisionProfiler.Log(ExcludedFromCapture
                ? "Overlay excluído da captura (WDA_EXCLUDEFROMCAPTURE)."
                : $"Overlay NÃO pôde ser excluído da captura (erro {error}): overlay escondido pra IA não enxergar o anel/caixas.");
        exclusionLogged = true;
    }

    // Quadro 100% transparente fora da tela: inicializa a janela layered sem mostrar nada.
    private void PushEmpty()
    {
        EnsureSurface(SizeStep, SizeStep);
        using (Graphics g = Graphics.FromImage(surface!))
            g.Clear(Color.Transparent);
        var dst = new NativePoint { X = -32000, Y = -32000 };
        var sz = new NativeSize { Cx = SizeStep, Cy = SizeStep };
        var src = new NativePoint();
        var blend = new BlendFunction { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
        LastUpdateError = Push(ref dst, ref sz, ref src, ref blend);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            // WS_EX_LAYERED entra só depois da exclusão (ver OnHandleCreated). Depois disso fica aqui também:
            // o WinForms reaplica o estilo da janela sozinho (Show/TopMost) e apagaria o layered.
            cp.ExStyle |= WsExTransparent | WsExToolWindow | WsExNoActivate | WsExTopmost;
            if (layeredReady)
                cp.ExStyle |= WsExLayered;
            return cp;
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible)
            Redraw(force: true);
    }

    // Pintura normal do WinForms não é usada: a janela layered mostra só o que vai no UpdateLayeredWindow.
    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected override void OnPaint(PaintEventArgs e) { }

    public void Render(IReadOnlyList<Detection> dets, Point center, int radius, bool boxes, bool fov, Color color)
    {
        if (IsDisposed || !IsHandleCreated)
            return;
        bool same = radius == fovRadius && center == fovCenter && boxes == showBoxes && fov == showFov
            && color.ToArgb() == fovColor.ToArgb() && (!boxes || SameBoxes(dets, detections));
        if (same)
            return;
        detections = dets;
        fovCenter = center;
        fovRadius = radius;
        showBoxes = boxes;
        showFov = fov;
        fovColor = color;
        Redraw(force: false);
    }

    // Compara com o último quadro DESENHADO, então um movimento lento não se perde.
    private static bool SameBoxes(IReadOnlyList<Detection> a, IReadOnlyList<Detection> b)
    {
        if (a.Count != b.Count)
            return false;
        for (int i = 0; i < a.Count; i++)
            if (MathF.Abs(a[i].X - b[i].X) >= 0.5f || MathF.Abs(a[i].Y - b[i].Y) >= 0.5f
                || MathF.Abs(a[i].Width - b[i].Width) >= 0.5f || MathF.Abs(a[i].Height - b[i].Height) >= 0.5f
                || (int)(a[i].Score * 100f) != (int)(b[i].Score * 100f))
                return false;
        return true;
    }

    private void Redraw(bool force)
    {
        if (!IsHandleCreated || !Visible)
            return;
        if (!ExcludedFromCapture)
        {
            if (Environment.TickCount64 - lastExcludeTry >= 1000)
                TryExclude();
            if (!ExcludedFromCapture)
            {
                PushEmpty(); // sem exclusão não desenha: a captura da IA veria o overlay
                return;
            }
        }
        bool ring = showFov && fovRadius > 0 && fovCenter != Point.Empty;
        bool any = ring || (showBoxes && detections.Count > 0);
        if (!any && !drewSomething && !force)
            return;
        drewSomething = any;

        // Quadrado em volta da mira que contém o anel e todas as caixas.
        Point c = fovCenter == Point.Empty ? ScreenCenter() : fovCenter;
        int half = ring ? fovRadius : 0;
        if (showBoxes)
            foreach (Detection d in detections)
            {
                half = Math.Max(half, (int)MathF.Ceiling(MathF.Max(MathF.Abs(d.X - c.X), MathF.Abs(d.X + d.Width - c.X))));
                half = Math.Max(half, (int)MathF.Ceiling(MathF.Max(MathF.Abs(d.Y - 18 - c.Y), MathF.Abs(d.Y + d.Height - c.Y))));
            }
        half += EdgePad;
        int size = (half * 2 + SizeStep - 1) / SizeStep * SizeStep;
        EnsureSurface(size, size);
        int left = c.X - size / 2, top = c.Y - size / 2;

        using (Graphics g = Graphics.FromImage(surface!))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            float cx = c.X - left, cy = c.Y - top;

            if (ring)
            {
                float r = fovRadius;
                // Halo leve por baixo + linha fina por cima: fica nítido sobre fundo claro e escuro.
                glow.Color = Color.FromArgb(55, fovColor);
                line.Color = Color.FromArgb(235, fovColor);
                g.DrawEllipse(Shadow, cx - r, cy - r, r * 2, r * 2);
                g.DrawEllipse(glow, cx - r, cy - r, r * 2, r * 2);
                g.DrawEllipse(line, cx - r, cy - r, r * 2, r * 2);
            }

            if (showBoxes && detections.Count > 0)
            {
                foreach (Detection d in detections)
                {
                    float x = d.X - left, y = d.Y - top;
                    g.DrawRectangle(Box, x, y, d.Width, d.Height);
                    string label = ((int)(d.Score * 100f)) + "%";
                    g.DrawString(label, LabelFont, LabelBrush, x, y - 17);
                }
            }
        }

        var dst = new NativePoint { X = left, Y = top };
        var sz = new NativeSize { Cx = size, Cy = size };
        var src = new NativePoint();
        var blend = new BlendFunction { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
        LastUpdateError = Push(ref dst, ref sz, ref src, ref blend);
    }

    private int Push(ref NativePoint dst, ref NativeSize sz, ref NativePoint src, ref BlendFunction blend)
    {
        if (UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref sz, memDc, ref src, 0, ref blend, 2))
            return 0;
        int error = Marshal.GetLastWin32Error();
        int ex = GetWindowLong(Handle, GwlExStyle);
        if ((ex & WsExLayered) == 0)
        {
            SetWindowLong(Handle, GwlExStyle, ex | WsExLayered);
            if (UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref sz, memDc, ref src, 0, ref blend, 2))
                return 0;
            error = Marshal.GetLastWin32Error();
        }
        return error;
    }

    private static Point ScreenCenter()
    {
        Rectangle b = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        return new Point(b.Left + b.Width / 2, b.Top + b.Height / 2);
    }

    private void EnsureSurface(int w, int h)
    {
        if (surface is not null && w == surfW && h == surfH)
            return;
        FreeSurface();
        var bmi = new BitmapInfoHeader
        {
            Size = Marshal.SizeOf<BitmapInfoHeader>(),
            Width = w,
            Height = -h, // top-down
            Planes = 1,
            BitCount = 32,
        };
        IntPtr screenDc = GetDC(IntPtr.Zero);
        memDc = CreateCompatibleDC(screenDc);
        ReleaseDC(IntPtr.Zero, screenDc);
        dib = CreateDIBSection(memDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
        oldBitmap = SelectObject(memDc, dib);
        surface = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, bits);
        surfW = w;
        surfH = h;
    }

    private void FreeSurface()
    {
        surface?.Dispose();
        surface = null;
        if (memDc != IntPtr.Zero)
        {
            SelectObject(memDc, oldBitmap);
            DeleteDC(memDc);
            memDc = IntPtr.Zero;
        }
        if (dib != IntPtr.Zero)
        {
            DeleteObject(dib);
            dib = IntPtr.Zero;
        }
    }

    protected override void Dispose(bool disposing)
    {
        FreeSurface();
        if (disposing)
        {
            glow.Dispose();
            line.Dispose();
        }
        base.Dispose(disposing);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize { public int Cx, Cy; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BlendFunction { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref NativePoint pptDst, ref NativeSize psize,
        IntPtr hdcSrc, ref NativePoint pptSrc, int crKey, ref BlendFunction pblend, int dwFlags);

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hDc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hDc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hDc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfoHeader bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
}
