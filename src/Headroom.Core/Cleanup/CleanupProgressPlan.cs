using Headroom.Core.Formatting;

namespace Headroom.Core.Cleanup;

/// <summary>
/// Converte o progresso de cada regra no progresso geral da limpeza, pelo tamanho: uma regra de 120 GB pesa mais
/// na barra do que uma de 100 MB. Antes cada regra valia o mesmo, e a barra corria nas regras pequenas e parava
/// nas grandes.
/// </summary>
public sealed class CleanupProgressPlan
{
    private readonly long[] _start;
    private readonly long[] _size;

    /// <param name="ruleBytes">Tamanho selecionado de cada regra, na ordem em que serão limpas.</param>
    public CleanupProgressPlan(IReadOnlyList<long> ruleBytes)
    {
        _size = ruleBytes.Select(b => Math.Max(0, b)).ToArray();
        _start = new long[_size.Length];
        long sum = 0;
        for (int i = 0; i < _size.Length; i++)
        {
            _start[i] = sum;
            sum += _size[i];
        }

        TotalBytes = sum;
    }

    public long TotalBytes { get; }

    public int RuleCount => _size.Length;

    /// <summary>
    /// Progresso geral quando a regra <paramref name="ruleIndex"/> está em <paramref name="ruleFraction"/> (0 a 1).
    /// As regras anteriores contam como processadas, inclusive as puladas.
    /// </summary>
    public CleanupProgress At(int ruleIndex, string ruleName, string detail, double ruleFraction)
    {
        if (RuleCount == 0)
        {
            return new CleanupProgress(ruleName, detail, 0);
        }

        ruleIndex = Math.Clamp(ruleIndex, 0, RuleCount - 1);
        ruleFraction = double.IsNaN(ruleFraction) ? 0 : Math.Clamp(ruleFraction, 0, 1);
        long done = _start[ruleIndex] + (long)Math.Round(_size[ruleIndex] * ruleFraction);
        double fraction = TotalBytes > 0
            ? done / (double)TotalBytes
            : (ruleIndex + ruleFraction) / RuleCount; // nada com tamanho (só comandos): conta por regra
        return new CleanupProgress(ruleName, detail, fraction, done, TotalBytes, ruleIndex, RuleCount);
    }

    /// <summary>Fim da limpeza (tudo processado).</summary>
    public CleanupProgress Completed(string ruleName, string detail) =>
        new(ruleName, detail, 1, TotalBytes, TotalBytes, RuleCount, RuleCount);

    /// <summary>
    /// Fração de uma regra pelo tamanho dos itens, com <paramref name="processed"/> itens prontos
    /// (<paramref name="prefixSums"/> vem de <see cref="PrefixSums"/>). Sem tamanho conhecido, conta por item.
    /// </summary>
    public static double FractionBySize(IReadOnlyList<long> prefixSums, int processed)
    {
        int count = prefixSums.Count - 1;
        if (count <= 0)
        {
            return 1;
        }

        processed = Math.Clamp(processed, 0, count);
        long total = prefixSums[count];
        return total > 0 ? prefixSums[processed] / (double)total : processed / (double)count;
    }

    /// <summary>Somas acumuladas (o primeiro é 0) para <see cref="FractionBySize"/>.</summary>
    public static long[] PrefixSums(IEnumerable<long> sizes)
    {
        var list = new List<long> { 0 };
        long sum = 0;
        foreach (long size in sizes)
        {
            sum += Math.Max(0, size);
            list.Add(sum);
        }

        return list.ToArray();
    }
}

/// <summary>Textos do progresso na tela Limpeza (testáveis sem a interface).</summary>
public static class CleanupProgressText
{
    /// <summary>Porcentagem inteira, arredondada para baixo: só mostra 100% quando acabou.</summary>
    public static string Percent(double fraction) =>
        $"{(int)Math.Floor((double.IsNaN(fraction) ? 0 : Math.Clamp(fraction, 0, 1)) * 100)}%";

    /// <summary>Linha principal da limpeza: quanto já foi processado e quanto falta.</summary>
    public static string CleaningTitle(CleanupProgress p)
    {
        if (p.BytesTotal > 0)
        {
            long left = Math.Max(0, p.BytesTotal - p.BytesDone);
            return $"Limpando: {ByteSize.Format(p.BytesDone)} de {ByteSize.Format(p.BytesTotal)}" +
                   (left > 0 ? $" · faltam {ByteSize.Format(left)}" : string.Empty);
        }

        return p.StepsTotal > 0
            ? $"Limpando: regra {Math.Min(p.StepsDone + 1, p.StepsTotal)} de {p.StepsTotal}"
            : "Limpando…";
    }

    /// <summary>Linha de baixo da limpeza: qual regra e o que ela está fazendo.</summary>
    public static string CleaningDetail(CleanupProgress p)
    {
        if (p.StepsTotal == 0 || p.StepsDone >= p.StepsTotal)
        {
            return $"{p.RuleName}: {p.Detail}";
        }

        return $"Regra {p.StepsDone + 1} de {p.StepsTotal} · {p.RuleName}: {p.Detail}";
    }

    /// <summary>Linha de baixo da análise: quantas regras já terminaram e quantas faltam.</summary>
    public static string AnalysisDetail(CleanupProgress p)
    {
        if (p.StepsTotal == 0)
        {
            return string.Empty;
        }

        int left = Math.Max(0, p.StepsTotal - p.StepsDone);
        return $"{p.StepsDone} de {p.StepsTotal} regras analisadas" + (left > 0 ? $" · faltam {left}" : string.Empty);
    }
}
