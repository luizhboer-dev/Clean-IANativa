using System.Diagnostics;

namespace Clean.Desktop.Vision;

// Ponte entre a thread de VISÃO (Publish: erro do alvo em px) e a do CONTROLE (Nudge: quanto somar no
// analógico direito).
//
// Por que é assim: o stick comanda a VELOCIDADE da câmera, mas a IA só vê o efeito ~40-100 ms depois
// (jogo renderiza + captura + inferência). Um controle que só olha o último erro continua empurrando
// durante esse "ponto cego" e PASSA do alvo (joga a mira pra fora / balança). Aqui:
//   1. Guardamos o stick TOTAL mandado (seu mouse + recoil + puxão) e PREVEMOS quanto a câmera já girou
//      desde a captura (preditor de Smith). O erro usado é o de AGORA, não o de 60 ms atrás.
//   2. O jogo é MEDIDO sozinho: o ganho (px/ms por unidade de stick) é aprendido POR FAIXA de stick
//      (0-6%, 6-15%, 15-30%, 30-50%, 50-75%, 75-100%) — isso já pega deadzone (ganho baixo na 1ª faixa)
//      e curva de resposta (ganho crescendo), sem chutar forma. Mais o atraso. É uma regressão linear,
//      suavizada entre faixas vizinhas, comparando o stick mandado com o quanto o alvo andou na tela.
//      Atraso só é aceito com evidência estatística; enquanto isso, chute do meio + puxão mais calmo.
//   3. O controle pede uma VELOCIDADE de câmera (fecha o erro em τ ms) e INVERTE essa curva medida pra
//      achar o stick (compensa deadzone e curva).
//   4. REGIÃO DE CONFIANÇA: o assist só manda stick até 1,25x o maior stick já visto na calibração; acima
//      da faixa medida a curva é extrapolada pro lado SEGURO (assume ganho maior -> manda menos stick).
//   5. O alvo é filtrado no referencial do MUNDO (α-β descontando o nosso próprio giro): suavizar não
//      atrasa a resposta ao nosso movimento, só limpa o tremor da caixa. A velocidade do alvo entra como
//      antecipação, só COMPLETANDO o que o seu mouse ainda não está dando (não briga com você).
//
// FORÇA     -> τ (quão rápido fecha o erro) + antecipação do alvo andando. Alto = cola forte.
// SUAVIDADE -> quanto filtra o tremor da caixa de detecção. Alto = mais liso.
//
// Eixos: stick X>0 = direita, Y>0 = cima. Erro de tela X>0 = alvo à direita, Y>0 = alvo abaixo.
// Internamente: stick em "coordenadas de tela" s = (X, -Y); o erro cai com de/dt = -G(|s|)·s.
internal sealed class AimAssist
{
    private const double CoastMs = 90;      // segura o alvo por até isso sem detecção nova
    private const double RampMs = 100;      // entrada suave ao (re)adquirir alvo
    private const double DeadzonePx = 3;    // erro previsto menor que isso = centralizado
    private const double MaxStick = 26000;  // teto do puxão somado com Força <= 100 (short = 32767)
    private const double MaxStickBoost = 32767; // teto com Força 200
    private const double SlewPerMs = 32767.0 / 45; // trava de segurança: fundo de escala em >= 45 ms
    private const double MaxTargetSpeed = 1.5;     // px/ms (1500 px/s na tela) - teto da antecipação
    private const double FullScale = 32767;
    private const double TrustMin = 7000;   // stick total que o assist pode mandar antes de ver dados
    private const double TrustGrow = 1.25;  // pode ir até 1,25x o maior stick já validado

    // ---- curva do jogo medida por faixa de |stick| (fração do fundo de escala) ----
    private static readonly double[] BinEdge = [0, 0.06, 0.15, 0.30, 0.50, 0.75, 1.0];
    private static readonly double[] BinCenter = [0.03, 0.105, 0.225, 0.40, 0.625, 0.875];
    private const int NB = 6;
    private static readonly double[] Lags = [12, 20, 28, 36, 44, 52, 60, 68, 76, 84, 92, 100, 108, 116, 124, 132];
    private const double Forget = 0.997;    // memória ~300 capturas
    private const double KMin = 300 / 1000.0 / FullScale, KMax = 12000 / 1000.0 / FullScale; // 300..12000 px/s
    private const double KDefault = 6000 / 1000.0 / FullScale; // antes de aprender: assume sensibilidade ALTA (conservador)
    private const double LagDefault = 60;   // atraso ainda não identificado: chute do meio da faixa típica
    private const double UserBusyStick = 9000;    // sem calibração: acima disso de stick seu, o assist não soma
    private const double UserBusyHoldMs = 70;     // + rampa de 60 ms = ~130 ms até a imagem alcançar
    private const double TauUncalibrated = 150; // antes de calibrar (atraso real pode chegar a ~130 ms)
    private const double TauFloorLagUnknown = 90;// com erro de atraso δ o preditor só é estável com τ >~ 2δ
    private const double Significance = 10; // razão de verossimilhança mínima pra aceitar o atraso
    private const double LagFar = 24;       // o atraso escolhido tem que ganhar de atrasos a >= 24 ms dele
    private const double ExciteMin = 1.5e11; // soma de S² (stick cru) mínima pra confiar
    private const double ExciteBin = 2e10;  // excitação mínima numa faixa pra considerá-la "medida"
    private const double SmoothRel = 0.05;  // suavização entre faixas vizinhas (relativa aos dados)
    private const double GrowBeyond = 0.6;  // acima da faixa medida: ganho cresce ~ m^0.6 (lado seguro)
    private const double LearnHoldMs = 300; // depois de entrar/sair da mira o zoom muda a escala: não aprende
    private const double LearnMaxTargetSpeed = 0.06; // só aprende com o alvo ~parado no mundo (px/ms)
    private const double LearnMinTrackMs = 120;
    private const int LutN = 128;

    private static int BinOf(double s)
    {
        double a = Math.Abs(s) / FullScale;
        for (int b = 0; b < NB - 1; b++)
            if (a < BinEdge[b + 1])
                return b;
        return NB - 1;
    }

    private readonly Func<double> clock;

    // ---- caixa de correio visão -> controle ----
    private readonly object gate = new();
    private int seq;
    private double mT, mX, mY, mSpan;

    // ---- só a thread do controle mexe daqui pra baixo ----
    private const int HistCap = 512;        // ~2 s de ticks de 4 ms
    private readonly double[] hT = new double[HistCap];
    private readonly double[][][] hI = Hist3(), hS = Hist3(); // [eixo][faixa][tick]: integral e stick da faixa
    private readonly double[][] hRaw = [new double[HistCap], new double[HistCap]]; // stick cru por eixo
    private int hHead = -1, hCount;
    private readonly double[][] scratch0 = [new double[NB], new double[NB]], scratch1 = [new double[NB], new double[NB]];

    private readonly Calib[] calib = [new(), new()]; // 0 = sem mirar, 1 = mirando
    private readonly Calib conservative = new(); // curva padrão até o ganho E o atraso serem confiáveis
    private int calibrationRevision, appliedCalibrationRevision;
    private int lastSeq;
    private int mode = -1;
    private double modeSince;
    private bool havePrev;
    private double pT, pX, pY;              // última medição crua (pra calibrar)

    private bool track;
    private double trackSince;
    private double zT, zX, zY, vX, vY;      // erro estimado em zT + velocidade do alvo (px/ms)
    private double lastMeas, span, ramp;
    // Agarre atual, pra trava de overshoot: direção/tamanho do erro no começo, se já passou, se já assentou.
    private double grabDirX, grabDirY, grabE0, grabNearSince;
    private bool grabOver, grabRelaxed;
    private double pullingAt = double.NegativeInfinity; // último tick em que o assist estava ativo num alvo
    // Intervalo médio entre detecções. Com a IA a ~20 FPS (orçamento de GPU) um frame perdido passava
    // dos 90 ms fixos -> o alvo "sumia", o rastreio recomeçava do zero (sem velocidade, entrada suave)
    // e a mira ficava pra trás de quem anda. A janela acompanha o FPS real da visão.
    private double measGap = 33;
    private double Coast => Math.Max(CoastMs, 2.6 * measGap);
    // Teto de stick: quando o assist está no teto e o alvo continua escapando (está andando mais rápido
    // do que o stick já validado consegue seguir), o teto cresce. A trava de overshoot cuida do excesso.
    private double cappedAt = double.NegativeInfinity, prevDist = double.NaN;
    // Termo INTEGRAL (px/ms) medido direto na caixa, sem passar pelo modelo: se o alvo fica sempre do
    // mesmo lado da mira (inimigo andando e o modelo do jogo errado em uns %), soma giro até zerar o
    // rastro. Some quando o erro troca de lado (passou) e zera ao trocar de alvo.
    private double iX, iY;
    private const double OverMax = 6, OverRelax = 1.1;

    private double outX, outY;              // puxão em coordenadas de tela
    private double userBusyAt = double.NegativeInfinity; // última vez que você mexeu forte o stick/mouse
    private double lastTick;

    public volatile bool Enabled;
    // O jogador pediu o puxão agora: a visão encurta a pausa e, no modo Otimizado, usa mais GPU.
    public bool Pulling => pulling;
    public AutoResetEvent PullStarted { get; } = new(false);
    private volatile bool pulling;
    public volatile bool Aiming;   // LT segurado no último tick do controle (o gravador de amostras usa)
    public volatile string Activation = "ads"; // "ads" | "fire" | "both" | "always"
    public volatile int Force = 75;     // 0..200: acima de 100 solta as travas de segurança aos poucos
    // Força dinâmica: com você mexendo forte NA DIREÇÃO do alvo, a força sobe de Force até ForceMax.
    public volatile bool Dynamic;
    public volatile int ForceMax = 150;

    // Força que vale neste tick (Force fixo, ou a dinâmica). Só a thread do controle escreve.
    private double forceNow = 75;
    private double Boost => Math.Clamp(forceNow - 100, 0, 100) / 100.0;

    // ---- força dinâmica: o seu jeito de mexer, aprendido (fração do stick cheio) ----
    // qLow ~ mediana e qHigh ~ percentil 90 do |stick| que VOCÊ manda enquanto mexe mirando. "Mexer
    // muito" é relativo a isso, não a um número fixo: quem joga com sensi baixa ou alta cai no mesmo lugar.
    private double qLow = 0.08, qHigh = 0.35;
    private double dynLevel;                // 0..1 aplicado (suavizado)
    private const double DynMoveMin = 0.02; // abaixo disso de stick seu = parado (não entra no aprendizado)
    private const double DynLearn = 0.0015; // passo do aprendizado por tick (~250 ticks/s)
    private const double DynAttackMs = 60, DynReleaseMs = 250, DynAwayReleaseMs = 35;
    public volatile int Smooth = 45;

    // ---- modo nativo (NudgeMouse): mouse → câmera é linear, sem calibração de curva ----
    private double _mouseSensitivity = 0.5;
    public double MouseSensitivity
    {
        get => Volatile.Read(ref _mouseSensitivity);
        set => Volatile.Write(ref _mouseSensitivity, value);
    }
    private const int MHCap = 128;
    private readonly double[] mhT = new double[MHCap];
    private readonly double[] mhCx = new double[MHCap], mhCy = new double[MHCap];
    private int mhHead = -1, mhCount;
    private double mhLag = 60;
    private double mouseOutX, mouseOutY;

    public AimAssist(Func<double>? clockMs = null) => clock = clockMs ?? StopwatchMs;

    private static double[][][] Hist3()
    {
        var a = new double[2][][];
        for (int ax = 0; ax < 2; ax++)
        {
            a[ax] = new double[NB][];
            for (int b = 0; b < NB; b++)
                a[ax][b] = new double[HistCap];
        }
        return a;
    }

    private static double StopwatchMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    public void Configure(AiVisionSettings s)
    {
        Enabled = s.AimEnabled;
        Activation = s.AimActivation;
        Force = s.AimForce;
        Smooth = s.AimSmooth;
        Dynamic = s.AimDynamic;
        ForceMax = s.AimForceMax;
    }

    // Thread de visão: só deixa a medição na caixa de correio (com a hora em que chegou).
    public void Publish(bool target, float ex, float ey, float spanPx)
    {
        if (!target)
            return;
        double now = clock();
        lock (gate)
        {
            seq++;
            mT = now;
            mX = ex;
            mY = ey;
            mSpan = spanPx;
        }
    }

    public void Reset()
    {
        // Mantém a calibração aprendida (a sensibilidade do jogo não muda entre sessões).
        track = false;
        havePrev = false;
        outX = outY = 0;
        mouseOutX = mouseOutY = 0;
        lastTick = 0;
        hHead = -1;
        hCount = 0;
        mhHead = -1;
        mhCount = 0;
        Aiming = pulling = false;
    }

    // Pode ser chamado pela UI; só a thread do controle altera os objetos de calibração.
    public void RequestRecalibration() => Interlocked.Increment(ref calibrationRevision);

    // Lido pela sessão na própria thread que executa Nudge; não expõe a calibração à UI.
    public bool HasFlatCalibration
    {
        get
        {
            Calib c = calib[mode == 1 ? 1 : 0];
            return c.ConfidentX && (c.Rate(0, .25 * FullScale) < .025 || c.Rate(1, .25 * FullScale) < .025);
        }
    }

    // Texto de diagnóstico da calibração aprendida.
    public string Describe()
    {
        static string One(Calib c) => c.ConfidentX
            ? $"giro com stick 25%: {c.Rate(0, 0.25 * FullScale) * 1000:F0} px/s, 100%: {c.Rate(0, FullScale) * 1000:F0} px/s, " +
              $"atraso {(c.LagKnown ? $"{c.Lag:F0} ms" : $"? (usando {LagDefault:F0})")}, faixa {c.Range / FullScale * 100:F0}%, " +
              $"trava x{c.Scale:F2} ({c.Overshoots} passadas), {(c.CanPredict ? "predição ativa" : "modo conservador")}"
            : "aprendendo";
        string dyn = Dynamic ? $" | força dinâmica: agora {forceNow:F0}% (mín {Force}, máx {Math.Max(Force, ForceMax)}), seu mexer leve {qLow * 100:F0}% / forte {qHigh * 100:F0}% de stick" : "";
        return $"mirando: {One(calib[1])} | sem mirar: {One(calib[0])}{dyn}";
    }

    // Thread do controle (~250 Hz). userX/userY = stick direito que já vai sair (mouse + macros), pra
    // podermos prever o giro da câmera. Devolve o quanto SOMAR nele.
    public (short dx, short dy) Nudge(bool aiming, bool shooting, short userX, short userY)
    {
        int revision = Volatile.Read(ref calibrationRevision);
        if (revision != appliedCalibrationRevision)
        {
            appliedCalibrationRevision = revision;
            calib[0] = new();
            calib[1] = new();
            Reset();
            mode = -1;
            lock (gate) lastSeq = seq; // exige uma detecção nova após mudar a sensibilidade
        }
        double t = clock();
        double dt = lastTick == 0 ? 4 : Math.Clamp(t - lastTick, 0.25, 40);
        lastTick = t;
        Aiming = aiming;
        bool pull = Enabled && (aiming || shooting) && Active(aiming, shooting);
        if (pull && !pulling)
            PullStarted.Set();
        pulling = pull;
        HistAdvance(t);

        int m = aiming ? 1 : 0;
        if (m != mode)
        {
            mode = m;
            modeSince = t;
            track = false;     // o zoom da mira muda a escala da tela: readquire
            havePrev = false;
        }
        Calib c = calib[m];

        int s;
        double rT, rX, rY, rSpan;
        lock (gate)
        {
            s = seq;
            rT = mT;
            rX = mX;
            rY = mY;
            rSpan = mSpan;
        }
        if (s != lastSeq)
        {
            lastSeq = s;
            OnMeasurement(c, rT, rX, rY, rSpan, learn: !shooting && t - modeSince >= LearnHoldMs);
        }

        double usx = userX, usy = -(double)userY; // stick do usuário em coordenadas de tela
        if (usx * usx + usy * usy > UserBusyStick * UserBusyStick * 0.25)
            userBusyAt = t;
        double tx = 0, ty = 0;
        bool active = Enabled && Active(aiming, shooting);
        bool valid = active && track && t - lastMeas <= Coast;
        if (track) // pelo tempo, e não por detecção: com a IA lenta, a segunda detecção demora
            ramp = Math.Min(1, ramp + dt / RampMs);
        if (!valid)
            UpdateDynamic(dt, usx, usy, 0, 0, false, aiming, false);
        if (valid)
        {
            pullingAt = t;
            bool conf = c.CanPredict;
            Calib response = conf ? c : conservative;
            // Erro previsto AGORA: estimativa + o quanto o alvo andou - o quanto a câmera já girou.
            var (mx, my) = conf ? Motion(c, zT, t) : (0, 0);
            double ex = zX + vX * (t - zT) - mx;
            double ey = zY + vY * (t - zT) - my;
            double d = Math.Sqrt(ex * ex + ey * ey);
            UpdateDynamic(dt, usx, usy, ex, ey, true, aiming, conf);

            double tF = Math.Clamp(forceNow, 0, 100) / 100.0;
            double boost = conf ? Boost : 0;         // reforço só com ganho e atraso validados
            double tau = 190 - 150 * tF - 18 * boost; // 190 ms (suave) -> 40 ms (Força 100) -> 22 ms (200)
            if (!conf)
                tau = Math.Max(tau * 1.6, TauUncalibrated * (1 - 0.35 * boost)); // sem previsão: só é estável com τ >> atraso
            else if (!c.LagKnown)
                tau = Math.Max(tau, TauFloorLagUnknown * (1 - 0.35 * boost)); // atraso incerto: rápido demais oscilaria
            double ffGain = conf ? Math.Min(1 + 0.15 * boost, 1.25 * tF + 0.15 * boost) : 0; // antecipação do alvo andando
            double edge = Math.Clamp((span - d) / (0.3 * span), 0, 1); // fraco na borda do FOV (flick livre)
            double p = d > DeadzonePx ? (d - DeadzonePx) / d : 0;
            double gate = 1;
            if (!conf)
            {
                // Sem modelo não dá pra prever quanto o SEU movimento ainda vai cobrir, e a imagem que
                // chega é de até ~130 ms atrás. Enquanto você mexe forte, e até a imagem alcançar esse
                // movimento, o assist sai da frente; depois pega.
                double mineNow = Math.Sqrt((double)userX * userX + (double)userY * userY);
                gate = Math.Clamp(1 - mineNow / UserBusyStick, 0, 1)
                     * Math.Clamp((t - userBusyAt - UserBusyHoldMs) / 60, 0, 1);
                p *= gate;
            }

            // Velocidade de câmera (px/ms): a que o seu stick já dá + a que o assist quer somar.
            double rUx = response.Rate(0, usx), rUy = response.Rate(1, usy);
            double ux = ex * p / tau * edge + TopUp(ffGain * vX + iX * gate * edge, rUx);
            double uy = ey * p / tau * edge + TopUp(ffGain * vY + iY * gate * edge, rUy);
            // Inverte a curva medida do jogo no stick TOTAL e tira o que é seu.
            double sx = response.Inv(0, rUx + ux * ramp), sy = response.Inv(1, rUy + uy * ramp);

            // Região de confiança: não manda (junto com você) stick maior do que já foi medido.
            double cap = Math.Min(FullScale, Math.Max(TrustMin * (1 + 0.6 * boost),
                (TrustGrow + 0.35 * boost) * (conf ? c.Range : 0)));
            double tot = Math.Sqrt(sx * sx + sy * sy), mine = Math.Sqrt(usx * usx + usy * usy);
            double lim = Math.Max(cap, mine);
            if (tot > lim)
            {
                cappedAt = t;
                sx *= lim / tot;
                sy *= lim / tot;
            }
            tx = sx - usx;
            ty = sy - usy;
            double mag = Math.Sqrt(tx * tx + ty * ty);
            double maxStick = MaxStick + (MaxStickBoost - MaxStick) * boost;
            if (mag > maxStick)
            {
                tx *= maxStick / mag;
                ty *= maxStick / mag;
            }
        }

        double step = SlewPerMs * (1 + 0.5 * Boost) * dt * (valid ? 1 : 2); // sem alvo: solta mais rápido
        outX += Math.Clamp(tx - outX, -step, step);
        outY += Math.Clamp(ty - outY, -step, step);

        short dx = Clamp(outX), dy = Clamp(-outY);
        // Registra o stick TOTAL que vai sair (é ele que gira a câmera), em coordenadas de tela.
        double totalX = Math.Clamp(userX + dx, short.MinValue, short.MaxValue);
        double totalY = Math.Clamp(userY + dy, short.MinValue, short.MaxValue);
        HistSetStick(totalX, -totalY);
        return (dx, dy);
    }

    // Modo nativo: devolve counts de mouse pra injetar, sem passar por stick/calibração.
    // Mouse → câmera é linear (1 count = MouseSensitivity px de giro), então não precisa de Calib.
    // Mais rápido que Nudge: sem regressão por faixa, sem inversão de curva, sem integral de stick.
    public (int dx, int dy) NudgeMouse(bool aiming, bool shooting)
    {
        double t = clock();
        double dt = lastTick == 0 ? 4 : Math.Clamp(t - lastTick, 0.25, 40);
        lastTick = t;
        Aiming = aiming;
        bool pull = Enabled && (aiming || shooting) && Active(aiming, shooting);
        if (pull && !pulling)
            PullStarted.Set();
        pulling = pull;

        MouseHistAdvance(t);

        int m = aiming ? 1 : 0;
        if (m != mode)
        {
            mode = m;
            modeSince = t;
            track = false;
            havePrev = false;
        }

        int s;
        double rT, rX, rY, rSpan;
        lock (gate)
        {
            s = seq;
            rT = mT;
            rX = mX;
            rY = mY;
            rSpan = mSpan;
        }
        if (s != lastSeq)
        {
            lastSeq = s;
            OnMeasurementMouse(rT, rX, rY, rSpan);
        }

        double tx = 0, ty = 0;
        bool active = Enabled && Active(aiming, shooting);
        bool valid = active && track && t - lastMeas <= Coast;
        if (track)
            ramp = Math.Min(1, ramp + dt / RampMs);

        if (valid)
        {
            var (mx, my) = MouseMotionPx(zT, t);
            double ex = zX + vX * (t - zT) - mx;
            double ey = zY + vY * (t - zT) - my;
            double d = Math.Sqrt(ex * ex + ey * ey);

            double tF = Math.Clamp(Force, 0, 100) / 100.0;
            double tau = Math.Max(50, 190 - 150 * tF);
            double ffGain = tF * 0.6;
            double edge = Math.Clamp((span - d) / (0.3 * span), 0, 1);
            double p = d > DeadzonePx ? (d - DeadzonePx) / d : 0;

            double ux = ex * p / tau * edge + ffGain * vX * ramp;
            double uy = ey * p / tau * edge + ffGain * vY * ramp;

            double sens = Math.Max(0.01, MouseSensitivity);
            tx = ux * dt * ramp / sens;
            ty = uy * dt * ramp / sens;

            double mag = Math.Sqrt(tx * tx + ty * ty);
            double maxCounts = 80 + 70 * tF;
            if (mag > maxCounts)
            {
                tx *= maxCounts / mag;
                ty *= maxCounts / mag;
            }
        }

        double step = (40 + 30 * Math.Clamp(Force, 0, 100) / 100.0) * dt / 4.0 * (valid ? 1 : 2.5);
        mouseOutX += Math.Clamp(tx - mouseOutX, -step, step);
        mouseOutY += Math.Clamp(ty - mouseOutY, -step, step);

        int dx = (int)Math.Round(mouseOutX);
        int dy = (int)Math.Round(mouseOutY);

        MouseHistRecord(dx, dy);

        return (dx, dy);
    }

    private void OnMeasurementMouse(double r, double ex, double ey, double sp)
    {
        double lag = mhLag;
        var (bx, by) = MouseMotionPx(r - lag, r);
        double zmx = ex - bx;
        double zmy = ey - by;

        double jump = Math.Max(60, 0.5 * sp);
        bool continuing = false;
        double px = 0, py = 0, h = 1;
        if (track && r - lastMeas <= Coast)
        {
            var (gx, gy) = MouseMotionPx(zT, r);
            h = Math.Max(1, r - zT);
            px = zX + vX * h - gx;
            py = zY + vY * h - gy;
            continuing = Math.Abs(zmx - px) + Math.Abs(zmy - py) <= jump;
        }

        if (havePrev && r - pT is > 0 and < 300)
            measGap = measGap * 0.9 + (r - pT) * 0.1;
        havePrev = true;
        pT = r;
        pX = ex;
        pY = ey;

        if (continuing)
        {
            double resX = zmx - px, resY = zmy - py;
            double tS = Math.Clamp(Smooth, 0, 100) / 100.0;
            double alpha = 1 - 0.75 * tS;
            double beta = 0.5 * alpha * alpha / (2 - alpha);
            zX = px + alpha * resX;
            zY = py + alpha * resY;
            vX = Math.Clamp(vX + beta * resX / h, -MaxTargetSpeed, MaxTargetSpeed);
            vY = Math.Clamp(vY + beta * resY / h, -MaxTargetSpeed, MaxTargetSpeed);
            zT = r;
            lastMeas = r;
            span = sp;
            return;
        }

        track = true;
        trackSince = r;
        zX = zmx;
        zY = zmy;
        vX = vY = 0;
        zT = r;
        ramp = 0;
        lastMeas = r;
        span = sp;
    }

    private void MouseHistAdvance(double t)
    {
        if (mhCount == 0)
        {
            mhHead = 0;
            mhCount = 1;
            mhT[0] = t;
            mhCx[0] = mhCy[0] = 0;
            return;
        }
        double h = t - mhT[mhHead];
        if (h <= 0)
            return;
        int n = (mhHead + 1) % MHCap;
        mhT[n] = t;
        mhCx[n] = mhCx[mhHead];
        mhCy[n] = mhCy[mhHead];
        mhHead = n;
        if (mhCount < MHCap)
            mhCount++;
    }

    private void MouseHistRecord(int dx, int dy)
    {
        if (mhCount == 0)
            return;
        mhCx[mhHead] += dx;
        mhCy[mhHead] += dy;
    }

    private (double mx, double my) MouseMotionPx(double t0, double t1)
    {
        double c0x = InterpolateMH(t0, mhCx);
        double c0y = InterpolateMH(t0, mhCy);
        double c1x = InterpolateMH(t1, mhCx);
        double c1y = InterpolateMH(t1, mhCy);
        double sens = Math.Max(0.01, MouseSensitivity);
        return ((c1x - c0x) * sens, (c1y - c0y) * sens);
    }

    private double InterpolateMH(double t, double[] c)
    {
        int k = mhHead;
        for (int n = 0; n < mhCount; n++)
        {
            if (mhT[k] <= t)
                return c[k];
            k = (k - 1 + MHCap) % MHCap;
        }
        int oldest = (mhHead - mhCount + 1 + MHCap) % MHCap;
        return c[oldest];
    }

    // Força dinâmica. us = seu stick (coordenadas de tela), e = erro previsto do alvo (px) a partir do
    // centro da mira. Sobe só se você mexe forte E indo pro alvo: longe do centro, pela direção do erro
    // (o alvo está pra onde você vai); com o alvo já na mira, pela velocidade dele (você acompanhando
    // quem anda). Mexer forte pra LONGE (flick pra outro lado) solta o reforço em ~35 ms.
    // trusted = o assist já aprendeu o jogo (o erro previsto e a velocidade do alvo valem). Sem isso a
    // imagem é de ~90 ms atrás: perto do centro, a direção do erro é ruído.
    private void UpdateDynamic(double dt, double usx, double usy, double ex, double ey, bool target, bool aiming, bool trusted)
    {
        double baseF = Math.Clamp(Force, 0, 200);
        if (!Dynamic)
        {
            forceNow = baseF;
            dynLevel = 0;
            return;
        }
        double m = Math.Sqrt(usx * usx + usy * usy) / FullScale;
        if (aiming && m > DynMoveMin)
        {
            // Quantis por aproximação estocástica (sobe/desce em passos fixos): estável e sem guardar histórico.
            qLow += DynLearn * (m > qLow ? 0.5 : -0.5);
            qHigh += DynLearn * (m > qHigh ? 0.9 : -0.1);
            qLow = Math.Clamp(qLow, 0.02, 0.8);
            qHigh = Math.Clamp(qHigh, qLow + 0.05, 1.0);
        }

        double want = 0;
        bool away = false;
        if (target && m > DynMoveMin)
        {
            double amount = Math.Clamp((m - qLow) / (qHigh - qLow), 0, 1);
            double un = m * FullScale;
            double d = Math.Sqrt(ex * ex + ey * ey);
            double cosErr = d > 0 ? (usx * ex + usy * ey) / (un * d) : 0;
            double vs = Math.Sqrt(vX * vX + vY * vY);
            double cosVel = trusted && vs > 0.05 ? (usx * vX + usy * vY) / (un * vs) : 0;
            double w = Math.Clamp((d - 10) / 20, 0, 1); // até 10 px do centro a direção do erro é ruído
            double dir = w * cosErr + (1 - w) * cosVel;
            double toward = Math.Clamp((dir - 0.2) / 0.6, 0, 1);
            away = dir < -0.2;
            want = amount * toward;
        }
        double tc = want > dynLevel ? DynAttackMs : away ? DynAwayReleaseMs : DynReleaseMs;
        dynLevel += (want - dynLevel) * (1 - Math.Exp(-dt / tc));
        double maxF = Math.Max(baseF, Math.Clamp(ForceMax, 0, 200));
        forceNow = baseF + (maxF - baseF) * dynLevel;
    }

    // Antecipação: completa a velocidade do alvo só no que o usuário ainda não está dando.
    private static double TopUp(double want, double userRate)
    {
        if (want == 0)
            return 0;
        if (Math.Sign(userRate) != Math.Sign(want))
            return want;
        return Math.Sign(want) * Math.Max(0, Math.Abs(want) - Math.Abs(userRate));
    }

    // Quanto a câmera girou (px) entre t0 e t1, segundo a curva medida.
    private (double mx, double my) Motion(Calib c, double t0, double t1)
    {
        HistIAll(t0, scratch0);
        HistIAll(t1, scratch1);
        double mx = 0, my = 0;
        for (int b = 0; b < NB; b++)
        {
            mx += c.Kx[b] * (scratch1[0][b] - scratch0[0][b]);
            my += c.Ky[b] * (scratch1[1][b] - scratch0[1][b]);
        }
        return (mx * c.Scale, my * c.Scale);
    }

    private void OnMeasurement(Calib c, double r, double ex, double ey, double sp, bool learn)
    {
        // Sem calibração ainda: previsão DESLIGADA. Com uma curva chutada a previsão erraria e o
        // rastreio ia "pular" a cada frame. Até aprender, o controle só puxa devagar e com cautela.
        bool conf = c.CanPredict;
        double lag = c.LagOr(LagDefault);
        var (bx, by) = conf ? Motion(c, r - lag, r) : (0, 0);
        // Medição levada até o instante da chegada: desconta o giro feito durante o atraso.
        double zmx = ex - bx;
        double zmy = ey - by;

        double jump = conf ? Math.Max(40, 0.35 * sp) : Math.Max(60, 0.5 * sp);
        bool continuing = false;
        double px = 0, py = 0, h = 1;
        if (track && r - lastMeas <= Coast)
        {
            var (gx, gy) = conf ? Motion(c, zT, r) : (0, 0);
            h = Math.Max(1, r - zT);
            px = zX + (conf ? vX * h : 0) - gx;
            py = zY + (conf ? vY * h : 0) - gy;
            continuing = Math.Abs(zmx - px) + Math.Abs(zmy - py) <= jump;
        }

        if (havePrev && r - pT is > 0 and < 300)
            measGap = measGap * 0.9 + (r - pT) * 0.1;

        // 1) Calibração: mesmo alvo, ~parado no mundo -> -Δe ≈ Σ K_faixa · ∫stick_faixa (com atraso).
        //    Antes de calibrar, a continuidade vem da própria caixa (salto cru limitado dentro do Update).
        bool sameTarget = continuing && r - trackSince >= LearnMinTrackMs
            && (!conf || (Math.Abs(vX) < LearnMaxTargetSpeed && Math.Abs(vY) < LearnMaxTargetSpeed));
        if (learn && havePrev && r - pT is > 0 and <= 70 && sameTarget)
            c.Update(this, pT, pX, pY, r, ex, ey);
        havePrev = true;
        pT = r;
        pX = ex;
        pY = ey;

        // 2) Rastreamento α-β no referencial do mundo.
        if (continuing)
        {
            GuardOvershoot(c, r, ex, ey);
            double dNow = Math.Sqrt(ex * ex + ey * ey);
            if (c.ConfidentX && r - cappedAt < 60 && dNow > 10 && !double.IsNaN(prevDist) && dNow >= prevDist - 2)
                c.Range = Math.Min(FullScale, Math.Max(c.Range, TrustMin / TrustGrow) * 1.12);
            // Só acumula com o erro PARADO ou crescendo (rastro de alvo andando). Aproximando de um alvo
            // parado o erro fecha rápido -> não acumula (senão o integral "embala" e passa do alvo).
            double hm = Math.Max(1, r - lastMeas);
            bool closing = !double.IsNaN(prevDist) && (prevDist - dNow) / hm > Math.Max(0.04, dNow / 500);
            // E só depois do agarre inicial (no começo o erro "não fecha" só por causa do atraso do jogo) e
            // com o rastreio vendo o alvo ANDAR de verdade (> 60 px/s): alvo parado nunca acumula.
            bool moving = vX * vX + vY * vY > 0.06 * 0.06;
            bool stalled = !double.IsNaN(prevDist) && !closing && moving && r - trackSince >= 220;
            prevDist = dNow;
            Integrate(ref iX, ex, hm, stalled);
            Integrate(ref iY, ey, hm, stalled);
            double resX = zmx - px, resY = zmy - py;
            double tS = Math.Clamp(Smooth, 0, 100) / 100.0;
            double alpha = 1 - 0.75 * tS;                    // 1 (cru) -> 0.25 (bem filtrado)
            double beta = 0.5 * alpha * alpha / (2 - alpha); // velocidade: sempre mais filtrada
            zX = px + alpha * resX;
            zY = py + alpha * resY;
            if (conf)
            {
                vX = Math.Clamp(vX + beta * resX / h, -MaxTargetSpeed, MaxTargetSpeed);
                vY = Math.Clamp(vY + beta * resY / h, -MaxTargetSpeed, MaxTargetSpeed);
            }
            else
                vX = vY = 0; // sem descontar o nosso giro, a "velocidade do alvo" seria lixo
            zT = r;
            lastMeas = r;
            span = sp;
            return;
        }

        // Alvo novo (ou trocou de alvo / ficou muito tempo sem ver): começa do zero, entrada suave.
        track = true;
        trackSince = r;
        grabE0 = Math.Sqrt(ex * ex + ey * ey);
        grabDirX = grabE0 > 0 ? ex / grabE0 : 0;
        grabDirY = grabE0 > 0 ? ey / grabE0 : 0;
        grabOver = grabRelaxed = false;
        grabNearSince = double.NaN;
        prevDist = double.NaN;
        iX = iY = 0;
        zX = zmx;
        zY = zmy;
        vX = vY = 0;
        zT = r;
        ramp = 0;
        lastMeas = r;
        span = sp;
    }

    // Ti = tempo pra o integral sozinho cobrir o erro: Força 100 -> 220 ms, Força 0 -> 900 ms.
    // Erro pequeno (≤ deadzone+3 px) não acumula (tremor da caixa). Trocou de lado: corta pela metade.
    private void Integrate(ref double acc, double e, double h, bool accumulate)
    {
        h = Math.Clamp(h, 0, 120);
        if (acc != 0 && Math.Sign(e) != Math.Sign(acc) && Math.Abs(e) > DeadzonePx + 3)
            acc = 0; // passou do alvo nesse eixo: o integral é que empurrou, solta
        double mag = Math.Abs(e) - (DeadzonePx + 3);
        if (mag <= 0 || !accumulate)
            return;
        double ti = 900 - 680 * Math.Clamp(forceNow, 0, 100) / 100.0 - 80 * Boost; // Força 200 -> 140 ms
        acc = Math.Clamp(acc + Math.Sign(e) * mag * h / (ti * ti), -MaxTargetSpeed, MaxTargetSpeed);
    }

    // Trava de overshoot. Usa a medição CRUA (o que a IA viu, sem modelo): se o alvo foi parar do OUTRO lado
    // da mira em relação ao começo do agarre, sem você estar mexendo forte, o assist passou do ponto ->
    // o jogo gira mais do que o modelo acha. Fica 1,5x mais cauteloso (até 4x). Agarre que assenta sem
    // passar (perto da mira por 250 ms) relaxa a trava em 10%.
    private void GuardOvershoot(Calib c, double r, double ex, double ey)
    {
        // Só conta quando o assist estava puxando (passada sua, com ele desligado, não é culpa do modelo).
        if (!c.CanPredict || grabE0 < 25 || r - pullingAt > 100)
            return;
        double along = ex * grabDirX + ey * grabDirY;
        bool userQuiet = r - userBusyAt > 150;
        if (userQuiet && along < -Math.Max(8, 0.12 * grabE0))
        {
            // Cresce conforme o tamanho da passada (1,25x .. 2x). Cada cruzamento conta: se o assist
            // oscilar de um lado pro outro, cada ida esfria mais e a oscilação morre rápido.
            double frac = Math.Clamp(-along / grabE0, 0.25, 1.0);
            grabOver = true;
            c.Scale = Math.Min(OverMax, c.Scale * (1 + frac));
            c.Overshoots++;
            double d0 = Math.Sqrt(ex * ex + ey * ey);
            grabE0 = d0;
            grabDirX = d0 > 0 ? ex / d0 : 0;
            grabDirY = d0 > 0 ? ey / d0 : 0;
            return;
        }
        double d = Math.Sqrt(ex * ex + ey * ey);
        if (d < 6)
        {
            if (double.IsNaN(grabNearSince))
                grabNearSince = r;
            else if (!grabOver && !grabRelaxed && r - grabNearSince >= 250 && c.Scale > 1)
            {
                c.Scale = Math.Max(1, c.Scale / OverRelax);
                grabRelaxed = true;
            }
        }
        else
            grabNearSince = double.NaN;
    }

    private bool Active(bool aiming, bool shooting) => Activation switch
    {
        "always" => true,
        "fire" => shooting,
        "both" => aiming && shooting,
        _ => aiming, // "ads"
    };

    private static short Clamp(double value) => (short)Math.Clamp(Math.Round(value), short.MinValue, short.MaxValue);

    // ---- histórico do stick total, por eixo e por faixa (integral acumulada, unidades·ms) ----

    private void HistAdvance(double t)
    {
        if (hCount == 0)
        {
            hHead = 0;
            hCount = 1;
            hT[0] = t;
            for (int ax = 0; ax < 2; ax++)
            {
                hRaw[ax][0] = 0;
                for (int b = 0; b < NB; b++)
                    hI[ax][b][0] = hS[ax][b][0] = 0;
            }
            return;
        }
        int i = hHead;
        double h = t - hT[i];
        if (h <= 0)
            return;
        int n = (i + 1) % HistCap;
        hT[n] = t;
        for (int ax = 0; ax < 2; ax++)
        {
            hRaw[ax][n] = hRaw[ax][i];
            for (int b = 0; b < NB; b++)
            {
                hI[ax][b][n] = hI[ax][b][i] + hS[ax][b][i] * h;
                hS[ax][b][n] = hS[ax][b][i];
            }
        }
        hHead = n;
        if (hCount < HistCap)
            hCount++;
    }

    private void HistSetStick(double sx, double sy)
    {
        if (hCount == 0)
            return;
        SetAxis(0, sx);
        SetAxis(1, sy);

        void SetAxis(int ax, double v)
        {
            hRaw[ax][hHead] = v;
            int bin = BinOf(v);
            for (int b = 0; b < NB; b++)
                hS[ax][b][hHead] = b == bin ? v : 0;
        }
    }

    // Integrais acumuladas de todas as faixas no instante t (stick constante entre ticks).
    private void HistIAll(double t, double[][] dst)
    {
        if (hCount == 0)
        {
            Array.Clear(dst[0]);
            Array.Clear(dst[1]);
            return;
        }
        int k = hHead;
        for (int n = 0; n < hCount; n++)
        {
            if (hT[k] <= t)
            {
                double h = t - hT[k];
                for (int ax = 0; ax < 2; ax++)
                    for (int b = 0; b < NB; b++)
                        dst[ax][b] = hI[ax][b][k] + hS[ax][b][k] * h;
                return;
            }
            k = (k - 1 + HistCap) % HistCap;
        }
        int oldest = (hHead - hCount + 1 + HistCap) % HistCap;
        for (int ax = 0; ax < 2; ax++)
            for (int b = 0; b < NB; b++)
                dst[ax][b] = hI[ax][b][oldest];
    }

    // Maior |stick cru| (vetor) registrado entre t0 e t1.
    private double HistMaxStick(double t0, double t1)
    {
        double best = 0;
        int k = hHead;
        for (int n = 0; n < hCount; n++)
        {
            double tk = hT[k];
            if (tk < t0)
                break;
            if (tk <= t1)
                best = Math.Max(best, Math.Sqrt(hRaw[0][k] * hRaw[0][k] + hRaw[1][k] * hRaw[1][k]));
            k = (k - 1 + HistCap) % HistCap;
        }
        return best;
    }

    // Regressão linear recursiva (com esquecimento) do ganho por faixa, por eixo, pra cada atraso
    // candidato; fica com o atraso que melhor explica o movimento (se a evidência for forte).
    private sealed class Calib
    {
        private readonly double[][][,] a = New3(); // [eixo][atraso] -> matriz normal NB×NB
        private readonly double[][][] g = New2();  // [eixo][atraso] -> vetor NB
        private readonly double[][] sxxRaw = [new double[Lags.Length], new double[Lags.Length]];
        private readonly double[] syy = new double[2];
        private double n;                    // número efetivo de amostras (com esquecimento)
        private readonly double[][] lut = [new double[LutN + 1], new double[LutN + 1]]; // giro(|s|) monotônico
        public readonly double[] Kx = new double[NB], Ky = new double[NB];
        public double Lag = LagDefault, Range;
        public bool ConfidentX, ConfidentY, LagKnown;
        // Uma curva plana na região útil faz o inverso saltar para um stick alto mesmo
        // para erros pequenos. Sem atraso identificado, a previsão também não é confiável.
        public bool CanPredict => ConfidentX && LagKnown
            && Rate(0, 0.25 * FullScale) >= 0.025
            && Rate(1, 0.25 * FullScale) >= 0.025;
        // Trava de segurança (malha fechada): multiplica o giro previsto. Sobe 1,5x quando o assist PASSA do
        // alvo sozinho (o jogo gira mais do que o modelo acha: calibração ruim, freio de mira do jogo,
        // caixa errada no aprendizado); desce devagar quando agarra sem passar.
        public double Scale = 1;
        public int Overshoots;
        private readonly double[][] sTmp = [new double[NB], new double[NB]];
        private readonly double[][] i0 = [new double[NB], new double[NB]], i1 = [new double[NB], new double[NB]];

        public Calib()
        {
            Array.Fill(Kx, KDefault);
            Array.Fill(Ky, KDefault);
            BuildLut(0, NB - 1);
            BuildLut(1, NB - 1);
        }

        private static double[][][,] New3()
        {
            var r = new double[2][][,];
            for (int ax = 0; ax < 2; ax++)
            {
                r[ax] = new double[Lags.Length][,];
                for (int j = 0; j < Lags.Length; j++)
                    r[ax][j] = new double[NB, NB];
            }
            return r;
        }

        private static double[][][] New2()
        {
            var r = new double[2][][];
            for (int ax = 0; ax < 2; ax++)
            {
                r[ax] = new double[Lags.Length][];
                for (int j = 0; j < Lags.Length; j++)
                    r[ax][j] = new double[NB];
            }
            return r;
        }

        public double LagOr(double fallback) => ConfidentX && LagKnown ? Lag : fallback;

        // Giro (px/ms) com stick s no eixo, pela curva medida (monotônica).
        public double Rate(int ax, double s)
        {
            double a = Math.Min(1, Math.Abs(s) / FullScale) * LutN;
            int i = Math.Min(LutN - 1, (int)a);
            double f = a - i;
            return Scale * Math.Sign(s) * (lut[ax][i] * (1 - f) + lut[ax][i + 1] * f);
        }

        // Stick que dá o giro r no eixo (inverso da curva medida).
        public double Inv(int ax, double r)
        {
            double want = Math.Abs(r) / Scale;
            if (want <= 0)
                return 0;
            double[] l = lut[ax];
            if (want >= l[LutN])
                return Math.Sign(r) * FullScale;
            int lo = 0, hi = LutN;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) / 2;
                if (l[mid] < want) lo = mid; else hi = mid;
            }
            double span = l[hi] - l[lo];
            double f = span > 1e-12 ? (want - l[lo]) / span : 1;
            return Math.Sign(r) * (lo + f) / LutN * FullScale;
        }

        // Curva de stick de jogo não "achata": o ganho (giro por unidade de stick) nunca cai quando o stick
        // aumenta (deadzone e curva só fazem ele CRESCER). Faixa alta medida mais baixa que a anterior é
        // dado ruim (ex.: caixa presa na tela durante o aprendizado) e virava curva plana -> stick 100%.
        // Regressão isotônica ponderada (pool-adjacent-violators): faixas vizinhas fora de ordem viram a
        // MÉDIA ponderada pelo quanto de dado cada uma tem. Não empurra a curva pra cima nem pra baixo
        // (pegar o máximo propagava ruído de faixa com pouco dado e superestimava tudo).
        private static void Isotonic(double[] k, double[] w)
        {
            int n = k.Length;
            var val = new double[n];
            var wt = new double[n];
            var len = new int[n];
            int top = 0;
            for (int i = 0; i < n; i++)
            {
                val[top] = k[i];
                wt[top] = Math.Max(w[i], 1e-9);
                len[top] = 1;
                while (top > 0 && val[top - 1] > val[top])
                {
                    double ww = wt[top - 1] + wt[top];
                    val[top - 1] = (val[top - 1] * wt[top - 1] + val[top] * wt[top]) / ww;
                    wt[top - 1] = ww;
                    len[top - 1] += len[top];
                    top--;
                }
                top++;
            }
            int o = 0;
            for (int b = 0; b < top; b++)
                for (int q = 0; q < len[b]; q++)
                    k[o++] = val[b];
        }

        private void Monotone(double[] k, int ax, int j)
        {
            var w = new double[NB];
            for (int b = 0; b < NB; b++)
                w[b] = a[ax][j][b, b];
            Isotonic(k, w);
        }

        // Curva giro(|s|) a partir dos ganhos por faixa: interpola entre os centros das faixas; acima da
        // última faixa medida, assume ganho crescendo (lado seguro). Força monotonicidade.
        private void BuildLut(int ax, int lastSeen)
        {
            double[] k = ax == 0 ? Kx : Ky;
            double[] l = lut[ax];
            l[0] = 0;
            for (int i = 1; i <= LutN; i++)
            {
                double m = (double)i / LutN;
                double gain;
                if (m >= BinCenter[lastSeen])
                    gain = k[lastSeen] * Math.Pow(m / BinCenter[lastSeen], GrowBeyond);
                else if (m <= BinCenter[0])
                    gain = k[0];
                else
                {
                    int b = 0;
                    while (b < NB - 2 && m > BinCenter[b + 1]) b++;
                    double f = (m - BinCenter[b]) / (BinCenter[b + 1] - BinCenter[b]);
                    gain = k[b] * (1 - f) + k[b + 1] * f;
                }
                l[i] = Math.Max(l[i - 1], gain * m * FullScale);
            }
        }

        // Resolve (A + μ·DᵀD)·K = g (suavização entre faixas vizinhas) e devolve a soma de resíduos².
        private double Solve(int ax, int j, double[] k)
        {
            var m = new double[NB, NB + 1];
            double[,] aj = a[ax][j];
            double tr = 0;
            for (int i = 0; i < NB; i++)
                tr += aj[i, i];
            double mu = SmoothRel * tr / NB + 1e6;
            for (int r = 0; r < NB; r++)
            {
                for (int q = 0; q < NB; q++)
                    m[r, q] = aj[r, q];
                m[r, NB] = g[ax][j][r];
            }
            for (int i = 0; i < NB - 1; i++)
            {
                m[i, i] += mu;
                m[i + 1, i + 1] += mu;
                m[i, i + 1] -= mu;
                m[i + 1, i] -= mu;
            }
            // Eliminação de Gauss com pivoteamento parcial.
            for (int col = 0; col < NB; col++)
            {
                int piv = col;
                for (int r = col + 1; r < NB; r++)
                    if (Math.Abs(m[r, col]) > Math.Abs(m[piv, col])) piv = r;
                if (Math.Abs(m[piv, col]) < 1e-30)
                {
                    Array.Clear(k);
                    return double.MaxValue;
                }
                if (piv != col)
                    for (int q = 0; q <= NB; q++)
                        (m[col, q], m[piv, q]) = (m[piv, q], m[col, q]);
                for (int r = col + 1; r < NB; r++)
                {
                    double f = m[r, col] / m[col, col];
                    for (int q = col; q <= NB; q++)
                        m[r, q] -= f * m[col, q];
                }
            }
            for (int r = NB - 1; r >= 0; r--)
            {
                double acc = m[r, NB];
                for (int q = r + 1; q < NB; q++)
                    acc -= m[r, q] * k[q];
                k[r] = acc / m[r, r];
            }
            // RSS = Σy² - 2·Kᵀg + Kᵀ·A·K
            double rss = syy[ax];
            for (int r = 0; r < NB; r++)
            {
                rss -= 2 * k[r] * g[ax][j][r];
                double ak = 0;
                for (int q = 0; q < NB; q++)
                    ak += aj[r, q] * k[q];
                rss += k[r] * ak;
            }
            return Math.Max(0, rss);
        }

        public void Update(AimAssist owner, double r0, double e0x, double e0y, double r1, double e1x, double e1y)
        {
            double yx = -(e1x - e0x), yy = -(e1y - e0y);
            if (Math.Abs(yx) > 150 || Math.Abs(yy) > 150)
                return; // salto absurdo (caixa errada)

            syy[0] = Forget * syy[0] + yx * yx;
            syy[1] = Forget * syy[1] + yy * yy;
            n = Forget * n + 1;
            Range = Math.Max(Range, owner.HistMaxStick(r1 - Lags[^1], r1 - 20));
            // Causalidade: com atraso menor que o intervalo entre capturas, a janela de stick conteria a
            // REAÇÃO do próprio assist ao ruído da medição anterior -> ajuste falso (viés de laço fechado).
            double minLag = r1 - r0 + 2;
            for (int j = 0; j < Lags.Length; j++)
            {
                bool use = Lags[j] >= minLag;
                if (use)
                {
                    owner.HistIAll(r1 - Lags[j], i1);
                    owner.HistIAll(r0 - Lags[j], i0);
                }
                for (int ax = 0; ax < 2; ax++)
                {
                    double y = ax == 0 ? yx : yy;
                    double[] sv = sTmp[ax];
                    double raw = 0;
                    for (int b = 0; b < NB; b++)
                    {
                        sv[b] = use ? i1[ax][b] - i0[ax][b] : 0;
                        raw += sv[b];
                    }
                    double[,] aj = a[ax][j];
                    double[] gj = g[ax][j];
                    for (int r = 0; r < NB; r++)
                    {
                        gj[r] = Forget * gj[r] + y * sv[r];
                        for (int q = 0; q < NB; q++)
                            aj[r, q] = Forget * aj[r, q] + sv[r] * sv[q];
                    }
                    sxxRaw[ax][j] = Forget * sxxRaw[ax][j] + raw * raw;
                }
            }

            // Melhor atraso (soma dos resíduos dos dois eixos).
            var kTmp = new double[NB];
            int bl = -1;
            double bestRes = double.MaxValue;
            var resOf = new double[Lags.Length];
            for (int j = 0; j < Lags.Length; j++)
            {
                resOf[j] = double.MaxValue;
                if (sxxRaw[0][j] < ExciteMin)
                    continue;
                double res = Solve(0, j, kTmp);
                res += sxxRaw[1][j] >= ExciteMin ? Solve(1, j, kTmp) : syy[1];
                resOf[j] = res;
                if (res < bestRes)
                {
                    bestRes = res;
                    bl = j;
                }
            }
            if (bl < 0)
                return;

            // Atraso: só confia se o melhor for claramente melhor que atrasos a >= 24 ms dele.
            double far = double.MaxValue;
            for (int j = 0; j < Lags.Length; j++)
                if (Math.Abs(Lags[j] - Lags[bl]) >= LagFar)
                    far = Math.Min(far, resOf[j]);
            bool lagKnown = far < double.MaxValue && far - bestRes >= Significance * bestRes / Math.Max(1, n);

            // Ganhos por faixa no atraso escolhido (negativo não existe: zera).
            var kx = new double[NB];
            double rssX = Solve(0, bl, kx);
            int lastX = LastSeen(0, bl);
            double kAvg = WeightedGain(0, bl, kx);
            if (kAvg >= KMin && kAvg <= KMax && Explains(0, rssX))
            {
                for (int b = 0; b < NB; b++)
                    Kx[b] = Math.Max(0, kx[b]);
                Monotone(Kx, 0, bl);
                Lag = Lags[bl];
                LagKnown = lagKnown;
                ConfidentX = true;
                BuildLut(0, lastX);
                if (!ConfidentY)
                {
                    Array.Copy(Kx, Ky, NB);
                    BuildLut(1, lastX);
                }
            }
            if (ConfidentX && sxxRaw[1][bl] >= ExciteMin)
            {
                var ky = new double[NB];
                double rssY = Solve(1, bl, ky);
                double kyAvg = WeightedGain(1, bl, ky);
                if (kyAvg >= KMin && kyAvg <= KMax && Explains(1, rssY))
                {
                    for (int b = 0; b < NB; b++)
                        Ky[b] = Math.Max(0, ky[b]);
                    Monotone(Ky, 1, bl);
                    ConfidentY = true;
                    BuildLut(1, Math.Max(LastSeen(1, bl), 0));
                }
            }
        }

        // O modelo explica o movimento? R² alto, OU (com muitas amostras) um ganho estatisticamente
        // forte: com sensibilidade alta cada passo é pequeno perto do tremor da caixa e o R² fica baixo
        // mesmo com o ganho certo. Estatística F ≈ (Σy² - RSS) / (RSS/n).
        private const double ExplainF = 40;
        private bool Explains(int ax, double rss)
        {
            if (syy[ax] <= 0 || rss >= syy[ax])
                return false;
            double r2 = 1 - rss / syy[ax];
            return r2 >= 0.25 || (n >= 60 && r2 >= 0.08 && (syy[ax] - rss) / (rss / n) >= ExplainF);
        }

        // Última faixa com excitação suficiente (acima dela a curva é extrapolada).
        private int LastSeen(int ax, int j)
        {
            int last = 0;
            for (int b = 0; b < NB; b++)
                if (a[ax][j][b, b] >= ExciteBin)
                    last = b;
            return last;
        }

        // Ganho médio ponderado pela excitação de cada faixa (pra checar se é plausível).
        private double WeightedGain(int ax, int j, double[] k)
        {
            double num = 0, den = 0;
            for (int b = 0; b < NB; b++)
            {
                double w = a[ax][j][b, b];
                num += w * k[b];
                den += w;
            }
            return den > 0 ? num / den : 0;
        }
    }
}
