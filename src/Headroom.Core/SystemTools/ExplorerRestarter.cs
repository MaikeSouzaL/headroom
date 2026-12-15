using System.Diagnostics;

namespace Headroom.Core.SystemTools;

/// <summary>Reinicia o Explorer (barra de tarefas, área de trabalho e janelas de pastas) para recarregar o menu de contexto.</summary>
public static class ExplorerRestarter
{
    public static async Task RestartAsync(CancellationToken ct = default)
    {
        int session = Process.GetCurrentProcess().SessionId;
        foreach (var process in Process.GetProcessesByName("explorer"))
        {
            using (process)
            {
                try
                {
                    // Só o Explorer desta sessão (nunca o de outro usuário conectado).
                    if (process.SessionId == session)
                    {
                        process.Kill();
                        process.WaitForExit(5000);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Já encerrou ou sem permissão: segue.
                }
            }
        }

        // O Windows reabre o shell sozinho; só se não voltar em alguns segundos, iniciamos manualmente.
        for (int i = 0; i < 12; i++)
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
            if (Process.GetProcessesByName("explorer").Length > 0)
            {
                return;
            }
        }

        Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
    }
}
