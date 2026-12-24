using Clean.Desktop;

namespace Clean.Desktop.Input;

/// <summary>
/// Injeta teclas no nível do driver (Interception) ou via SendInput.
/// SendKey é lock-free no hot path.
/// </summary>
internal sealed class NativeKeyInjector : INativeKeyInjector, IDisposable
{
    private readonly nint context;
    private readonly int keyboardDevice;
    private readonly bool interceptionAvailable;

    public NativeKeyInjector()
    {
        if (!InterceptionBindings.TryLoad())
            return;

        try
        {
            context = InterceptionBindings.CreateContext();
            if (context == 0)
                return;
            keyboardDevice = InterceptionBindings.FindFirstKeyboard(context);
            if (keyboardDevice == 0)
            {
                InterceptionBindings.DestroyContext(context);
                context = 0;
                return;
            }
            interceptionAvailable = true;
        }
        catch
        {
            if (context != 0)
                InterceptionBindings.DestroyContext(context);
            context = 0;
        }
    }

    /// <summary>
    /// Envia key down ou key up. Hot path: zero alocação.
    /// scanCode já deve ser o scan code HW (ex: 0x1E = A). Para extended (setas, ctrl direito), passe com bit 0xE000.
    /// </summary>
    public void SendKey(ushort scanCode, bool down)
    {
        bool extended = (scanCode & 0xE000) != 0;
        ushort raw = (ushort)(scanCode & 0xFF);

        if (interceptionAvailable)
        {
            ushort state = down ? InterceptionBindings.KeyDown : InterceptionBindings.KeyUp;
            if (extended)
                state |= InterceptionBindings.KeyE0;

            var stroke = new InterceptionBindings.Stroke
            {
                KeyCode = raw,
                KeyState = state
            };
            InterceptionBindings.Send(context, keyboardDevice, ref stroke, 1);
        }
        else
        {
            uint flags = SendInputApi.KEYEVENTF_SCANCODE;
            if (!down)
                flags |= SendInputApi.KEYEVENTF_KEYUP;
            if (extended)
                flags |= SendInputApi.KEYEVENTF_EXTENDEDKEY;

            var input = new SendInputApi.INPUT
            {
                type = SendInputApi.INPUT_KEYBOARD,
                ki = new SendInputApi.KEYBDINPUT
                {
                    wScan = raw,
                    dwFlags = flags
                }
            };
            SendInputApi.SendInput(1, ref input, SendInputApi.InputSize);
        }
    }

    /// <summary>
    /// Press + release com hold configurável.
    /// Para tempos sub-16ms usa spin-wait (mais preciso que Thread.Sleep).
    /// </summary>
    public void TapKey(ushort scanCode, int holdMs = 40)
    {
        SendKey(scanCode, down: true);
        if (holdMs <= 0)
        {
            SendKey(scanCode, down: false);
            return;
        }
        // Sub-16ms: spin-wait é mais preciso que qualquer timer do Windows
        if (holdMs < 16)
        {
            long target = Environment.TickCount64 + holdMs;
            while (Environment.TickCount64 < target)
                Thread.SpinWait(32);
        }
        else
        {
            Thread.Sleep(holdMs);
        }
        SendKey(scanCode, down: false);
    }

    /// <summary>
    /// Envia uma sequência de tap (press+release) com gap entre cada tecla.
    /// </summary>
    public void TapKeySequence(ReadOnlySpan<ushort> scanCodes, int gapMs = 40)
    {
        for (int i = 0; i < scanCodes.Length; i++)
        {
            if (i > 0 && gapMs > 0)
            {
                if (gapMs < 16)
                {
                    long target = Environment.TickCount64 + gapMs;
                    while (Environment.TickCount64 < target)
                        Thread.SpinWait(32);
                }
                else
                {
                    Thread.Sleep(gapMs);
                }
            }
            TapKey(scanCodes[i], holdMs: 40);
        }
    }

    private bool _disposed;
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (context != 0)
            InterceptionBindings.DestroyContext(context);
    }
}
