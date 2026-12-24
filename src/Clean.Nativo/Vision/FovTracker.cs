namespace Clean.Desktop.Vision;

// Escolhe o alvo do assist e o raio do FOV a cada frame da visão.
//
// FOV fixo: alvo = o mais perto da mira dentro do raio configurado (como sempre foi).
// FOV automático: o raio configurado vira o MÁXIMO (área de aquisição). Achou um alvo -> TRAVA nele e o
// anel encolhe até o tamanho do inimigo (altura da caixa × folga), sempre deixando o inimigo dentro.
// Enquanto travado, o alvo é o MESMO inimigo do frame anterior (o mais perto de onde ele estava), não o
// que estiver mais perto da mira: duas detecções ao mesmo tempo não fazem a mira pular entre elas, e o
// que cair fora do anel menor é ignorado. Sumiu por mais de LoseMs -> destrava e o anel volta a abrir.
internal sealed class FovTracker
{
    private const double LoseMs = 120;    // tolera falhas breves antes de procurar outro alvo
    private const double ShrinkMs = 45;    // fechamento rápido, ainda suavizado entre detecções
    private const double GrowMs = 30;      // reabre rapidamente quando perde o alvo
    private const float MinRadius = 24;
    private const float SizeFactor = 0.75f; // raio = 0,75 × altura da caixa com folga 100%

    private bool locked;
    private float lockX, lockY, lockH;      // ponto de mira do alvo travado (relativo à mira) e altura
    private double lastSeen, lastTime;
    private float radius;

    public bool Locked => locked;
    public float Radius => radius;

    public void Reset()
    {
        locked = false;
        radius = 0;
        lastTime = 0;
    }

    // dets em pixels de tela; devolve o raio atual do anel e o erro (px) do alvo escolhido, se houver.
    public (float Radius, bool Found, float Ex, float Ey) Update(IReadOnlyList<Detection> dets,
        float centerX, float centerY, float baseRadius, int headBias, bool auto, int scalePct, double nowMs)
    {
        float bias = Math.Clamp(headBias, 0, 60) / 100f;
        baseRadius = Math.Max(1, baseRadius);
        double dt = lastTime == 0 ? 16 : Math.Clamp(nowMs - lastTime, 0, 200);
        lastTime = nowMs;

        if (!auto)
        {
            locked = false;
            radius = baseRadius;
            int best = Nearest(dets, centerX, centerY, bias, 0, 0, baseRadius, baseRadius);
            if (best < 0)
                return (radius, false, 0, 0);
            var (bx, by) = AimPoint(dets[best], centerX, centerY, bias);
            return (radius, true, bx, by);
        }

        if (radius <= 0)
            radius = baseRadius;

        int pick = -1;
        if (locked)
        {
            // Mesmo inimigo: o mais perto de onde ele estava, dentro de um salto compatível com o tamanho.
            float reach = MathF.Max(30, 0.8f * lockH);
            pick = Nearest(dets, centerX, centerY, bias, lockX, lockY, reach, baseRadius, lockH);
            if (pick < 0 && nowMs - lastSeen > LoseMs)
                locked = false;
        }
        if (!locked)
            pick = Nearest(dets, centerX, centerY, bias, 0, 0, baseRadius, baseRadius);

        float desired = baseRadius;
        bool found = false;
        float ex = 0, ey = 0;
        if (pick >= 0)
        {
            Detection d = dets[pick];
            (ex, ey) = AimPoint(d, centerX, centerY, bias);
            locked = true;
            lockX = ex;
            lockY = ey;
            lockH = d.Height;
            lastSeen = nowMs;
            found = true;
        }
        if (locked)
        {
            float size = d0(lockH) * SizeFactor * Math.Clamp(scalePct, 50, 200) / 100f;
            float dist = MathF.Sqrt(lockX * lockX + lockY * lockY);
            desired = Math.Clamp(MathF.Max(size, dist + 0.35f * lockH), MathF.Min(MinRadius, baseRadius), baseRadius);
        }

        double tau = desired < radius ? ShrinkMs : GrowMs;
        float a = (float)(1 - Math.Exp(-dt / tau));
        radius += (desired - radius) * a;
        // O alvo travado nunca fica fora do anel por causa da animação.
        if (found)
            radius = MathF.Max(radius, MathF.Min(baseRadius, MathF.Sqrt(ex * ex + ey * ey) + 2));
        return (radius, found, ex, ey);

        static float d0(float h) => MathF.Max(h, 1);
    }

    private static (float, float) AimPoint(Detection d, float cx, float cy, float bias)
        => (d.CenterX - cx, d.CenterY - d.Height * bias - cy);

    // Índice da detecção cujo ponto de mira está mais perto de (refX, refY) (relativo à mira): no máximo
    // maxRef dele e maxCenter da mira.
    // refH > 0: também pesa a diferença de altura da caixa (o mesmo inimigo não muda de tamanho de um frame pro outro).
    private static int Nearest(IReadOnlyList<Detection> dets, float cx, float cy, float bias, float refX, float refY, float maxRef, float maxCenter, float refH = 0)
    {
        int best = -1;
        float bestD = float.MaxValue;
        for (int i = 0; i < dets.Count; i++)
        {
            var (ex, ey) = AimPoint(dets[i], cx, cy, bias);
            float fromRef = MathF.Sqrt((ex - refX) * (ex - refX) + (ey - refY) * (ey - refY));
            float fromCenter = MathF.Sqrt(ex * ex + ey * ey);
            if (fromRef > maxRef || fromCenter > maxCenter)
                continue;
            float cost = refH > 0 ? fromRef + 0.5f * MathF.Abs(dets[i].Height - refH) : fromRef;
            if (cost < bestD)
            {
                bestD = cost;
                best = i;
            }
        }
        return best;
    }
}
