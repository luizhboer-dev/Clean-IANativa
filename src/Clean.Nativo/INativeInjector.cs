namespace Clean.Desktop;

internal interface INativeMouseInjector
{
    void InjectMouseDelta(int dx, int dy);
    bool InterceptionAvailable { get; }
}

internal interface INativeKeyInjector
{
    void SendKey(ushort scanCode, bool down);
    void TapKey(ushort scanCode, int holdMs = 40);
}
