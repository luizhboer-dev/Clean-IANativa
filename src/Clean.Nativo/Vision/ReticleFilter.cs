namespace Clean.Desktop.Vision;

// Descarta a caixa que é a MIRA DO JOGO (anel/ponto vermelho da holográfica), não um inimigo.
//
// Visto nas amostras gravadas na partida (20261222-202740): o modelo marcava o anel vermelho como inimigo
// (nota até 0,85), sozinho ou junto com um alvo longe numa caixa só bem maior que o alvo. Ao atirar o anel
// SOBE com o recuo da arma -> caixa acima do centro -> o assist puxava pra cima -> o anel acompanha a arma
// (não fica pra trás quando a câmera sobe) -> continuava puxando ("fica levantando a mira").
//
// Conferido nas amostras: são 3 casos de caixa com o anel dentro:
//   1) só o anel (tiro na parede, clarão): nota baixa -> sai;
//   2) anel + alvo longe embaixo numa caixa só: o modelo TAMBÉM marca o alvo numa caixa menor dentro dela
//      -> a grande sai e fica a do alvo (é essa que esticava pra cima com o recuo);
//   3) alvo de verdade com o anel por cima: nota alta e nada dentro -> fica.
//
// Como acha o anel: pixels vermelhos fortes (R alto, bem acima de G e B) perto do centro da captura. O
// retângulo deles é o anel se tiver tamanho de mira e for VAZADO (anel, não um objeto vermelho cheio).
// Uma caixa "tem o anel" quando contém quase todo ele e o anel ocupa boa parte dela; um inimigo perto, com
// o anel por cima, tem a caixa muito maior que o anel e nem entra na regra.
// Só funciona com mira avermelhada (a cor que estava nas amostras); outra cor não é detectada e nada muda.
internal static class ReticleFilter
{
    public const int SearchRadius = 80;     // px em volta do centro (o anel balança com o recuo)
    private const int MinRed = 140;
    private const int MinRedExcess = 50;    // R - max(G, B)
    private const int MinPixels = 20;
    private const int MinSide = 10, MaxSide = 120;
    private const float MaxFill = 0.40f;    // pixels vermelhos / área do retângulo (anel é vazado)
    private const float MinInside = 0.60f;  // parte do anel dentro da caixa
    private const float MinCover = 0.22f;   // área do anel / área da caixa
    private const float LowScore = 0.62f;   // anel sozinho: 0,30-0,57 nas amostras; alvo com anel: 0,71+
    private const float InnerInside = 0.80f; // outra caixa conta como "dentro" com 80% dela dentro
    private const float InnerMaxArea = 0.70f; // e sendo bem menor

    public readonly record struct Ring(int X, int Y, int Width, int Height, int Pixels);

    // Procura o anel. buffer BGRA, captura quadrada cap x cap.
    public static unsafe Ring? Find(byte[] buffer, int stride, int cap)
    {
        int c = cap / 2, r = Math.Min(SearchRadius, c - 1);
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1, count = 0;
        fixed (byte* basePtr = buffer)
        {
            for (int y = c - r; y <= c + r; y++)
            {
                byte* p = basePtr + y * stride + (c - r) * 4;
                for (int x = c - r; x <= c + r; x++, p += 4)
                {
                    int rr = p[2];
                    if (rr < MinRed || rr - Math.Max(p[0], p[1]) < MinRedExcess)
                        continue;
                    count++;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        if (count < MinPixels)
            return null;
        int w = maxX - minX + 1, h = maxY - minY + 1;
        if (w < MinSide || h < MinSide || w > MaxSide || h > MaxSide)
            return null;
        float aspect = w / (float)h;
        if (aspect < 0.5f || aspect > 2f || count > MaxFill * w * h)
            return null;
        return new Ring(minX, minY, w, h, count);
    }

    public static bool IsReticle(Detection d, Ring ring)
    {
        float ix = MathF.Max(0, MathF.Min(d.X + d.Width, ring.X + ring.Width) - MathF.Max(d.X, ring.X));
        float iy = MathF.Max(0, MathF.Min(d.Y + d.Height, ring.Y + ring.Height) - MathF.Max(d.Y, ring.Y));
        float ringArea = ring.Width * ring.Height;
        float boxArea = MathF.Max(1, d.Width * d.Height);
        return ix * iy >= MinInside * ringArea && ringArea >= MinCover * boxArea;
    }

    // Lista sem as caixas que são a mira; dropped = quantas saíram.
    public static List<Detection> Remove(List<Detection> dets, byte[] buffer, int stride, int cap, out int dropped)
    {
        dropped = 0;
        if (dets.Count == 0 || Find(buffer, stride, cap) is not Ring ring)
            return dets;
        var kept = new List<Detection>(dets.Count);
        for (int i = 0; i < dets.Count; i++)
        {
            Detection d = dets[i];
            if (IsReticle(d, ring) && (d.Score < LowScore || HasInner(dets, i)))
                dropped++;
            else
                kept.Add(d);
        }
        return kept;
    }

    private static bool HasInner(List<Detection> dets, int outer)
    {
        Detection o = dets[outer];
        float oArea = o.Width * o.Height;
        for (int j = 0; j < dets.Count; j++)
        {
            if (j == outer)
                continue;
            Detection d = dets[j];
            float area = d.Width * d.Height;
            if (area <= 0 || area > InnerMaxArea * oArea)
                continue;
            float ix = MathF.Max(0, MathF.Min(d.X + d.Width, o.X + o.Width) - MathF.Max(d.X, o.X));
            float iy = MathF.Max(0, MathF.Min(d.Y + d.Height, o.Y + o.Height) - MathF.Max(d.Y, o.Y));
            if (ix * iy >= InnerInside * area)
                return true;
        }
        return false;
    }
}
