namespace Clean.Desktop.Vision;

// Anti falso positivo por PERSISTÊNCIA. Com confiança baixa o modelo acha o inimigo real, mas também
// "pisca" caixas aleatórias (folha, sombra, borda de parede) que aparecem 1 frame e somem. Inimigo real
// continua no mesmo lugar (ou perto) nos frames seguintes. Regra:
//   nota >= confirm            -> vale na hora;
//   nota >= confirm/2          -> precisa aparecer em 2 frames seguidos (1 falha tolerada);
//   abaixo disso               -> precisa de 3.
// Depois de confirmado, o alvo continua valendo enquanto for visto (mesmo com nota baixa).
internal sealed class DetectionFilter
{
    private const int MaxMisses = 1;      // frames sem ver antes de esquecer o candidato
    private const float MatchIou = 0.2f;

    private sealed class Track
    {
        public Detection Box;
        public int Hits;
        public int Misses;
        public bool Confirmed;
        public bool SeenNow;
    }

    private readonly List<Track> tracks = [];

    public void Reset() => tracks.Clear();

    // dets: detecções do frame (já com NMS). Devolve só as confirmadas, na mesma ordem de entrada.
    public List<Detection> Filter(List<Detection> dets, float confirm)
    {
        foreach (Track t in tracks)
            t.SeenNow = false;

        var output = new List<Detection>(dets.Count);
        // Maiores notas casam primeiro — insertion sort manual pra evitar LINQ (zero-alloc no hot path).
        int count = dets.Count;
        Span<int> order = count <= 64 ? stackalloc int[count] : new int[count];
        for (int i = 0; i < count; i++) order[i] = i;
        for (int i = 1; i < count; i++)
        {
            int key = order[i];
            float keyScore = dets[key].Score;
            int j = i - 1;
            while (j >= 0 && dets[order[j]].Score < keyScore)
            {
                order[j + 1] = order[j];
                j--;
            }
            order[j + 1] = key;
        }
        Span<bool> confirmedIdx = count <= 64 ? stackalloc bool[count] : new bool[count];
        foreach (int i in order)
        {
            Detection d = dets[i];
            Track? best = null;
            float bestScore = 0;
            foreach (Track t in tracks)
            {
                if (t.SeenNow)
                    continue;
                float s = Similarity(d, t.Box);
                if (s > bestScore)
                {
                    bestScore = s;
                    best = t;
                }
            }
            if (best is null)
            {
                best = new Track { Box = d };
                tracks.Add(best);
            }
            else
            {
                best.Box = d;
                best.Hits++;
            }
            if (best.Hits == 0)
                best.Hits = 1;
            best.Misses = 0;
            best.SeenNow = true;
            int need = d.Score >= confirm ? 1 : d.Score >= confirm * 0.5f ? 2 : 3;
            if (best.Hits >= need)
                best.Confirmed = true;
            confirmedIdx[i] = best.Confirmed;
        }

        for (int k = tracks.Count - 1; k >= 0; k--)
        {
            Track t = tracks[k];
            if (!t.SeenNow && ++t.Misses > MaxMisses)
                tracks.RemoveAt(k);
        }
        if (tracks.Count > 128)
            tracks.RemoveRange(0, tracks.Count - 128);

        for (int i = 0; i < dets.Count; i++)
            if (confirmedIdx[i])
                output.Add(dets[i]);
        return output;
    }

    // > 0 = mesmo alvo. IoU, ou (alvo andando/caixa tremendo) centro perto em relação ao tamanho.
    private static float Similarity(Detection a, Detection b)
    {
        float iou = Iou(a, b);
        if (iou >= MatchIou)
            return 1 + iou;
        float acx = a.X + a.Width / 2, acy = a.Y + a.Height / 2;
        float bcx = b.X + b.Width / 2, bcy = b.Y + b.Height / 2;
        float dist = MathF.Sqrt((acx - bcx) * (acx - bcx) + (acy - bcy) * (acy - bcy));
        float reach = MathF.Max(12f, 0.6f * MathF.Max(MathF.Max(a.Width, a.Height), MathF.Max(b.Width, b.Height)));
        float sizeRatio = MathF.Max(a.Height, b.Height) / MathF.Max(1f, MathF.Min(a.Height, b.Height));
        if (dist > reach || sizeRatio > 2.5f)
            return 0;
        return 1 - dist / reach; // 0..1, sempre abaixo de um casamento por IoU
    }

    private static float Iou(Detection a, Detection b)
    {
        float l = MathF.Max(a.X, b.X), t = MathF.Max(a.Y, b.Y);
        float r = MathF.Min(a.X + a.Width, b.X + b.Width), btm = MathF.Min(a.Y + a.Height, b.Y + b.Height);
        float w = r - l, h = btm - t;
        if (w <= 0 || h <= 0)
            return 0;
        float inter = w * h;
        float uni = a.Width * a.Height + b.Width * b.Height - inter;
        return uni > 0 ? inter / uni : 0;
    }
}
