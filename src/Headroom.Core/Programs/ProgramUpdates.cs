using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Headroom.Core.SystemTools;

namespace Headroom.Core.Programs;

/// <summary>Programa instalado que tem uma versão mais nova disponível (linha de "winget upgrade").</summary>
/// <param name="RequiresExplicit">Veio da seção "precisam ser atualizados explicitamente" (ex.: pacote com versão fixada).</param>
public sealed record WingetPackage(string Name, string Id, string Version, string Available, string Source,
    bool RequiresExplicit = false)
{
    /// <summary>Versão instalada desconhecida (winget mostra "Unknown"/"Desconhecido" ou "&lt; x").</summary>
    public bool VersionIsUnknown =>
        Version.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ||
        Version.Equals("Desconhecido", StringComparison.OrdinalIgnoreCase);
}

public enum UpdateOutcome
{
    Succeeded,

    /// <summary>Atualizou, mas o Windows precisa reiniciar para concluir.</summary>
    SucceededRestartNeeded,

    Failed,

    /// <summary>Interrompido (Ctrl+C no winget ou cancelamento do usuário).</summary>
    Cancelled,
}

public sealed record UpdateResult(WingetPackage Package, UpdateOutcome Outcome, int ExitCode, string Message)
{
    public bool Success => Outcome is UpdateOutcome.Succeeded or UpdateOutcome.SucceededRestartNeeded;
}

/// <summary>Andamento da atualização em lote: <paramref name="Index"/> começa em 1.</summary>
public sealed record UpdateProgress(int Index, int Total, WingetPackage Current);

/// <summary>Resultado da busca de atualizações.</summary>
public sealed record UpdateListResult(IReadOnlyList<WingetPackage> Packages, string? Error);

/// <summary>
/// Lê a tabela de "winget upgrade". Os cabeçalhos são traduzidos (pt-BR: Nome/ID/Versão/Disponível/Origem),
/// então as colunas são identificadas pela posição de cada título na linha do cabeçalho (a linha logo acima do
/// separador de traços) e não pelo texto.
/// </summary>
public static class WingetOutputParser
{
    // IDs do winget: Publicador.Pacote, IDs do MSIX (MSIX\Nome_hash) e do ARP (sem espaços).
    private static readonly Regex IdPattern = new(@"^[\w][\w.+\-\\{}()]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IReadOnlyList<WingetPackage> Parse(string output)
    {
        var result = new List<WingetPackage>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return result;
        }

        // O spinner/barra de progresso do winget usa \r e backspace; cada trecho vira uma "linha" descartável.
        var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.None)
            .Select(l => new string(l.Where(c => c == '\t' || !char.IsControl(c)).ToArray()).TrimEnd())
            .Where(l => l.Length > 0)
            .ToList();

        List<int>? columns = null;
        int tables = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i];
            if (i + 1 < lines.Count && IsSeparator(lines[i + 1]))
            {
                // Esta linha é um cabeçalho de tabela (a primeira, ou a da seção "atualizar explicitamente").
                var found = FindColumnStarts(line);
                if (found is not null)
                {
                    columns = found;
                    tables++;
                }

                i++; // pula o separador
                continue;
            }

            if (columns is null || IsSeparator(line))
            {
                continue;
            }

            var package = ParseRow(line, columns, tables > 1);
            if (package is not null)
            {
                result.Add(package);
            }
        }

        return result;
    }

    private static bool IsSeparator(string line)
    {
        string t = line.Trim();
        return t.Length >= 5 && t.All(c => c == '-');
    }

    /// <summary>Posições (em colunas de tela) onde começa cada título do cabeçalho.</summary>
    private static List<int>? FindColumnStarts(string header)
    {
        var starts = StartsAfterGap(header, minGap: 2);
        if (starts.Count < 4)
        {
            // Cabeçalho sem folga de 2 espaços (coluna estreita): tenta separar por qualquer espaço.
            starts = StartsAfterGap(header, minGap: 1);
        }

        return starts.Count >= 4 ? starts : null;
    }

    private static List<int> StartsAfterGap(string text, int minGap)
    {
        var starts = new List<int>();
        int cell = 0;
        int gap = minGap; // o início da linha conta como folga
        foreach (var rune in text.EnumerateRunes())
        {
            int width = RuneWidth(rune);
            if (rune.Value == ' ')
            {
                gap++;
            }
            else
            {
                if (gap >= minGap)
                {
                    starts.Add(cell);
                }

                gap = 0;
            }

            cell += width;
        }

        return starts;
    }

    private static WingetPackage? ParseRow(string line, List<int> columns, bool explicitSection)
    {
        string Cell(int index)
        {
            int start = columns[index];
            int end = index + 1 < columns.Count ? columns[index + 1] : int.MaxValue;
            return SliceCells(line, start, end).Trim();
        }

        string name = Cell(0);
        string id = Cell(1);
        string version = Cell(2);
        string available = Cell(3);
        string source = columns.Count > 4 ? Cell(4) : string.Empty;

        if (name.Length == 0 || version.Length == 0 || available.Length == 0 || !IdPattern.IsMatch(id))
        {
            return null; // resumo ("60 atualizações disponíveis."), aviso ou linha quebrada
        }

        return new WingetPackage(name, id, version, available, source, explicitSection);
    }

    /// <summary>Recorta o texto pelas colunas de tela (caracteres CJK ocupam 2).</summary>
    internal static string SliceCells(string text, int startCell, int endCell)
    {
        var sb = new StringBuilder();
        int cell = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (cell >= endCell)
            {
                break;
            }

            if (cell >= startCell)
            {
                sb.Append(rune.ToString());
            }

            cell += RuneWidth(rune);
        }

        return sb.ToString();
    }

    internal static int DisplayWidth(string text) => text.EnumerateRunes().Sum(RuneWidth);

    private static int RuneWidth(Rune rune)
    {
        int v = rune.Value;
        var category = Rune.GetUnicodeCategory(rune);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
        {
            return 0;
        }

        bool wide = v is >= 0x1100 and <= 0x115F
            or >= 0x2E80 and <= 0xA4CF
            or >= 0xAC00 and <= 0xD7A3
            or >= 0xF900 and <= 0xFAFF
            or >= 0xFE30 and <= 0xFE6F
            or >= 0xFF00 and <= 0xFF60
            or >= 0xFFE0 and <= 0xFFE6
            or >= 0x1F300 and <= 0x1F64F
            or >= 0x1F900 and <= 0x1F9FF
            or >= 0x20000 and <= 0x3FFFD;
        return wide ? 2 : 1;
    }
}

/// <summary>Traduz o código de saída do "winget upgrade" para um resultado e uma mensagem em português.</summary>
public static class WingetExitCodes
{
    /// <summary>
    /// Os valores (HRESULTs 0x8A15xxxx) foram conferidos com "winget error --input" na versão 1.30.
    /// </summary>
    public static (UpdateOutcome Outcome, string Message) Describe(int exitCode)
    {
        if (exitCode == 0)
        {
            return (UpdateOutcome.Succeeded, "Atualizado.");
        }

        return unchecked((uint)exitCode) switch
        {
            0x8A150109 or 0x8A15010A or 0x8A15010B =>
                (UpdateOutcome.SucceededRestartNeeded, "Atualizado; reinicie o Windows para concluir."),
            0x8A15010D => (UpdateOutcome.Succeeded, "Já estava instalado nessa versão."),
            0x8A15002B => (UpdateOutcome.Failed,
                "Nenhuma atualização aplicável: já está atualizado ou o instalador não serve para este PC."),
            0x8A150005 => (UpdateOutcome.Cancelled, "Interrompido."),
            0x8A15010C => (UpdateOutcome.Cancelled, "O instalador foi cancelado."),
            0x8A150101 or 0x8A150103 or 0x8A150111 =>
                (UpdateOutcome.Failed, "O programa está em uso. Feche-o e tente de novo (pode precisar reiniciar o Windows)."),
            0x8A150102 => (UpdateOutcome.Failed, "Outra instalação está em andamento. Aguarde terminar e tente de novo."),
            0x8A150104 or 0x8A150110 => (UpdateOutcome.Failed, "Falta uma dependência necessária para atualizar."),
            0x8A150105 => (UpdateOutcome.Failed, "Sem espaço em disco suficiente."),
            0x8A150106 => (UpdateOutcome.Failed, "Memória insuficiente para o instalador."),
            0x8A150107 => (UpdateOutcome.Failed, "Sem conexão com a internet."),
            0x8A150108 => (UpdateOutcome.Failed, "O instalador pede para procurar o suporte do programa."),
            0x8A15010E => (UpdateOutcome.Failed, "A versão disponível é anterior à instalada."),
            0x8A15010F => (UpdateOutcome.Failed, "Bloqueado por uma política do sistema."),
            0x8A150112 => (UpdateOutcome.Failed, "O instalador recusou os parâmetros usados."),
            0x8A150113 => (UpdateOutcome.Failed, "Este PC não é compatível com a nova versão."),
            0x8A150114 => (UpdateOutcome.Failed, "O instalador não suporta atualização; desinstale e instale de novo."),
            0x8A150115 or 0x8A150006 => (UpdateOutcome.Failed, "O instalador terminou com erro."),
            0x8A150008 => (UpdateOutcome.Failed, "Não foi possível baixar o instalador."),
            0x8A150010 => (UpdateOutcome.Failed, "Não há instalador compatível com este PC."),
            0x8A150011 => (UpdateOutcome.Failed,
                "O arquivo baixado não confere com o esperado (hash); bloqueado por segurança."),
            0x8A15002D => (UpdateOutcome.Failed, "A verificação de segurança do instalador falhou."),
            0x8A150014 => (UpdateOutcome.Failed, "O pacote não foi encontrado entre os instalados."),
            0x8A150016 => (UpdateOutcome.Failed, "Mais de um pacote corresponde a esse ID."),
            0x8A150017 => (UpdateOutcome.Failed, "O manifesto do pacote não foi encontrado."),
            0x8A150019 => (UpdateOutcome.Failed, "Precisa de administrador. Reabra o Headroom como administrador."),
            _ => (UpdateOutcome.Failed, $"Falhou (código 0x{unchecked((uint)exitCode):X8})."),
        };
    }
}

/// <summary>Procura e aplica atualizações de programas pelo winget (Gerenciador de Pacotes do Windows).</summary>
public static class ProgramUpdates
{
    /// <summary>Página do "Instalador de Aplicativo" (que traz o winget) na Microsoft Store.</summary>
    public const string StoreUri = "ms-windows-store://pdp/?productid=9NBLGGH4NNS1";

    private static readonly Regex SafeId = new(@"^[\w][\w.+\-\\{}()]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Caminho do winget.exe (PATH, depois o alias em WindowsApps), ou null se não estiver instalado.</summary>
    public static string? FindWinget()
    {
        string? onPath = CommandRunner.FindOnPath("winget.exe");
        if (onPath is not null)
        {
            return onPath;
        }

        string alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "winget.exe");
        return File.Exists(alias) ? alias : null;
    }

    public const string ListArguments = "upgrade --include-unknown --accept-source-agreements --disable-interactivity";

    /// <summary>Argumentos para atualizar um único pacote (o ID já validado, sem espaços nem aspas).</summary>
    public static string BuildUpgradeArguments(string id)
    {
        if (!SafeId.IsMatch(id))
        {
            throw new ArgumentException($"ID de pacote inválido: \"{id}\".", nameof(id));
        }

        return $"upgrade --id {id} --exact --silent --accept-package-agreements --accept-source-agreements --disable-interactivity";
    }

    /// <summary>Lista os programas com atualização disponível (só leitura).</summary>
    public static async Task<UpdateListResult> ListAsync(string wingetPath, CancellationToken cancellationToken = default)
    {
        // Redirecionado, o winget escreve em UTF-8 (conferido), não na página de código OEM do console.
        var run = await CommandRunner.RunAsync(wingetPath, ListArguments, TimeSpan.FromMinutes(3),
            encoding: new UTF8Encoding(false), cancellationToken: cancellationToken).ConfigureAwait(false);
        if (run.TimedOut)
        {
            return new UpdateListResult(Array.Empty<WingetPackage>(), "O winget demorou demais para responder.");
        }

        var packages = WingetOutputParser.Parse(run.Output);
        if (packages.Count == 0 && !run.Success)
        {
            string detail = LastMeaningfulLine(run.Combined);
            return new UpdateListResult(packages,
                $"O winget terminou com erro (código 0x{unchecked((uint)run.ExitCode):X8})." +
                (detail.Length > 0 ? " " + detail : string.Empty));
        }

        return new UpdateListResult(packages, null);
    }

    private static string LastMeaningfulLine(string text) =>
        text.Split('\n', '\r').Select(l => l.Trim()).LastOrDefault(l => l.Length > 3 && l.Any(char.IsLetter)) ?? string.Empty;

    /// <summary>
    /// Atualiza um pacote por vez. O cancelamento vale entre pacotes: o instalador em andamento termina
    /// (interromper um instalador no meio pode deixar o programa quebrado).
    /// </summary>
    public static Task<IReadOnlyList<UpdateResult>> UpdateAsync(string wingetPath, IReadOnlyList<WingetPackage> packages,
        IProgress<UpdateProgress>? progress, IProgress<UpdateResult>? results, CancellationToken cancellationToken) =>
        UpdateAsync(packages, progress, results, cancellationToken,
            args => CommandRunner.RunAsync(wingetPath, args, TimeSpan.FromMinutes(45),
                encoding: new UTF8Encoding(false), cancellationToken: CancellationToken.None));

    internal static async Task<IReadOnlyList<UpdateResult>> UpdateAsync(IReadOnlyList<WingetPackage> packages,
        IProgress<UpdateProgress>? progress, IProgress<UpdateResult>? results, CancellationToken cancellationToken,
        Func<string, Task<CommandResult>> run)
    {
        var all = new List<UpdateResult>();
        for (int i = 0; i < packages.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var package = packages[i];
            progress?.Report(new UpdateProgress(i + 1, packages.Count, package));
            var result = await UpdateOneAsync(package, run).ConfigureAwait(false);
            all.Add(result);
            results?.Report(result);
        }

        return all;
    }

    private static async Task<UpdateResult> UpdateOneAsync(WingetPackage package, Func<string, Task<CommandResult>> run)
    {
        string args;
        try
        {
            args = BuildUpgradeArguments(package.Id);
        }
        catch (ArgumentException ex)
        {
            return new UpdateResult(package, UpdateOutcome.Failed, -1, ex.Message);
        }

        CommandResult command;
        try
        {
            command = await run(args).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return new UpdateResult(package, UpdateOutcome.Failed, -1, $"Não foi possível executar o winget: {ex.Message}");
        }

        if (command.TimedOut)
        {
            return new UpdateResult(package, UpdateOutcome.Failed, -1, "O instalador demorou demais e foi interrompido.");
        }

        if (command.ExitCode == -1 && !string.IsNullOrWhiteSpace(command.Error))
        {
            return new UpdateResult(package, UpdateOutcome.Failed, -1, command.Error.Trim());
        }

        var (outcome, message) = WingetExitCodes.Describe(command.ExitCode);
        return new UpdateResult(package, outcome, command.ExitCode, message);
    }
}
