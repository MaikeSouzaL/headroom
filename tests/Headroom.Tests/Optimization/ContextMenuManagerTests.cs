using Headroom.Core.Optimization;
using Microsoft.Win32;

namespace Headroom.Tests.Optimization;

/// <summary>
/// Todos os testes escrevem só em HKCU\Software\HeadroomTests\&lt;guid&gt; (criada e apagada aqui):
/// as "classes" de usuário e de computador são simuladas por subchaves dessa área. Nada do registro real é tocado.
/// </summary>
public sealed class ContextMenuManagerTests : IDisposable
{
    private readonly string _root = $@"Software\HeadroomTests\{Guid.NewGuid():N}";
    private readonly Dictionary<string, string?> _companies = new(StringComparer.OrdinalIgnoreCase);

    private ContextMenuRoots Roots => new(
        new RegistryLocation(Registry.CurrentUser, _root + @"\UserClasses"),
        new RegistryLocation(Registry.CurrentUser, _root + @"\MachineClasses"),
        new RegistryLocation(Registry.CurrentUser, _root + @"\UserShell"),
        new RegistryLocation(Registry.CurrentUser, _root + @"\MachineShell"));

    private ContextMenuManager Manager(bool admin = false) =>
        new(Roots, admin, path => _companies.TryGetValue(path, out var c) ? c : null);

    public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(@"Software\HeadroomTests\" + _root.Split('\\')[^1], throwOnMissingSubKey: false);

    private static RegistryKey Key(string path)
    {
        return Registry.CurrentUser.CreateSubKey(path, writable: true);
    }

    private void Set(string relative, string? name, object value)
    {
        using var key = Key(_root + "\\" + relative);
        key.SetValue(name, value);
    }

    private void AddVerb(string area, string target, string verb, string command, string? muiVerb = null)
    {
        Set($@"{area}\{target}\shell\{verb}\command", null, command);
        if (muiVerb is not null)
        {
            Set($@"{area}\{target}\shell\{verb}", "MUIVerb", muiVerb);
        }
    }

    private void AddHandler(string area, string target, string name, string clsid, string friendly, string dll)
    {
        Set($@"{area}\{target}\shellex\ContextMenuHandlers\{name}", null, clsid);
        Set($@"{area}\CLSID\{clsid}", null, friendly);
        Set($@"{area}\CLSID\{clsid}\InprocServer32", null, dll);
    }

    [Fact]
    public void Enumerate_reads_verbs_handlers_names_and_company()
    {
        _companies[@"C:\Acme\tool.exe"] = "Acme Corp";
        _companies[@"C:\Acme\ext.dll"] = "Acme Corp";
        AddVerb("UserClasses", "Directory", "acme_tool", "\"C:\\Acme\\tool.exe\" \"%1\"", "Abrir com &Acme");
        AddHandler("UserClasses", "*", "AcmeExt", "{11111111-2222-3333-4444-555555555555}", "Acme Shell Extension", @"C:\Acme\ext.dll");

        var entries = Manager().Enumerate();

        var verb = Assert.Single(entries, e => e.Kind == ContextMenuEntryKind.Verb);
        Assert.Equal("Abrir com Acme", verb.DisplayName);
        Assert.Equal(@"C:\Acme\tool.exe", verb.BinaryPath);
        Assert.Equal("Acme Corp", verb.Company);
        Assert.Equal(PublisherOrigin.ThirdParty, verb.Origin);
        Assert.True(verb.IsEnabled);
        Assert.Equal(ContextMenuHive.User, verb.Hive);
        Assert.Equal("pastas", verb.TargetText);

        var handler = Assert.Single(entries, e => e.Kind == ContextMenuEntryKind.Handler);
        Assert.Equal("Acme Shell Extension", handler.DisplayName);
        Assert.Equal(@"C:\Acme\ext.dll", handler.BinaryPath);
        Assert.Equal("{11111111-2222-3333-4444-555555555555}", handler.Clsid);
        Assert.True(handler.IsEnabled);
    }

    [Fact]
    public void Verb_disable_and_enable_roundtrip_uses_LegacyDisable()
    {
        _companies[@"C:\Acme\tool.exe"] = "Acme Corp";
        AddVerb("UserClasses", "Directory", "acme_tool", "\"C:\\Acme\\tool.exe\" \"%1\"");
        var manager = Manager();
        var item = manager.List().Single();

        Assert.Equal(ContextMenuChange.Changed, manager.SetEnabled(item, false));
        Assert.False(manager.List().Single().IsEnabled);
        using (var key = Registry.CurrentUser.OpenSubKey(_root + @"\UserClasses\Directory\shell\acme_tool"))
        {
            Assert.NotNull(key!.GetValue("LegacyDisable"));
            Assert.NotNull(key.OpenSubKey("command")); // o comando segue intacto
        }

        Assert.Equal(ContextMenuChange.NothingToDo, manager.SetEnabled(manager.List().Single(), false));
        Assert.Equal(ContextMenuChange.Changed, manager.SetEnabled(manager.List().Single(), true));
        Assert.True(manager.List().Single().IsEnabled);
    }

    [Fact]
    public void Machine_verb_requires_admin()
    {
        _companies[@"C:\Acme\tool.exe"] = "Acme Corp";
        AddVerb("MachineClasses", "Directory", "acme_tool", "\"C:\\Acme\\tool.exe\" \"%1\"");

        var item = Manager(admin: false).List().Single();
        Assert.True(item.RequiresAdmin);
        Assert.Equal(ContextMenuChange.RequiresAdmin, Manager(admin: false).SetEnabled(item, false));
        Assert.True(Manager().List().Single().IsEnabled);

        Assert.Equal(ContextMenuChange.Changed, Manager(admin: true).SetEnabled(item, false));
        Assert.False(Manager().List().Single().IsEnabled);
    }

    [Fact]
    public void Handler_disable_writes_to_user_Blocked_and_enable_removes_it()
    {
        const string clsid = "{AAAAAAAA-0000-0000-0000-000000000001}";
        _companies[@"C:\Acme\ext.dll"] = "Acme Corp";
        AddHandler("MachineClasses", "Directory", "AcmeExt", clsid, "Acme Ext", @"C:\Acme\ext.dll");
        var manager = Manager(); // sem administrador: handlers bloqueiam por usuário

        Assert.Equal(ContextMenuChange.Changed, manager.SetEnabled(manager.List().Single(), false));
        using (var blocked = Registry.CurrentUser.OpenSubKey(_root + @"\UserShell\Blocked"))
        {
            Assert.NotNull(blocked!.GetValue(clsid));
        }

        Assert.False(manager.List().Single().IsEnabled);
        Assert.Equal(ContextMenuChange.Changed, manager.SetEnabled(manager.List().Single(), true));
        Assert.True(manager.List().Single().IsEnabled);
    }

    [Fact]
    public void Handler_blocked_in_machine_needs_admin_to_enable()
    {
        const string clsid = "{AAAAAAAA-0000-0000-0000-000000000002}";
        _companies[@"C:\Acme\ext.dll"] = "Acme Corp";
        AddHandler("UserClasses", "*", "AcmeExt", clsid, "Acme Ext", @"C:\Acme\ext.dll");
        using (var blocked = Key(_root + @"\MachineShell\Blocked"))
        {
            blocked.SetValue(clsid, "x");
        }

        Assert.False(Manager().List().Single().IsEnabled);
        Assert.Equal(ContextMenuChange.RequiresAdmin, Manager(admin: false).SetEnabled(Manager().List().Single(), true));
        Assert.Equal(ContextMenuChange.Changed, Manager(admin: true).SetEnabled(Manager().List().Single(), true));
        Assert.True(Manager().List().Single().IsEnabled);
    }

    [Fact]
    public void Microsoft_and_system_verbs_are_protected_and_untouched()
    {
        _companies[@"C:\Windows\System32\thing.dll"] = "Microsoft Corporation";
        AddHandler("MachineClasses", "*", "Sendto", "{AAAAAAAA-0000-0000-0000-000000000003}", "Enviar para", @"C:\Windows\System32\thing.dll");
        AddVerb("MachineClasses", "Directory", "open", "\"C:\\Acme\\x.exe\" \"%1\"");
        var manager = Manager(admin: true);

        var items = manager.List();
        Assert.All(items, i => Assert.Equal(PublisherOrigin.Microsoft, i.Origin));
        Assert.All(items, i => Assert.Equal(ContextMenuChange.Protected, manager.SetEnabled(i, false)));
        Assert.True(Manager().List().All(i => i.IsEnabled));
        Assert.False(Registry.CurrentUser.OpenSubKey(_root + @"\UserShell") is not null);
    }

    [Fact]
    public void Same_handler_in_several_targets_is_one_item_with_all_locations()
    {
        const string clsid = "{AAAAAAAA-0000-0000-0000-000000000004}";
        _companies[@"C:\Acme\ext.dll"] = "Acme Corp";
        AddHandler("UserClasses", "*", "AcmeExt", clsid, "Acme Ext", @"C:\Acme\ext.dll");
        AddHandler("UserClasses", "Directory", "AcmeExt", clsid, "Acme Ext", @"C:\Acme\ext.dll");
        AddHandler("UserClasses", "Drive", "AcmeExt", clsid, "Acme Ext", @"C:\Acme\ext.dll");

        var item = Assert.Single(Manager().List());
        Assert.Equal(3, item.Entries.Count);
        Assert.Equal("arquivos, pastas, unidades", item.LocationsText);
    }

    [Fact]
    public void User_hive_wins_over_machine_for_the_same_verb()
    {
        _companies[@"C:\Acme\a.exe"] = "Acme Corp";
        AddVerb("MachineClasses", "Directory", "acme", "\"C:\\Acme\\a.exe\"");
        AddVerb("UserClasses", "Directory", "acme", "\"C:\\Acme\\a.exe\"");

        var entry = Assert.Single(Manager().Enumerate());
        Assert.Equal(ContextMenuHive.User, entry.Hive);
    }

    [Fact]
    public void Wrapper_commands_are_attributed_to_the_referenced_file()
    {
        string temp = Path.Combine(Path.GetTempPath(), "HeadroomTests-" + Guid.NewGuid().ToString("N") + ".bat");
        File.WriteAllText(temp, "@echo off");
        try
        {
            _companies[temp] = "Acme Corp";
            AddVerb("UserClasses", "Directory", "acme_cmd", $"cmd.exe /c \"{temp}\" \"%1\"");

            var entry = Assert.Single(Manager().Enumerate());
            Assert.Equal(temp, entry.BinaryPath);
            Assert.Equal(PublisherOrigin.ThirdParty, entry.Origin);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    [Fact]
    public void Real_system_can_be_read_without_changes()
    {
        // Somente leitura do registro real (HKCU/HKLM Classes): garante que a leitura não quebra nesta máquina.
        var items = ContextMenuManager.ForCurrentSystem(isAdministrator: false).List();
        Assert.NotEmpty(items);
        Assert.All(items, i => Assert.False(string.IsNullOrWhiteSpace(i.DisplayName)));
    }
}
