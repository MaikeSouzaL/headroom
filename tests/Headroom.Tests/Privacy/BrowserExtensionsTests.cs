using Headroom.Core.Privacy;
using Headroom.Tests.TestHelpers;

namespace Headroom.Tests.Privacy;

public sealed class BrowserExtensionsTests : IDisposable
{
    private const string IdLocalized = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string IdPlain = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string IdDisabled = "cccccccccccccccccccccccccccccccc";
    private const string IdComponent = "dddddddddddddddddddddddddddddddd";
    private const string IdOrphan = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
    private const string IdProfile1 = "ffffffffffffffffffffffffffffffff";

    private static readonly DateTime Now = new(2026, 6, 1);
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string BuildChromium()
    {
        string userData = _temp.CreateDirectory("Chrome/User Data");
        File.WriteAllText(Path.Combine(userData, "Local State"),
            """{"profile":{"info_cache":{"Default":{"name":"Pessoal"},"Profile 1":{"name":"Trabalho"}}}}""");

        // Default: localizada (pt_BR vence en), simples, desativada, componente e órfã.
        string def = Path.Combine(userData, "Default");
        WriteManifest(def, IdLocalized, "1.0_0",
            """{"name":"__MSG_extName__","description":"__MSG_extDesc__","version":"1.0","default_locale":"en","permissions":["tabs","storage"],"host_permissions":["<all_urls>"]}""",
            new DateTime(2026, 5, 1));
        WriteLocale(def, IdLocalized, "1.0_0", "en", """{"extName":{"message":"Name EN"},"extDesc":{"message":"Desc EN"}}""");
        WriteLocale(def, IdLocalized, "1.0_0", "pt_BR", """{"EXTNAME":{"message":"Nome em português"}}""");
        WriteLocale(def, IdLocalized, "1.0_0", "pt_PT", """{"extName":{"message":"Nome PT"},"extDesc":{"message":"Descrição PT"}}""");

        WriteManifest(def, IdPlain, "2.3_0", """{"name":"Simples","version":"2.3","permissions":["storage"]}""", new DateTime(2024, 1, 1));
        _temp.CreateFile($"Chrome/User Data/Default/Extensions/{IdPlain}/2.3_0/big.bin", 5000);

        WriteManifest(def, IdDisabled, "1.0_0", """{"name":"Desligada","version":"1.0"}""", new DateTime(2026, 5, 20));
        WriteManifest(def, IdComponent, "1.0_0", """{"name":"Componente","version":"1.0"}""", new DateTime(2026, 5, 20));
        WriteManifest(def, IdOrphan, "1.0_0", """{"name":"Órfã","version":"1.0"}""", new DateTime(2026, 5, 20));

        File.WriteAllText(Path.Combine(def, "Secure Preferences"), $$"""
            {"extensions":{"settings":{
              "{{IdLocalized}}":{"location":1,"from_webstore":true,"path":"{{IdLocalized}}\\1.0_0","install_time":"13300000000000000"},
              "{{IdPlain}}":{"location":1,"state":1,"from_webstore":false},
              "{{IdDisabled}}":{"location":2,"state":0},
              "{{IdComponent}}":{"location":5}
            } } }
            """);

        // Profile 1: extensão desativada por motivo (disable_reasons) e tema.
        string p1 = Path.Combine(userData, "Profile 1");
        WriteManifest(p1, IdProfile1, "1.0_0",
            """{"name":"Em outro perfil","version":"1.0","permissions":["cookies","webRequest"],"content_scripts":[{"matches":["*://*/*"]}]}""", new DateTime(2026, 5, 1));
        File.WriteAllText(Path.Combine(p1, "Preferences"),
            "{\"extensions\":{\"settings\":{\"" + IdProfile1 + "\":{\"location\":1,\"disable_reasons\":1}}}}");
        return userData;
    }

    private static void WriteManifest(string profile, string id, string versionFolder, string json, DateTime written)
    {
        string dir = Path.Combine(profile, "Extensions", id, versionFolder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), json);
        Directory.SetLastWriteTime(dir, written);
    }

    private static void WriteLocale(string profile, string id, string versionFolder, string locale, string json)
    {
        string dir = Path.Combine(profile, "Extensions", id, versionFolder, "_locales", locale);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "messages.json"), json);
    }

    private IReadOnlyList<BrowserExtension> ScanChromium(string userData) =>
        BrowserExtensionScanner.Scan([new BrowserExtensionRoot("chrome", "Google Chrome", userData, BrowserFamily.Chromium)], Now);

    [Fact]
    public void Chromium_ListsProfilesWithDisplayNamesAndSkipsComponentsAndOrphans()
    {
        var all = ScanChromium(BuildChromium());

        Assert.Equal(4, all.Count);
        Assert.DoesNotContain(all, e => e.Id == IdComponent);
        Assert.DoesNotContain(all, e => e.Id == IdOrphan);
        Assert.Equal("Pessoal", all.First(e => e.Id == IdPlain).ProfileName);
        Assert.Equal("Default", all.First(e => e.Id == IdPlain).ProfileDirectory);
        Assert.Equal("Trabalho", all.First(e => e.Id == IdProfile1).ProfileName);
    }

    [Fact]
    public void Chromium_ResolvesMessagePlaceholdersPreferringBrazilianPortuguese()
    {
        var ext = ScanChromium(BuildChromium()).First(e => e.Id == IdLocalized);

        Assert.Equal("Nome em português", ext.Name);       // pt_BR, chave com caixa diferente
        Assert.Equal("Descrição PT", ext.Description);     // não existe em pt_BR: cai para pt_PT
        Assert.Equal("1.0", ext.Version);
        Assert.Equal("Loja de extensões", ext.Source);
        Assert.NotNull(ext.InstalledAt);
    }

    [Fact]
    public void Chromium_UnresolvablePlaceholderFallsBackToId()
    {
        string userData = _temp.CreateDirectory("Edge/User Data");
        string def = Path.Combine(userData, "Default");
        WriteManifest(def, IdPlain, "1_0", """{"name":"__MSG_missing__","version":"1"}""", Now);

        var ext = Assert.Single(ScanChromium(userData)); // sem preferências: lista mesmo assim
        Assert.Equal(IdPlain, ext.Name);
        Assert.Equal("Default", ext.ProfileName);
    }

    [Fact]
    public void Chromium_ReadsEnabledStateSizeAndStaleness()
    {
        var all = ScanChromium(BuildChromium());

        Assert.False(all.First(e => e.Id == IdDisabled).IsEnabled);   // state 0
        Assert.False(all.First(e => e.Id == IdProfile1).IsEnabled);   // disable_reasons em Preferences
        Assert.True(all.First(e => e.Id == IdLocalized).IsEnabled);

        var plain = all.First(e => e.Id == IdPlain);
        Assert.True(plain.SizeBytes >= 5000);
        Assert.True(plain.IsStale);                                    // 2024 < 12 meses antes de jun/2026
        Assert.False(all.First(e => e.Id == IdLocalized).IsStale);
        Assert.Equal("Instalada manualmente (arquivo)", plain.Source);
    }

    [Fact]
    public void Chromium_FlagsBroadPermissions()
    {
        var all = ScanChromium(BuildChromium());

        var localized = all.First(e => e.Id == IdLocalized);
        Assert.True(localized.HasBroadAccess);
        Assert.Contains(localized.BroadPermissions, p => p.Contains("todos os sites"));
        Assert.Contains(localized.BroadPermissions, p => p.Contains("abas"));

        var other = all.First(e => e.Id == IdProfile1); // content script em *://*/*, cookies, webRequest
        Assert.Contains(other.BroadPermissions, p => p.Contains("todos os sites"));
        Assert.Contains(other.BroadPermissions, p => p.Contains("cookies"));

        Assert.False(all.First(e => e.Id == IdPlain).HasBroadAccess);
    }

    [Fact]
    public void Chromium_MarksThemes()
    {
        string userData = _temp.CreateDirectory("Brave/User Data");
        WriteManifest(Path.Combine(userData, "Default"), IdPlain, "1_0", """{"name":"Tema","version":"1","theme":{"colors":{}}}""", Now);

        Assert.True(Assert.Single(ScanChromium(userData)).IsTheme);
    }

    [Fact]
    public void Chromium_ToleratesBrokenJsonAndBom()
    {
        string userData = _temp.CreateDirectory("Chromium/User Data");
        File.WriteAllText(Path.Combine(userData, "Local State"), "{ não é json");
        string def = Path.Combine(userData, "Default");
        WriteManifest(def, IdPlain, "1_0", "\uFEFF{\"name\":\"Com BOM\",\"version\":\"1\"}", Now);
        File.WriteAllText(Path.Combine(def, "Secure Preferences"), "{\"extensions\":");   // truncado
        WriteManifest(def, IdDisabled, "1_0", "{ quebrado", Now);

        var ext = Assert.Single(ScanChromium(userData));
        Assert.Equal("Com BOM", ext.Name);
        Assert.True(ext.IsEnabled);
    }

    [Fact]
    public void Chromium_ReadsFilesOpenedByTheBrowser()
    {
        string userData = BuildChromium();
        using var locked = new FileStream(Path.Combine(userData, "Default", "Secure Preferences"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        Assert.Equal(4, ScanChromium(userData).Count);
    }

    [Fact]
    public void Chromium_UnpackedExtensionUsesItsOwnFolder()
    {
        string userData = _temp.CreateDirectory("Chrome2/User Data");
        string dev = _temp.CreateDirectory("dev-ext");
        File.WriteAllText(Path.Combine(dev, "manifest.json"), """{"name":"Dev","version":"0.1"}""");
        string def = Path.Combine(userData, "Default");
        Directory.CreateDirectory(def);
        File.WriteAllText(Path.Combine(def, "Secure Preferences"),
            "{\"extensions\":{\"settings\":{\"" + IdPlain + "\":{\"location\":4,\"path\":" + System.Text.Json.JsonSerializer.Serialize(dev) + "}}}}");

        var ext = Assert.Single(ScanChromium(userData));
        Assert.Equal(dev, ext.Path);
        Assert.Equal("Descompactada (modo desenvolvedor)", ext.Source);
    }

    [Fact]
    public void Opera_TreatsBrowserFolderAsSingleProfile()
    {
        string opera = _temp.CreateDirectory("Opera Stable");
        WriteManifest(opera, IdPlain, "1_0", """{"name":"Opera ext","version":"1"}""", Now);
        File.WriteAllText(Path.Combine(opera, "Secure Preferences"), "{\"extensions\":{\"settings\":{\"" + IdPlain + "\":{\"location\":1}}}}");

        var ext = Assert.Single(BrowserExtensionScanner.Scan([new BrowserExtensionRoot("opera", "Opera", opera, BrowserFamily.ChromiumSingleProfile)], Now));
        Assert.Equal(".", ext.ProfileDirectory);
        Assert.Equal("Opera", ext.ProfileName);
    }

    [Fact]
    public void MissingRootsProduceNothing()
    {
        var roots = new[]
        {
            new BrowserExtensionRoot("chrome", "Chrome", _temp.Combine("nada"), BrowserFamily.Chromium),
            new BrowserExtensionRoot("firefox", "Firefox", _temp.Combine("nada2"), BrowserFamily.Firefox),
        };

        Assert.Empty(BrowserExtensionScanner.Scan(roots, Now));
    }

    // ---------- Firefox ----------

    private string BuildFirefox()
    {
        string root = _temp.CreateDirectory("Mozilla/Firefox");
        File.WriteAllText(Path.Combine(root, "profiles.ini"), """
            [Install308046B0AF4A39CB]
            Default=Profiles/abc.default-release
            Locked=1

            [Profile1]
            Name=trabalho
            IsRelative=1
            Path=Profiles/xyz.trabalho

            [Profile0]
            Name=default-release
            IsRelative=1
            Path=Profiles/abc.default-release
            Default=1

            [General]
            StartWithLastProfile=1
            """);

        string xpi = _temp.CreateFile("Mozilla/Firefox/Profiles/abc.default-release/extensions/ublock@x.xpi", 4096);
        Directory.CreateDirectory(Path.Combine(root, "Profiles", "xyz.trabalho"));
        File.WriteAllText(Path.Combine(root, "Profiles", "abc.default-release", "extensions.json"), $$"""
            {"schemaVersion":36,"addons":[
              {"id":"ublock@x","type":"extension","location":"app-profile","active":true,"userDisabled":false,"version":"1.5",
               "defaultLocale":{"name":"Bloqueador","description":"Bloqueia anúncios"},"updateDate":1700000000000,
               "path":{{System.Text.Json.JsonSerializer.Serialize(xpi)}},
               "userPermissions":{"permissions":["webRequest","webRequestBlocking","storage"],"origins":["<all_urls>"]} },
              {"id":"off@x","type":"extension","location":"app-profile","active":false,"userDisabled":true,"version":"2","defaultLocale":{"name":"Desligada"},"updateDate":1790000000000},
              {"id":"sys@mozilla.org","type":"extension","location":"app-system-addons","active":true,"version":"1","defaultLocale":{"name":"Sistema"} },
              {"id":"builtin@mozilla.org","type":"extension","location":"app-builtin","active":true,"version":"1","defaultLocale":{"name":"Embutida"} },
              {"id":"theme@x","type":"theme","location":"app-profile","active":false,"version":"1","defaultLocale":{"name":"Tema"} }
            ]}
            """);
        return root;
    }

    [Fact]
    public void Firefox_ListsOnlyProfileExtensionsWithStatePermissionsAndSize()
    {
        var all = BrowserExtensionScanner.Scan([new BrowserExtensionRoot("firefox", "Mozilla Firefox", BuildFirefox(), BrowserFamily.Firefox)], Now);

        Assert.Equal(2, all.Count);
        var ublock = all.First(e => e.Id == "ublock@x");
        Assert.Equal("Bloqueador", ublock.Name);
        Assert.Equal("default-release", ublock.ProfileName);
        Assert.True(ublock.ProfileIsDefault);
        Assert.Equal(4096, ublock.SizeBytes);
        Assert.True(ublock.IsEnabled);
        Assert.True(ublock.HasBroadAccess);
        Assert.True(ublock.IsStale); // updateDate nov/2023

        var off = all.First(e => e.Id == "off@x");
        Assert.False(off.IsEnabled);
        Assert.False(off.IsStale);
    }

    // ---------- Permissões e comando de remoção ----------

    [Theory]
    [InlineData("<all_urls>", true)]
    [InlineData("*://*/*", true)]
    [InlineData("https://*/*", true)]
    [InlineData("http://*/", true)]
    [InlineData("https://*.google.com/*", false)]
    [InlineData("https://example.com/*", false)]
    [InlineData("file:///*", false)]
    [InlineData("storage", false)]
    public void AllSitesPattern(string pattern, bool expected) =>
        Assert.Equal(expected, ExtensionPermissions.IsAllSitesPattern(pattern));

    [Fact]
    public void DeclarativeNetRequestIsBroadOnlyWithAllSites()
    {
        Assert.Empty(ExtensionPermissions.FindBroad(["declarativeNetRequest", "https://a.com/*"]));
        Assert.Empty(ExtensionPermissions.FindBroad(["declarativeNetRequest"]));
        Assert.Equal(2, ExtensionPermissions.FindBroad(["declarativeNetRequest", "<all_urls>"]).Count);
    }

    private static BrowserExtension Make(string key, BrowserFamily family, string dir, string name = "P", bool isDefault = false, string id = IdPlain) => new()
    {
        BrowserKey = key,
        BrowserName = key,
        Family = family,
        ProfileDirectory = dir,
        ProfileName = name,
        ProfileIsDefault = isDefault,
        Id = id,
        Name = "x",
        Path = "c:\\x",
    };

    [Fact]
    public void RemovalPlan_Chromium_UsesProfileDirectoryAndExtensionPage()
    {
        var plan = BrowserExtensionLauncher.CreateRemovalPlan(Make("edge", BrowserFamily.Chromium, "Profile 1"), _ => @"C:\edge.exe");

        Assert.NotNull(plan);
        Assert.Equal(@"C:\edge.exe", plan.ExecutablePath);
        Assert.Equal($"--profile-directory=\"Profile 1\" \"edge://extensions/?id={IdPlain}\"", plan.Arguments);
    }

    [Fact]
    public void RemovalPlan_Opera_HasNoProfileArgument()
    {
        var plan = BrowserExtensionLauncher.CreateRemovalPlan(Make("opera", BrowserFamily.ChromiumSingleProfile, "."), _ => @"C:\opera.exe");

        Assert.Equal($"\"opera://extensions/?id={IdPlain}\"", plan!.Arguments);
    }

    [Fact]
    public void RemovalPlan_Firefox_UsesProfileFlagOnlyWhenNotDefault()
    {
        Func<string, string?> find = _ => @"C:\firefox.exe";

        Assert.Equal("about:addons", BrowserExtensionLauncher.CreateRemovalPlan(Make("firefox", BrowserFamily.Firefox, "a.b", "padrão", true, "x@y"), find)!.Arguments);
        Assert.Equal("-P \"trabalho\" about:addons", BrowserExtensionLauncher.CreateRemovalPlan(Make("firefox", BrowserFamily.Firefox, "a.c", "trabalho", false, "x@y"), find)!.Arguments);
    }

    [Fact]
    public void RemovalPlan_RejectsMissingBrowserAndUnsafeValues()
    {
        Assert.Null(BrowserExtensionLauncher.CreateRemovalPlan(Make("chrome", BrowserFamily.Chromium, "Default"), _ => null));
        Assert.Null(BrowserExtensionLauncher.CreateRemovalPlan(Make("chrome", BrowserFamily.Chromium, "De\"fault"), _ => @"C:\c.exe"));
        Assert.Null(BrowserExtensionLauncher.CreateRemovalPlan(Make("chrome", BrowserFamily.Chromium, "Default", id: "nao-e-um-id"), _ => @"C:\c.exe"));
    }
}
