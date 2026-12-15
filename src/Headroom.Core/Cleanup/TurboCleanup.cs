using Headroom.Core.Cleanup.Deletion;
using Headroom.Core.Cleanup.Rules;
using Headroom.Core.Formatting;

namespace Headroom.Core.Cleanup;

/// <summary>
/// Limpeza turbo: as limpezas seguras (temporários, caches, restos do Windows e dos programas) em um clique,
/// sem escanear o disco. Nunca esvazia a Lixeira (pode haver algo que o usuário queira recuperar), não roda
/// comandos demorados e nunca fecha programas: o que estiver em uso é pulado.
/// </summary>
public sealed class TurboCleanup
{
    private readonly CleanupContext _context;

    public TurboCleanup(CleanupContext context)
    {
        _context = context;
    }

    /// <summary>Regras que entram na limpeza turbo (só itens seguros e marcados por padrão).</summary>
    public static bool Includes(ICleanupRule rule) =>
        !rule.IsInformational &&
        rule.Risk == RiskLevel.Safe &&
        rule.EnabledByDefault &&
        rule.Category is not (CleanupCategory.Privacy or CleanupCategory.Advanced or CleanupCategory.UserFiles) &&
        rule.Id != RecycleBinRule.RuleId;

    public IReadOnlyList<ICleanupRule> SelectRules(IEnumerable<ICleanupRule> rules) =>
        rules.Where(r => Includes(r) && SafeIsApplicable(r)).ToList();

    /// <summary>Analisa as regras da limpeza turbo e devolve só o que tem algo a apagar.</summary>
    public async Task<TurboPlan> AnalyzeAsync(IEnumerable<ICleanupRule> catalog, IProgress<CleanupProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var rules = SelectRules(catalog);
        var analyses = await new CleanupEngine(_context).AnalyzeAsync(rules, progress, cancellationToken).ConfigureAwait(false);

        // Comandos (ex.: limpeza de caches por ferramenta) podem demorar e precisar de internet: ficam de fora.
        return new TurboPlan(analyses.Where(a => a.HasWork && !a.IsAction && a.SelectedBytes > 0)
            .OrderByDescending(a => a.SelectedBytes)
            .ToList());
    }

    public Task<CleanupSummary> CleanAsync(TurboPlan plan, DeletionMode mode, bool isAdministrator,
        IProgress<CleanupProgress>? progress = null, CancellationToken cancellationToken = default,
        IRecycler? recycler = null, string? logDirectory = null) =>
        new CleanupEngine(_context).CleanAsync(plan.Analyses, new CleanupRunOptions
        {
            Mode = mode,
            CreateRestorePoint = false, // só itens seguros: não há o que restaurar
            IsAdministrator = isAdministrator,
            LogPrefix = "limpeza-turbo",
            LogDirectory = logDirectory,
            Recycler = recycler,
            OnProcessesRunning = null, // nunca fecha programas: arquivos em uso são pulados
        }, progress, cancellationToken);

    private bool SafeIsApplicable(ICleanupRule rule)
    {
        try
        {
            return rule.IsApplicable(_context);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }
}

/// <summary>O que a limpeza turbo encontrou.</summary>
public sealed class TurboPlan
{
    public TurboPlan(IReadOnlyList<CleanupAnalysis> analyses)
    {
        Analyses = analyses;
    }

    public IReadOnlyList<CleanupAnalysis> Analyses { get; }
    public long TotalBytes => Analyses.Sum(a => a.SelectedBytes);
    public int ItemCount => Analyses.Sum(a => a.Items.Count(i => i.IsSelected));
    public bool IsEmpty => Analyses.Count == 0;

    /// <summary>"• Temporários do Windows: 1,2 GB" das maiores limpezas, mais "e outras N".</summary>
    public string Describe(int maxLines = 6)
    {
        var lines = Analyses.Take(maxLines).Select(a => $"• {a.Rule.Name}: {ByteSize.Format(a.SelectedBytes)}").ToList();
        int rest = Analyses.Count - maxLines;
        if (rest > 0)
        {
            lines.Add($"• e mais {rest} limpeza(s): {ByteSize.Format(Analyses.Skip(maxLines).Sum(a => a.SelectedBytes))}");
        }

        return string.Join("\n", lines);
    }
}
