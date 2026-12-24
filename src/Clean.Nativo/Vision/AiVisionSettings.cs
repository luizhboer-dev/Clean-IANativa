using System.Text.Json.Serialization;

namespace Clean.Desktop.Vision;

// Configuração da aba IA ASSIST.
internal sealed record AiVisionSettings(
    bool Enabled = false,
    string ModelPath = "",
    string ExecutionProvider = "dml",
    int CaptureSize = 640,
    float Confidence = 0.25f,
    float NmsIou = 0.45f,
    int MaxFps = 60,
    bool ShowOverlay = true,
    bool ShowBoxes = true,
    bool ShowFovRing = true,
    int FovRadius = 180,
    string FovColor = "#5AC8FF",  // cor do anel (#RRGGBB)
    // FOV automático: o anel encolhe até o tamanho do inimigo travado (o raio acima vira o máximo).
    // Com ele travado num alvo, outra detecção fora desse anel menor não puxa a mira.
    bool AutoFov = false,
    int AutoFovScale = 100,         // 50..200 %: folga do anel em volta do inimigo
    // Puxão magnético do mouse em direção ao alvo.
    bool AimEnabled = false,
    string AimActivation = "ads",   // "ads" (mirando) | "fire" (atirando) | "both" | "always"
    int AimForce = 75,              // 0..200: agressividade da cola (acima de 100 = além do limite seguro)
    // Força dinâmica: a força sobe de AimForce até AimForceMax conforme você mexe forte indo pro alvo.
    bool AimDynamic = false,
    int AimForceMax = 150,
    int AimSmooth = 45,             // 0..100: estabilidade/filtro (alto = sem balançada / sem jogar pra fora)
    int AimHeadBias = 25,           // 0..60 % da altura da caixa, pra cima (mira no peito/cabeça)
    // Ensemble OPCIONAL: roda vários .onnx juntos e funde a UNIÃO das detecções (enxerga mais).
    bool EnsembleEnabled = false,
    string[]? EnsembleModels = null,
    // Multiescala: além da região inteira (reduzida), roda o modelo num recorte do centro no tamanho
    // NATIVO da entrada (1:1) — alvo longe perto da mira não perde pixels. Custa 2x inferência.
    bool MultiScale = true,
    // Anti falso positivo: caixa de nota baixa só vale se aparecer no mesmo lugar em frames seguidos.
    // Nota >= ConfirmScore passa direto. Assim dá pra usar confiança baixa sem encher de lixo.
    bool FalsePositiveFilter = true,
    float ConfirmScore = 0.45f,
    // Gravador de amostras (dataset): salva o que a IA viu + rótulos YOLO pra treinar/avaliar.
    bool RecordSamples = false,
    bool RecordOnlyAiming = true,
    // Prioridade de GPU do app: "realtime" (padrão: a IA não fica na fila atrás do jogo) | "high" | "normal".
    string GpuPriority = "realtime",
    // Orçamento de GPU (% do tempo): a IA espera entre frames pra nunca ocupar mais que essa fatia.
    // Com prioridade "tempo real" cada inferência é rápida, mas sem teto ela roubava ~70% do jogo.
    int GpuBudget = 25,
    // Só o modo Otimizado preenche: o que vale enquanto a IA puxa a mira. 0 = o mesmo de sempre.
    [property: JsonIgnore] int AimGpuBudget = 0,
    [property: JsonIgnore] string AimGpuPriority = "normal")
{
    public static AiVisionSettings Default { get; } = new();

    public AiVisionSettings Normalize() => this with
    {
        ModelPath = ModelPath ?? string.Empty,
        ExecutionProvider = ExecutionProvider is "cpu" ? "cpu" : "dml",
        CaptureSize = Math.Clamp(CaptureSize, 160, 1280),
        Confidence = Math.Clamp(Confidence, 0.05f, 0.95f),
        NmsIou = Math.Clamp(NmsIou, 0.10f, 0.90f),
        MaxFps = Math.Clamp(MaxFps, 10, 240),
        FovRadius = Math.Clamp(FovRadius, 20, 2000),
        FovColor = NormalizeColor(FovColor),
        AutoFovScale = Math.Clamp(AutoFovScale, 50, 200),
        AimActivation = AimActivation is "fire" or "both" or "always" ? AimActivation : "ads",
        AimForce = Math.Clamp(AimForce, 0, 200),
        AimForceMax = Math.Clamp(AimForceMax, 0, 200),
        AimSmooth = Math.Clamp(AimSmooth, 0, 100),
        AimHeadBias = Math.Clamp(AimHeadBias, 0, 60),
        ConfirmScore = Math.Clamp(ConfirmScore, 0.10f, 0.95f),
        GpuPriority = GpuPriority is "high" or "normal" ? GpuPriority : "realtime",
        GpuBudget = Math.Clamp(GpuBudget, 5, 100),
        EnsembleModels = (EnsembleModels ?? Array.Empty<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray()
    };

    // Modo Otimizado: o jogo passa na frente da IA, menos ao mirar. Com 10% as detecções ficam tão
    // espaçadas que a calibração não aprende e o puxão some. As escolhas salvas do usuário não mudam.
    public AiVisionSettings GameFirst() => this with
    {
        GpuPriority = "normal",
        GpuBudget = Math.Min(GpuBudget, 10),
        MultiScale = false,
        EnsembleEnabled = false,
        ShowOverlay = false,
        RecordSamples = false,
        AimGpuBudget = GpuBudget,
        AimGpuPriority = GpuPriority
    };

    public AiVisionSettings For(bool pulling) => pulling && AimGpuBudget > 0
        ? this with { GpuBudget = AimGpuBudget, GpuPriority = AimGpuPriority } : this;

    private static string NormalizeColor(string? c)
        => c is { Length: 7 } && c[0] == '#' && c.Skip(1).All(Uri.IsHexDigit) ? c.ToUpperInvariant() : "#5AC8FF";

    public System.Drawing.Color FovDrawingColor()
    {
        string c = NormalizeColor(FovColor);
        return System.Drawing.Color.FromArgb(Convert.ToInt32(c[1..3], 16), Convert.ToInt32(c[3..5], 16), Convert.ToInt32(c[5..7], 16));
    }
}
