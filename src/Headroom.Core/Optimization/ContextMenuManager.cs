using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Headroom.Core.Optimization;

public enum ContextMenuEntryKind
{
    /// <summary>Comando estático: <c>...\shell\&lt;verbo&gt;</c>.</summary>
    Verb,

    /// <summary>Extensão de shell (DLL): <c>...\shellex\ContextMenuHandlers\&lt;nome&gt;</c> → CLSID.</summary>
    Handler,
}

public enum ContextMenuHive
{
    User,
    Machine,
}

public enum ContextMenuChange
{
    Changed,
    NothingToDo,
    RequiresAdmin,
    Protected,
    NotFound,
}

/// <summary>Uma chave do registro (hive + caminho). Permite apontar os testes para uma área própria.</summary>
public sealed record RegistryLocation(RegistryKey Base, string Path)
{
    public RegistryKey? Open(bool writable = false) => Base.OpenSubKey(Path, writable);

    public RegistryKey Create() => Base.CreateSubKey(Path, writable: true);
}

/// <summary>Onde o gerenciador lê e grava: as "classes" (HKCU/HKLM\Software\Classes) e a pasta "Shell Extensions".</summary>
public sealed record ContextMenuRoots(
    RegistryLocation UserClasses,
    RegistryLocation MachineClasses,
    RegistryLocation UserShellExtensions,
    RegistryLocation MachineShellExtensions)
{
    private const string ShellExtensionsPath = @"Software\Microsoft\Windows\CurrentVersion\Shell Extensions";

    public static ContextMenuRoots ForCurrentSystem() => new(
        new RegistryLocation(Registry.CurrentUser, @"Software\Classes"),
        new RegistryLocation(Registry.LocalMachine, @"Software\Classes"),
        new RegistryLocation(Registry.CurrentUser, ShellExtensionsPath),
        new RegistryLocation(Registry.LocalMachine, ShellExtensionsPath));
}

/// <summary>Uma entrada do menu de contexto em um alvo específico (ex.: Directory\shell\git_shell).</summary>
public sealed class ContextMenuEntry
{
    public required ContextMenuEntryKind Kind { get; init; }
    public required ContextMenuHive Hive { get; init; }

    /// <summary>Alvo dentro de Classes: "*", "Directory", "Directory\Background"...</summary>
    public required string Target { get; init; }

    /// <summary>Nome da chave do verbo ou do handler.</summary>
    public required string KeyName { get; init; }

    public required string DisplayName { get; init; }
    public string? Command { get; init; }
    public string? Clsid { get; init; }

    /// <summary>Arquivo que o item executa/carrega (EXE do comando ou DLL da extensão).</summary>
    public string? BinaryPath { get; init; }

    public string? Company { get; init; }
    public required PublisherOrigin Origin { get; init; }
    public bool IsEnabled { get; init; }

    /// <summary>Caminho da chave dentro de Classes (verbos).</summary>
    public string KeyPath => Kind == ContextMenuEntryKind.Verb
        ? $@"{Target}\shell\{KeyName}"
        : $@"{Target}\shellex\ContextMenuHandlers\{KeyName}";

    /// <summary>Verbos definidos em HKLM só podem ser alterados por administrador.</summary>
    public bool RequiresAdmin => Kind == ContextMenuEntryKind.Verb && Hive == ContextMenuHive.Machine;

    public string TargetText => ContextMenuManager.DescribeTarget(Target);
}

/// <summary>Linha da tela: a mesma extensão/comando agrupado nos vários alvos onde aparece.</summary>
public sealed class ContextMenuItem
{
    public required IReadOnlyList<ContextMenuEntry> Entries { get; init; }

    public ContextMenuEntry First => Entries[0];
    public string DisplayName => First.DisplayName;
    public ContextMenuEntryKind Kind => First.Kind;
    public string? Command => First.Command;
    public string? BinaryPath => First.BinaryPath;
    public string? Company => First.Company;
    public PublisherOrigin Origin => First.Origin;
    public bool IsEnabled => Entries.All(e => e.IsEnabled);
    public bool RequiresAdmin => Entries.Any(e => e.RequiresAdmin);

    public string LocationsText => string.Join(", ",
        Entries.Select(e => e.TargetText).Distinct(StringComparer.OrdinalIgnoreCase));
}

/// <summary>
/// Lista e liga/desliga (de forma reversível) entradas do menu de contexto do Explorer adicionadas por programas.
///
/// Como desativar, e o que o Explorer respeita:
///  • Comandos estáticos (shell\verbo): valor <c>LegacyDisable</c> na própria chave do verbo. O Explorer esconde o item
///    e apagar o valor o traz de volta. Fica na chave onde o verbo foi definido: HKCU não precisa de administrador;
///    verbos de HKLM precisam (não dá para "sombrear" com uma chave em HKCU: a chave de HKCU esconderia os valores de
///    HKLM, inclusive o comando).
///  • Extensões (shellex\ContextMenuHandlers): lista <c>Shell Extensions\Blocked</c> (valor = CLSID). A lista existe em
///    HKLM (todos os usuários, exige administrador; é o que o ShellExView usa) e em HKCU (só este usuário). Aqui
///    sempre gravamos em HKCU, sem administrador, também para handlers definidos em HKLM. Isso segue a documentação
///    do shell (a verificação "bloqueado" consulta as duas colmeias), mas NÃO foi comprovado no Explorer desta máquina;
///    o Explorer precisa ser reiniciado para recarregar as extensões. Reativar remove o CLSID de HKCU e, se estiver
///    também em HKLM, só consegue com administrador.
/// Itens da Microsoft/Windows nunca são alterados (proteção aqui no Core, não só na tela).
/// </summary>
public sealed partial class ContextMenuManager
{
    /// <summary>Alvos comuns do clique direito (nomes sob Classes).</summary>
    public static readonly string[] Targets =
    [
        "*", "AllFilesystemObjects", "Directory", @"Directory\Background", "Folder", "Drive", "DesktopBackground",
    ];

    // Verbos do próprio Windows: nunca oferecidos para desativar, mesmo que o programa tenha trocado o comando.
    private static readonly HashSet<string> SystemVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "open", "opennewwindow", "opennewprocess", "opennewtab", "explore", "find", "edit", "print", "printto", "runas",
        "runasuser", "play", "pintohome", "pintostartscreen", "cmd", "Powershell", "properties", "delete", "rename",
        "copy", "cut", "paste", "link", "Windows.ModernShare", "Windows.PowerShell",
    };

    // Programas "ponte": o que importa é o arquivo que eles recebem como argumento.
    private static readonly HashSet<string> Wrappers = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe", "rundll32.exe", "mshta.exe", "explorer.exe",
    };

    private readonly ContextMenuRoots _roots;
    private readonly bool _isAdministrator;
    private readonly Func<string, string?> _companyLookup;

    public ContextMenuManager(ContextMenuRoots roots, bool isAdministrator, Func<string, string?>? companyLookup = null)
    {
        _roots = roots;
        _isAdministrator = isAdministrator;
        _companyLookup = companyLookup ?? PublisherClassifier.GetCompany;
    }

    public static ContextMenuManager ForCurrentSystem(bool isAdministrator) =>
        new(ContextMenuRoots.ForCurrentSystem(), isAdministrator);

    public static string DescribeTarget(string target) => target.ToLowerInvariant() switch
    {
        "*" => "arquivos",
        "allfilesystemobjects" => "arquivos e pastas",
        "directory" or "folder" => "pastas",
        @"directory\background" => "fundo da pasta",
        "drive" => "unidades",
        "desktopbackground" => "área de trabalho",
        _ => target,
    };

    /// <summary>Entradas agrupadas (uma linha por extensão ou comando, com todos os alvos onde aparece).</summary>
    public IReadOnlyList<ContextMenuItem> List() => Group(Enumerate());

    public static IReadOnlyList<ContextMenuItem> Group(IEnumerable<ContextMenuEntry> entries) => entries
        .GroupBy(e => e.Kind == ContextMenuEntryKind.Handler && e.Clsid is not null
            ? "H|" + e.Clsid.ToLowerInvariant()
            : $"{e.Kind}|{e.KeyName.ToLowerInvariant()}|{(e.BinaryPath ?? e.Command ?? string.Empty).ToLowerInvariant()}")
        .Select(g => new ContextMenuItem { Entries = g.ToList() })
        .OrderBy(i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    public IReadOnlyList<ContextMenuEntry> Enumerate()
    {
        var blocked = ReadBlocked();
        var found = new Dictionary<string, ContextMenuEntry>(StringComparer.OrdinalIgnoreCase);

        // HKCU primeiro: se o mesmo item existe nas duas colmeias, o de HKCU é o que vale.
        foreach (var hive in new[] { ContextMenuHive.User, ContextMenuHive.Machine })
        {
            using var classes = (hive == ContextMenuHive.User ? _roots.UserClasses : _roots.MachineClasses).Open();
            if (classes is null)
            {
                continue;
            }

            foreach (string target in Targets)
            {
                using var targetKey = classes.OpenSubKey(target);
                if (targetKey is null)
                {
                    continue;
                }

                using (var shell = targetKey.OpenSubKey("shell"))
                {
                    foreach (string name in shell?.GetSubKeyNames() ?? [])
                    {
                        using var verb = shell!.OpenSubKey(name);
                        if (verb is not null)
                        {
                            Add(found, ReadVerb(hive, target, name, verb));
                        }
                    }
                }

                using (var handlers = targetKey.OpenSubKey(@"shellex\ContextMenuHandlers"))
                {
                    foreach (string name in handlers?.GetSubKeyNames() ?? [])
                    {
                        using var handler = handlers!.OpenSubKey(name);
                        if (handler is not null && ReadHandler(hive, target, name, handler, blocked) is { } entry)
                        {
                            Add(found, entry);
                        }
                    }
                }
            }
        }

        return found.Values.ToList();
    }

    private static void Add(Dictionary<string, ContextMenuEntry> found, ContextMenuEntry entry) =>
        found.TryAdd($"{entry.Kind}|{entry.Target}|{entry.KeyName}", entry);

    // ---------- leitura ----------

    private ContextMenuEntry ReadVerb(ContextMenuHive hive, string target, string name, RegistryKey verb)
    {
        string? command = null;
        string? clsid = verb.GetValue("ExplorerCommandHandler") as string;
        using (var commandKey = verb.OpenSubKey("command"))
        {
            command = commandKey?.GetValue(null) as string;
            clsid ??= commandKey?.GetValue("DelegateExecute") as string;
        }

        string? binary = null;
        if (!string.IsNullOrWhiteSpace(command))
        {
            binary = ResolveCommandBinary(command);
        }
        else if (IsGuid(clsid))
        {
            binary = ResolveInprocServer(clsid!);
        }

        string? company = binary is null ? null : _companyLookup(binary);
        var origin = SystemVerbs.Contains(name)
            ? PublisherOrigin.Microsoft
            : PublisherClassifier.Classify(company, binary);

        string? rawName = verb.GetValue("MUIVerb") as string;
        if (string.IsNullOrWhiteSpace(rawName))
        {
            rawName = verb.GetValue(null) as string;
        }

        string display = PublisherClassifier.CleanMenuText(PublisherClassifier.ResolveIndirectString(rawName) ?? string.Empty);
        if (display.Length == 0)
        {
            display = name;
        }

        return new ContextMenuEntry
        {
            Kind = ContextMenuEntryKind.Verb,
            Hive = hive,
            Target = target,
            KeyName = name,
            DisplayName = display,
            Command = command,
            Clsid = IsGuid(clsid) ? clsid : null,
            BinaryPath = binary,
            Company = company,
            Origin = origin,
            IsEnabled = verb.GetValue("LegacyDisable") is null,
        };
    }

    private ContextMenuEntry? ReadHandler(ContextMenuHive hive, string target, string name, RegistryKey handler,
        HashSet<string> blocked)
    {
        string? clsid = handler.GetValue(null) as string;
        if (!IsGuid(clsid))
        {
            clsid = IsGuid(name.Trim()) ? name.Trim() : null;
        }

        if (clsid is null)
        {
            return null;
        }

        string? binary = ResolveInprocServer(clsid);
        string? company = binary is null ? null : _companyLookup(binary);
        string? friendly = ReadClsidName(clsid);
        string display = string.IsNullOrWhiteSpace(friendly) || IsGuid(friendly) ? name.Trim() : friendly.Trim();

        return new ContextMenuEntry
        {
            Kind = ContextMenuEntryKind.Handler,
            Hive = hive,
            Target = target,
            KeyName = name,
            DisplayName = display,
            Clsid = clsid,
            BinaryPath = binary,
            Company = company,
            Origin = PublisherClassifier.Classify(company, binary),
            IsEnabled = !blocked.Contains(clsid),
        };
    }

    private string? ResolveCommandBinary(string command)
    {
        var parsed = CommandLineParser.Parse(command);
        string? exe = parsed.ExecutablePath;
        if (exe is null)
        {
            return null;
        }

        if (Wrappers.Contains(Path.GetFileName(exe)))
        {
            // Ex.: cmd /c "C:\Tools\x.bat" ou rundll32 C:\Tools\x.dll,Entry: o dono é o arquivo referenciado.
            var referenced = FileReference().Matches(parsed.Arguments)
                .Select(m => m.Value)
                .FirstOrDefault(p => File.Exists(p) && !PublisherClassifier.IsUnderWindowsDirectory(p));
            if (referenced is not null)
            {
                return referenced;
            }
        }

        return exe;
    }

    [GeneratedRegex(@"[A-Za-z]:\\[^""|<>*?,]+?\.(?:exe|dll|bat|cmd|ps1|vbs|lnk)", RegexOptions.IgnoreCase)]
    private static partial Regex FileReference();

    private string? ReadClsidName(string clsid) => ReadFromClsid(clsid, null, null);

    private string? ResolveInprocServer(string clsid)
    {
        string? raw = ReadFromClsid(clsid, "InprocServer32", null) ?? ReadFromClsid(clsid, "LocalServer32", null);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return CommandLineParser.Parse(raw).ExecutablePath;
    }

    /// <summary>Lê o valor padrão de CLSID\{x}[\sub] (HKCU, depois HKLM, depois a visão 32 bits de HKLM).</summary>
    private string? ReadFromClsid(string clsid, string? subKey, string? valueName)
    {
        string path = subKey is null ? $@"CLSID\{clsid}" : $@"CLSID\{clsid}\{subKey}";
        foreach (var location in new[] { _roots.UserClasses, _roots.MachineClasses })
        {
            using var classes = location.Open();
            using var key = classes?.OpenSubKey(path);
            if (key?.GetValue(valueName) is string value && !string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        using var machine = _roots.MachineClasses.Open();
        using var wow = machine?.OpenSubKey($@"Wow6432Node\{path}");
        return wow?.GetValue(valueName) as string;
    }

    private static bool IsGuid(string? text) =>
        text is not null && Guid.TryParse(text.Trim(), out _) && text.Trim().StartsWith('{');

    private HashSet<string> ReadBlocked()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var location in new[] { _roots.UserShellExtensions, _roots.MachineShellExtensions })
        {
            using var shellExtensions = location.Open();
            using var blocked = shellExtensions?.OpenSubKey("Blocked");
            foreach (string value in blocked?.GetValueNames() ?? [])
            {
                set.Add(value.Trim());
            }
        }

        return set;
    }

    // ---------- alteração ----------

    public ContextMenuChange SetEnabled(ContextMenuItem item, bool enabled)
    {
        var result = ContextMenuChange.NothingToDo;
        var handledClsids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in item.Entries)
        {
            if (entry.Kind == ContextMenuEntryKind.Handler && entry.Clsid is { } clsid && !handledClsids.Add(clsid))
            {
                continue; // o bloqueio é por CLSID: uma gravação vale para todos os alvos
            }

            var one = SetEnabled(entry, enabled);
            if (one is ContextMenuChange.Protected or ContextMenuChange.RequiresAdmin or ContextMenuChange.NotFound)
            {
                return one;
            }

            if (one == ContextMenuChange.Changed)
            {
                result = ContextMenuChange.Changed;
            }
        }

        return result;
    }

    public ContextMenuChange SetEnabled(ContextMenuEntry entry, bool enabled)
    {
        if (entry.Origin == PublisherOrigin.Microsoft)
        {
            return ContextMenuChange.Protected;
        }

        try
        {
            return entry.Kind == ContextMenuEntryKind.Verb
                ? SetVerbEnabled(entry, enabled)
                : SetHandlerEnabled(entry, enabled);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            return ContextMenuChange.RequiresAdmin;
        }
    }

    private ContextMenuChange SetVerbEnabled(ContextMenuEntry entry, bool enabled)
    {
        if (entry.Hive == ContextMenuHive.Machine && !_isAdministrator)
        {
            return ContextMenuChange.RequiresAdmin;
        }

        var root = entry.Hive == ContextMenuHive.User ? _roots.UserClasses : _roots.MachineClasses;
        using var key = new RegistryLocation(root.Base, $@"{root.Path}\{entry.KeyPath}").Open(writable: true);
        if (key is null)
        {
            return ContextMenuChange.NotFound;
        }

        bool currentlyEnabled = key.GetValue("LegacyDisable") is null;
        if (currentlyEnabled == enabled)
        {
            return ContextMenuChange.NothingToDo;
        }

        if (enabled)
        {
            key.DeleteValue("LegacyDisable", throwOnMissingValue: false);
        }
        else
        {
            key.SetValue("LegacyDisable", string.Empty, RegistryValueKind.String);
        }

        return ContextMenuChange.Changed;
    }

    private ContextMenuChange SetHandlerEnabled(ContextMenuEntry entry, bool enabled)
    {
        if (entry.Clsid is not { } clsid)
        {
            return ContextMenuChange.NotFound;
        }

        if (!enabled)
        {
            using var shellExtensions = _roots.UserShellExtensions.Create();
            using var blocked = shellExtensions.CreateSubKey("Blocked", writable: true);
            if (blocked.GetValue(clsid) is not null)
            {
                return ContextMenuChange.NothingToDo;
            }

            blocked.SetValue(clsid, "Bloqueado pelo Headroom: " + entry.DisplayName, RegistryValueKind.String);
            return ContextMenuChange.Changed;
        }

        bool changed = RemoveBlocked(_roots.UserShellExtensions, clsid);
        using (var machine = _roots.MachineShellExtensions.Open())
        using (var machineBlocked = machine?.OpenSubKey("Blocked"))
        {
            if (machineBlocked?.GetValue(clsid) is not null)
            {
                if (!_isAdministrator)
                {
                    return ContextMenuChange.RequiresAdmin; // bloqueado para todos os usuários por outro programa/ferramenta
                }

                changed |= RemoveBlocked(_roots.MachineShellExtensions, clsid);
            }
        }

        return changed ? ContextMenuChange.Changed : ContextMenuChange.NothingToDo;
    }

    private static bool RemoveBlocked(RegistryLocation shellExtensions, string clsid)
    {
        using var key = shellExtensions.Open(writable: true);
        using var blocked = key?.OpenSubKey("Blocked", writable: true);
        if (blocked?.GetValue(clsid) is null)
        {
            return false;
        }

        blocked.DeleteValue(clsid, throwOnMissingValue: false);
        return true;
    }
}
