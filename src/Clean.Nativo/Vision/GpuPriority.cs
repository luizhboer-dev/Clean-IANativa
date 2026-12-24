using System.Runtime.InteropServices;

namespace Clean.Desktop.Vision;

// Prioridade de agendamento da GPU para o PROCESSO do app (mesmo recurso que o OBS usa pra gravar sem
// travar com jogo pesado). Sem isso, com o Warzone ocupando a GPU, cada inferência da IA espera na fila
// atrás dos frames do jogo: medido aqui (RX 6600, jogo em foco) 18-98 ms por frame em NORMAL contra
// 9-12 ms em REALTIME. Afeta só o agendamento do trabalho de GPU deste processo (captura + IA).
internal static class GpuPriority
{
    // d3dkmthk.h — D3DKMT_SCHEDULINGPRIORITYCLASS
    private const int Normal = 2, High = 4, Realtime = 5;

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr process, int priority);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    private static string applied = "";
    private static readonly HashSet<string> logged = []; // no modo Otimizado a prioridade muda a cada mirada

    public static void Apply(string level)
    {
        if (level == applied)
            return;
        int cls = level switch { "realtime" => Realtime, "high" => High, _ => Normal };
        int status;
        try
        {
            status = D3DKMTSetProcessSchedulingPriorityClass(GetCurrentProcess(), cls);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            VisionProfiler.Log("Prioridade de GPU indisponível neste Windows: " + e.Message);
            applied = level;
            return;
        }
        applied = level;
        if (!logged.Add(level + status))
            return;
        VisionProfiler.Log(status == 0
            ? $"Prioridade de GPU: {level}."
            : $"Prioridade de GPU {level} recusada (NTSTATUS 0x{status:X8}); seguindo no padrão do Windows.");
    }
}
