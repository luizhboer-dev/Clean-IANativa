using System.Drawing;
using System.Windows.Forms;

namespace Clean.Desktop.Vision;

// Mantém o overlay em uma thread própria: na thread da janela, cada desenho segurava os pacotes do mouse.
// Se a IA for mais rápida que o desenho, só o quadro mais novo é desenhado.
internal sealed class DetectionOverlay : IDisposable
{
    private sealed record Frame(IReadOnlyList<Detection> Detections, Point Center, int Radius, bool Boxes, bool Fov, Color Color);

    private readonly Thread thread;
    private DetectionOverlayForm form = null!;
    private Frame? latest;
    private int queued;

    public DetectionOverlay()
    {
        using var ready = new ManualResetEventSlim();
        thread = new Thread(() =>
        {
            using (form = new DetectionOverlayForm())
            {
                _ = form.Handle;
                ready.Set();
                Application.Run();
            }
        }) { IsBackground = true, Name = "Clean IA Overlay" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
    }

    public void SetVisible(bool visible) => Post(() => form.Visible = visible);

    public void Render(IReadOnlyList<Detection> detections, Point center, int radius, bool boxes, bool fov, Color color)
    {
        Volatile.Write(ref latest, new Frame(detections, center, radius, boxes, fov, color));
        if (Interlocked.Exchange(ref queued, 1) == 0)
            Post(DrawLatest);
    }

    private void DrawLatest()
    {
        Interlocked.Exchange(ref queued, 0);
        if (Volatile.Read(ref latest) is { } frame)
            form.Render(frame.Detections, frame.Center, frame.Radius, frame.Boxes, frame.Fov, frame.Color);
    }

    private void Post(Action action)
    {
        try { form.BeginInvoke(action); }
        catch (InvalidOperationException) { /* o overlay já foi encerrado */ }
    }

    public void Dispose()
    {
        Post(Application.ExitThread);
        thread.Join(2000);
    }
}
