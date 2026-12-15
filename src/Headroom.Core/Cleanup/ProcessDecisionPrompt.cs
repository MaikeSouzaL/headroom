using Headroom.Core.SystemTools;

namespace Headroom.Core.Cleanup;

/// <summary>Resposta ao aviso de programa aberto, com a caixa "Aplicar para todos" do aviso.</summary>
public readonly record struct ProcessAnswer(ProcessDecision Decision, bool ApplyToAll);

/// <summary>
/// Aviso de programa aberto com "Aplicar para todos": com a caixa marcada, a mesma escolha vale para as próximas
/// regras desta limpeza, sem perguntar de novo. Crie um por limpeza: uma nova rodada volta a perguntar.
/// </summary>
/// <remarks>
/// "Continuar sem fechar" lembrado também chega às regras que exigem o programa fechado (o aviso delas nem tem esse
/// botão): o <see cref="CleanupEngine"/> pula essas regras, então nenhum programa é fechado sem essa escolha.
/// </remarks>
public sealed class ProcessDecisionPrompt(Func<ICleanupRule, IReadOnlyList<RunningProcessInfo>, Task<ProcessAnswer>> ask)
{
    /// <summary>A escolha marcada com "Aplicar para todos" nesta limpeza (null = ainda pergunta).</summary>
    public ProcessDecision? Remembered { get; private set; }

    /// <summary>Use como <see cref="CleanupRunOptions.OnProcessesRunning"/>.</summary>
    public async Task<ProcessDecision> DecideAsync(ICleanupRule rule, IReadOnlyList<RunningProcessInfo> running)
    {
        if (Remembered is { } remembered)
        {
            return remembered;
        }

        var answer = await ask(rule, running).ConfigureAwait(false);
        if (answer.ApplyToAll)
        {
            Remembered = answer.Decision;
        }

        return answer.Decision;
    }
}
