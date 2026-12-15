using System.Text.Json;

namespace Headroom.Core.Privacy;

/// <summary>Família do navegador (muda onde ficam as extensões e como o estado é lido).</summary>
public enum BrowserFamily
{
    /// <summary>Chrome, Edge, Brave, Vivaldi, Chromium: "User Data" com uma pasta por perfil.</summary>
    Chromium,

    /// <summary>Opera: a própria pasta do navegador é o único perfil.</summary>
    ChromiumSingleProfile,

    /// <summary>Firefox: perfis listados em profiles.ini.</summary>
    Firefox,
}

/// <summary>Onde procurar as extensões de um navegador (parametrizado para os testes nunca lerem os navegadores reais).</summary>
/// <param name="Key">Chave estável: chrome, edge, brave, vivaldi, chromium, opera, operagx, firefox.</param>
/// <param name="Name">Nome exibido do navegador.</param>
/// <param name="Path">Chromium: pasta "User Data" (Opera: a pasta do navegador). Firefox: pasta que contém profiles.ini.</param>
/// <param name="Family">Família do navegador.</param>
public sealed record BrowserExtensionRoot(string Key, string Name, string Path, BrowserFamily Family);

/// <summary>Uma extensão instalada em um perfil de um navegador.</summary>
public sealed class BrowserExtension
{
    public required string BrowserKey { get; init; }
    public required string BrowserName { get; init; }
    public required BrowserFamily Family { get; init; }

    /// <summary>Nome da pasta do perfil ("Default", "Profile 1"); "." quando o perfil é a própria pasta do navegador.</summary>
    public required string ProfileDirectory { get; init; }

    /// <summary>Nome exibido do perfil (o que o usuário vê no navegador).</summary>
    public required string ProfileName { get; init; }

    /// <summary>Firefox: perfil padrão (abre sem -P). Chromium: sempre falso.</summary>
    public bool ProfileIsDefault { get; init; }

    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;

    /// <summary>Pasta (ou arquivo .xpi) da extensão, para "Mostrar pasta".</summary>
    public required string Path { get; init; }

    public long SizeBytes { get; init; }
    public DateTime? LastUpdated { get; init; }
    public DateTime? InstalledAt { get; init; }
    public bool IsEnabled { get; init; } = true;
    public bool IsTheme { get; init; }

    /// <summary>De onde veio: "Loja de extensões", "Descompactada (modo desenvolvedor)", "Instalada por outro programa"...</summary>
    public string Source { get; init; } = string.Empty;

    /// <summary>Permissões amplas (ver <see cref="ExtensionPermissions"/>).</summary>
    public IReadOnlyList<string> BroadPermissions { get; init; } = [];

    /// <summary>Sem atualização há mais de 12 meses.</summary>
    public bool IsStale { get; init; }

    public bool HasBroadAccess => BroadPermissions.Count > 0;
}

/// <summary>
/// Lista as extensões de navegadores Chromium e Firefox, em todos os perfis. Só LÊ: nunca altera Preferences,
/// Secure Preferences nem as pastas das extensões (o Chromium protege esses arquivos com um MAC de integridade).
/// </summary>
public static class BrowserExtensionScanner
{
    private const long MaxJsonBytes = 32L * 1024 * 1024;
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private static readonly JsonDocumentOptions JsonOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    /// <summary>Raízes padrão desta máquina (só as que existem).</summary>
    public static IReadOnlyList<BrowserExtensionRoot> DefaultRoots()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        BrowserExtensionRoot[] all =
        [
            new("chrome", "Google Chrome", System.IO.Path.Combine(local, "Google", "Chrome", "User Data"), BrowserFamily.Chromium),
            new("edge", "Microsoft Edge", System.IO.Path.Combine(local, "Microsoft", "Edge", "User Data"), BrowserFamily.Chromium),
            new("brave", "Brave", System.IO.Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"), BrowserFamily.Chromium),
            new("vivaldi", "Vivaldi", System.IO.Path.Combine(local, "Vivaldi", "User Data"), BrowserFamily.Chromium),
            new("chromium", "Chromium", System.IO.Path.Combine(local, "Chromium", "User Data"), BrowserFamily.Chromium),
            new("opera", "Opera", System.IO.Path.Combine(roaming, "Opera Software", "Opera Stable"), BrowserFamily.ChromiumSingleProfile),
            new("operagx", "Opera GX", System.IO.Path.Combine(roaming, "Opera Software", "Opera GX Stable"), BrowserFamily.ChromiumSingleProfile),
            new("firefox", "Mozilla Firefox", System.IO.Path.Combine(roaming, "Mozilla", "Firefox"), BrowserFamily.Firefox),
        ];
        return all.Where(r => Directory.Exists(r.Path)).ToList();
    }

    /// <summary>Varre as raízes informadas. Erros em um perfil ou extensão são ignorados (o resto continua).</summary>
    /// <param name="now">"Agora" (local) para decidir o que está sem atualização; padrão: relógio do sistema.</param>
    public static IReadOnlyList<BrowserExtension> Scan(IEnumerable<BrowserExtensionRoot> roots, DateTime? now = null, CancellationToken ct = default)
    {
        DateTime clock = now ?? DateTime.Now;
        var result = new List<BrowserExtension>();
        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (root.Family == BrowserFamily.Firefox)
                {
                    ScanFirefox(root, clock, result, ct);
                }
                else
                {
                    ScanChromium(root, clock, result, ct);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Raiz ilegível: segue para o próximo navegador.
            }
        }

        return result;
    }

    // ---------- Chromium ----------

    private sealed record ChromiumPref(int? Location, int? State, long DisableReasons, bool FromWebStore, DateTime? InstalledAt, string? Path);

    private static void ScanChromium(BrowserExtensionRoot root, DateTime now, List<BrowserExtension> result, CancellationToken ct)
    {
        foreach (var (dirName, displayName) in EnumerateChromiumProfiles(root))
        {
            ct.ThrowIfCancellationRequested();
            string profileDir = dirName == "." ? root.Path : System.IO.Path.Combine(root.Path, dirName);
            try
            {
                ScanChromiumProfile(root, profileDir, dirName, displayName, now, result, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Perfil com problema: ignora só ele.
            }
        }
    }

    private static List<(string Dir, string Name)> EnumerateChromiumProfiles(BrowserExtensionRoot root)
    {
        var profiles = new List<(string Dir, string Name)>();
        if (root.Family == BrowserFamily.ChromiumSingleProfile)
        {
            profiles.Add((".", root.Name));
            return profiles;
        }

        var names = ReadChromiumProfileNames(System.IO.Path.Combine(root.Path, "Local State"));
        var dirs = new HashSet<string>(names.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var dir in Directory.EnumerateDirectories(root.Path))
        {
            string leaf = System.IO.Path.GetFileName(dir);
            if (leaf.Equals("Default", StringComparison.OrdinalIgnoreCase)
                || (leaf.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase) && leaf.Length > 8 && leaf[8..].All(char.IsDigit)))
            {
                dirs.Add(leaf);
            }
        }

        foreach (var leaf in dirs.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (Directory.Exists(System.IO.Path.Combine(root.Path, leaf)))
            {
                profiles.Add((leaf, names.TryGetValue(leaf, out var shown) && !string.IsNullOrWhiteSpace(shown) ? shown : leaf));
            }
        }

        return profiles;
    }

    /// <summary>"Local State" → profile.info_cache: pasta do perfil → nome exibido.</summary>
    private static Dictionary<string, string> ReadChromiumProfileNames(string localStatePath)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var doc = TryReadJson(localStatePath);
        if (doc is not null
            && doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty("profile", out var profile)
            && profile.ValueKind == JsonValueKind.Object
            && profile.TryGetProperty("info_cache", out var cache)
            && cache.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in cache.EnumerateObject())
            {
                names[entry.Name] = entry.Value.ValueKind == JsonValueKind.Object ? GetString(entry.Value, "name") ?? entry.Name : entry.Name;
            }
        }

        return names;
    }

    private static void ScanChromiumProfile(BrowserExtensionRoot root, string profileDir, string dirName, string profileName,
        DateTime now, List<BrowserExtension> result, CancellationToken ct)
    {
        string extensionsDir = System.IO.Path.Combine(profileDir, "Extensions");
        var prefs = LoadChromiumPrefs(profileDir, out bool prefsLoaded);

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(extensionsDir))
        {
            foreach (var dir in Directory.EnumerateDirectories(extensionsDir))
            {
                string leaf = System.IO.Path.GetFileName(dir);
                if (IsExtensionId(leaf))
                {
                    ids.Add(leaf);
                }
            }
        }

        foreach (var (id, pref) in prefs)
        {
            // Entradas com pasta própria (descompactadas) não aparecem em Extensions\.
            if (pref.Path is { } p && System.IO.Path.IsPathRooted(p))
            {
                ids.Add(id);
            }
        }

        foreach (var id in ids.Order(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            prefs.TryGetValue(id, out var pref);

            // Preferências lidas e a extensão não consta: sobra de uma extensão já removida.
            if (prefsLoaded && pref is null)
            {
                continue;
            }

            // Componentes do navegador (location 5 e 10) não são extensões do usuário.
            if (pref?.Location is 5 or 10)
            {
                continue;
            }

            try
            {
                var ext = ReadChromiumExtension(root, dirName, profileName, id, pref, extensionsDir, now);
                if (ext is not null)
                {
                    result.Add(ext);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Extensão ilegível: ignora só ela.
            }
        }
    }

    private static bool IsExtensionId(string name) =>
        name.Length == 32 && name.All(c => c is >= 'a' and <= 'p');

    /// <summary>Lê extensions.settings de "Secure Preferences" e, para o que faltar, de "Preferences".</summary>
    private static Dictionary<string, ChromiumPref> LoadChromiumPrefs(string profileDir, out bool loaded)
    {
        var prefs = new Dictionary<string, ChromiumPref>(StringComparer.OrdinalIgnoreCase);
        loaded = false;
        foreach (var file in new[] { "Secure Preferences", "Preferences" })
        {
            using var doc = TryReadJson(System.IO.Path.Combine(profileDir, file));
            if (doc is null)
            {
                continue;
            }

            loaded = true;
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("extensions", out var ext)
                && ext.ValueKind == JsonValueKind.Object
                && ext.TryGetProperty("settings", out var settings)
                && settings.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in settings.EnumerateObject())
                {
                    if (entry.Value.ValueKind == JsonValueKind.Object && !prefs.ContainsKey(entry.Name))
                    {
                        prefs[entry.Name] = ParsePref(entry.Value);
                    }
                }
            }
        }

        return prefs;
    }

    private static ChromiumPref ParsePref(JsonElement e)
    {
        long reasons = 0;
        if (e.TryGetProperty("disable_reasons", out var dr))
        {
            reasons = dr.ValueKind switch
            {
                JsonValueKind.Number when dr.TryGetInt64(out var n) => n,
                JsonValueKind.Array => dr.GetArrayLength() > 0 ? 1 : 0,
                _ => 0,
            };
        }

        DateTime? installed = null;
        if (GetString(e, "install_time") is { } it && long.TryParse(it, out var micros) && micros > 0)
        {
            // Microssegundos desde 1601 (formato "WebKit").
            try
            {
                installed = DateTime.FromFileTimeUtc(micros * 10).ToLocalTime();
            }
            catch (ArgumentOutOfRangeException)
            {
            }
        }

        return new ChromiumPref(
            GetInt(e, "location"),
            GetInt(e, "state"),
            reasons,
            e.TryGetProperty("from_webstore", out var fw) && fw.ValueKind == JsonValueKind.True,
            installed,
            GetString(e, "path"));
    }

    private static BrowserExtension? ReadChromiumExtension(BrowserExtensionRoot root, string profileDirName, string profileName,
        string id, ChromiumPref? pref, string extensionsDir, DateTime now)
    {
        string idDir = System.IO.Path.Combine(extensionsDir, id);
        string? manifestDir = null;
        DateTime? updated = null;
        string shownPath = idDir;

        if (pref?.Path is { } p && System.IO.Path.IsPathRooted(p))
        {
            // Descompactada (modo desenvolvedor): a pasta fica onde o usuário escolheu.
            string manifestFile = System.IO.Path.Combine(p, "manifest.json");
            if (File.Exists(manifestFile))
            {
                manifestDir = p;
                shownPath = p;
                updated = File.GetLastWriteTime(manifestFile);
            }
        }
        else if (Directory.Exists(idDir))
        {
            var versions = new DirectoryInfo(idDir).EnumerateDirectories()
                .Where(d => File.Exists(System.IO.Path.Combine(d.FullName, "manifest.json")))
                .OrderByDescending(d => d.LastWriteTimeUtc)
                .ToList();
            if (versions.Count > 0)
            {
                updated = versions[0].LastWriteTime;
                manifestDir = versions[0].FullName;

                // O "path" das preferências ("id\1.2.3_0") diz qual versão está em uso.
                if (pref?.Path is { Length: > 0 } rel)
                {
                    string leaf = rel.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
                    var active = versions.FirstOrDefault(d => d.Name.Equals(leaf, StringComparison.OrdinalIgnoreCase));
                    if (active is not null)
                    {
                        manifestDir = active.FullName;
                    }
                }
            }
        }

        if (manifestDir is null)
        {
            return null;
        }

        using var manifest = TryReadJson(System.IO.Path.Combine(manifestDir, "manifest.json"));
        if (manifest is null || manifest.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var m = manifest.RootElement;
        var messages = new MessageCatalog(manifestDir, GetString(m, "default_locale"));
        string name = messages.Resolve(GetString(m, "name")) is { Length: > 0 } n ? n : id;
        string description = messages.Resolve(GetString(m, "description")) ?? string.Empty;
        if (description.Length > 300)
        {
            description = description[..300] + "…";
        }

        var wanted = new List<string>();
        AddStrings(m, "permissions", wanted);
        AddStrings(m, "host_permissions", wanted);
        if (m.TryGetProperty("content_scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Array)
        {
            foreach (var script in scripts.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object))
            {
                AddStrings(script, "matches", wanted);
            }
        }

        bool disabled = pref is not null && (pref.State == 0 || pref.DisableReasons != 0);
        return new BrowserExtension
        {
            BrowserKey = root.Key,
            BrowserName = root.Name,
            Family = root.Family,
            ProfileDirectory = profileDirName,
            ProfileName = profileName,
            Id = id,
            Name = name,
            Description = description,
            Version = GetString(m, "version") ?? string.Empty,
            Path = shownPath,
            SizeBytes = DirectorySize(shownPath),
            LastUpdated = updated,
            InstalledAt = pref?.InstalledAt,
            IsEnabled = !disabled,
            IsTheme = m.TryGetProperty("theme", out _),
            Source = DescribeChromiumSource(pref),
            BroadPermissions = ExtensionPermissions.FindBroad(wanted),
            IsStale = updated is { } u && u < now.AddMonths(-12),
        };
    }

    private static string DescribeChromiumSource(ChromiumPref? pref) => pref?.Location switch
    {
        1 => pref.FromWebStore ? "Loja de extensões" : "Instalada manualmente (arquivo)",
        2 or 3 or 6 => "Instalada por outro programa",
        4 => "Descompactada (modo desenvolvedor)",
        7 or 9 => "Imposta pela organização",
        8 => "Linha de comando",
        null => "Origem desconhecida",
        _ => "Outra origem",
    };

    /// <summary>
    /// Resolve "__MSG_chave__" lendo _locales\&lt;idioma&gt;\messages.json na ordem pt_BR, pt_PT, pt, idioma padrão do
    /// manifesto, en. Cada idioma é lido uma única vez.
    /// </summary>
    private sealed class MessageCatalog
    {
        private readonly string _localesDir;
        private readonly string? _defaultLocale;
        private readonly Dictionary<string, Dictionary<string, string>?> _cache = new(StringComparer.OrdinalIgnoreCase);
        private List<string>? _order;

        public MessageCatalog(string extensionDir, string? defaultLocale)
        {
            _localesDir = System.IO.Path.Combine(extensionDir, "_locales");
            _defaultLocale = defaultLocale;
        }

        public string? Resolve(string? value)
        {
            if (value is null || !value.StartsWith("__MSG_", StringComparison.Ordinal) || !value.EndsWith("__", StringComparison.Ordinal) || value.Length <= 8)
            {
                return value?.Trim();
            }

            string key = value[6..^2];
            foreach (var locale in Order())
            {
                var messages = Load(locale);
                if (messages is not null && messages.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text))
                {
                    return text.Trim();
                }
            }

            return null;
        }

        private List<string> Order()
        {
            if (_order is not null)
            {
                return _order;
            }

            var available = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // normalizado -> nome real da pasta
            try
            {
                if (Directory.Exists(_localesDir))
                {
                    foreach (var dir in Directory.EnumerateDirectories(_localesDir))
                    {
                        string leaf = System.IO.Path.GetFileName(dir);
                        available[leaf.Replace('-', '_')] = leaf;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            var order = new List<string>();
            string[] preferred = ["pt_BR", "pt_PT", "pt", _defaultLocale ?? string.Empty, "en", "en_US", "en_GB"];
            foreach (var wanted in preferred)
            {
                if (wanted.Length > 0 && available.TryGetValue(wanted.Replace('-', '_'), out var real) && !order.Contains(real))
                {
                    order.Add(real);
                }
            }

            foreach (var real in available.Values.Order(StringComparer.OrdinalIgnoreCase))
            {
                if (!order.Contains(real))
                {
                    order.Add(real);
                }
            }

            return _order = order;
        }

        private Dictionary<string, string>? Load(string locale)
        {
            if (_cache.TryGetValue(locale, out var cached))
            {
                return cached;
            }

            Dictionary<string, string>? messages = null;
            using var doc = TryReadJson(System.IO.Path.Combine(_localesDir, locale, "messages.json"), 2 * 1024 * 1024);
            if (doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                messages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in doc.RootElement.EnumerateObject())
                {
                    if (entry.Value.ValueKind == JsonValueKind.Object && GetString(entry.Value, "message") is { } text)
                    {
                        messages[entry.Name] = text;
                    }
                }
            }

            _cache[locale] = messages;
            return messages;
        }
    }

    // ---------- Firefox ----------

    private sealed record FirefoxProfile(string Name, string Directory, bool IsDefault);

    private static void ScanFirefox(BrowserExtensionRoot root, DateTime now, List<BrowserExtension> result, CancellationToken ct)
    {
        foreach (var profile in ReadFirefoxProfiles(root.Path))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                ScanFirefoxProfile(root, profile, now, result);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Perfil com problema: ignora só ele.
            }
        }
    }

    /// <summary>Lê profiles.ini ([ProfileN] com Name/Path/IsRelative e [InstallXXX] com o perfil padrão).</summary>
    private static List<FirefoxProfile> ReadFirefoxProfiles(string firefoxRoot)
    {
        var profiles = new List<FirefoxProfile>();
        string ini = System.IO.Path.Combine(firefoxRoot, "profiles.ini");
        if (File.Exists(ini))
        {
            var sections = new List<(string Header, Dictionary<string, string> Values)>();
            Dictionary<string, string>? current = null;
            foreach (var raw in ReadLinesShared(ini))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] is ';' or '#')
                {
                    continue;
                }

                if (line[0] == '[' && line[^1] == ']')
                {
                    current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    sections.Add((line[1..^1], current));
                }
                else if (current is not null)
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0)
                    {
                        current[line[..eq].Trim()] = line[(eq + 1)..].Trim();
                    }
                }
            }

            static string Normalize(string path) => path.Replace('/', '\\').TrimEnd('\\');
            var installDefaults = sections
                .Where(s => s.Header.StartsWith("Install", StringComparison.OrdinalIgnoreCase) && s.Values.ContainsKey("Default"))
                .Select(s => Normalize(s.Values["Default"]))
                .ToList();

            var found = new List<(string Name, string Path, string Dir, bool Flagged)>();
            foreach (var (header, values) in sections)
            {
                if (!header.StartsWith("Profile", StringComparison.OrdinalIgnoreCase) || !values.TryGetValue("Path", out var rawPath) || rawPath.Length == 0)
                {
                    continue;
                }

                string path = Normalize(rawPath);
                bool relative = !values.TryGetValue("IsRelative", out var rel) || rel != "0";
                string dir = relative ? System.IO.Path.Combine(firefoxRoot, path) : path;
                values.TryGetValue("Name", out var name);
                found.Add((string.IsNullOrWhiteSpace(name) ? System.IO.Path.GetFileName(path) : name, path, dir, values.TryGetValue("Default", out var d) && d == "1"));
            }

            bool anyInstallDefault = found.Any(f => installDefaults.Contains(f.Path, StringComparer.OrdinalIgnoreCase));
            foreach (var f in found)
            {
                bool isDefault = anyInstallDefault ? installDefaults.Contains(f.Path, StringComparer.OrdinalIgnoreCase) : f.Flagged;
                profiles.Add(new FirefoxProfile(f.Name, f.Dir, isDefault));
            }
        }
        else
        {
            // Sem profiles.ini: usa as pastas de Profiles\ (nome = parte depois do ponto).
            string folder = System.IO.Path.Combine(firefoxRoot, "Profiles");
            if (Directory.Exists(folder))
            {
                foreach (var dir in Directory.EnumerateDirectories(folder))
                {
                    string leaf = System.IO.Path.GetFileName(dir);
                    int dot = leaf.IndexOf('.');
                    profiles.Add(new FirefoxProfile(dot >= 0 && dot < leaf.Length - 1 ? leaf[(dot + 1)..] : leaf, dir, false));
                }
            }
        }

        return profiles;
    }

    private static void ScanFirefoxProfile(BrowserExtensionRoot root, FirefoxProfile profile, DateTime now, List<BrowserExtension> result)
    {
        using var doc = TryReadJson(System.IO.Path.Combine(profile.Directory, "extensions.json"));
        if (doc is null
            || doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("addons", out var addons)
            || addons.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var addon in addons.EnumerateArray())
        {
            if (addon.ValueKind != JsonValueKind.Object
                || GetString(addon, "type") != "extension"
                || GetString(addon, "location") != "app-profile"
                || GetString(addon, "id") is not { Length: > 0 } id)
            {
                continue; // temas, dicionários, add-ons do sistema e embutidos ficam de fora
            }

            // Componentes do próprio Firefox atualizados no perfil (ex.: New Tab): ocultos ou assinados como "sistema".
            if (IsTrue(addon, "hidden") || GetInt(addon, "signedState") == 3)
            {
                continue;
            }

            string? name = null;
            string? description = null;
            if (addon.TryGetProperty("defaultLocale", out var locale) && locale.ValueKind == JsonValueKind.Object)
            {
                name = GetString(locale, "name");
                description = GetString(locale, "description");
            }

            string file = GetString(addon, "path") is { Length: > 0 } p
                ? p
                : System.IO.Path.Combine(profile.Directory, "extensions", id + ".xpi");

            long size = 0;
            DateTime? written = null;
            if (File.Exists(file))
            {
                size = new FileInfo(file).Length;
                written = File.GetLastWriteTime(file);
            }
            else if (Directory.Exists(file))
            {
                size = DirectorySize(file);
                written = Directory.GetLastWriteTime(file);
            }

            DateTime? updated = FromUnixMs(GetLong(addon, "updateDate")) ?? written;
            var wanted = new List<string>();
            if (addon.TryGetProperty("userPermissions", out var perms) && perms.ValueKind == JsonValueKind.Object)
            {
                AddStrings(perms, "permissions", wanted);
                AddStrings(perms, "origins", wanted);
            }

            bool active = !addon.TryGetProperty("active", out var a) || a.ValueKind != JsonValueKind.False;
            bool disabledFlag = IsTrue(addon, "userDisabled") || IsTrue(addon, "appDisabled") || IsTrue(addon, "softDisabled");

            result.Add(new BrowserExtension
            {
                BrowserKey = root.Key,
                BrowserName = root.Name,
                Family = BrowserFamily.Firefox,
                ProfileDirectory = System.IO.Path.GetFileName(profile.Directory.TrimEnd('\\', '/')),
                ProfileName = profile.Name,
                ProfileIsDefault = profile.IsDefault,
                Id = id,
                Name = string.IsNullOrWhiteSpace(name) ? id : name.Trim(),
                Description = description?.Trim() ?? string.Empty,
                Version = GetString(addon, "version") ?? string.Empty,
                Path = file,
                SizeBytes = size,
                LastUpdated = updated,
                InstalledAt = FromUnixMs(GetLong(addon, "installDate")),
                IsEnabled = active && !disabledFlag,
                Source = "Complemento do Firefox",
                BroadPermissions = ExtensionPermissions.FindBroad(wanted),
                IsStale = updated is { } u && u < now.AddMonths(-12),
            });
        }
    }

    // ---------- Utilidades ----------

    private static bool IsTrue(JsonElement e, string property) =>
        e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.True;

    private static DateTime? FromUnixMs(long? ms)
    {
        if (ms is not > 0)
        {
            return null;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(ms.Value).LocalDateTime;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static string? GetString(JsonElement e, string property) =>
        e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? GetInt(JsonElement e, string property) =>
        e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static long? GetLong(JsonElement e, string property) =>
        e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private static void AddStrings(JsonElement e, string property, List<string> into)
    {
        if (e.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
            {
                // Algumas permissões do Chromium são objetos (ex.: sockets); só as textuais interessam.
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                {
                    into.Add(s);
                }
            }
        }
    }

    /// <summary>Soma os arquivos da pasta (sem seguir links). Erros de acesso são ignorados.</summary>
    private static long DirectorySize(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        long total = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", options))
            {
                total += file.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return total;
    }

    /// <summary>Lê um JSON com o arquivo possivelmente aberto pelo navegador. Nulo se ausente, travado, grande demais ou inválido.</summary>
    private static JsonDocument? TryReadJson(string path, long maxBytes = MaxJsonBytes)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > maxBytes)
            {
                return null;
            }

            var bytes = new byte[stream.Length];
            int read = 0;
            while (read < bytes.Length)
            {
                int n = stream.Read(bytes, read, bytes.Length - read);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }

            var memory = new ReadOnlyMemory<byte>(bytes, 0, read);
            if (memory.Span.StartsWith(Utf8Bom))
            {
                memory = memory[3..];
            }

            return JsonDocument.Parse(memory, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static List<string> ReadLinesShared(string path)
    {
        var lines = new List<string>();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                lines.Add(line);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return lines;
    }
}
