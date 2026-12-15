using Headroom.Core.Cleanup;
using Headroom.Core.Settings;
using Headroom.Tests.TestHelpers;

namespace Headroom.Tests.Cleanup;

public class CleanupProgressTests
{
    [Fact]
    public void Plan_WeighsRulesBySize()
    {
        var plan = new CleanupProgressPlan(new long[] { 100, 900 });

        var startOfSecond = plan.At(1, "grande", "Preparando…", 0);
        Assert.Equal(0.1, startOfSecond.Fraction, 6);
        Assert.Equal(100, startOfSecond.BytesDone);
        Assert.Equal(1000, startOfSecond.BytesTotal);
        Assert.Equal(1, startOfSecond.StepsDone);
        Assert.Equal(2, startOfSecond.StepsTotal);

        var middleOfSecond = plan.At(1, "grande", "x", 0.5);
        Assert.Equal(550, middleOfSecond.BytesDone);
        Assert.Equal(0.55, middleOfSecond.Fraction, 6);
    }

    [Fact]
    public void Plan_WithoutSizes_CountsByRule()
    {
        var plan = new CleanupProgressPlan(new long[] { 0, 0 });

        var p = plan.At(1, "comando", "x", 0.5);

        Assert.Equal(0.75, p.Fraction, 6);
        Assert.Equal(0, p.BytesTotal);
    }

    [Fact]
    public void Plan_ClampsBadInput()
    {
        var plan = new CleanupProgressPlan(new long[] { -5, 10 });

        Assert.Equal(10, plan.TotalBytes);
        Assert.Equal(0, plan.At(0, "a", "x", double.NaN).Fraction);
        Assert.Equal(1, plan.At(5, "b", "x", 7).Fraction);
        Assert.Equal(0, new CleanupProgressPlan(Array.Empty<long>()).At(0, "a", "x", 0.5).Fraction);
    }

    [Fact]
    public void Plan_Completed_IsFull()
    {
        var plan = new CleanupProgressPlan(new long[] { 3, 7 });

        var done = plan.Completed("Concluído", "ok");

        Assert.Equal(1, done.Fraction);
        Assert.Equal(10, done.BytesDone);
        Assert.Equal(2, done.StepsDone);
    }

    [Fact]
    public void FractionBySize_FollowsItemSizes()
    {
        var prefix = CleanupProgressPlan.PrefixSums(new long[] { 10, 990 });

        Assert.Equal(0, CleanupProgressPlan.FractionBySize(prefix, 0));
        Assert.Equal(0.01, CleanupProgressPlan.FractionBySize(prefix, 1), 6);
        Assert.Equal(1, CleanupProgressPlan.FractionBySize(prefix, 2));
        Assert.Equal(1, CleanupProgressPlan.FractionBySize(prefix, 99));

        var unknown = CleanupProgressPlan.PrefixSums(new long[] { 0, 0, 0, 0 });
        Assert.Equal(0.5, CleanupProgressPlan.FractionBySize(unknown, 2), 6);
        Assert.Equal(1, CleanupProgressPlan.FractionBySize(CleanupProgressPlan.PrefixSums(Array.Empty<long>()), 0));
    }

    [Theory]
    [InlineData(0, "0%")]
    [InlineData(0.214, "21%")]
    [InlineData(0.999, "99%")]
    [InlineData(1, "100%")]
    [InlineData(1.5, "100%")]
    [InlineData(double.NaN, "0%")]
    public void Percent_RoundsDownAndOnlyShows100WhenDone(double fraction, string expected) =>
        Assert.Equal(expected, CleanupProgressText.Percent(fraction));

    [Fact]
    public void Texts_ShowWhatIsLeft()
    {
        var p = new CleanupProgress("Temporários", @"C:\x", 0.25, 250L << 20, 1000L << 20, 3, 45);

        Assert.Contains("faltam", CleanupProgressText.CleaningTitle(p));
        Assert.StartsWith("Limpando:", CleanupProgressText.CleaningTitle(p));
        Assert.Equal(@"Regra 4 de 45 · Temporários: C:\x", CleanupProgressText.CleaningDetail(p));

        var finished = p with { BytesDone = p.BytesTotal, StepsDone = 45 };
        Assert.DoesNotContain("faltam", CleanupProgressText.CleaningTitle(finished));
        Assert.Equal(@"Temporários: C:\x", CleanupProgressText.CleaningDetail(finished));

        var commandsOnly = new CleanupProgress("DISM", "rodando", 0.5, 0, 0, 1, 2);
        Assert.Equal("Limpando: regra 2 de 2", CleanupProgressText.CleaningTitle(commandsOnly));

        var analysis = new CleanupProgress("uv", "Concluído", 0.9, StepsDone: 40, StepsTotal: 45);
        Assert.Equal("40 de 45 regras analisadas · faltam 5", CleanupProgressText.AnalysisDetail(analysis));
        Assert.Equal("45 de 45 regras analisadas", CleanupProgressText.AnalysisDetail(analysis with { StepsDone = 45 }));
    }

    [Fact]
    public async Task Engine_ReportsProgressBySizeAndInOrder()
    {
        using var logs = new TempDirectory();
        var rules = new ICleanupRule[] { new SizedRule("pequena", 100), new SizedRule("grande", 900) };
        var engine = new CleanupEngine(new CleanupContext(new AppSettings(), false));
        var analyses = await engine.AnalyzeAsync(rules);
        var reports = new List<CleanupProgress>();

        await engine.CleanAsync(analyses, new CleanupRunOptions { CreateRestorePoint = false, LogDirectory = logs.Path },
            new SyncProgress(reports));

        // Metade da regra grande = 100 + 450 de 1000 (antes: (1 + 0,5) / 2 regras = 75%).
        var middle = reports.Single(r => r.RuleName == "grande" && r.Detail == "metade");
        Assert.Equal(0.55, middle.Fraction, 6);
        Assert.Equal(550, middle.BytesDone);
        Assert.Equal(1, middle.StepsDone);

        Assert.Equal(reports.Select(r => r.Fraction).OrderBy(f => f), reports.Select(r => r.Fraction));
        Assert.Equal(1, reports[^1].Fraction);
        Assert.Equal(1000, reports[^1].BytesDone);
    }

    /// <summary>Regra falsa (ação de tamanho fixo) que avisa quando está na metade.</summary>
    private sealed class SizedRule(string id, long bytes)
        : CleanupRuleBase(id, CleanupCategory.System, id, id, RiskLevel.Safe)
    {
        public override Task<CleanupAnalysis> AnalyzeAsync(CleanupContext context, CancellationToken cancellationToken) =>
            Task.FromResult(CleanupAnalysis.Action(this, bytes, "teste"));

        public override Task<CleanupRunResult> CleanAsync(CleanupAnalysis analysis, CleanupExecution execution,
            IProgress<CleanupProgress>? progress, CancellationToken cancellationToken)
        {
            progress?.Report(new CleanupProgress(Name, "metade", 0.5));
            return Task.FromResult(new CleanupRunResult(this) { BytesFreed = bytes });
        }
    }

    private sealed class SyncProgress(List<CleanupProgress> reports) : IProgress<CleanupProgress>
    {
        public void Report(CleanupProgress value)
        {
            lock (reports)
            {
                reports.Add(value);
            }
        }
    }
}
