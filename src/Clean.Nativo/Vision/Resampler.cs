using System.Numerics;

namespace Clean.Desktop.Vision;

// Redimensiona uma região de um buffer BGRA para o tensor NCHW float (R,G,B /255) do modelo.
// Por eixo: REDUZINDO usa média de ÁREA (cada pixel do modelo é a média ponderada de todos os pixels de
// origem que ele cobre — alvo fino/pequeno não some nem serrilha, em qualquer escala); AMPLIANDO ou 1:1
// usa bilinear (1:1 vira cópia exata). Separável: passada horizontal num buffer float, depois vertical.
internal sealed class Resampler
{
    private readonly int srcW, srcH, dstW, dstH;
    private readonly Axis ax, ay;
    private readonly float[] tmp; // srcH linhas × dstW × 3 canais (R,G,B)

    public Resampler(int srcW, int srcH, int dstW, int dstH)
    {
        this.srcW = srcW;
        this.srcH = srcH;
        this.dstW = dstW;
        this.dstH = dstH;
        ax = new Axis(srcW, dstW);
        ay = new Axis(srcH, dstH);
        tmp = new float[srcH * dstW * 3];
    }

    public bool Matches(int w, int h) => w == srcW && h == srcH;

    // Taps de um eixo: para cada pixel de destino, o primeiro pixel de origem, quantos e os pesos (soma 1).
    internal sealed class Axis
    {
        public readonly int[] Start;
        public readonly int[] Count;
        public readonly float[] Weight; // [dst * MaxTaps + k]
        public readonly int MaxTaps;

        public Axis(int src, int dst)
        {
            Start = new int[dst];
            Count = new int[dst];
            if (src > dst)
            {
                double s = (double)src / dst;
                MaxTaps = (int)Math.Ceiling(s) + 1;
                Weight = new float[dst * MaxTaps];
                for (int m = 0; m < dst; m++)
                {
                    double a = m * s, b = (m + 1) * s;
                    int i0 = (int)Math.Floor(a);
                    int i1 = Math.Min(src, (int)Math.Ceiling(b)); // exclusivo
                    Start[m] = i0;
                    Count[m] = i1 - i0;
                    double sum = 0;
                    for (int i = i0; i < i1; i++)
                    {
                        double ov = Math.Min(b, i + 1) - Math.Max(a, i);
                        Weight[m * MaxTaps + (i - i0)] = (float)ov;
                        sum += ov;
                    }
                    for (int k = 0; k < Count[m]; k++)
                        Weight[m * MaxTaps + k] = (float)(Weight[m * MaxTaps + k] / sum);
                }
            }
            else
            {
                MaxTaps = 2;
                Weight = new float[dst * 2];
                double s = (double)src / dst;
                for (int m = 0; m < dst; m++)
                {
                    double f = (m + 0.5) * s - 0.5;
                    f = Math.Clamp(f, 0, src - 1);
                    int i0 = (int)f;
                    double w1 = f - i0;
                    Start[m] = i0;
                    if (i0 + 1 < src && w1 > 1e-6)
                    {
                        Count[m] = 2;
                        Weight[m * 2] = (float)(1 - w1);
                        Weight[m * 2 + 1] = (float)w1;
                    }
                    else
                    {
                        Count[m] = 1;
                        Weight[m * 2] = 1f;
                    }
                }
            }
        }
    }

    // bgra: buffer BGRA empacotado (stride em bytes); região (x0,y0,srcW,srcH). dst: tensor [3, dstH, dstW].
    public unsafe void Run(byte[] bgra, int stride, int x0, int y0, Span<float> dst)
    {
        const float inv255 = 1f / 255f;
        int plane = dstW * dstH;
        if (srcW == dstW && srcH == dstH)
        {
            Copy(bgra, stride, x0, y0, dst, plane);
            return;
        }
        int rowLength = dstW * 3;
        int mx = ax.MaxTaps, my = ay.MaxTaps;
        fixed (byte* src = bgra)
        fixed (float* t = tmp)
        fixed (float* d = dst)
        fixed (int* xs = ax.Start, xc = ax.Count, ys = ay.Start, yc = ay.Count)
        fixed (float* xw = ax.Weight, yw = ay.Weight)
        {
            // Horizontal: cada linha da região -> dstW pixels.
            for (int y = 0; y < srcH; y++)
            {
                byte* row = src + (long)(y0 + y) * stride + (long)x0 * 4;
                float* o = t + (long)y * dstW * 3;
                for (int m = 0; m < dstW; m++)
                {
                    byte* p = row + xs[m] * 4;
                    float* w = xw + m * mx;
                    float r = 0, g = 0, b = 0;
                    for (int k = 0; k < xc[m]; k++, p += 4)
                    {
                        float wk = w[k];
                        b += p[0] * wk;
                        g += p[1] * wk;
                        r += p[2] * wk;
                    }
                    o[m * 3] = r;
                    o[m * 3 + 1] = g;
                    o[m * 3 + 2] = b;
                }
            }
            // Vertical: soma as linhas de origem (SIMD) e separa nos planos R, G, B do tensor.
            float* sum = stackalloc float[rowLength];
            for (int n = 0; n < dstH; n++)
            {
                float* w = yw + n * my;
                int s0 = ys[n], cnt = yc[n];
                float* outR = d + n * dstW, outG = outR + plane, outB = outG + plane;
                new Span<float>(sum, rowLength).Clear();
                for (int k = 0; k < cnt; k++)
                    AddRow(sum, t + (long)(s0 + k) * rowLength, w[k], rowLength);
                for (int m = 0; m < dstW; m++)
                {
                    float* c = sum + m * 3;
                    outR[m] = c[0] * inv255;
                    outG[m] = c[1] * inv255;
                    outB[m] = c[2] * inv255;
                }
            }
        }
    }

    private static unsafe void AddRow(float* sum, float* row, float weight, int length)
    {
        var weights = new Vector<float>(weight);
        int i = 0;
        for (; i <= length - Vector<float>.Count; i += Vector<float>.Count)
            (Vector.Load(sum + i) + Vector.Load(row + i) * weights).Store(sum + i);
        for (; i < length; i++)
            sum[i] += row[i] * weight;
    }

    // Região do tamanho da entrada do modelo: só troca o formato, sem redimensionar.
    private static readonly float[] Normalized = Enumerable.Range(0, 256).Select(value => value * (1f / 255f)).ToArray();

    private unsafe void Copy(byte[] bgra, int stride, int x0, int y0, Span<float> dst, int plane)
    {
        fixed (byte* src = bgra)
        fixed (float* d = dst, table = Normalized)
        {
            for (int y = 0; y < srcH; y++)
            {
                byte* p = src + (long)(y0 + y) * stride + (long)x0 * 4;
                float* outR = d + y * dstW, outG = outR + plane, outB = outG + plane;
                for (int x = 0; x < srcW; x++, p += 4)
                {
                    outR[x] = table[p[2]];
                    outG[x] = table[p[1]];
                    outB[x] = table[p[0]];
                }
            }
        }
    }
}
