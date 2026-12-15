using Headroom.Core.Cleanup;
using Headroom.Core.Cleanup.Catalog;
using Headroom.Core.Cleanup.Deletion;
using Headroom.Core.Cleanup.Rules;
using Headroom.Core.Cli;
using Headroom.Core.Drives;
using Headroom.Core.Settings;
using Headroom.Tests.TestHelpers;
using Microsoft.Win32;

namespace Headroom.Tests.Extras;

public class TrayAndTurboTests
{
    // ---------- Limpeza turbo ----------

    [Fact]
    public void Turbo_OnlySafeRules_NeverTheRecycleBin_NorPrivacyAdvancedOrUserFiles()
    {
        var rules = RuleCatalog.BuiltIn(new AppSettings());
        var turbo = rules.Where(TurboCleanup.Includes).ToList();

        Assert.NotEmpty(turbo);
        Assert.Contains(turbo, r => r.Id == "sys.temp.user");
        Assert.DoesNotContain(turbo, r => r.Id == RecycleBinRule.RuleId);
        Assert.All(turbo, r =>
        {
            Assert.Equal(RiskLevel.Safe, r.Risk);
            Assert.True(r.EnabledByDefault);
            Assert.False(r.IsInformational);
            Assert.DoesNotContain(r.Category, new[] { CleanupCategory.Privacy, CleanupCategory.Advanced, CleanupCategory.UserFiles });
        });
    }

    [Fact]
    public async Task Turbo_SkipsReviewRules_Commands_AndEmptyRules_ThenCleansTheRest()
    {
        using var temp = new TempDirectory();
        string junk = temp.CreateFile("cache\\lixo.tmp", 4096);
        string kept = temp.CreateFile("review\\importante.dat", 4096);
        var rules = new ICleanupRule[]
        {
            new FilesRule("t.safe", RiskLevel.Safe, junk),
            new FilesRule("t.review", RiskLevel.Review, kept),
            new FilesRule("t.empty", RiskLevel.Safe),
            new CommandLikeRule(),
        };

        var turbo = new TurboCleanup(new CleanupContext(new AppSettings(), false));
        var plan = await turbo.AnalyzeAsync(rules);

        Assert.Equal(new[] { "t.safe" }, plan.Analyses.Select(a => a.Rule.Id));
        Assert.Equal(4096, plan.TotalBytes);
        Assert.Contains("t.safe", plan.Describe());

        var summary = await turbo.CleanAsync(plan, DeletionMode.Permanent, false, logDirectory: temp.Combine("logs"));

        Assert.Equal(4096, summary.TotalBytesFreed);
        Assert.False(File.Exists(junk));
        Assert.True(File.Exists(kept));
    }

    [Fact]
    public void TurboPlan_Describe_SummarizesTheRest()
    {
        var analyses = Enumerable.Range(1, 8)
            .Select(i => new CleanupAnalysis(new FilesRule($"r{i}", RiskLevel.Safe), [new CleanupItem($@"C:\x\{i}", i * 1024, false, DateTime.Now)]))
            .ToList();

        string text = new TurboPlan(analyses).Describe(maxLines: 6);

        Assert.Equal(7, text.Split('\n').Length);
        Assert.Contains("e mais 2 limpeza(s)", text);
    }

    // ---------- Monitor de espaço ----------

    private static DriveSummary Drive(string letter, double freePercent, DriveType type = DriveType.Fixed, bool system = false) =>
        new(letter + "\\", "", "NTFS", type, DriveMediaKind.Ssd, null, 1000L * 1024 * 1024 * 1024,
            (long)(1000L * 1024 * 1024 * 1024 * freePercent / 100), system);

    [Fact]
    public void Monitor_AlertsOnce_RepeatsAfterInterval_AndAgainAfterRecovering()
    {
        var monitor = new LowSpaceMonitor { RepeatAlertAfter = TimeSpan.FromHours(6) };
        var t0 = new DateTime(2026, 12, 15, 10, 0, 0);
        var low = new[] { Drive("C:", 5, system: true), Drive("D:", 40) };

        Assert.Equal(new[] { "C:" }, monitor.Check(low, 10, t0).ToAlert.Select(d => d.Letter));
        Assert.Empty(monitor.Check(low, 10, t0.AddMinutes(5)).ToAlert);
        Assert.Single(monitor.Check(low, 10, t0.AddMinutes(5)).Low);
        Assert.Single(monitor.Check(low, 10, t0.AddHours(6)).ToAlert);

        // Liberou espaço e encheu de novo: avisa na hora.
        Assert.Empty(monitor.Check([Drive("C:", 30, system: true)], 10, t0.AddHours(7)).ToAlert);
        Assert.Single(monitor.Check(low, 10, t0.AddHours(7.1)).ToAlert);
    }

    [Fact]
    public void Monitor_IgnoresRemovableAndNetworkDrives()
    {
        var monitor = new LowSpaceMonitor();
        var drives = new[] { Drive("E:", 1, DriveType.Removable), Drive("Z:", 1, DriveType.Network) };

        Assert.Empty(monitor.Check(drives, 10, DateTime.Now).Low);
    }

    [Fact]
    public void Monitor_AutoClean_OnlyWhenEnabled_SystemDriveLow_AndOncePerInterval()
    {
        var monitor = new LowSpaceMonitor { AutoCleanInterval = TimeSpan.FromHours(24) };
        var t0 = new DateTime(2026, 12, 15, 10, 0, 0);
        var systemLow = monitor.Check([Drive("C:", 5, system: true)], 10, t0);
        var dataLow = new LowSpaceMonitor().Check([Drive("C:", 50, system: true), Drive("D:", 2)], 10, t0);

        Assert.False(monitor.ShouldAutoClean(systemLow, enabled: false, t0));
        Assert.False(monitor.ShouldAutoClean(dataLow, enabled: true, t0));
        Assert.True(monitor.ShouldAutoClean(systemLow, enabled: true, t0));

        monitor.MarkAutoClean(t0);
        Assert.False(monitor.ShouldAutoClean(systemLow, enabled: true, t0.AddHours(23)));
        Assert.True(monitor.ShouldAutoClean(systemLow, enabled: true, t0.AddHours(24)));
    }

    [Fact]
    public void Monitor_Tooltip_FitsTheWindowsLimit()
    {
        var drives = "CDEFGHIJKLMNOP".Select(c => Drive(c + ":", 50)).ToList();

        string tip = LowSpaceMonitor.Tooltip(drives);

        Assert.StartsWith("Headroom", tip);
        Assert.Contains("C:", tip);
        Assert.True(tip.Length <= 127);
    }

    // ---------- Inicialização com o Windows ----------

    [Fact]
    public void StartupRegistration_RegistersUpdatesAndRemoves()
    {
        string key = @"Software\HeadroomTests\Run-" + Guid.NewGuid().ToString("N")[..8];
        var registration = new StartupRegistration(key, "Teste");
        try
        {
            Assert.False(registration.IsRegistered);

            registration.Register(@"C:\Apps\Headroom.exe");
            Assert.Equal("\"C:\\Apps\\Headroom.exe\" --tray", registration.CurrentCommand);

            registration.Register(@"D:\Portatil\Headroom.exe");
            Assert.Equal("\"D:\\Portatil\\Headroom.exe\" --tray", registration.CurrentCommand);

            registration.Unregister();
            registration.Unregister();
            Assert.False(registration.IsRegistered);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        }
    }

    // ---------- Linha de comando ----------

    [Fact]
    public void Parse_TrayAndWindow_OpenTheInterface()
    {
        var tray = CommandLineOptions.Parse(["--tray"]);
        var window = CommandLineOptions.Parse(["--janela"]);

        Assert.True(tray.Tray);
        Assert.False(tray.IsCommandLineMode);
        Assert.True(window.ForceWindow);
        Assert.False(window.IsCommandLineMode);
        Assert.True(CommandLineOptions.Parse(["--bandeja"]).Tray);
    }

    // ---------- Regras falsas ----------

    private sealed class FilesRule(string id, RiskLevel risk, params string[] files)
        : CleanupRuleBase(id, CleanupCategory.System, id, id, risk)
    {
        public override Task<CleanupAnalysis> AnalyzeAsync(CleanupContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new CleanupAnalysis(this,
                files.Select(f => new CleanupItem(f, new FileInfo(f).Length, false, File.GetLastWriteTime(f))).ToList()));
    }

    private sealed class CommandLikeRule() : CleanupRuleBase("t.command", CleanupCategory.System, "Comando", "Comando", RiskLevel.Safe)
    {
        public override Task<CleanupAnalysis> AnalyzeAsync(CleanupContext context, CancellationToken cancellationToken) =>
            Task.FromResult(CleanupAnalysis.Action(this, 1024, "comando"));
    }
}
