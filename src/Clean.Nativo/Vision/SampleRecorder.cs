using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Clean.Desktop.Vision;

// Grava o que a IA VIU na partida, no formato de dataset YOLO (Ultralytics):
//   samples\<sessão>\images\NNNNNN.jpg   recorte capturado (exatamente o que entrou no modelo, antes de redimensionar)
//   samples\<sessão>\labels\NNNNNN.txt   "0 cx cy w h" normalizado — PRÉ-rótulos (detecções confirmadas, nota >= 0.30):
//                                         precisam ser revisados (apagar os errados, desenhar os que faltaram)
//   samples\<sessão>\preds.csv           TODAS as detecções cruas com nota e se passaram no filtro (pra medir)
//   samples\<sessão>\data.yaml           pronto pro "yolo train data=data.yaml"
// Frame salvo SEM caixa nenhuma também vale (é justamente onde o modelo errou, se tinha inimigo).
// Grava no máximo 2 por segundo, numa thread separada (não segura a IA); se o disco atrasar, descarta.
internal sealed class SampleRecorder : IDisposable
{
    private const int IntervalMs = 500;
    private const int MaxPerSession = 3000;
    private const float LabelMinScore = 0.30f;

    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Clean Emulador", "samples");

    private sealed record Job(byte[] Bgra, int Size, Detection[] Raw, bool[] Kept);

    private readonly BlockingCollection<Job> queue = new(4);
    private readonly Thread worker;
    private readonly Action<string>? status;
    private string? dir;
    private int saved, queued;
    private long lastAt = long.MinValue / 2;
    private bool fullWarned;

    public SampleRecorder(Action<string>? status)
    {
        this.status = status;
        worker = new Thread(Work) { IsBackground = true, Name = "Clean IA Samples" };
        worker.Start();
    }

    public string? Directory => dir;
    public int Saved => saved;

    // raw: detecções do frame em pixels da captura (0..size); kept: quais passaram no filtro.
    public void Offer(byte[] bgra, int stride, int size, IReadOnlyList<Detection> raw, IReadOnlyList<Detection> kept)
    {
        long now = Environment.TickCount64;
        if (now - lastAt < IntervalMs)
            return;
        if (saved + Volatile.Read(ref queued) >= MaxPerSession)
        {
            if (!fullWarned)
            {
                fullWarned = true;
                status?.Invoke($"Amostras: limite de {MaxPerSession} nesta sessão. Desligue e ligue a gravação pra abrir outra pasta.");
            }
            return;
        }
        lastAt = now;

        // Copia empacotada (stride = size*4) — o buffer da captura é reaproveitado no próximo frame.
        var copy = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
            Buffer.BlockCopy(bgra, y * stride, copy, y * size * 4, size * 4);
        var rawArr = raw.ToArray();
        var keptFlags = new bool[rawArr.Length];
        for (int i = 0; i < rawArr.Length; i++)
            keptFlags[i] = kept.Contains(rawArr[i]);
        if (queue.TryAdd(new Job(copy, size, rawArr, keptFlags)))
            Interlocked.Increment(ref queued);
    }

    private void Work()
    {
        try
        {
            foreach (Job job in queue.GetConsumingEnumerable())
            {
                Interlocked.Decrement(ref queued);
                try
                {
                    Save(job);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ExternalException)
                {
                    status?.Invoke("Amostras: falha ao salvar (" + e.Message + ").");
                }
            }
        }
        catch (InvalidOperationException) { /* fila encerrada */ }
    }

    private void Save(Job job)
    {
        if (dir is null)
        {
            dir = Path.Combine(Root, DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
            System.IO.Directory.CreateDirectory(Path.Combine(dir, "images"));
            System.IO.Directory.CreateDirectory(Path.Combine(dir, "labels"));
            File.WriteAllText(Path.Combine(dir, "data.yaml"),
                "# Dataset gravado pelo Clean Emulador. REVISE os rótulos antes de treinar (são pré-rótulos da IA).\n" +
                "path: .\ntrain: images\nval: images\nnames:\n  0: inimigo\n");
            File.WriteAllText(Path.Combine(dir, "preds.csv"), "arquivo,nota,x,y,largura,altura,passou_no_filtro,tamanho_captura\n");
            VisionProfiler.Log("Gravando amostras em " + dir);
        }

        string name = (saved + 1).ToString("D6", CultureInfo.InvariantCulture);
        SaveJpeg(job, Path.Combine(dir, "images", name + ".jpg"));

        var labels = new StringBuilder();
        var preds = new StringBuilder();
        float s = job.Size;
        for (int i = 0; i < job.Raw.Length; i++)
        {
            Detection d = job.Raw[i];
            preds.Append(CultureInfo.InvariantCulture,
                $"{name}.jpg,{d.Score:F3},{d.X:F1},{d.Y:F1},{d.Width:F1},{d.Height:F1},{(job.Kept[i] ? 1 : 0)},{job.Size}\n");
            if (!job.Kept[i] || d.Score < LabelMinScore)
                continue;
            float x0 = Math.Clamp(d.X, 0, s), y0 = Math.Clamp(d.Y, 0, s);
            float x1 = Math.Clamp(d.X + d.Width, 0, s), y1 = Math.Clamp(d.Y + d.Height, 0, s);
            if (x1 - x0 < 1 || y1 - y0 < 1)
                continue;
            labels.Append(CultureInfo.InvariantCulture,
                $"0 {(x0 + x1) / 2 / s:F6} {(y0 + y1) / 2 / s:F6} {(x1 - x0) / s:F6} {(y1 - y0) / s:F6}\n");
        }
        File.WriteAllText(Path.Combine(dir, "labels", name + ".txt"), labels.ToString());
        File.AppendAllText(Path.Combine(dir, "preds.csv"), preds.ToString());

        saved++;
        if (saved == 1 || saved % 25 == 0)
            status?.Invoke($"Amostras: {saved} salvas em {dir}");
    }

    private static readonly ImageCodecInfo? JpegCodec =
        ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private static void SaveJpeg(Job job, string path)
    {
        int size = job.Size;
        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppRgb);
        BitmapData data = bmp.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int y = 0; y < size; y++)
                Marshal.Copy(job.Bgra, y * size * 4, data.Scan0 + y * data.Stride, size * 4);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        if (JpegCodec is null)
        {
            bmp.Save(path, ImageFormat.Jpeg);
            return;
        }
        using var p = new EncoderParameters(1);
        p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 95L);
        bmp.Save(path, JpegCodec, p);
    }

    public void Dispose()
    {
        queue.CompleteAdding();
        worker.Join(3000);
        queue.Dispose();
    }
}
