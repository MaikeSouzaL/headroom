using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Headroom.App.Services;
using Headroom.Core.Formatting;
using Headroom.Core.Privacy;

namespace Headroom.App.ViewModels;

/// <summary>Linha de extensão de navegador.</summary>
public sealed class ExtensionRowViewModel
{
    public ExtensionRowViewModel(BrowserExtension extension)
    {
        Extension = extension;
    }

    public BrowserExtension Extension { get; }
    public string Name => Extension.Name;
    public string Description => Extension.Description;
    public string Version => Extension.Version;
    public string BrowserName => Extension.BrowserName;
    public string ProfileName => Extension.ProfileName;
    public string GroupName => $"{Extension.BrowserName} · {Extension.ProfileName}";
    public long Size => Extension.SizeBytes;
    public string SizeText => Extension.SizeBytes > 0 ? ByteSize.Format(Extension.SizeBytes) : "—";
    public DateTime? LastUpdated => Extension.LastUpdated;
    public string LastUpdatedText => Extension.LastUpdated?.ToString("dd/MM/yyyy") ?? "—";
    public bool IsEnabled => Extension.IsEnabled;
    public string StateText => Extension.IsEnabled ? "Ativa" : "Desativada";
    public bool IsTheme => Extension.IsTheme;
    public bool HasBroadAccess => Extension.HasBroadAccess;
    public bool IsStale => Extension.IsStale;
    public string Path => Extension.Path;

    /// <summary>Texto de apoio abaixo do nome: versão, origem e descrição.</summary>
    public string Details =>
        (Extension.Version.Length > 0 ? "v" + Extension.Version + " · " : string.Empty) + Extension.Source +
        (Extension.Description.Length > 0 ? " · " + Extension.Description.ReplaceLineEndings(" ") : string.Empty);

    public string BroadAccessTooltip => "Permissões de alto alcance:\n• " + string.Join("\n• ", Extension.BroadPermissions);
}

/// <summary>Extensões instaladas nos navegadores (todos os perfis): ver, filtrar e abrir a remoção no navegador.</summary>
public sealed partial class ExtensionsViewModel : ObservableObject, IPageActivated
{
    private const string AllBrowsers = "Todos os navegadores";

    private readonly AppServices _services;
    private bool _loaded;
    private List<ExtensionRowViewModel> _all = new();

    public ExtensionsViewModel(AppServices services)
    {
        _services = services;
        Browsers.Add(AllBrowsers);
        _selectedBrowser = AllBrowsers;
        View = CollectionViewSource.GetDefaultView(Rows);
        View.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ExtensionRowViewModel.GroupName)));
        View.SortDescriptions.Add(new SortDescription(nameof(ExtensionRowViewModel.GroupName), ListSortDirection.Ascending));
        View.SortDescriptions.Add(new SortDescription(nameof(ExtensionRowViewModel.Name), ListSortDirection.Ascending));
        View.Filter = Matches;
    }

    public ObservableCollection<ExtensionRowViewModel> Rows { get; } = new();
    public ObservableCollection<string> Browsers { get; } = new();
    public ICollectionView View { get; }

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _search = string.Empty;
    [ObservableProperty] private string _selectedBrowser;
    [ObservableProperty] private string _statusText = "Clique em \"Atualizar lista\" para ler as extensões dos navegadores.";
    [ObservableProperty] private string _totalsText = string.Empty;
    [ObservableProperty] private bool _isEmpty;

    partial void OnSearchChanged(string value) => RefreshFilter();

    partial void OnSelectedBrowserChanged(string value) => RefreshFilter();

    public void OnActivated()
    {
        if (!_loaded)
        {
            _loaded = true;
            _ = RefreshAsync();
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        StatusText = "Lendo as extensões dos navegadores…";
        try
        {
            var found = await Task.Run(() => BrowserExtensionScanner.Scan(BrowserExtensionScanner.DefaultRoots()));
            _all = found.Select(e => new ExtensionRowViewModel(e)).ToList();

            string previous = SelectedBrowser;
            Browsers.Clear();
            Browsers.Add(AllBrowsers);
            foreach (var name in _all.Select(r => r.BrowserName).Distinct().Order())
            {
                Browsers.Add(name);
            }

            SelectedBrowser = Browsers.Contains(previous) ? previous : AllBrowsers;

            Rows.Clear();
            foreach (var row in _all)
            {
                Rows.Add(row);
            }

            RefreshFilter();
            StatusText = _all.Count == 0
                ? "Nenhuma extensão encontrada nos navegadores instalados."
                : "Lista atualizada. Navegadores abertos podem demorar a refletir mudanças recentes.";
        }
        catch (Exception ex)
        {
            await _services.Dialogs.ErrorAsync("Não foi possível listar as extensões", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool Matches(object item)
    {
        var row = (ExtensionRowViewModel)item;
        if (SelectedBrowser != AllBrowsers && row.BrowserName != SelectedBrowser)
        {
            return false;
        }

        string s = Search.Trim();
        return s.Length == 0
               || row.Name.Contains(s, StringComparison.OrdinalIgnoreCase)
               || row.Description.Contains(s, StringComparison.OrdinalIgnoreCase)
               || row.ProfileName.Contains(s, StringComparison.OrdinalIgnoreCase)
               || row.Extension.Id.Contains(s, StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshFilter()
    {
        View.Refresh();
        var shown = Rows.Where(r => Matches(r)).ToList();
        int profiles = shown.Select(r => r.GroupName).Distinct().Count();
        IsEmpty = shown.Count == 0;
        TotalsText = shown.Count == 0
            ? string.Empty
            : $"{shown.Count} {(shown.Count == 1 ? "extensão" : "extensões")} em {profiles} {(profiles == 1 ? "perfil" : "perfis")}, " +
              ByteSize.Format(shown.Sum(r => r.Size));
    }

    /// <summary>
    /// Abre o navegador (no perfil certo) na página da extensão. O Chromium protege as extensões com uma assinatura
    /// de integridade, então apagar a pasta ou editar as preferências faria o navegador reclamar ou reinstalar.
    /// </summary>
    [RelayCommand]
    private async Task RemoveInBrowserAsync(ExtensionRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        var plan = BrowserExtensionLauncher.CreateRemovalPlan(row.Extension);
        if (plan is null)
        {
            string manual = BrowserExtensionLauncher.ExtensionPageUrl(row.Extension.BrowserKey, row.Extension.Id) is { } url
                ? $"\n\nAbra o navegador, escolha o perfil \"{row.ProfileName}\" e cole este endereço na barra: {url}"
                : "\n\nAbra o Firefox e use o menu Complementos e temas (about:addons).";
            await _services.Dialogs.InfoAsync("Navegador não encontrado",
                $"Não consegui localizar o {row.BrowserName} para abrir a página da extensão \"{row.Name}\"." + manual);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(plan.ExecutablePath, plan.Arguments) { UseShellExecute = false });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            await _services.Dialogs.ErrorAsync($"Não foi possível abrir o {row.BrowserName}", ex);
        }
    }

    [RelayCommand]
    private void ShowFolder(ExtensionRowViewModel? row)
    {
        if (row is not null)
        {
            _services.Shell.OpenInExplorer(row.Path);
        }
    }
}
