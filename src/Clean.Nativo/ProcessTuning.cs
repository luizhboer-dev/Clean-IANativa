using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace Clean.Desktop;

// Com o jogo na frente, o Clean é um programa de fundo: o Windows pode reduzir o clock dele (EcoQoS)
// e ignorar a precisão pedida para os temporizadores. O modo Otimizado recusa as duas economias.
internal static class ProcessTuning
{
    private const int PowerThrottling = 4;
    private const uint ExecutionSpeed = 1, IgnoreTimerResolution = 4;
    private static readonly nint ProcessHandle = Process.GetCurrentProcess().Handle;
    private static readonly int ThrottlingSize = Marshal.SizeOf<ThrottlingState>();
    private static bool timerActive;

    public static bool Apply(bool lowLatency)
    {
        GCSettings.LatencyMode = lowLatency ? GCLatencyMode.SustainedLowLatency : GCLatencyMode.Interactive;

        if (lowLatency && !timerActive)
        {
            TimeBeginPeriod(1);
            timerActive = true;
        }
        else if (!lowLatency && timerActive)
        {
            TimeEndPeriod(1);
            timerActive = false;
        }

        var state = new ThrottlingState { Version = 1, Control = lowLatency ? ExecutionSpeed | IgnoreTimerResolution : 0 };
        if (SetProcessInformation(ProcessHandle, PowerThrottling, ref state, ThrottlingSize))
            return true;
        state.Control &= ExecutionSpeed;
        return SetProcessInformation(ProcessHandle, PowerThrottling, ref state, ThrottlingSize);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThrottlingState { public uint Version, Control, State; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(nint process, int kind, ref ThrottlingState state, int size);

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint period);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint period);
}
