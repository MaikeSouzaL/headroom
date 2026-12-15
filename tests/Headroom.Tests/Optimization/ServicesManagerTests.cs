using Headroom.Core.Optimization;
using Headroom.Tests.TestHelpers;

namespace Headroom.Tests.Optimization;

/// <summary>Usa um backend falso: nenhum serviço real é lido para alterar nem alterado.</summary>
public sealed class ServicesManagerTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeBackend _backend = new();

    public void Dispose() => _temp.Dispose();

    private sealed class FakeBackend : IServiceBackend
    {
        public List<RawServiceInfo> Services { get; } = [];
        public List<string> Calls { get; } = [];

        public IReadOnlyList<RawServiceInfo> Enumerate() => Services.ToList();

        public void SetStartType(string name, ServiceStartType startType)
        {
            Calls.Add($"set:{name}:{startType}");
            int i = Services.FindIndex(s => s.Name == name);
            var old = Services[i];
            Services[i] = Clone(old, startType, old.State);
        }

        public void Start(string name)
        {
            Calls.Add("start:" + name);
            int i = Services.FindIndex(s => s.Name == name);
            Services[i] = Clone(Services[i], Services[i].StartType, ServiceRunState.Running);
        }

        public void Stop(string name)
        {
            Calls.Add("stop:" + name);
            int i = Services.FindIndex(s => s.Name == name);
            Services[i] = Clone(Services[i], Services[i].StartType, ServiceRunState.Stopped);
        }

        private static RawServiceInfo Clone(RawServiceInfo s, ServiceStartType start, ServiceRunState state) => new()
        {
            Name = s.Name, DisplayName = s.DisplayName, Description = s.Description, State = state, StartType = start,
            ImagePath = s.ImagePath, ServiceDll = s.ServiceDll, Account = s.Account, LaunchProtected = s.LaunchProtected,
            DependsOn = s.DependsOn,
        };
    }

    private static RawServiceInfo Svc(string name, string image, ServiceStartType start = ServiceStartType.Automatic,
        ServiceRunState state = ServiceRunState.Running, string[]? dependsOn = null, string? dll = null, bool protectedLaunch = false) => new()
    {
        Name = name, DisplayName = name + " display", ImagePath = image, StartType = start, State = state,
        DependsOn = dependsOn ?? [], ServiceDll = dll, LaunchProtected = protectedLaunch,
    };

    private ServicesManager Manager(bool admin = true)
    {
        var companies = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Acme\acme.exe"] = "Acme Corp",
            [@"C:\Acme\sec.exe"] = "Kaspersky Lab",
            [@"C:\Windows\system32\svchost.exe"] = "Microsoft Corporation",
            [@"C:\Windows\system32\netsvc.dll"] = "Microsoft Corporation",
            [@"C:\Acme\hostedsvc.dll"] = "Acme Corp",
        };
        return new ServicesManager(_backend, new ServiceUndoStore(_temp.Combine("undo.json")), admin,
            _ => true, p => companies.TryGetValue(p, out var c) ? c : null);
    }

    [Fact]
    public void Classification_separates_third_party_microsoft_and_svchost_hosted()
    {
        _backend.Services.Add(Svc("Acme", "\"C:\\Acme\\acme.exe\" -svc"));
        _backend.Services.Add(Svc("Netsvc", @"C:\Windows\system32\svchost.exe -k netsvcs -p", dll: @"C:\Windows\system32\netsvc.dll"));
        _backend.Services.Add(Svc("Hosted", @"C:\Windows\system32\svchost.exe -k AcmeGroup", dll: @"C:\Acme\hostedsvc.dll"));
        _backend.Services.Add(Svc("Mystery", @"C:\Nowhere\x.exe"));

        var list = Manager().List().ToDictionary(e => e.Name);
        Assert.Equal(PublisherOrigin.ThirdParty, list["Acme"].Origin);
        Assert.Equal("Acme Corp", list["Acme"].Company);
        Assert.Equal(PublisherOrigin.Microsoft, list["Netsvc"].Origin);
        Assert.Equal("netsvcs", list["Netsvc"].SvchostGroup);
        Assert.Equal(PublisherOrigin.ThirdParty, list["Hosted"].Origin); // svchost, mas a DLL é de terceiros
        Assert.Equal(@"C:\Acme\hostedsvc.dll", list["Hosted"].BinaryPath);
        Assert.Equal(PublisherOrigin.ThirdParty, list["Mystery"].Origin); // _ => true: arquivo "existe", fora do Windows, sem empresa
    }

    [Fact]
    public void Microsoft_critical_and_unknown_services_are_refused()
    {
        _backend.Services.Add(Svc("Netsvc", @"C:\Windows\system32\svchost.exe -k netsvcs", dll: @"C:\Windows\system32\netsvc.dll"));
        _backend.Services.Add(Svc("Dhcp", "\"C:\\Acme\\acme.exe\"")); // nome crítico mesmo com "dono" de terceiros
        _backend.Services.Add(Svc("Prot", "\"C:\\Acme\\acme.exe\"", protectedLaunch: true));
        var manager = Manager();

        Assert.Equal(ServiceChangeOutcome.Protected, manager.SetStartType("Netsvc", ServiceStartType.Disabled).Outcome);
        Assert.Equal(ServiceChangeOutcome.Protected, manager.SetStartType("Dhcp", ServiceStartType.Disabled).Outcome);
        Assert.Equal(ServiceChangeOutcome.Protected, manager.SetStartType("Prot", ServiceStartType.Manual).Outcome);
        Assert.Equal(ServiceChangeOutcome.Protected, manager.Stop("Netsvc").Outcome);
        Assert.Empty(_backend.Calls);
    }

    [Fact]
    public void Requires_admin_and_calls_nothing_without_it()
    {
        _backend.Services.Add(Svc("Acme", "\"C:\\Acme\\acme.exe\""));
        var manager = Manager(admin: false);

        Assert.Equal(ServiceChangeOutcome.RequiresAdmin, manager.SetStartType("Acme", ServiceStartType.Disabled).Outcome);
        Assert.Equal(ServiceChangeOutcome.RequiresAdmin, manager.Stop("Acme").Outcome);
        Assert.Empty(_backend.Calls);
        Assert.False(File.Exists(_temp.Combine("undo.json")));
    }

    [Fact]
    public void First_change_saves_original_and_restore_returns_to_it()
    {
        _backend.Services.Add(Svc("Acme", "\"C:\\Acme\\acme.exe\"", ServiceStartType.AutomaticDelayed));
        var manager = Manager();

        Assert.Equal(ServiceChangeOutcome.Changed, manager.SetStartType("Acme", ServiceStartType.Manual).Outcome);
        Assert.Equal(ServiceChangeOutcome.Changed, manager.SetStartType("Acme", ServiceStartType.Disabled).Outcome);

        var entry = manager.List().Single();
        Assert.Equal(ServiceStartType.Disabled, entry.StartType);
        Assert.Equal(ServiceStartType.AutomaticDelayed, entry.OriginalStartType); // só o primeiro valor é guardado
        Assert.True(entry.HasOriginalToRestore);

        Assert.Equal(ServiceChangeOutcome.Changed, manager.RestoreOriginal("Acme").Outcome);
        Assert.Equal(ServiceStartType.AutomaticDelayed, manager.List().Single().StartType);
        Assert.Null(manager.List().Single().OriginalStartType);
        Assert.Equal(ServiceChangeOutcome.NoOriginalSaved, manager.RestoreOriginal("Acme").Outcome);
    }

    [Fact]
    public void Same_start_type_changes_nothing_and_saves_nothing()
    {
        _backend.Services.Add(Svc("Acme", "\"C:\\Acme\\acme.exe\"", ServiceStartType.Manual));
        var result = Manager().SetStartType("Acme", ServiceStartType.Manual);
        Assert.Equal(ServiceChangeOutcome.NothingToDo, result.Outcome);
        Assert.Empty(_backend.Calls);
        Assert.False(File.Exists(_temp.Combine("undo.json")));
    }

    [Fact]
    public void Running_third_party_dependents_need_confirmation()
    {
        _backend.Services.Add(Svc("Base", "\"C:\\Acme\\acme.exe\""));
        _backend.Services.Add(Svc("Child", "\"C:\\Acme\\acme.exe\"", dependsOn: ["Base"]));
        var manager = Manager();

        var first = manager.SetStartType("Base", ServiceStartType.Disabled);
        Assert.Equal(ServiceChangeOutcome.NeedsConfirmation, first.Outcome);
        Assert.Equal("Child", Assert.Single(first.Dependents!).Name);
        Assert.Equal(ServiceChangeOutcome.NeedsConfirmation, manager.Stop("Base").Outcome);
        Assert.Empty(_backend.Calls);

        Assert.Equal(ServiceChangeOutcome.Changed, manager.SetStartType("Base", ServiceStartType.Disabled, dependentsConfirmed: true).Outcome);
    }

    [Fact]
    public void Manual_start_type_does_not_need_dependent_confirmation()
    {
        _backend.Services.Add(Svc("Base", "\"C:\\Acme\\acme.exe\""));
        _backend.Services.Add(Svc("Child", "\"C:\\Acme\\acme.exe\"", dependsOn: ["Base"]));
        Assert.Equal(ServiceChangeOutcome.Changed, Manager().SetStartType("Base", ServiceStartType.Manual).Outcome);
    }

    [Fact]
    public void Stopped_dependents_do_not_block()
    {
        _backend.Services.Add(Svc("Base", "\"C:\\Acme\\acme.exe\""));
        _backend.Services.Add(Svc("Child", "\"C:\\Acme\\acme.exe\"", state: ServiceRunState.Stopped, dependsOn: ["Base"]));
        Assert.Equal(ServiceChangeOutcome.Changed, Manager().Stop("Base").Outcome);
    }

    [Fact]
    public void Running_windows_dependents_block_completely()
    {
        _backend.Services.Add(Svc("Base", "\"C:\\Acme\\acme.exe\""));
        _backend.Services.Add(Svc("WinChild", @"C:\Windows\system32\svchost.exe -k netsvcs", dll: @"C:\Windows\system32\netsvc.dll", dependsOn: ["Base"]));
        var manager = Manager();

        var result = manager.SetStartType("Base", ServiceStartType.Disabled, dependentsConfirmed: true);
        Assert.Equal(ServiceChangeOutcome.Protected, result.Outcome);
        Assert.Empty(_backend.Calls);
    }

    [Fact]
    public void Start_and_stop_work_and_disabled_services_cannot_start()
    {
        _backend.Services.Add(Svc("Acme", "\"C:\\Acme\\acme.exe\"", state: ServiceRunState.Stopped));
        var manager = Manager();

        Assert.Equal(ServiceChangeOutcome.Changed, manager.Start("Acme").Outcome);
        Assert.Equal(ServiceRunState.Running, manager.List().Single().State);
        Assert.Equal(ServiceChangeOutcome.Changed, manager.Stop("Acme").Outcome);
        Assert.Equal(ServiceChangeOutcome.Changed, manager.SetStartType("Acme", ServiceStartType.Disabled).Outcome);
        Assert.Equal(ServiceChangeOutcome.Failed, manager.Start("Acme").Outcome);
    }

    [Fact]
    public void Security_software_is_flagged()
    {
        _backend.Services.Add(Svc("Sec", "\"C:\\Acme\\sec.exe\""));
        Assert.True(Manager().List().Single().IsSecuritySoftware);
    }

    [Fact]
    public void Unknown_service_name_is_not_found()
    {
        Assert.Equal(ServiceChangeOutcome.NotFound, Manager().SetStartType("Nope", ServiceStartType.Manual).Outcome);
    }

    [Fact]
    public void Undo_store_persists_only_first_value_and_survives_new_instances()
    {
        string path = _temp.Combine("sub", "store.json");
        var store = new ServiceUndoStore(path);
        Assert.True(store.SaveIfAbsent("A", ServiceStartType.Automatic));
        Assert.False(store.SaveIfAbsent("A", ServiceStartType.Manual));

        var reloaded = new ServiceUndoStore(path);
        Assert.Equal(ServiceStartType.Automatic, reloaded.GetOriginal("a")); // sem diferenciar maiúsculas
        reloaded.Remove("A");
        Assert.Null(new ServiceUndoStore(path).GetOriginal("A"));
    }

    [Fact]
    public void Undo_store_ignores_corrupt_file()
    {
        string path = _temp.Combine("bad.json");
        File.WriteAllText(path, "{ nao e json");
        var store = new ServiceUndoStore(path);
        Assert.Null(store.GetOriginal("A"));
        Assert.True(store.SaveIfAbsent("A", ServiceStartType.Manual));
    }

    [Fact]
    public void Real_system_services_can_be_read_without_changes()
    {
        // Somente leitura: confere que o parser lê os serviços reais desta máquina e que o Windows é protegido.
        var list = new ServicesManager(new WindowsServiceBackend(), new ServiceUndoStore(_temp.Combine("real.json")), isAdministrator: true).List();
        Assert.True(list.Count > 20);
        var dhcp = list.FirstOrDefault(e => e.Name.Equals("Dhcp", StringComparison.OrdinalIgnoreCase));
        if (dhcp is not null)
        {
            Assert.True(dhcp.IsProtected);
        }

        Assert.Contains(list, e => e.Origin == PublisherOrigin.Microsoft);
    }
}
