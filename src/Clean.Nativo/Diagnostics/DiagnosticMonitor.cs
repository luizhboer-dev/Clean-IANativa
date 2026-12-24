namespace Clean.Desktop;

internal sealed record DiagnosticPreferences(bool Enabled = true, bool Notifications = true);
internal sealed record DiagnosticIssue(string Code, string Severity, string Confidence, string Title,
    string Evidence, string Suggestion, string Page, long FirstSeen, long LastSeen, bool Active);
internal sealed record DiagnosticMetrics(int Reports, int MovingReports, double InputIntervalMs,
    double DeliveryP95Ms, double ReportP95Ms, double SaturationPercent, double VisionFps,
    double InferenceMs, int Overshoots, double OppositionPercent, int BadCalibrationReports,
    double OutputSaturationPercent = 0);
internal sealed record DiagnosticSnapshot(string Status, DiagnosticMetrics Metrics,
    DiagnosticIssue[] Issues, DiagnosticIssue[] History, DiagnosticIssue? Notification);
internal sealed record DiagnosticContext
{
    public bool Capturing { get; init; }
    public bool VisionEnabled { get; init; }
    public bool VisionRunning { get; init; }
    public bool VisionLimited { get; init; }
    public bool AimEnabled { get; init; }
    public bool Dynamic { get; init; }
    public int Force { get; init; }
    public int ForceMax { get; init; }
    public bool WindowsInput { get; init; }
    public bool ExclusiveInput { get; init; }
}

internal sealed class DiagnosticMonitor
{
    private readonly object gate = new();
    private readonly Samples inputGaps = new(), delivery = new(), ticks = new(2048);
    private readonly Dictionary<string, int> streaks = [];
    private readonly Dictionary<string, DiagnosticIssue> active = [];
    private readonly Dictionary<string, long> lastNotified = [];
    private readonly List<DiagnosticIssue> history = [];
    private DiagnosticMetrics metrics = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
    private double lastInput = double.NegativeInfinity, lastReport = double.NegativeInfinity;
    private double lastSeenTarget = double.NegativeInfinity;
    private double previousErrorX, previousErrorY, lastCorrection, lastUser, lastVision;
    private int reports, moving, saturated, opposed, assisted, tails, badCalibration, visionFrames, crossings, outputSaturated;
    private double inferenceTotal, windowStart = double.NaN;
    private double captureStarted;
    private bool aiming, observing;
    private long lastToast = long.MinValue / 2;
    private volatile bool enabled = true;

    public void SetEnabled(bool value)
    {
        lock (gate)
        {
            enabled = value;
            ResetWindow();
            streaks.Clear();
            foreach (string code in active.Keys.ToArray()) Resolve(code, active[code].LastSeen);
            observing = false;
        }
    }

    public void ObserveVision(double nowMs, double inferenceMs, bool found, float errorX, float errorY)
    {
        if (!enabled) return;
        lock (gate)
        {
            visionFrames++;
            inferenceTotal += Math.Max(0, inferenceMs);
            lastVision = nowMs;
            if (found && aiming && nowMs - lastReport < 80 && nowMs - lastInput > 150
                && lastUser < 500 && lastCorrection > 500 && nowMs - lastSeenTarget < 150)
            {
                double jump = Math.Sqrt(Math.Pow(errorX - previousErrorX, 2) + Math.Pow(errorY - previousErrorY, 2));
                bool crossX = Math.Abs(errorX) > 8 && Math.Abs(previousErrorX) > 8
                    && Math.Abs(errorY) < 30 && Math.Abs(previousErrorY) < 30
                    && Math.Sign(errorX) != Math.Sign(previousErrorX);
                bool crossY = Math.Abs(errorY) > 8 && Math.Abs(previousErrorY) > 8
                    && Math.Abs(errorX) < 30 && Math.Abs(previousErrorX) < 30
                    && Math.Sign(errorY) != Math.Sign(previousErrorY);
                if (jump < 45 && (crossX || crossY)) crossings++;
            }
            if (found)
            {
                previousErrorX = errorX;
                previousErrorY = errorY;
                lastSeenTarget = nowMs;
            }
        }
    }

    public void ReportFailure(string code, string title, string evidence, string suggestion, string page, long nowMs)
    {
        if (!enabled) return;
        lock (gate) Update(new(code, "error", "alta", title, evidence, suggestion, page, nowMs, nowMs, true));
    }

    public void ClearHistory()
    {
        lock (gate) history.Clear();
    }

    public DiagnosticSnapshot Evaluate(long nowMs, DiagnosticContext context)
    {
        lock (gate)
        {
            bool playing = enabled && context.Capturing;
            if (playing != observing)
            {
                observing = playing;
                ResetWindow();
                streaks.Clear();
                windowStart = nowMs;
                captureStarted = nowMs;
                foreach (string code in active.Keys.Where(k => !k.StartsWith("fault-")).ToArray()) Resolve(code, nowMs);
            }
            if (double.IsNaN(windowStart)) windowStart = nowMs;
            if (nowMs - windowStart >= 2000)
            {
                double seconds = Math.Max(.001, (nowMs - windowStart) / 1000);
                metrics = new(reports, moving, inputGaps.Percentile(.5), delivery.Percentile(.95),
                    ticks.Percentile(.95), Percent(saturated, moving),
                    visionFrames / seconds, visionFrames == 0 ? 0 : inferenceTotal / visionFrames,
                    crossings, Percent(opposed, assisted), badCalibration, Percent(outputSaturated, reports));
                var seen = new HashSet<string>();
                void Rule(string code, bool condition, int windows, string severity, string confidence,
                    string title, string evidence, string suggestion, string page)
                {
                    condition &= enabled;
                    seen.Add(code);
                    int count = condition ? streaks.GetValueOrDefault(code) + 1 : 0;
                    streaks[code] = count;
                    if (count >= windows)
                        Update(new(code, severity, confidence, title, evidence, suggestion, page, nowMs, nowMs, true));
                    else if (!condition) Resolve(code, nowMs);
                }
                bool enough = playing && reports >= 100;
                double visionAge = Math.Max(0, nowMs - Math.Max(lastVision, captureStarted));
                Rule("vision-slow", enough && context.VisionEnabled && !context.VisionLimited && visionFrames >= 5 && moving >= 30
                    && metrics.VisionFps < 15, 3, "warning", "alta",
                    "A visão está atualizando poucas vezes por segundo", $"Visão medida: {metrics.VisionFps:F1} FPS; inferência média: {metrics.InferenceMs:F1} ms.",
                    "Experimente um modelo menor, desative ensemble/multiescala ou reduza a região capturada.", "ia");
                Rule("vision-stale", enough && context.VisionEnabled && context.AimEnabled && moving >= 30
                    && visionAge > 1500, 3, "warning", "alta",
                    "A visão não está entregando quadros recentes", $"Sem quadro de visão novo há {visionAge / 1000:F1} s durante movimento.",
                    "Confira se a visão está ativa e se o modelo carregou. Desative e reative a visão.", "ia");
                Rule("dynamic-range", context.VisionEnabled && context.AimEnabled && context.Dynamic && context.ForceMax < context.Force, 2, "warning", "alta",
                    "A faixa de força dinâmica está invertida", $"Força base: {context.Force}%; máxima: {context.ForceMax}%. A implementação usa a base como mínimo.",
                    "Deixe Força máxima igual ou acima da Força base para a dinâmica ter espaço para variar.", "ia");
                foreach (string code in active.Keys.Where(k => !k.StartsWith("fault-") && !seen.Contains(k)).ToArray()) Resolve(code, nowMs);
                if (context.VisionRunning && visionFrames > 0) Resolve("fault-vision", nowMs);
                if (playing && context.ExclusiveInput) Resolve("fault-input", nowMs);
                ResetCounters();
                windowStart = nowMs;
            }
            DiagnosticIssue? notification = null;
            if (enabled && nowMs - lastToast >= 45000)
            {
                notification = active.Values.Where(i => i.Severity != "info"
                    && nowMs - lastNotified.GetValueOrDefault(i.Code, long.MinValue / 2) >= 180000)
                    .OrderBy(i => i.Severity == "error" ? 0 : 1).ThenBy(i => i.FirstSeen).FirstOrDefault();
                if (notification is not null)
                {
                    lastNotified[notification.Code] = nowMs;
                    lastToast = nowMs;
                }
            }
            string status = !enabled ? "Pausado" : !playing ? "Aguardando captura" : reports < 100
                && metrics.Reports < 100 ? "Coletando sinais" : "Monitorando";
            return new(status, metrics, active.Values.OrderBy(i => i.Severity == "error" ? 0 : i.Severity == "warning" ? 1 : 2).ToArray(),
                history.AsEnumerable().Reverse().ToArray(), notification);
        }
    }

    private void Update(DiagnosticIssue issue)
    {
        if (active.TryGetValue(issue.Code, out var existing)) issue = issue with { FirstSeen = existing.FirstSeen };
        else
        {
            history.Add(issue);
            if (history.Count > 40) history.RemoveAt(0);
        }
        active[issue.Code] = issue;
    }

    private void Resolve(string code, long nowMs)
    {
        if (!active.Remove(code, out var issue)) return;
        for (int i = history.Count - 1; i >= 0; i--)
            if (history[i].Code == code && history[i].FirstSeen == issue.FirstSeen)
            { history[i] = issue with { LastSeen = nowMs, Active = false }; break; }
    }

    private void ResetWindow()
    {
        ResetCounters();
        metrics = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        windowStart = double.NaN;
        lastInput = lastReport = lastSeenTarget = double.NegativeInfinity;
        aiming = false;
    }
    private void ResetCounters()
    {
        reports = moving = saturated = opposed = assisted = tails = badCalibration = visionFrames = crossings = outputSaturated = 0;
        inferenceTotal = 0;
        inputGaps.Clear(); delivery.Clear(); ticks.Clear();
    }
    private static double Percent(int part, int total) => total == 0 ? 0 : 100.0 * part / total;
    private sealed class Samples(int size = 256)
    {
        private readonly double[] values = new double[size];
        private int next;
        public int Count { get; private set; }
        public void Add(double value) { if (!double.IsFinite(value)) return; values[next] = value; next = (next + 1) % values.Length; Count = Math.Min(Count + 1, values.Length); }
        public double Percentile(double p) { if (Count == 0) return 0; var copy = values[..Count]; Array.Sort(copy); return copy[(int)Math.Ceiling((Count - 1) * p)]; }
        public void Clear() { Count = next = 0; }
    }
}
