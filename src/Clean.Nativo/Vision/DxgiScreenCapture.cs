using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Clean.Desktop.Vision;

// Captura de baixa latência via DXGI Desktop Duplication: copia só o recorte central na GPU e mapeia
// para a CPU. O formato do frame é LIDO do próprio desktop e convertido para BGRA 8-bit — assim HDR
// (FSR4: R16G16B16A16_Float scRGB ou R10G10B10A2) não deixa a IA cega. Buffer sempre BGRA empacotado.
internal sealed class DxgiScreenCapture : IDisposable
{
    // sRGB OETF (0..1 linear -> 8-bit), pra converter HDR scRGB (linear) numa imagem "normal" pro modelo.
    private static readonly byte[] SrgbLut = BuildSrgbLut();

    private ID3D11Device device = null!;
    private ID3D11DeviceContext context = null!;
    private IDXGIOutputDuplication? duplication;
    private bool firstFrame;         // a primeira imagem vale mesmo sem apresentação nova
    private long retryAt;
    private const int RetryMs = 250;
    private ID3D11Texture2D? staging;
    private int stagingSize;
    private Format stagingFormat = Format.Unknown;
    private int formatKind;          // 0 BGRA8, 1 RGBA8, 2 R10G10B10A2, 3 RGBA16F, 4 desconhecido
    private bool formatLogged;
    private int screenWidth;
    private int screenHeight;

    public byte[] Buffer { get; private set; } = [];
    public int Stride { get; private set; }
    public Rectangle Region { get; private set; }

    // A captura caiu (troca de resolução, tela segura do UAC, driver de vídeo reiniciado) e ainda não voltou.
    public bool Interrupted => duplication is null;

    public DxgiScreenCapture()
    {
        try { Initialize(); }
        catch { Release(); throw; }
    }

    private static byte[] BuildSrgbLut()
    {
        var t = new byte[1025];
        for (int i = 0; i <= 1024; i++)
        {
            double l = i / 1024.0;
            double s = l <= 0.0031308 ? 12.92 * l : 1.055 * Math.Pow(l, 1 / 2.4) - 0.055;
            t[i] = (byte)Math.Clamp((int)Math.Round(s * 255), 0, 255);
        }
        return t;
    }

    private void Initialize()
    {
#pragma warning disable CS8625 // adapter nulo = adaptador padrão com DriverType.Hardware
        Result result = D3D11.D3D11CreateDevice(null, DriverType.Hardware,
            DeviceCreationFlags.BgraSupport, null, out device!, out context!);
#pragma warning restore CS8625
        result.CheckError();

        using IDXGIDevice dxgiDevice = device.QueryInterface<IDXGIDevice>();
        using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
        adapter.EnumOutputs(0, out IDXGIOutput? outputMaybe).CheckError();
        using IDXGIOutput output = outputMaybe!;
        using IDXGIOutput1 output1 = output.QueryInterface<IDXGIOutput1>();

        OutputDescription desc = output.Description;
        screenWidth = desc.DesktopCoordinates.Right - desc.DesktopCoordinates.Left;
        screenHeight = desc.DesktopCoordinates.Bottom - desc.DesktopCoordinates.Top;

        duplication = output1.DuplicateOutput(device);
        firstFrame = true;
    }

    private void EnsureStaging(int captureSize, Format format)
    {
        if (staging is not null && stagingSize == captureSize && stagingFormat == format)
            return;
        staging?.Dispose();
        staging = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)captureSize,
            Height = (uint)captureSize,
            MipLevels = 1,
            ArraySize = 1,
            Format = format, // IGUAL à origem, senão o CopySubresourceRegion falha
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        });
        stagingSize = captureSize;
        stagingFormat = format;
        formatKind = ClassifyFormat(format);
        if (!formatLogged)
        {
            VisionProfiler.Log($"Captura DXGI: formato {format} -> BGRA (kind {formatKind}).");
            formatLogged = true;
        }
    }

    private static int ClassifyFormat(Format f) => f switch
    {
        Format.B8G8R8A8_UNorm or Format.B8G8R8A8_UNorm_SRgb or Format.B8G8R8A8_Typeless => 0,
        Format.R8G8B8A8_UNorm or Format.R8G8B8A8_UNorm_SRgb or Format.R8G8B8A8_Typeless => 1,
        Format.R10G10B10A2_UNorm or Format.R10G10B10A2_Typeless => 2,
        Format.R16G16B16A16_Float or Format.R16G16B16A16_Typeless => 3,
        _ => 4
    };

    // true: há um frame novo em Buffer (BGRA). false: sem mudança ou captura interrompida (ver Interrupted).
    public bool TryCapture(int captureSize, int timeoutMs)
    {
        if (duplication is null && !TryRestore(timeoutMs))
            return false;

        captureSize = Math.Min(captureSize, Math.Min(screenWidth, screenHeight));
        int left = (screenWidth - captureSize) / 2;
        int top = (screenHeight - captureSize) / 2;
        Region = new Rectangle(left, top, captureSize, captureSize);

        Result result = duplication!.AcquireNextFrame((uint)timeoutMs, out OutduplFrameInfo info, out IDXGIResource? resource);
        if (result == Vortice.DXGI.ResultCode.WaitTimeout)
            return false;
        if (result.Failure)
        {
            resource?.Dispose();
            Lose(result.Description);
            return false;
        }

        // Só o cursor mudou: a imagem é a mesma, então a IA não precisa rodar de novo.
        if (info.LastPresentTime == 0 && !firstFrame)
        {
            resource?.Dispose();
            ReleaseFrame();
            return false;
        }

        try
        {
            using ID3D11Texture2D texture = resource!.QueryInterface<ID3D11Texture2D>();
            EnsureStaging(captureSize, texture.Description.Format);
            var box = new Box(left, top, 0, left + captureSize, top + captureSize, 1);
            context.CopySubresourceRegion(staging!, 0, 0, 0, 0, texture, 0, box);

            MappedSubresource map = context.Map(staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                ConvertToBgra(map.DataPointer, (int)map.RowPitch, captureSize);
            }
            finally
            {
                context.Unmap(staging!, 0);
            }
        }
        catch (SharpGenException error)
        {
            resource!.Dispose();
            Lose(error.Message);
            return false;
        }
        resource!.Dispose();
        ReleaseFrame();
        firstFrame = false;
        return true;
    }

    // Converte o recorte mapeado (qualquer formato suportado) para BGRA 8-bit empacotado em Buffer.
    private unsafe void ConvertToBgra(IntPtr srcPtr, int rowPitch, int cap)
    {
        int outStride = cap * 4;
        int needed = outStride * cap;
        if (Buffer.Length != needed)
            Buffer = new byte[needed];
        Stride = outStride;

        byte* src0 = (byte*)srcPtr;
        byte[] lut = SrgbLut;
        fixed (byte* dst0 = Buffer)
        fixed (byte* lutPtr = lut)
        {
            for (int y = 0; y < cap; y++)
            {
                byte* s = src0 + (long)y * rowPitch;
                byte* d = dst0 + (long)y * outStride;
                switch (formatKind)
                {
                    case 0: // BGRA8: já está no formato de saída
                        Unsafe.CopyBlock(d, s, (uint)outStride);
                        break;
                    case 1: // RGBA8: troca R<->B
                        for (int x = 0; x < cap; x++)
                        {
                            byte* p = s + x * 4;
                            byte* o = d + x * 4;
                            o[0] = p[2]; o[1] = p[1]; o[2] = p[0]; o[3] = p[3];
                        }
                        break;
                    case 2: // R10G10B10A2_UNorm (já codificado): escala 10->8 bits
                        for (int x = 0; x < cap; x++)
                        {
                            uint v = *(uint*)(s + x * 4);
                            byte* o = d + x * 4;
                            o[0] = (byte)(((v >> 20) & 0x3FF) * 255 / 1023); // B
                            o[1] = (byte)(((v >> 10) & 0x3FF) * 255 / 1023); // G
                            o[2] = (byte)((v & 0x3FF) * 255 / 1023);         // R
                            o[3] = 255;
                        }
                        break;
                    case 3: // R16G16B16A16_Float (scRGB linear): clampa e aplica sRGB via LUT
                        for (int x = 0; x < cap; x++)
                        {
                            byte* p = s + x * 8;
                            byte* o = d + x * 4;
                            o[0] = ToSrgb(p + 4, lutPtr); // B
                            o[1] = ToSrgb(p + 2, lutPtr); // G
                            o[2] = ToSrgb(p, lutPtr);     // R
                            o[3] = 255;
                        }
                        break;
                    default: // desconhecido: melhor esforço, trata como BGRA8
                        Unsafe.CopyBlock(d, s, (uint)Math.Min(outStride, rowPitch));
                        break;
                }
            }
        }
    }

    private static unsafe byte ToSrgb(byte* halfPtr, byte* lut)
    {
        float f = (float)Unsafe.ReadUnaligned<Half>(halfPtr);
        if (f <= 0f) return lut[0];
        if (f >= 1f) return lut[1024];
        return lut[(int)(f * 1024f)];
    }

    internal void Lose(string reason)
    {
        VisionProfiler.Log("Captura DXGI interrompida: " + reason.Trim());
        Release();
        retryAt = Environment.TickCount64 + RetryMs;
    }

    // Se a captura caiu durante o uso da imagem, o erro aparece ao devolvê-la.
    private void ReleaseFrame()
    {
        try { duplication!.ReleaseFrame(); }
        catch (SharpGenException error) { Lose(error.Message); }
    }

    // O Windows recusa a duplicação enquanto a tela está trocando de modo; insiste até ela voltar.
    private bool TryRestore(int timeoutMs)
    {
        long wait = retryAt - Environment.TickCount64;
        if (wait > 0)
        {
            Thread.Sleep((int)Math.Min(wait, timeoutMs));
            return false;
        }
        try
        {
            Initialize();
            VisionProfiler.Log("Captura DXGI retomada.");
            return true;
        }
        catch (SharpGenException)
        {
            Release();
            retryAt = Environment.TickCount64 + RetryMs;
            return false;
        }
    }

    private void Release()
    {
        duplication?.Dispose();
        duplication = null;
        staging?.Dispose();
        staging = null;
        stagingSize = 0;
        stagingFormat = Format.Unknown;
        context?.Dispose();
        context = null!;
        device?.Dispose();
        device = null!;
    }

    public void Dispose() => Release();
}
