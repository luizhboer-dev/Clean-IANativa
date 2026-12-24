using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Clean.Desktop.Vision;

// YOLO (Ultralytics v8/v11) ONNX. O tamanho de entrada e o layout da saída são lidos DO MODELO,
// então dá pra trocar o .onnx por outro (1 ou N classes, entrada 640/416/etc.) sem mexer no código.
// Saída esperada: [1, 4+nc, anchors] (channels-first) ou [1, anchors, 4+nc] (channels-last),
// caixa em cx,cy,w,h (pixels da entrada) + nc scores de classe. Score do alvo = maior score de classe.
internal sealed class YoloModel : IDisposable
{
    private readonly InferenceSession session;
    private readonly string inputName;
    private readonly string outputName;
    private readonly int inW;
    private readonly int inH;
    private readonly DenseTensor<float> input;
    private readonly List<NamedOnnxValue> inputs;
    // Um redimensionador por tamanho de região (passada ampla e recorte nativo têm tamanhos diferentes).
    private readonly List<Resampler> resamplers = [];

    public int InputWidth => inW;
    public int InputHeight => inH;

    // Layout da saída, descoberto no primeiro Run (dims reais) e cacheado.
    private int outChannels = -1;
    private int outAnchors = -1;
    private int outClasses = -1;
    private bool channelsFirst;
    private bool decodeLogged;

    private string gpuProviderLabel = "CPU (fallback)";

    public string Provider { get; }

    public YoloModel(string modelPath, string provider)
    {
        session = provider == "cpu" ? CreateCpu(modelPath) : CreateGpuWithRetry(modelPath);
        Provider = provider == "cpu" ? "CPU" : gpuProviderLabel;
        inputName = session.InputMetadata.Keys.First();
        outputName = session.OutputMetadata.Keys.First();

        // Tamanho de entrada do próprio modelo: [1,3,H,W]. Se for dinâmico (-1), usa 640.
        int[] dims = session.InputMetadata[inputName].Dimensions;
        inH = dims.Length == 4 && dims[2] > 0 ? dims[2] : 640;
        inW = dims.Length == 4 && dims[3] > 0 ? dims[3] : 640;
        VisionProfiler.Log($"Modelo: entrada {inputName}[{string.Join(',', dims)}] -> usando {inW}x{inH}; saída {outputName}.");

        input = new DenseTensor<float>([1, 3, inH, inW]);
        inputs = [NamedOnnxValue.CreateFromTensor(inputName, input)];
    }

    // Config de baixa CPU: o maior vilão é o thread pool do ORT ficar em "spin-wait" enquanto a GPU
    // processa (queima ~meio núcleo à toa). Desligar o spin resolve. ORT_SEQUENTIAL + sem memory pattern
    // são exigências do DirectML EP.
    private static SessionOptions BuildOptions()
    {
        var options = new SessionOptions
        {
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            EnableMemoryPattern = false,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = 1,
            InterOpNumThreads = 1
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        options.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
        return options;
    }

    // No processo do app (que hospeda o WebView2) o adaptador 0 pode ser o de software (Basic Render/WARP),
    // e o DML falha nele com 887A0004. Então enumeramos os adaptadores e tentamos a GPU real primeiro.
    private InferenceSession CreateGpuWithRetry(string modelPath)
    {
        foreach (int dev in EnumerateAdapterIndices())
        {
            var options = BuildOptions();
            try
            {
                options.AppendExecutionProvider_DML(dev);
                var sessionTry = new InferenceSession(modelPath, options);
                gpuProviderLabel = $"DirectML (adaptador {dev})";
                VisionProfiler.Log($"DirectML OK no adaptador {dev}.");
                return sessionTry;
            }
            catch (Exception error)
            {
                options.Dispose();
                VisionProfiler.Log($"DML adaptador {dev} falhou: {error.Message.Split('\n')[0]}");
            }
        }

        VisionProfiler.Log("DirectML indisponível em todos os adaptadores -> CPU (fallback).");
        gpuProviderLabel = "CPU (fallback)";
        return CreateCpu(modelPath);
    }

    // Índices de adaptadores DXGI, GPUs reais (mais VRAM) primeiro, software por último.
    private static List<int> EnumerateAdapterIndices()
    {
        var hardware = new List<(int index, long vram)>();
        var software = new List<int>();
        try
        {
            using var factory = Vortice.DXGI.DXGI.CreateDXGIFactory1<Vortice.DXGI.IDXGIFactory1>();
            for (int i = 0; ; i++)
            {
                SharpGen.Runtime.Result r = factory.EnumAdapters1((uint)i, out Vortice.DXGI.IDXGIAdapter1? adapter);
                if (r.Failure || adapter is null)
                    break;
                using (adapter)
                {
                    var desc = adapter.Description1;
                    bool isSoftware = (desc.Flags & Vortice.DXGI.AdapterFlags.Software) != 0;
                    long vram = (long)(ulong)desc.DedicatedVideoMemory;
                    VisionProfiler.Log($"Adaptador {i}: {desc.Description.Trim()} VRAM={vram / 1024 / 1024}MB software={isSoftware}");
                    if (isSoftware)
                        software.Add(i);
                    else
                        hardware.Add((i, vram));
                }
            }
        }
        catch (Exception e)
        {
            VisionProfiler.Log("Enumeração de adaptadores falhou: " + e.Message);
        }

        var order = hardware.OrderByDescending(a => a.vram).Select(a => a.index).ToList();
        order.AddRange(software);
        if (order.Count == 0)
            order.Add(0); // sem enumeração: tenta o padrão
        return order;
    }

    private static InferenceSession CreateCpu(string modelPath) => new(modelPath, BuildOptions());

    // Roda o modelo numa REGIÃO (x0,y0,w,h) do buffer BGRA. Detecções em pixels do BUFFER inteiro.
    // Região do tamanho da entrada do modelo = escala 1:1 (nada de reduzir: alvo longe mantém os pixels).
    public List<Detection> DetectRegion(byte[] bgra, int stride, int x0, int y0, int w, int h, float confidence, float nmsIou)
    {
        Resampler? rs = resamplers.Find(r => r.Matches(w, h));
        if (rs is null)
        {
            rs = new Resampler(w, h, inW, inH);
            resamplers.Add(rs);
        }
        rs.Run(bgra, stride, x0, y0, input.Buffer.Span);
        List<Detection> found = RunAndDecode(w, h, confidence, nmsIou);
        if (x0 != 0 || y0 != 0)
            for (int i = 0; i < found.Count; i++)
                found[i] = found[i] with { X = found[i].X + x0, Y = found[i].Y + y0 };
        return found;
    }

    // Captura GDI (fallback): converte o bitmap para BGRA empacotado, pra usar o mesmo caminho do DXGI.
    public static int BitmapToBgra(Bitmap bitmap, ref byte[] buffer)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        BitmapData data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = bitmap.Width * 4;
            if (buffer.Length != stride * bitmap.Height)
                buffer = new byte[stride * bitmap.Height];
            for (int y = 0; y < bitmap.Height; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, buffer, y * stride, stride);
            return stride;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private List<Detection> RunAndDecode(int regionW, int regionH, float confidence, float nmsIou)
    {
        using var results = session.Run(inputs);
        var output = (DenseTensor<float>)results.First().AsTensor<float>();
        ReadOnlySpan<int> dims = output.Dimensions;

        if (outChannels < 0)
            DiscoverLayout(dims);

        int channels = outChannels, anchors = outAnchors, classes = outClasses;
        if (channels < 5 || anchors <= 0)
            return []; // layout não reconhecido (já logado)

        // Caixa em pixels da ENTRADA do modelo -> pixels da região.
        float mtcX = (float)regionW / inW;
        float mtcY = (float)regionH / inH;
        ReadOnlySpan<float> data = output.Buffer.Span;

        var raw = new List<Detection>(64);
        if (channelsFirst)
        {
            // element(c, i) = c*anchors + i
            int cxOff = 0, cyOff = anchors, wOff = 2 * anchors, hOff = 3 * anchors, clsOff = 4 * anchors;
            for (int i = 0; i < anchors; i++)
            {
                float score = data[clsOff + i];
                for (int c = 1; c < classes; c++)
                {
                    float s = data[clsOff + c * anchors + i];
                    if (s > score) score = s;
                }
                if (score < confidence)
                    continue;
                AddBox(raw, data[cxOff + i], data[cyOff + i], data[wOff + i], data[hOff + i], score, mtcX, mtcY);
            }
        }
        else
        {
            // element(i, c) = i*channels + c
            for (int i = 0; i < anchors; i++)
            {
                int off = i * channels;
                float score = data[off + 4];
                for (int c = 5; c < channels; c++)
                {
                    float s = data[off + c];
                    if (s > score) score = s;
                }
                if (score < confidence)
                    continue;
                AddBox(raw, data[off], data[off + 1], data[off + 2], data[off + 3], score, mtcX, mtcY);
            }
        }

        return NonMaxSuppression(raw, nmsIou);
    }

    private static void AddBox(List<Detection> raw, float cx, float cy, float w, float h, float score, float mtcX, float mtcY)
    {
        cx *= mtcX; w *= mtcX;
        cy *= mtcY; h *= mtcY;
        raw.Add(new Detection(cx - w / 2f, cy - h / 2f, w, h, score));
    }

    private void DiscoverLayout(ReadOnlySpan<int> dims)
    {
        if (dims.Length != 3)
        {
            VisionProfiler.Log($"Saída inesperada [{DimsText(dims)}]: esperado 3 dimensões (YOLO v8/v11). Detecção desligada.");
            outChannels = 0;
            outAnchors = 0;
            outClasses = 0;
            return;
        }

        int d1 = dims[1], d2 = dims[2];
        channelsFirst = d1 <= d2;        // v8: [1, 4+nc, anchors]; transposto: [1, anchors, 4+nc]
        outChannels = channelsFirst ? d1 : d2;
        outAnchors = channelsFirst ? d2 : d1;
        outClasses = outChannels - 4;
        if (!decodeLogged)
        {
            VisionProfiler.Log($"Saída [{DimsText(dims)}] -> canais={outChannels} anchors={outAnchors} classes={outClasses} ({(channelsFirst ? "channels-first" : "channels-last")}).");
            if (outClasses < 1)
                VisionProfiler.Log("Modelo com formato não suportado (canais < 5). Use um export YOLO v8/v11.");
            decodeLogged = true;
        }
    }

    private static string DimsText(ReadOnlySpan<int> dims)
    {
        var parts = new string[dims.Length];
        for (int i = 0; i < dims.Length; i++)
            parts[i] = dims[i].ToString();
        return string.Join(',', parts);
    }

    // Funde a UNIÃO de detecções de vários modelos (ensemble), removendo as sobrepostas por NMS.
    public static List<Detection> MergeUnion(List<Detection> union, float iouThreshold)
        => NonMaxSuppression(union, iouThreshold);

    private static List<Detection> NonMaxSuppression(List<Detection> detections, float iouThreshold)
    {
        detections.Sort(static (a, b) => b.Score.CompareTo(a.Score));
        var keep = new List<Detection>(detections.Count);
        foreach (Detection candidate in detections)
        {
            bool overlaps = false;
            foreach (Detection kept in keep)
            {
                if (IntersectionOverUnion(candidate, kept) > iouThreshold)
                {
                    overlaps = true;
                    break;
                }
            }
            if (!overlaps)
                keep.Add(candidate);
            if (keep.Count >= 64)
                break;
        }
        return keep;
    }

    private static float IntersectionOverUnion(Detection a, Detection b)
    {
        float left = MathF.Max(a.X, b.X);
        float top = MathF.Max(a.Y, b.Y);
        float right = MathF.Min(a.X + a.Width, b.X + b.Width);
        float bottom = MathF.Min(a.Y + a.Height, b.Y + b.Height);
        float w = right - left;
        float h = bottom - top;
        if (w <= 0f || h <= 0f)
            return 0f;
        float intersection = w * h;
        float union = a.Width * a.Height + b.Width * b.Height - intersection;
        return union > 0f ? intersection / union : 0f;
    }

    public void Dispose()
    {
        session.Dispose();
    }
}
