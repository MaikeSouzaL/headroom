using Microsoft.Win32;

namespace Headroom.Core.Privacy;

/// <summary>Programa e argumentos para abrir o navegador na página da extensão.</summary>
public sealed record BrowserLaunchPlan(string ExecutablePath, string Arguments);

/// <summary>
/// "Remover no navegador": o Chromium protege Secure Preferences com um MAC e reinstala/reclama quando a pasta da
/// extensão some, então o Headroom NUNCA remove extensões sozinho. Em vez disso abre o navegador, no perfil certo,
/// na página da extensão (chrome://extensions/?id=...), onde o usuário clica em "Remover".
/// </summary>
public static class BrowserExtensionLauncher
{
    /// <summary>Esquema da página de extensões de cada navegador Chromium.</summary>
    private static string? Scheme(string key) => key switch
    {
        "chrome" or "chromium" => "chrome",
        "edge" => "edge",
        "brave" => "brave",
        "opera" or "operagx" => "opera",
        "vivaldi" => "vivaldi",
        _ => null,
    };

    /// <summary>Endereço da extensão no navegador (ex.: chrome://extensions/?id=abc...). Nulo se não for Chromium.</summary>
    public static string? ExtensionPageUrl(string browserKey, string id) =>
        Scheme(browserKey) is { } s ? $"{s}://extensions/?id={id}" : null;

    /// <summary>
    /// Monta a linha de comando. Retorna nulo se o navegador não for encontrado ou se algum valor tiver
    /// caracteres que não podem ir com segurança na linha de comando.
    /// </summary>
    /// <param name="findExecutable">Localiza o .exe pela chave do navegador (padrão: <see cref="FindExecutable"/>).</param>
    public static BrowserLaunchPlan? CreateRemovalPlan(BrowserExtension ext, Func<string, string?>? findExecutable = null)
    {
        string? exe = (findExecutable ?? FindExecutable)(ext.BrowserKey);
        if (string.IsNullOrEmpty(exe))
        {
            return null;
        }

        if (ext.Family == BrowserFamily.Firefox)
        {
            if (ext.ProfileIsDefault)
            {
                return new BrowserLaunchPlan(exe, "about:addons");
            }

            // Perfil que não é o padrão: -P escolhe pelo nome.
            return IsSafeArgument(ext.ProfileName) ? new BrowserLaunchPlan(exe, $"-P \"{ext.ProfileName}\" about:addons") : null;
        }

        if (ExtensionPageUrl(ext.BrowserKey, ext.Id) is not { } url || !IsExtensionId(ext.Id))
        {
            return null;
        }

        // Opera: o perfil é a própria pasta do navegador, não existe --profile-directory.
        if (ext.Family == BrowserFamily.ChromiumSingleProfile || ext.ProfileDirectory == ".")
        {
            return new BrowserLaunchPlan(exe, $"\"{url}\"");
        }

        return IsSafeArgument(ext.ProfileDirectory)
            ? new BrowserLaunchPlan(exe, $"--profile-directory=\"{ext.ProfileDirectory}\" \"{url}\"")
            : null;
    }

    private static bool IsExtensionId(string id) => id.Length == 32 && id.All(c => c is >= 'a' and <= 'p');

    private static bool IsSafeArgument(string value) =>
        value.Length > 0 && !value.Any(c => c is '"' or '\\' or '\r' or '\n' || char.IsControl(c));

    /// <summary>Procura o executável: chave "App Paths" do registro e, depois, os locais de instalação conhecidos.</summary>
    public static string? FindExecutable(string browserKey)
    {
        string? exeName = browserKey switch
        {
            "chrome" => "chrome.exe",
            "edge" => "msedge.exe",
            "brave" => "brave.exe",
            "vivaldi" => "vivaldi.exe",
            "opera" => "opera.exe",
            "firefox" => "firefox.exe",
            _ => null, // Chromium e Opera GX não registram App Paths próprio
        };

        if (exeName is not null && FromAppPaths(exeName) is { } registered)
        {
            return registered;
        }

        return Candidates(browserKey).FirstOrDefault(File.Exists);
    }

    private static string? FromAppPaths(string exeName)
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var key = baseKey.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
                    if (key?.GetValue(null) is string value)
                    {
                        string path = value.Trim().Trim('"');
                        if (File.Exists(path))
                        {
                            return path;
                        }
                    }
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
                {
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> Candidates(string key)
    {
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        string[] relative = key switch
        {
            "chrome" => [@"Google\Chrome\Application\chrome.exe"],
            "chromium" => [@"Chromium\Application\chrome.exe"],
            "edge" => [@"Microsoft\Edge\Application\msedge.exe"],
            "brave" => [@"BraveSoftware\Brave-Browser\Application\brave.exe"],
            "vivaldi" => [@"Vivaldi\Application\vivaldi.exe"],
            "opera" => [@"Opera\opera.exe"],
            "operagx" => [@"Opera GX\opera.exe"],
            "firefox" => [@"Mozilla Firefox\firefox.exe"],
            _ => [],
        };

        foreach (var r in relative)
        {
            foreach (var root in new[] { pf, pf86 })
            {
                if (root.Length > 0)
                {
                    yield return Path.Combine(root, r);
                }
            }

            if (local.Length > 0)
            {
                yield return Path.Combine(local, r);
                yield return Path.Combine(local, "Programs", r); // Opera instala em %LOCALAPPDATA%\Programs
            }
        }
    }
}
