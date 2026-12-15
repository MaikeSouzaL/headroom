using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Headroom.Core.Optimization;

/// <summary>De quem é um item (menu de contexto, serviço): Microsoft/Windows, terceiros ou não identificado.</summary>
public enum PublisherOrigin
{
    Microsoft,
    ThirdParty,
    Unknown,
}

/// <summary>Classifica arquivos por empresa (FileVersionInfo) e resolve textos "@dll,-id" do Windows.</summary>
public static class PublisherClassifier
{
    private static readonly ConcurrentDictionary<string, string?> CompanyCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Nome da empresa do arquivo (cache por caminho); null se não houver ou o arquivo não existir.</summary>
    public static string? GetCompany(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        return CompanyCache.GetOrAdd(path, static p =>
        {
            try
            {
                if (!File.Exists(p))
                {
                    return null;
                }

                string? company = FileVersionInfo.GetVersionInfo(p).CompanyName;
                return string.IsNullOrWhiteSpace(company) ? null : company.Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        });
    }

    /// <summary>
    /// Microsoft: a empresa do arquivo contém "Microsoft", ou ele não declara empresa mas mora dentro da pasta do Windows.
    /// Terceiros: tem outra empresa, ou é um arquivo existente fora do Windows sem empresa. Senão: não identificado.
    /// </summary>
    public static PublisherOrigin Classify(string? company, string? path, Func<string, bool>? fileExists = null)
    {
        if (!string.IsNullOrWhiteSpace(company))
        {
            return company.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)
                ? PublisherOrigin.Microsoft
                : PublisherOrigin.ThirdParty;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return PublisherOrigin.Unknown;
        }

        if (IsUnderWindowsDirectory(path))
        {
            return PublisherOrigin.Microsoft;
        }

        return (fileExists ?? File.Exists)(path) ? PublisherOrigin.ThirdParty : PublisherOrigin.Unknown;
    }

    public static bool IsUnderWindowsDirectory(string path)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        return path.StartsWith(windows, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolve "@%SystemRoot%\system32\x.dll,-123" (SHLoadIndirectString); textos comuns voltam como estão.
    /// Falhando, devolve null.
    /// </summary>
    public static string? ResolveIndirectString(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = text.Trim();
        if (!text.StartsWith('@'))
        {
            return text;
        }

        var buffer = new StringBuilder(512);
        int hr = SHLoadIndirectString(text, buffer, buffer.Capacity, IntPtr.Zero);
        return hr == 0 && buffer.Length > 0 ? buffer.ToString() : null;
    }

    /// <summary>Tira "&amp;" (tecla de atalho) e o que vem depois de tabulação de um texto de menu.</summary>
    public static string CleanMenuText(string text)
    {
        int tab = text.IndexOf('\t');
        if (tab >= 0)
        {
            text = text[..tab];
        }

        return text.Replace("&", string.Empty, StringComparison.Ordinal).Trim();
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHLoadIndirectString(string source, StringBuilder outBuffer, int outBufferSize, IntPtr reserved);
}
