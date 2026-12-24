using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Clean.Desktop;

// Suspende a interface (WebView2) enquanto o jogo está na frente: sem scripts, sem GPU e com menos memória.
internal sealed class InterfaceSleep
{
    private readonly WebView2 view;
    private readonly Label cover = new()
    {
        Dock = DockStyle.Fill,
        Visible = false,
        TextAlign = ContentAlignment.MiddleCenter,
        ForeColor = Color.FromArgb(200, 180, 215),
        BackColor = Color.FromArgb(16, 10, 23),
        Font = new Font("Segoe UI", 12),
        Text = "Modo Otimizado: interface pausada durante o jogo." + Environment.NewLine + "Clique aqui para voltar."
    };

    public bool Asleep { get; private set; }

    public InterfaceSleep(WebView2 view, Control owner)
    {
        this.view = view;
        owner.Controls.Add(cover);
    }

    // Devolve true quando a interface acabou de acordar e precisa receber o estado atual.
    public bool Update(bool sleep)
    {
        if (sleep == Asleep || view.CoreWebView2 is not { } core)
            return false;
        Asleep = sleep;
        cover.Visible = sleep;
        view.Visible = !sleep; // a suspensão exige a página invisível
        if (sleep)
            _ = Suspend(core);
        else
            Try(() =>
            {
                core.Resume();
                core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
            });
        return !sleep;
    }

    private async Task Suspend(CoreWebView2 core)
    {
        try
        {
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            await core.TrySuspendAsync();
            if (!Asleep)
                core.Resume();
        }
        catch (Exception error) when (IsWebViewError(error)) { /* invisível já basta para não usar a GPU */ }
    }

    private static void Try(Action action)
    {
        try { action(); }
        catch (Exception error) when (IsWebViewError(error)) { /* runtime antigo ou página encerrada */ }
    }

    private static bool IsWebViewError(Exception error) =>
        error is COMException or InvalidOperationException or NotImplementedException or ObjectDisposedException;
}
