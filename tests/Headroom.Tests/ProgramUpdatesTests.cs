using Headroom.Core.Programs;
using Headroom.Core.SystemTools;

namespace Headroom.Tests;

public class ProgramUpdatesTests
{
    private static string Row(string name, string id, string version, string available, string source) =>
        name.PadRight(30) + id.PadRight(30) + version.PadRight(15) + available.PadRight(16) + source;

    private static string PtBrSample =>
        string.Join("\r\n",
            "   - \r   \\ \r   | \r" + "Nome".PadRight(30) + "ID".PadRight(30) + "Versão".PadRight(15) + "Disponível".PadRight(16) + "Origem",
            new string('-', 105),
            Row("7-Zip 26.02 (x64)", "7zip.7zip", "26.02", "26.06", "winget"),
            Row("Epson Scan 2", "EPSON.EpsonScan2", "Unknown", "6.7.89.1", "winget"),
            Row("Unity Hub 3.17.3", "Unity.UnityHub", "< 3.21.0.65535", "4.0.3.65535", "winget"),
            Row("Foxit PDF Reader", "Foxit.FoxitReader", "2025.3.0.35737", "2026.2.2.39862", "winget"),
            Row("Zoom Workplace", "Zoom.Zoom.EXE", "6.6.11 (23272)", "7.2.5 (51704)", "winget"),
            Row("Um nome muito comprido cor…", "Foo.Bar", "1.0", "2.0", "msstore"),
            "60 atualizações disponíveis.",
            "2 pacotes têm números de versão que não podem ser determinados. Use --include-unknown para ver todos os resultados.");

    [Fact]
    public void Parse_PtBr_ReadsColumnsByHeaderOffsets()
    {
        var list = WingetOutputParser.Parse(PtBrSample);

        Assert.Equal(6, list.Count);
        Assert.Equal(new WingetPackage("7-Zip 26.02 (x64)", "7zip.7zip", "26.02", "26.06", "winget"), list[0]);
        Assert.Equal("Unknown", list[1].Version);
        Assert.True(list[1].VersionIsUnknown);
        Assert.Equal("< 3.21.0.65535", list[2].Version);
        Assert.Equal("2025.3.0.35737", list[3].Version);
        Assert.Equal("2026.2.2.39862", list[3].Available);
        Assert.Equal("6.6.11 (23272)", list[4].Version);
        Assert.Equal("7.2.5 (51704)", list[4].Available);
        Assert.EndsWith("…", list[5].Name);
        Assert.Equal("msstore", list[5].Source);
    }

    [Fact]
    public void Parse_EnUs_WithExplicitSection()
    {
        string text = string.Join("\n",
            "Name".PadRight(30) + "Id".PadRight(30) + "Version".PadRight(15) + "Available".PadRight(16) + "Source",
            new string('-', 100),
            Row("Git", "Git.Git", "2.55.0.3", "2.56.1.2", "winget"),
            Row("Node.js", "OpenJS.NodeJS.22", "22.22.1", "22.24.0", "winget"),
            "2 upgrades available.",
            "",
            "The following packages have an upgrade available, but require explicit targeting for upgrade:",
            "Name".PadRight(30) + "Id".PadRight(30) + "Version".PadRight(15) + "Available".PadRight(16) + "Source",
            new string('-', 100),
            Row("Pinned App", "Some.Pinned", "1.0", "1.1", "winget"),
            "1 package(s) have pins that prevent upgrade.");

        var list = WingetOutputParser.Parse(text);

        Assert.Equal(new[] { "Git.Git", "OpenJS.NodeJS.22", "Some.Pinned" }, list.Select(p => p.Id));
        Assert.False(list[0].RequiresExplicit);
        Assert.True(list[2].RequiresExplicit);
    }

    [Fact]
    public void Parse_WideCharacters_KeepColumnsAligned()
    {
        // Cada caractere CJK ocupa 2 colunas de tela: o nome tem 4 caracteres = 8 colunas + 22 de preenchimento.
        string name = "微信聊天" + new string(' ', 22);
        string text = "Name".PadRight(30) + "Id".PadRight(20) + "Version".PadRight(12) + "Available".PadRight(12) + "Source\r\n" +
                      new string('-', 80) + "\r\n" +
                      name + "Tencent.WeChat".PadRight(20) + "3.9".PadRight(12) + "4.0".PadRight(12) + "winget\r\n";

        var list = WingetOutputParser.Parse(text);

        var p = Assert.Single(list);
        Assert.Equal("微信聊天", p.Name);
        Assert.Equal("Tencent.WeChat", p.Id);
        Assert.Equal("3.9", p.Version);
        Assert.Equal("4.0", p.Available);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Nenhuma atualização disponível foi encontrada.\r\nNão há nenhum pacote instalado correspondente.")]
    [InlineData("   - \r   \\ \r")]
    public void Parse_NoTable_ReturnsEmpty(string text) => Assert.Empty(WingetOutputParser.Parse(text));

    [Theory]
    [InlineData(0, UpdateOutcome.Succeeded)]
    [InlineData(unchecked((int)0x8A150109), UpdateOutcome.SucceededRestartNeeded)]
    [InlineData(unchecked((int)0x8A15010D), UpdateOutcome.Succeeded)]
    [InlineData(unchecked((int)0x8A15002B), UpdateOutcome.Failed)]
    [InlineData(unchecked((int)0x8A150101), UpdateOutcome.Failed)]
    [InlineData(unchecked((int)0x8A150005), UpdateOutcome.Cancelled)]
    [InlineData(12345, UpdateOutcome.Failed)]
    public void ExitCodes_MapToOutcome(int code, UpdateOutcome expected)
    {
        var (outcome, message) = WingetExitCodes.Describe(code);
        Assert.Equal(expected, outcome);
        Assert.False(string.IsNullOrWhiteSpace(message));
    }

    [Fact]
    public void ExitCodes_Unknown_ShowsHex() =>
        Assert.Contains("0x00003039", WingetExitCodes.Describe(12345).Message);

    [Fact]
    public void BuildUpgradeArguments_RejectsUnsafeIds()
    {
        Assert.Contains("--id Git.Git --exact --silent", ProgramUpdates.BuildUpgradeArguments("Git.Git"));
        Assert.Throws<ArgumentException>(() => ProgramUpdates.BuildUpgradeArguments("Git.Git --force"));
        Assert.Throws<ArgumentException>(() => ProgramUpdates.BuildUpgradeArguments("\"x\""));
    }

    [Fact]
    public async Task UpdateAsync_RunsOneByOne_ReportsProgressAndStopsWhenCancelled()
    {
        var packages = new[]
        {
            new WingetPackage("A", "A.A", "1", "2", "winget"),
            new WingetPackage("B", "B.B", "1", "2", "winget"),
            new WingetPackage("C", "C.C", "1", "2", "winget"),
        };
        using var cts = new CancellationTokenSource();
        var calls = new List<string>();
        var progress = new List<int>();

        Task<CommandResult> Run(string args)
        {
            calls.Add(args);
            if (args.Contains("A.A"))
            {
                return Task.FromResult(new CommandResult(0, "", "", false));
            }

            cts.Cancel(); // o usuário cancela durante o segundo pacote
            return Task.FromResult(new CommandResult(unchecked((int)0x8A150101), "", "", false));
        }

        var results = await ProgramUpdates.UpdateAsync(packages, new SyncProgress<UpdateProgress>(p => progress.Add(p.Index)),
            null, cts.Token, Run);

        Assert.Equal(2, calls.Count);
        Assert.Equal(new[] { 1, 2 }, progress);
        Assert.Equal(UpdateOutcome.Succeeded, results[0].Outcome);
        Assert.Equal(UpdateOutcome.Failed, results[1].Outcome);
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
