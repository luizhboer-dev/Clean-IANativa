namespace Clean.Desktop.Input;

internal sealed class HeldKeys
{
    private readonly HashSet<string> keys = [];
    private nint window;

    public void Track(nint foreground, string code, bool down)
    {
        lock (keys)
        {
            Follow(foreground);
            if (down)
                keys.Add(code);
            else
                keys.Remove(code);
        }
    }

    public string[] In(nint foreground)
    {
        lock (keys)
        {
            Follow(foreground);
            return [.. keys];
        }
    }

    public void Observe(nint foreground)
    {
        lock (keys)
            Follow(foreground);
    }

    public void Clear()
    {
        lock (keys)
            keys.Clear();
    }

    private void Follow(nint foreground)
    {
        if (window == foreground)
            return;
        window = foreground;
        keys.Clear();
    }
}
