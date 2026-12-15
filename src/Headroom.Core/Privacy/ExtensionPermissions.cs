namespace Headroom.Core.Privacy;

/// <summary>
/// Separa as permissões "de alto alcance" de uma extensão (acesso a todos os sites, abas, histórico, cookies, rede etc.).
/// Funciona para manifestos do Chromium (permissions + host_permissions + content_scripts) e do Firefox
/// (userPermissions.permissions + origins).
/// </summary>
public static class ExtensionPermissions
{
    /// <summary>Verdadeiro se o padrão cobre todos os sites ("&lt;all_urls&gt;", "*://*/*", "https://*/*"...).</summary>
    public static bool IsAllSitesPattern(string pattern)
    {
        pattern = pattern.Trim();
        if (pattern.Equals("<all_urls>", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        int sep = pattern.IndexOf("://", StringComparison.Ordinal);
        if (sep <= 0)
        {
            return false;
        }

        string scheme = pattern[..sep].ToLowerInvariant();
        if (scheme is not ("*" or "http" or "https" or "ws" or "wss"))
        {
            return false;
        }

        string rest = pattern[(sep + 3)..];
        int slash = rest.IndexOf('/');
        string host = slash < 0 ? rest : rest[..slash];
        return host == "*";
    }

    /// <summary>Padrão de site (tem "://" ou é "&lt;all_urls&gt;"), em oposição a uma permissão de API.</summary>
    public static bool IsHostPattern(string permission) =>
        permission.Contains("://", StringComparison.Ordinal) || permission.Equals("<all_urls>", StringComparison.OrdinalIgnoreCase);

    /// <summary>Rótulos (em português) das permissões amplas encontradas. Lista vazia se não houver nenhuma.</summary>
    public static IReadOnlyList<string> FindBroad(IEnumerable<string> permissionsAndHosts)
    {
        var api = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool allSites = false;
        foreach (var raw in permissionsAndHosts)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (IsHostPattern(raw))
            {
                allSites |= IsAllSitesPattern(raw);
            }
            else
            {
                api.Add(raw.Trim());
            }
        }

        var labels = new List<string>();
        if (allSites)
        {
            labels.Add("Lê e altera os dados de todos os sites");
        }

        foreach (var (key, label) in ApiLabels)
        {
            if (api.Contains(key))
            {
                labels.Add(label);
            }
        }

        // Regras de rede só são "amplas" quando valem para todos os sites.
        if (allSites && (api.Contains("declarativeNetRequest") || api.Contains("declarativeNetRequestWithHostAccess")))
        {
            labels.Add("Bloqueia ou redireciona requisições de todos os sites");
        }

        return labels;
    }

    private static readonly (string Key, string Label)[] ApiLabels =
    [
        ("tabs", "Vê o endereço e o título das abas abertas"),
        ("history", "Lê e apaga o histórico de navegação"),
        ("cookies", "Lê e altera cookies"),
        ("webRequest", "Observa o tráfego de rede"),
        ("webRequestBlocking", "Bloqueia ou altera o tráfego de rede"),
        ("clipboardRead", "Lê a área de transferência"),
        ("nativeMessaging", "Conversa com programas do computador"),
        ("debugger", "Depura páginas (acesso total ao conteúdo)"),
        ("management", "Gerencia outras extensões"),
        ("proxy", "Controla o proxy do navegador"),
    ];
}
