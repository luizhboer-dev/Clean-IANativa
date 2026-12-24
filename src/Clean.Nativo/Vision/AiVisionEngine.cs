using System.Diagnostics;
using System.Drawing;

namespace Clean.Desktop.Vision;

// Laço de visão em background: captura -> inferência -> decode/NMS -> evento com detecções (em pixels da TELA).
// Laço de visão: captura → inferência → detecções → AimAssist injeta mouse delta.
internal sealed class AiVisionEngine : IDisposable
{
    private readonly object gate = new();
    private AiVisionSettings settings = AiVisionSettings.Default;
    private Thread? worker;
    private volatile bool running;
    private ManualResetEvent stop = new(false); // um por laço: o anterior nunca volta a rodar

    // detecções (coord. de tela), fps medido, centro do FOV (tela), raio do FOV.
    public event Action<IReadOnlyList<Detection>, double, Point, int>? Updated;
    public event Action<string>? Status;
    public event Action<double, double, bool, float, float>? Measured;
    public event Action<string>? Failed;

    // Fase 2: estado compartilhado para a thread do controle puxar a mira (null = só visão).
    public AimAssist? Aim { get; set; }

    public bool IsRunning => running;
    public AiVisionSettings Settings { get { lock (gate) return settings; } }

    public void Apply(AiVisionSettings next)
    {
        next = next.Normalize();
        bool restart;
        lock (gate)
        {
            // Reinicia o laço quando muda o conjunto de modelos (inclui ensemble) ou o provider.
            restart = running && (next.ExecutionProvider != settings.ExecutionProvider
                || !ModelPaths(next).SequenceEqual(ModelPaths(settings)));
            settings = next;
        }

        if (!next.Enabled)
        {
            Stop();
            return;
        }
        if (ModelPaths(next).Count == 0)
        {
            Stop();
            Failed?.Invoke("Nenhum modelo ONNX selecionado foi encontrado.");
            Status?.Invoke("Modelo não encontrado. Selecione um arquivo .onnx válido.");
            return;
        }
        if (!running)
            Start();
        else if (restart)
        {
            Stop();
            Start();
        }
    }

    private void Start()
    {
        running = true;
        var previous = worker;
        var signal = stop = new ManualResetEvent(false);
        worker = new Thread(() =>
        {
            previous?.Join(); // uma inferência longa ainda pode estar terminando
            if (!signal.WaitOne(0))
                Loop(signal);
        }) { IsBackground = true, Name = "Clean IA Vision", Priority = ThreadPriority.AboveNormal };
        worker.Start();
    }

    public void Stop()
    {
        if (!running)
            return;
        running = false;
        stop.Set();
        if (worker?.Join(1500) == true)
            worker = null;
        Updated?.Invoke(Array.Empty<Detection>(), 0, Point.Empty, 0);
    }

    private void Loop(ManualResetEvent stop)
    {
        AiVisionSettings local = Settings;
        var models = new List<YoloModel>();
        DxgiScreenCapture? dxgi = null;
        ScreenCapture? gdi = null;
        var frameTimer = Stopwatch.StartNew();
        double fps = 0;
        bool interrupted = false;

        try
        {
            foreach (string path in ModelPaths(local))
                models.Add(new YoloModel(path, local.ExecutionProvider));
            if (models.Count == 0)
            {
                running = false;
                Status?.Invoke("Modelo não encontrado. Selecione um arquivo .onnx válido.");
                return;
            }
            try
            {
                dxgi = new DxgiScreenCapture();
            }
            catch (Exception ex)
            {
                Status?.Invoke("DXGI indisponível (" + ex.Message + "); usando captura GDI.");
                gdi = new ScreenCapture();
            }
            string ens = models.Count > 1 ? $", ensemble {models.Count} modelos (união)" : "";
            Status?.Invoke($"IA ativa — provider {models[0].Provider}, captura {(dxgi is not null ? "DXGI" : "GDI")}{ens}.");
            byte[] gdiBuffer = [];
            using var pause = new PreciseTimer();
            WaitHandle[] wake = Aim is { } assist ? [stop, pause.Signal, assist.PullStarted] : [stop, pause.Signal];
            bool pulling = false, warned = false;
            int slow = 0;

            var stats = new Stopwatch();
            stats.Start();
            int statFrames = 0, statIdle = 0, statReticle = 0;
            double statDetect = 0, statWorst = 0, gpuAvgMs = 0;
            var screenDets = new List<Detection>(32);

            while (running)
            {
                if (pulling != (Aim?.Pulling == true))
                {
                    pulling = !pulling;
                    gpuAvgMs = 0; // a prioridade da GPU muda junto, e com ela o tempo da inferência
                    slow = 0;
                }
                local = Settings.For(pulling);
                GpuPriority.Apply(local.GpuPriority);
                long frameStart = Stopwatch.GetTimestamp();

                // Diagnóstico a cada 10 s: FPS real e custo da inferência (o que importa na partida).
                if (stats.ElapsedMilliseconds >= 10_000)
                {
                    double secs = stats.Elapsed.TotalSeconds;
                    VisionProfiler.Log($"visão: {statFrames / secs:F0} FPS, inferência média {(statFrames > 0 ? statDetect / statFrames : 0):F1} ms (pior {statWorst:F1}), " +
                        $"{statIdle} esperas sem frame novo, multiescala {(local.MultiScale ? "on" : "off")}, {models.Count} modelo(s), GPU {local.GpuPriority}, " +
                        $"IA ocupou {statDetect / (secs * 10):F0}% do tempo (orçamento {local.GpuBudget}%), {statReticle} caixas da mira do jogo descartadas");
                    stats.Restart();
                    statFrames = statIdle = statReticle = 0;
                    statDetect = statWorst = 0;
                }
                Rectangle region;
                byte[] buffer;
                int stride;

                if (dxgi is not null)
                {
                    // Timeout GENEROSO e fixo (não amarrado ao FPS): é só uma espera que dorme, sem gastar CPU.
                    // Com timeout curto, um pico de GPU ao atirar atrasa o frame além do prazo e a captura
                    // desistia -> caixas congelavam ao atirar. O limite de FPS é aplicado pelo sleep no fim.
                    bool captured = dxgi.TryCapture(local.CaptureSize, 150);
                    if (dxgi.Interrupted != interrupted)
                    {
                        interrupted = dxgi.Interrupted;
                        if (interrupted)
                        {
                            filter.Reset();
                            fov.Reset();
                            Updated?.Invoke(Array.Empty<Detection>(), 0, Point.Empty, 0);
                        }
                        Status?.Invoke(interrupted
                            ? "Captura de tela interrompida. A IA volta sozinha quando a tela responder."
                            : "Captura de tela retomada.");
                    }
                    if (!captured)
                    {
                        statIdle++;
                        continue; // sem imagem nova (tela estática): mantém as últimas caixas
                    }
                    region = dxgi.Region;
                    buffer = dxgi.Buffer;
                    stride = dxgi.Stride;
                }
                else
                {
                    Bitmap frame = gdi!.Capture(local.CaptureSize);
                    region = gdi.Region;
                    stride = YoloModel.BitmapToBgra(frame, ref gdiBuffer);
                    buffer = gdiBuffer;
                }

                long detectStart = Stopwatch.GetTimestamp();
                List<Detection> raw = DetectFrame(models, buffer, stride, region.Width, local);
                double detectMs = (Stopwatch.GetTimestamp() - detectStart) * 1000.0 / Stopwatch.Frequency;
                if (!running)
                    break;
                statFrames++;
                statDetect += detectMs;
                statWorst = Math.Max(statWorst, detectMs);
                // A própria arma/mãos do jogador: caixa grande encostada na borda de baixo da captura.
                // Ela não se mexe quando a câmera gira -> o assist empurrava pra ela pra sempre e a
                // calibração aprendia que o stick "não gira" (curva plana -> stick 100% -> mira pra fora).
                raw.RemoveAll(d => IsOwnWeapon(d, region.Width));
                var cand = raw;
                // A mira vermelha do jogo (anel da holográfica) também vem como "inimigo"; ao atirar ela sobe
                // com o recuo e o assist puxava pra cima. Ver ReticleFilter.
                cand = ReticleFilter.Remove(cand, buffer, stride, region.Width, out int reticleDropped);
                statReticle += reticleDropped;
                List<Detection> found = local.FalsePositiveFilter ? filter.Filter(cand, local.ConfirmScore) : cand;
                Record(local, buffer, stride, region.Width, raw, found);

                screenDets.Clear();
                foreach (Detection d in found)
                    screenDets.Add(d with { X = d.X + region.Left, Y = d.Y + region.Top });

                var center = new Point(region.Left + region.Width / 2, region.Top + region.Height / 2);
                double elapsed = frameTimer.Elapsed.TotalSeconds;
                frameTimer.Restart();
                if (elapsed > 0)
                    fps = fps * 0.8 + (1.0 / elapsed) * 0.2;

                var aimPick = fov.Update(screenDets, center.X, center.Y, local.FovRadius, local.AimHeadBias,
                    local.AutoFov, local.AutoFovScale, Environment.TickCount64);
                Measured?.Invoke(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency,
                    detectMs, aimPick.Found, aimPick.Ex, aimPick.Ey);
                Updated?.Invoke(new List<Detection>(screenDets), Math.Round(fps, 1), center, (int)MathF.Round(aimPick.Radius));
                PublishAim(aimPick.Found, aimPick.Ex, aimPick.Ey, local.FovRadius);

                // Limita ao MaxFps E ao orçamento de GPU: inferência de D ms com orçamento B% -> frame a
                // cada D·100/B ms no mínimo (o jogo fica com o resto da GPU). Média suavizada pra um pico
                // isolado não derrubar a IA. Com DXGI o próximo AcquireNextFrame pega o frame mais novo.
                gpuAvgMs = gpuAvgMs <= 0 ? detectMs : gpuAvgMs * 0.85 + detectMs * 0.15;
                double targetMs = Math.Max(1000.0 / Math.Max(1, local.MaxFps), gpuAvgMs * 100.0 / Math.Max(5, local.GpuBudget));
                double spentMs = (Stopwatch.GetTimestamp() - frameStart) * 1000.0 / Stopwatch.Frequency;
                // Acima de 70 ms entre detecções o AimAssist não aprende o jogo e puxa no modo cauteloso.
                slow = pulling && targetMs > 70 ? slow + 1 : 0;
                if (slow >= 10 && !warned)
                {
                    warned = true;
                    Status?.Invoke($"A IA está lenta para puxar a mira neste PC: {targetMs:F0} ms entre detecções. "
                        + "Use um modelo menor, aumente o limite de GPU ou desligue a IA para recuperar FPS.");
                }
                if (targetMs > spentMs)
                {
                    pause.Start(targetMs - spentMs);
                    WaitHandle.WaitAny(wake);
                }
            }
        }
        catch (Exception error)
        {
            running = false;
            Failed?.Invoke(error.Message);
            Status?.Invoke("Falha na IA: " + error.Message);
        }
        finally
        {
            foreach (YoloModel m in models)
                m.Dispose();
            dxgi?.Dispose();
            gdi?.Dispose();
            filter.Reset();
            fov.Reset();
            recorder?.Dispose();
            recorder = null;
        }
    }

    private readonly DetectionFilter filter = new();
    private readonly FovTracker fov = new();
    private SampleRecorder? recorder;

    // Uma captura -> todos os modelos, em até duas escalas, fundidos por NMS. Pixels da captura.
    //   ampla : a região capturada inteira, reduzida pra entrada do modelo (pega alvo perto/grande);
    //   nativa: recorte do centro no tamanho EXATO da entrada (1:1) — alvo longe perto da mira com
    //           todos os pixels. Caixa encostada na borda do recorte é descartada (alvo cortado ao meio:
    //           a passada ampla já vê ele inteiro).
    internal static List<Detection> DetectFrame(List<YoloModel> models, byte[] buffer, int stride, int cap, AiVisionSettings s)
    {
        var all = new List<Detection>();
        int passes = 0;
        foreach (YoloModel m in models)
        {
            all.AddRange(m.DetectRegion(buffer, stride, 0, 0, cap, cap, s.Confidence, s.NmsIou));
            passes++;
            int w = m.InputWidth, h = m.InputHeight;
            if (!s.MultiScale || cap < w * 1.25f || cap < h * 1.25f)
                continue;
            int x0 = (cap - w) / 2, y0 = (cap - h) / 2;
            const float edge = 2f;
            foreach (Detection d in m.DetectRegion(buffer, stride, x0, y0, w, h, s.Confidence, s.NmsIou))
            {
                bool cut = d.X <= x0 + edge || d.Y <= y0 + edge
                    || d.X + d.Width >= x0 + w - edge || d.Y + d.Height >= y0 + h - edge;
                if (!cut)
                    all.Add(d);
            }
            passes++;
        }
        return passes > 1 ? YoloModel.MergeUnion(all, s.NmsIou) : all;
    }

    // Conferido nas amostras gravadas na partida (12 caixas pegas, todas arma/mãos do jogador).
    internal static bool IsOwnWeapon(Detection d, int cap)
        => d.Y + d.Height >= cap - 3 && (d.Width >= cap * 0.30f || d.Height >= cap * 0.35f);

    private void Record(AiVisionSettings s, byte[] buffer, int stride, int cap, List<Detection> raw, List<Detection> kept)
    {
        if (!s.RecordSamples)
        {
            if (recorder is not null)
            {
                int n = recorder.Saved;
                string? where = recorder.Directory;
                recorder.Dispose();
                recorder = null;
                if (n > 0)
                    Status?.Invoke($"Gravação parada: {n} amostras em {where}");
            }
            return;
        }
        recorder ??= new SampleRecorder(msg => Status?.Invoke(msg));
        if (s.RecordOnlyAiming && Aim is { } a && !a.Aiming)
            return;
        recorder.Offer(buffer, stride, cap, raw, kept);
    }

    // Conjunto de modelos a rodar: ensemble (se ligado e com arquivos válidos), senão o modelo único.
    private static List<string> ModelPaths(AiVisionSettings s)
    {
        var paths = new List<string>();
        if (s.EnsembleEnabled && s.EnsembleModels is { Length: > 0 })
            paths.AddRange(s.EnsembleModels.Where(File.Exists));
        if (paths.Count == 0 && !string.IsNullOrWhiteSpace(s.ModelPath) && File.Exists(s.ModelPath))
            paths.Add(s.ModelPath);
        return paths;
    }

    // Publica o erro (px) do alvo escolhido pelo FovTracker para a thread do controle. O "span" do assist
    // continua sendo o raio configurado (o FOV automático só decide QUAL alvo, não muda o puxão).
    private void PublishAim(bool found, float ex, float ey, int fovRadius)
    {
        AimAssist? aim = Aim;
        if (aim is null)
            return;

        aim.Publish(found, ex, ey, Math.Max(1, fovRadius));

        // Diagnóstico: o que o assist mediu do jogo (ganho/curva/atraso), a cada 10 s com alvo.
        long now = Environment.TickCount64;
        if (found && aim.Enabled && now - lastAimLog >= 10_000)
        {
            lastAimLog = now;
            VisionProfiler.Log("aim calibração: " + aim.Describe());
        }
    }

    private long lastAimLog;

    public void Dispose() => Stop();
}
