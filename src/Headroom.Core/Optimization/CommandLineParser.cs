using System.Text.RegularExpressions;

namespace Headroom.Core.Optimization;

/// <summary>Executável e argumentos extraídos de uma linha de comando (ImagePath de serviço, verbo de menu...).</summary>
public sealed record ParsedCommand(string? ExecutablePath, string Arguments);

/// <summary>
/// Interpreta linhas de comando do jeito do Windows: caminho entre aspas, sem aspas (com espaços, testando
/// cada prefixo contra o disco, como o CreateProcess), variáveis de ambiente, prefixos "\??\" e "\SystemRoot\"
/// e executável sem extensão.
/// </summary>
public static partial class CommandLineParser
{
    public static ParsedCommand Parse(string? commandLine, Func<string, bool>? fileExists = null)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return new ParsedCommand(null, string.Empty);
        }

        fileExists ??= File.Exists;
        string text = Environment.ExpandEnvironmentVariables(commandLine.Trim());

        if (text.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            text = text[4..];
        }

        const string systemRoot = @"\SystemRoot";
        if (text.StartsWith(systemRoot + "\\", StringComparison.OrdinalIgnoreCase))
        {
            text = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + text[systemRoot.Length..];
        }

        if (text.StartsWith('"'))
        {
            int end = text.IndexOf('"', 1);
            string quoted = end < 0 ? text[1..] : text[1..end];
            string rest = end < 0 ? string.Empty : text[(end + 1)..].Trim();
            return new ParsedCommand(WithExtension(quoted, fileExists), rest);
        }

        // Sem aspas: o primeiro prefixo (até um espaço) que existe como arquivo é o executável.
        for (int i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && text[i] != ' ')
            {
                continue;
            }

            string candidate = text[..i];
            if (candidate.Length == 0)
            {
                continue;
            }

            if (fileExists(candidate))
            {
                return new ParsedCommand(candidate, Rest(text, i));
            }

            if (!Path.HasExtension(candidate) && fileExists(candidate + ".exe"))
            {
                return new ParsedCommand(candidate + ".exe", Rest(text, i));
            }
        }

        // Nada existe no disco (programa removido?): usa o primeiro ".exe" do texto, ou o primeiro token.
        int exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exe >= 0)
        {
            return new ParsedCommand(text[..(exe + 4)], text[(exe + 4)..].Trim());
        }

        int space = text.IndexOf(' ');
        return space < 0
            ? new ParsedCommand(text, string.Empty)
            : new ParsedCommand(text[..space], text[(space + 1)..].Trim());
    }

    private static string Rest(string text, int index) => index >= text.Length ? string.Empty : text[(index + 1)..].Trim();

    private static string WithExtension(string path, Func<string, bool> fileExists) =>
        !Path.HasExtension(path) && !fileExists(path) && fileExists(path + ".exe") ? path + ".exe" : path;

    /// <summary>Grupo do svchost ("-k netsvcs") ou null.</summary>
    public static string? GetSvchostGroup(string arguments)
    {
        var match = SvchostGroup().Match(arguments);
        return match.Success ? match.Groups[1].Value : null;
    }

    [GeneratedRegex("""(?:^|\s)-k\s+"?([^\s"]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex SvchostGroup();
}
