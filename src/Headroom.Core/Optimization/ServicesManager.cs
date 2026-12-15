using System.ComponentModel;

namespace Headroom.Core.Optimization;

/// <summary>
/// Lista serviços do Windows e permite mudar o tipo de inicialização / iniciar / parar os de terceiros.
/// Regras de segurança (valem aqui no Core, não só na tela):
///  • só serviços de terceiros: Microsoft/Windows e não identificados são recusados;
///  • serviços críticos (lista fixa de nomes, ou marcados como LaunchProtected) são recusados;
///  • desativar ou parar um serviço de que outros serviços em execução dependem: recusa se algum dependente é do
///    Windows; se são só de terceiros, devolve NeedsConfirmation com a lista e exige confirmação explícita;
///  • antes da primeira alteração de um serviço, o tipo original é salvo no <see cref="ServiceUndoStore"/>.
/// </summary>
public sealed class ServicesManager
{
    // Mesmo sendo da Microsoft (já protegidos pela classificação), ficam nomeados aqui como cinto e suspensório.
    private static readonly HashSet<string> CriticalNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "RpcSs", "RpcEptMapper", "DcomLaunch", "LSM", "SamSs", "EventLog", "PlugPlay", "Power", "ProfSvc", "Winmgmt",
        "BrokerInfrastructure", "gpsvc", "Schedule", "CryptSvc", "TrustedInstaller", "WinDefend", "mpssvc", "BFE",
        "Dhcp", "Dnscache", "nsi", "Themes", "UserManager", "wscsvc", "lanmanserver", "lanmanworkstation", "Audiosrv",
        "AudioEndpointBuilder", "SystemEventsBroker", "TimeBrokerSvc", "StateRepository", "CoreMessagingRegistrar",
        "KeyIso", "LanmanWorkstation", "Netlogon", "SENS", "ShellHWDetection", "Wcmsvc", "WpnService", "WlanSvc",
    };

    // Segurança de terceiros: pode ser alterado, mas a tela pede um aviso extra.
    private static readonly string[] SecurityVendors =
    [
        "Kaspersky", "Avast", "AVG", "Bitdefender", "ESET", "Norton", "Symantec", "McAfee", "Malwarebytes", "Sophos",
        "Trend Micro", "F-Secure", "Panda", "Avira", "Webroot", "CrowdStrike", "SentinelOne", "Cylance", "Comodo",
    ];

    private readonly IServiceBackend _backend;
    private readonly ServiceUndoStore _store;
    private readonly bool _isAdministrator;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, string?> _companyLookup;

    public ServicesManager(IServiceBackend backend, ServiceUndoStore store, bool isAdministrator,
        Func<string, bool>? fileExists = null, Func<string, string?>? companyLookup = null)
    {
        _backend = backend;
        _store = store;
        _isAdministrator = isAdministrator;
        _fileExists = fileExists ?? File.Exists;
        _companyLookup = companyLookup ?? PublisherClassifier.GetCompany;
    }

    public static ServicesManager ForCurrentSystem(bool isAdministrator) =>
        new(new WindowsServiceBackend(), new ServiceUndoStore(), isAdministrator);

    public IReadOnlyList<ServiceEntry> List()
    {
        var raws = _backend.Enumerate();
        var originals = _store.GetAll();
        var entries = new List<ServiceEntry>(raws.Count);
        var classify = new Func<RawServiceInfo, ServiceEntry>(Classify);
        entries.AddRange(raws.AsParallel().Select(classify));

        var byName = entries.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);

        // Dependentes (quem depende de mim) que estão rodando.
        var dependents = new Dictionary<string, List<ServiceEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            foreach (string dependency in entry.Raw.DependsOn)
            {
                if (entry.State is not ServiceRunState.Stopped and not ServiceRunState.Unknown)
                {
                    if (!dependents.TryGetValue(dependency, out var list))
                    {
                        dependents[dependency] = list = [];
                    }

                    list.Add(entry);
                }
            }
        }

        foreach (var entry in entries)
        {
            if (dependents.TryGetValue(entry.Name, out var list))
            {
                entry.RunningDependents = list.OrderBy(d => d.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
            }

            if (originals.TryGetValue(entry.Name, out var original))
            {
                entry.OriginalStartType = original;
            }
        }

        return entries.OrderBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private ServiceEntry Classify(RawServiceInfo raw)
    {
        var parsed = CommandLineParser.Parse(raw.ImagePath, _fileExists);
        string? exe = parsed.ExecutablePath;
        string? group = null;
        string? binary = exe;

        if (exe is not null && Path.GetFileName(exe).Equals("svchost.exe", StringComparison.OrdinalIgnoreCase))
        {
            group = CommandLineParser.GetSvchostGroup(parsed.Arguments);
            string? dll = CommandLineParser.Parse(raw.ServiceDll, _fileExists).ExecutablePath;
            binary = dll ?? exe;
        }

        string? company = binary is null ? null : _companyLookup(binary);
        var origin = PublisherClassifier.Classify(company, binary, _fileExists);

        return new ServiceEntry
        {
            Raw = raw,
            ExecutablePath = exe,
            SvchostGroup = group,
            BinaryPath = binary,
            Company = company,
            Origin = origin,
            IsCritical = CriticalNames.Contains(raw.Name) || raw.LaunchProtected,
            IsSecuritySoftware = company is not null
                && SecurityVendors.Any(v => company.Contains(v, StringComparison.OrdinalIgnoreCase)),
        };
    }

    public ServiceChangeResult SetStartType(string name, ServiceStartType startType, bool dependentsConfirmed = false)
    {
        var entry = Find(name);
        if (entry is null)
        {
            return new ServiceChangeResult(ServiceChangeOutcome.NotFound, "Serviço não encontrado.");
        }

        var check = CheckCanChange(entry);
        if (check is not null)
        {
            return check;
        }

        if (entry.StartType == startType)
        {
            return new ServiceChangeResult(ServiceChangeOutcome.NothingToDo);
        }

        if (startType == ServiceStartType.Disabled && CheckDependents(entry, dependentsConfirmed) is { } blocked)
        {
            return blocked;
        }

        return Apply(entry, () =>
        {
            _store.SaveIfAbsent(entry.Name, entry.StartType);
            _backend.SetStartType(entry.Name, startType);
        });
    }

    public ServiceChangeResult Start(string name)
    {
        var entry = Find(name);
        if (entry is null)
        {
            return new ServiceChangeResult(ServiceChangeOutcome.NotFound, "Serviço não encontrado.");
        }

        var check = CheckCanChange(entry);
        if (check is not null)
        {
            return check;
        }

        if (entry.StartType == ServiceStartType.Disabled)
        {
            return new ServiceChangeResult(ServiceChangeOutcome.Failed,
                "O serviço está desativado. Mude o início para Manual ou Automático antes de iniciá-lo.");
        }

        return Apply(entry, () => _backend.Start(entry.Name));
    }

    public ServiceChangeResult Stop(string name, bool dependentsConfirmed = false)
    {
        var entry = Find(name);
        if (entry is null)
        {
            return new ServiceChangeResult(ServiceChangeOutcome.NotFound, "Serviço não encontrado.");
        }

        var check = CheckCanChange(entry);
        if (check is not null)
        {
            return check;
        }

        if (CheckDependents(entry, dependentsConfirmed) is { } blocked)
        {
            return blocked;
        }

        return Apply(entry, () => _backend.Stop(entry.Name));
    }

    /// <summary>Volta ao tipo de inicialização de antes da primeira alteração feita pelo Headroom.</summary>
    public ServiceChangeResult RestoreOriginal(string name)
    {
        var entry = Find(name);
        if (entry is null)
        {
            return new ServiceChangeResult(ServiceChangeOutcome.NotFound, "Serviço não encontrado.");
        }

        if (_store.GetOriginal(name) is not { } original)
        {
            return new ServiceChangeResult(ServiceChangeOutcome.NoOriginalSaved, "Não há valor original salvo para este serviço.");
        }

        var check = CheckCanChange(entry);
        if (check is not null)
        {
            return check;
        }

        var result = entry.StartType == original
            ? new ServiceChangeResult(ServiceChangeOutcome.NothingToDo)
            : Apply(entry, () => _backend.SetStartType(entry.Name, original));

        if (result.Succeeded)
        {
            _store.Remove(name);
        }

        return result;
    }

    private ServiceEntry? Find(string name) =>
        List().FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private ServiceChangeResult? CheckCanChange(ServiceEntry entry)
    {
        if (entry.IsCritical)
        {
            return new ServiceChangeResult(ServiceChangeOutcome.Protected,
                "Este é um serviço essencial do sistema e não pode ser alterado.");
        }

        if (entry.Origin != PublisherOrigin.ThirdParty)
        {
            return new ServiceChangeResult(ServiceChangeOutcome.Protected, entry.Origin == PublisherOrigin.Microsoft
                ? "Serviços do Windows/Microsoft não podem ser alterados pelo Headroom."
                : "Não foi possível identificar o dono deste serviço; por segurança ele não pode ser alterado.");
        }

        if (!_isAdministrator)
        {
            return new ServiceChangeResult(ServiceChangeOutcome.RequiresAdmin,
                "Alterar serviços exige executar o Headroom como administrador.");
        }

        return null;
    }

    private static ServiceChangeResult? CheckDependents(ServiceEntry entry, bool confirmed)
    {
        var dependents = entry.RunningDependents;
        if (dependents.Count == 0)
        {
            return null;
        }

        if (dependents.Any(d => d.Origin != PublisherOrigin.ThirdParty || d.IsCritical))
        {
            return new ServiceChangeResult(ServiceChangeOutcome.Protected,
                "Serviços do Windows em execução dependem deste: " +
                string.Join(", ", dependents.Select(d => d.DisplayName)) + ".", dependents);
        }

        return confirmed
            ? null
            : new ServiceChangeResult(ServiceChangeOutcome.NeedsConfirmation,
                "Outros serviços em execução dependem deste: " +
                string.Join(", ", dependents.Select(d => d.DisplayName)) + ".", dependents);
    }

    private static ServiceChangeResult Apply(ServiceEntry entry, Action action)
    {
        try
        {
            action();
            return new ServiceChangeResult(ServiceChangeOutcome.Changed);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
        {
            return new ServiceChangeResult(ServiceChangeOutcome.RequiresAdmin,
                "Acesso negado. Execute o Headroom como administrador.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            return new ServiceChangeResult(ServiceChangeOutcome.Failed, $"Não foi possível alterar \"{entry.DisplayName}\": {ex.Message}");
        }
    }
}
