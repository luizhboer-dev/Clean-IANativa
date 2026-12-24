using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Clean.Desktop;

// Temporizador de alta resolução. Thread.Sleep acompanha o relógio do Windows e arredonda para cerca de 16 ms.
internal sealed class PreciseTimer : IDisposable
{
    private readonly EventWaitHandle signal = new(false, EventResetMode.AutoReset);
    private volatile bool running;
    private Thread? loopThread;

    public PreciseTimer()
    {
        var handle = CreateWaitableTimerEx(0, null, 2, 0x00100002);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            handle = CreateWaitableTimerEx(0, null, 0, 0x00100002); // antes do Windows 10 1803
        }
        int error = Marshal.GetLastWin32Error();
        signal.SafeWaitHandle.Dispose();
        signal.SafeWaitHandle = handle;
        if (handle.IsInvalid)
        {
            signal.Dispose();
            throw new Win32Exception(error, "Não foi possível criar o temporizador.");
        }
    }

    public PreciseTimer(double periodMs, Action tick, Action<Exception> onError) : this()
    {
        running = true;
        Start(periodMs, (int)periodMs);
        loopThread = new Thread(() =>
        {
            try
            {
                while (running)
                {
                    signal.WaitOne();
                    if (!running) break;
                    tick();
                }
            }
            catch (Exception ex) when (running)
            {
                onError(ex);
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.Highest,
            Name = "Clean Nativo macros"
        };
        loopThread.Start();
    }

    public WaitHandle Signal => signal;

    public void Start(double milliseconds, int period = 0)
    {
        long due = -Math.Max(1, (long)(milliseconds * 10_000));
        if (!SetWaitableTimer(signal.SafeWaitHandle, ref due, period, 0, 0, false))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Não foi possível iniciar o temporizador.");
    }

    public void Wait(double milliseconds)
    {
        if (milliseconds <= 0)
            return;
        Start(milliseconds);
        signal.WaitOne();
    }

    public void Dispose()
    {
        if (!running && loopThread is null) { signal.Dispose(); return; }
        running = false;
        try { signal.Set(); } catch (ObjectDisposedException) { }
        loopThread?.Join(500);
        signal.Dispose();
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateWaitableTimerEx(nint attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period,
        nint callback, nint argument, [MarshalAs(UnmanagedType.Bool)] bool resume);
}
