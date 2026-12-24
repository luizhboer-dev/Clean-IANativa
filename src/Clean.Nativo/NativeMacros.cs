namespace Clean.Desktop;

internal sealed record NativeMacroSettings(
    bool Recoil = false,
    int RecoilVertical = 20,
    int RecoilHorizontal = 0,
    bool RecoilAdsOnly = false,
    bool AutoPing = false,
    int PingIntervalMs = 740,
    bool PingAdsOnly = false,
    ushort PingScanCode = 0,
    string? PingKey = null,
    bool DoubleY = false,
    ushort DoubleYScanCode = 0,
    string? DoubleYKey = null,
    int DoubleYTapGapMs = 53,
    int DoubleYRepeatGapMs = 180,
    bool SlideCancel = false,
    int SlideDelayMs = 300,
    ushort JumpScanCode = 0,
    string? JumpKey = null,
    ushort CrouchScanCode = 0,
    string? CrouchKey = null,
    bool AutoJump = false,
    int JumpIntervalMs = 300,
    string? AutoJumpKey = null,
    bool Parachute = false,
    string ParachuteKey = "AltLeft",
    int ParachuteBoost = 50,
    bool DropMoney = false,
    ushort[] DropSequenceScanCodes = null!,
    bool AimBuff = false,
    string AimBuffMode = "both",
    int AimBuffAmplitude = 3,
    int AimBuffSpeed = 25,
    int AimBuffIntensity = 60,
    bool RapidFire = false,
    int RapidFireIntervalMs = 50)
{
    public static NativeMacroSettings Default { get; } = new() { DropSequenceScanCodes = [] };

    public NativeMacroSettings Normalize() => this with
    {
        RecoilVertical = Math.Clamp(RecoilVertical, 0, 100),
        RecoilHorizontal = Math.Clamp(RecoilHorizontal, -100, 100),
        PingIntervalMs = Math.Clamp(PingIntervalMs, 100, 3000),
        PingScanCode = ResolveKey(PingKey, PingScanCode),
        DoubleYScanCode = ResolveKey(DoubleYKey, DoubleYScanCode),
        DoubleYTapGapMs = Math.Clamp(DoubleYTapGapMs, 20, 180),
        DoubleYRepeatGapMs = Math.Clamp(DoubleYRepeatGapMs, 40, 1000),
        SlideDelayMs = Math.Clamp(SlideDelayMs, 0, 1000),
        JumpScanCode = ResolveKey(JumpKey ?? AutoJumpKey, JumpScanCode),
        CrouchScanCode = ResolveKey(CrouchKey, CrouchScanCode),
        JumpIntervalMs = Math.Clamp(JumpIntervalMs, 80, 1200),
        ParachuteBoost = Math.Clamp(ParachuteBoost, 1, 100),
        DropSequenceScanCodes = DropSequenceScanCodes ?? [],
        AimBuffMode = NormalizeAimBuffMode(AimBuffMode),
        AimBuffAmplitude = Math.Clamp(AimBuffAmplitude, 1, 20),
        AimBuffSpeed = Math.Clamp(AimBuffSpeed, 1, 100),
        AimBuffIntensity = Math.Clamp(AimBuffIntensity, 1, 100),
        RapidFireIntervalMs = Math.Clamp(RapidFireIntervalMs, 10, 500)
    };

    private static ushort ResolveKey(string? keyName, ushort existing) =>
        !string.IsNullOrEmpty(keyName) ? Input.ScanCodes.FromKeyName(keyName) : existing;

    internal static string NormalizeAimBuffMode(string? mode) =>
        mode is "aiming" or "shooting" or "always" ? mode : "both";
}

internal sealed class NativeMacros
{
    private const int PingPressMs = 40;
    private const int DoubleYPressMs = 53;
    private const int ManualInputWindowMs = 120;
    private const int DropStepMs = 80;

    private readonly object heldLock = new();
    private readonly HashSet<(nint Device, string Key)> held = [];
    private long? pingStarted;
    private long? doubleYStarted;
    private bool doubleYRequested;
    private bool dropRequested;
    private bool stanceHeld;
    private long? slideDue;
    private long slideUntil;
    private long? jumpStarted;
    private long? dropStarted;
    private int dropStep;
    private long? lastMouseMotion;
    private long? lastKeyActivity;
    private bool pingKeyDown;
    private bool doubleYKeyDown;
    private bool jumpKeyDown;
    private long rapidFireLast;

    public NativeMacroSettings Settings { get; set; } = NativeMacroSettings.Default;
    public volatile bool IsAiming;
    public volatile bool IsShooting;

    public void NoteMouseMotion(long now) => lastMouseMotion = now;
    public void NoteKeyActivity(long now) => lastKeyActivity = now;

    public bool Handles(string key) =>
        (Settings.Parachute && key == Settings.ParachuteKey)
        || (Settings.DoubleY && key == "DoubleYTrigger")
        || (Settings.DropMoney && key == "DropMoneyTrigger");

    public bool Key(nint device, string key, bool down)
    {
        bool parachute = Settings.Parachute && key == Settings.ParachuteKey;
        if (!parachute)
            return false;

        var input = (device, key);
        lock (heldLock)
        {
            if (down)
                held.Add(input);
            else
                held.Remove(input);
        }
        return true;
    }

    public void ReleaseDevice(nint device) { lock (heldLock) held.RemoveWhere(input => input.Device == device); }

    public void Clear()
    {
        lock (heldLock) held.Clear();
        IsAiming = IsShooting = false;
        pingStarted = doubleYStarted = slideDue = jumpStarted = dropStarted = null;
        doubleYRequested = dropRequested = stanceHeld = false;
        pingKeyDown = doubleYKeyDown = jumpKeyDown = false;
        lastMouseMotion = lastKeyActivity = null;
        slideUntil = 0;
        dropStep = 0;
    }

    public void Tick(long now, bool aiming, bool shooting, INativeMouseInjector mouse, INativeKeyInjector keys)
    {
        TickRecoil(now, aiming, shooting, mouse);
        TickAimBuff(now, aiming, shooting, mouse);
        TickPing(now, aiming, shooting, keys);
        TickDoubleY(now, keys);
        TickAutoJump(now, keys);
        TickSlideCancel(now, keys);
        TickDropMoney(now, keys);
        TickRapidFire(now, shooting, mouse);
        TickParachute(now, mouse);
    }

    private void TickRecoil(long now, bool aiming, bool shooting, INativeMouseInjector mouse)
    {
        if (!Settings.Recoil || !shooting)
            return;
        if (Settings.RecoilAdsOnly && !aiming)
            return;
        int dx = Settings.RecoilHorizontal;
        int dy = Settings.RecoilVertical;
        if (dx != 0 || dy != 0)
            mouse.InjectMouseDelta(dx, dy);
    }

    private void TickAimBuff(long now, bool aiming, bool shooting, INativeMouseInjector mouse)
    {
        if (!Settings.AimBuff)
            return;
        bool active = Settings.AimBuffMode switch
        {
            "always" => true,
            "aiming" => aiming,
            "shooting" => shooting,
            _ => aiming && shooting
        };
        if (!active)
            return;

        bool always = Settings.AimBuffMode == "always";
        bool mouseBusy = always && lastMouseMotion is { } mm && now - mm < ManualInputWindowMs;
        if (mouseBusy)
            return;

        double boost = 1 + (Settings.AimBuffIntensity - 1) / 99.0 * 1.35;
        int amplitude = Math.Clamp((int)Math.Round(Settings.AimBuffAmplitude * boost), 1, 30);
        int tickDelay = Math.Max(5, 24 - (int)Math.Round(Settings.AimBuffSpeed / 100.0 * 18));
        int switchTicks = Math.Max(1, 9 - Settings.AimBuffSpeed / 12);
        long half = Math.Max(1, (long)switchTicks * tickDelay);
        int direction = now / half % 2 == 0 ? 1 : -1;
        mouse.InjectMouseDelta(direction * amplitude, 0);
    }

    private void TickPing(long now, bool aiming, bool shooting, INativeKeyInjector keys)
    {
        if (!Settings.AutoPing || Settings.PingScanCode == 0 || !shooting)
        {
            ReleasePingKey(keys);
            pingStarted = null;
            return;
        }
        if (Settings.PingAdsOnly && !aiming)
        {
            ReleasePingKey(keys);
            pingStarted = null;
            return;
        }
        if (pingStarted is null || now - pingStarted.Value >= Settings.PingIntervalMs)
            pingStarted = now;

        bool press = now - pingStarted.Value < PingPressMs;
        if (press && !pingKeyDown)
        {
            keys.SendKey(Settings.PingScanCode, true);
            pingKeyDown = true;
        }
        else if (!press && pingKeyDown)
        {
            keys.SendKey(Settings.PingScanCode, false);
            pingKeyDown = false;
        }
    }

    private void ReleasePingKey(INativeKeyInjector keys)
    {
        if (pingKeyDown)
        {
            keys.SendKey(Settings.PingScanCode, false);
            pingKeyDown = false;
        }
    }

    private void TickDoubleY(long now, INativeKeyInjector keys)
    {
        if (!Settings.DoubleY || Settings.DoubleYScanCode == 0)
        {
            ReleaseDoubleYKey(keys);
            doubleYStarted = null;
            return;
        }

        int secondTap = DoubleYPressMs + Settings.DoubleYTapGapMs;
        int endOfPair = secondTap + DoubleYPressMs;
        if (doubleYStarted is { } start)
        {
            long elapsed = now - start;
            if (elapsed < endOfPair + Settings.DoubleYRepeatGapMs)
            {
                bool press = elapsed < DoubleYPressMs || (elapsed >= secondTap && elapsed < endOfPair);
                SetDoubleYKey(press, keys);
                return;
            }
            doubleYStarted = null;
        }
        if (!doubleYRequested)
        {
            ReleaseDoubleYKey(keys);
            return;
        }
        doubleYRequested = false;
        doubleYStarted = now;
        SetDoubleYKey(true, keys);
    }

    private void SetDoubleYKey(bool down, INativeKeyInjector keys)
    {
        if (down && !doubleYKeyDown)
        {
            keys.SendKey(Settings.DoubleYScanCode, true);
            doubleYKeyDown = true;
        }
        else if (!down && doubleYKeyDown)
        {
            keys.SendKey(Settings.DoubleYScanCode, false);
            doubleYKeyDown = false;
        }
    }

    private void ReleaseDoubleYKey(INativeKeyInjector keys)
    {
        if (doubleYKeyDown)
        {
            keys.SendKey(Settings.DoubleYScanCode, false);
            doubleYKeyDown = false;
        }
    }

    private void TickAutoJump(long now, INativeKeyInjector keys)
    {
        if (!Settings.AutoJump || Settings.JumpScanCode == 0 || !jumpKeyDown)
            return;

        if (jumpStarted is null || now - jumpStarted.Value >= Settings.JumpIntervalMs)
            jumpStarted = now;

        bool press = now - jumpStarted.Value < 42;
        if (press)
            keys.SendKey(Settings.JumpScanCode, true);
        else
            keys.SendKey(Settings.JumpScanCode, false);
    }

    private void TickSlideCancel(long now, INativeKeyInjector keys)
    {
        if (!Settings.SlideCancel || Settings.JumpScanCode == 0)
            return;

        if (stanceHeld)
        {
            if (slideDue is null)
                slideDue = now + Settings.SlideDelayMs;
        }

        if (slideDue is { } due && now >= due)
        {
            slideDue = null;
            slideUntil = now + 42;
        }

        if (now < slideUntil)
            keys.SendKey(Settings.JumpScanCode, true);
        else if (slideUntil > 0 && now >= slideUntil)
        {
            keys.SendKey(Settings.JumpScanCode, false);
            slideUntil = 0;
        }
    }

    private void TickDropMoney(long now, INativeKeyInjector keys)
    {
        if (!Settings.DropMoney || Settings.DropSequenceScanCodes is not { Length: > 0 } seq)
            return;

        if (dropStarted is { } start)
        {
            long elapsed = now - start;
            int step = (int)(elapsed / DropStepMs);
            if (step < seq.Length * 2)
            {
                int keyIndex = step / 2;
                bool press = step % 2 == 0;
                if (step != dropStep)
                {
                    dropStep = step;
                    keys.SendKey(seq[keyIndex], press);
                }
                return;
            }
            dropStarted = null;
        }

        if (!dropRequested)
            return;
        dropRequested = false;
        dropStarted = now;
        dropStep = -1;
    }

    private void TickRapidFire(long now, bool shooting, INativeMouseInjector mouse)
    {
        if (!Settings.RapidFire || Settings.RapidFireIntervalMs <= 0 || !shooting)
            return;

        if (now - rapidFireLast >= Settings.RapidFireIntervalMs)
        {
            rapidFireLast = now;
            mouse.InjectMouseDelta(0, 0);
        }
    }

    private void TickParachute(long now, INativeMouseInjector mouse)
    {
        // No modo nativo o paraquedas não amplifica stick; deixamos reservado para expansão futura.
    }

    private bool IsHeld(string key)
    {
        lock (heldLock)
        {
            foreach (var input in held)
                if (input.Key == key)
                    return true;
            return false;
        }
    }
}
