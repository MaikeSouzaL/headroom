using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Headroom.App.Services;
using Headroom.Core.Optimization;
using Headroom.Core.SystemTools;

namespace Headroom.App.ViewModels;

/// <summary>Linha do menu de contexto: um comando ou extensão (com todos os lugares onde aparece) e o liga/desliga.</summary>
public sealed partial class ContextMenuRowViewModel : ObservableObject
{
    private readonly MenuServicesViewModel _owner;
    private bool _suppress;

    public ContextMenuRowViewModel(ContextMenuItem item, bool isAdministrator, MenuServicesViewModel owner)
    {
        Item = item;
        _owner = owner;
        _isEnabled = item.IsEnabled;
        IsWindowsItem = item.Origin == PublisherOrigin.Microsoft;
        CanToggle = !IsWindowsItem && (!item.RequiresAdmin || isAdministrator);
        Note = IsWindowsItem
            ? "Item do Windows (protegido: só leitura)"
            : item.RequiresAdmin && !isAdministrator
                ? "Definido para todos os usuários: exige administrador"
                : null;
    }

    public ContextMenuItem Item { get; }
    public bool IsWindowsItem { get; }
    public bool CanToggle { get; }
    public string? Note { get; }

    public string Name => Item.DisplayName;
    public string KindText => Item.Kind == ContextMenuEntryKind.Handler ? "Extensão" : "Comando";
    public string Locations => Item.LocationsText;
    public string Detail => Item.Command ?? Item.BinaryPath ?? "(sem comando visível)";

    public string Program => Item.Company
        ?? (Item.BinaryPath is { } path ? Path.GetFileName(path) : null)
        ?? "Não identificado";

    [ObservableProperty]
    private bool _isEnabled;

    partial void OnIsEnabledChanged(bool value)
    {
        if (!_suppress)
        {
            _ = _owner.ToggleMenuAsync(this, value);
        }
    }

    internal void Revert(bool value)
    {
        _suppress = true;
        IsEnabled = value;
        _suppress = false;
    }
}

/// <summary>Opção do ComboBox de tipo de inicialização.</summary>
public sealed record StartTypeOption(ServiceStartType Value, string Text);

/// <summary>Linha de serviço: estado, tipo de inicialização editável e ações.</summary>
public sealed partial class ServiceRowViewModel : ObservableObject
{
    public static readonly IReadOnlyList<StartTypeOption> StartTypeOptions =
    [
        new(ServiceStartType.Automatic, "Automático"),
        new(ServiceStartType.AutomaticDelayed, "Automático (atrasado)"),
        new(ServiceStartType.Manual, "Manual"),
        new(ServiceStartType.Disabled, "Desativado"),
    ];

    private readonly MenuServicesViewModel _owner;
    private bool _suppress;

    public ServiceRowViewModel(ServiceEntry entry, bool isAdministrator, MenuServicesViewModel owner)
    {
        Entry = entry;
        _owner = owner;
        _selectedStartType = entry.StartType;
        CanChange = !entry.IsProtected && isAdministrator;
        Note = entry.IsCritical || entry.Origin == PublisherOrigin.Microsoft
            ? "Serviço do Windows (protegido: só leitura)"
            : entry.Origin == PublisherOrigin.Unknown
                ? "Dono não identificado (protegido: só leitura)"
                : !isAdministrator
                    ? "Exige administrador para alterar"
                    : null;
    }

    public ServiceEntry Entry { get; }
    public bool CanChange { get; }
    public string? Note { get; }

    public string Name => Entry.Name;
    public string DisplayName => Entry.DisplayName;
    public string Description => string.IsNullOrWhiteSpace(Entry.Raw.Description) ? "(sem descrição)" : Entry.Raw.Description!;
    public string Company => Entry.Company ?? (Entry.BinaryPath is null ? "Não identificado" : "(sem nome de empresa)");
    public string Detail => Entry.SvchostGroup is { } group
        ? $"{Entry.BinaryPath} (svchost -k {group})"
        : Entry.BinaryPath ?? Entry.Raw.ImagePath ?? string.Empty;
    public bool IsSecuritySoftware => Entry.IsSecuritySoftware;
    public bool IsRunning => Entry.State is ServiceRunState.Running or ServiceRunState.Paused or ServiceRunState.StartPending;
    public bool CanToggleRun => CanChange && Entry.State is ServiceRunState.Running or ServiceRunState.Stopped;
    public string RunActionText => IsRunning ? "Parar" : "Iniciar";
    public bool HasOriginal => Entry.HasOriginalToRestore;
    public string OriginalText => Entry.OriginalStartType is { } original
        ? $"Restaurar original ({StartTypeOptions.First(o => o.Value == original).Text})"
        : string.Empty;

    public string StatusText => Entry.State switch
    {
        ServiceRunState.Running => "Em execução",
        ServiceRunState.Stopped => "Parado",
        ServiceRunState.StartPending => "Iniciando…",
        ServiceRunState.StopPending => "Parando…",
        ServiceRunState.Paused => "Pausado",
        ServiceRunState.ContinuePending or ServiceRunState.PausePending => "Alterando…",
        _ => "Desconhecido",
    };

    [ObservableProperty]
    private ServiceStartType _selectedStartType;

    partial void OnSelectedStartTypeChanged(ServiceStartType value)
    {
        if (!_suppress && value != Entry.StartType)
        {
            _ = _owner.ChangeStartTypeAsync(this, value);
        }
    }

    internal void Revert()
    {
        _suppress = true;
        SelectedStartType = Entry.StartType;
        _suppress = false;
    }
}

/// <summary>
/// Menu e serviços: entradas do clique direito e serviços de terceiros que pesam no PC, sempre reversível.
/// Itens do Windows/Microsoft aparecem (se o usuário quiser ver) apenas para leitura; o Core também os recusa.
/// </summary>
public sealed partial class MenuServicesViewModel : ObservableObject, IPageActivated
{
    private readonly AppServices _services;
    private readonly ContextMenuManager _menu;
    private readonly ServicesManager _serviceManager;
    private bool _loaded;

    public MenuServicesViewModel(AppServices services)
    {
        _services = services;
        _menu = ContextMenuManager.ForCurrentSystem(services.IsAdministrator);
        _serviceManager = ServicesManager.ForCurrentSystem(services.IsAdministrator);

        MenuView = CollectionViewSource.GetDefaultView(MenuItems);
        MenuView.Filter = o => o is ContextMenuRowViewModel row && MatchesMenu(row);
        ServicesView = CollectionViewSource.GetDefaultView(Services);
        ServicesView.Filter = o => o is ServiceRowViewModel row && MatchesService(row);
    }

    public bool IsAdministrator => _services.IsAdministrator;

    [ObservableProperty] private int _selectedTab;
    [ObservableProperty] private bool _isBusy;

    // ---------- Menu de contexto ----------

    public ObservableCollection<ContextMenuRowViewModel> MenuItems { get; } = new();
    public ICollectionView MenuView { get; }

    [ObservableProperty] private string _menuSearch = string.Empty;
    [ObservableProperty] private bool _showWindowsMenuItems;
    [ObservableProperty] private string _menuSummary = "Carregando…";
    [ObservableProperty] private bool _needsExplorerRestart;

    partial void OnMenuSearchChanged(string value) => RefreshMenuView();

    partial void OnShowWindowsMenuItemsChanged(bool value) => RefreshMenuView();

    private bool MatchesMenu(ContextMenuRowViewModel row)
    {
        if (!ShowWindowsMenuItems && row.IsWindowsItem)
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(MenuSearch)
            || row.Name.Contains(MenuSearch, StringComparison.CurrentCultureIgnoreCase)
            || row.Program.Contains(MenuSearch, StringComparison.CurrentCultureIgnoreCase)
            || row.Detail.Contains(MenuSearch, StringComparison.CurrentCultureIgnoreCase);
    }

    private void RefreshMenuView()
    {
        MenuView.Refresh();
        UpdateMenuSummary();
    }

    private void UpdateMenuSummary()
    {
        int shown = MenuView.Cast<object>().Count();
        int thirdParty = MenuItems.Count(r => !r.IsWindowsItem);
        int off = MenuItems.Count(r => !r.IsWindowsItem && !r.IsEnabled);
        MenuSummary = $"{thirdParty} item(ns) adicionados por programas ({off} desativado(s)). Mostrando {shown}.";
    }

    internal async Task ToggleMenuAsync(ContextMenuRowViewModel row, bool enabled)
    {
        try
        {
            var result = await Task.Run(() => _menu.SetEnabled(row.Item, enabled));
            switch (result)
            {
                case ContextMenuChange.Changed:
                    NeedsExplorerRestart = true;
                    await RefreshMenuAsync();
                    break;
                case ContextMenuChange.NothingToDo:
                    await RefreshMenuAsync();
                    break;
                case ContextMenuChange.RequiresAdmin:
                    row.Revert(!enabled);
                    await _services.Dialogs.InfoAsync("Requer administrador",
                        "Este item vale para todos os usuários do PC (ou está bloqueado para todos); alterá-lo exige executar o Headroom como administrador.");
                    break;
                case ContextMenuChange.Protected:
                    row.Revert(!enabled);
                    await _services.Dialogs.InfoAsync("Item protegido", "Itens do Windows/Microsoft não podem ser alterados pelo Headroom.");
                    break;
                default:
                    row.Revert(!enabled);
                    await _services.Dialogs.InfoAsync("Item não encontrado", "O item não existe mais no registro. A lista será atualizada.");
                    await RefreshMenuAsync();
                    break;
            }
        }
        catch (Exception ex)
        {
            row.Revert(!enabled);
            await _services.Dialogs.ErrorAsync("Não foi possível alterar", ex);
        }
    }

    [RelayCommand]
    private async Task RestartExplorerAsync()
    {
        if (!await _services.Dialogs.ConfirmAsync("Reiniciar o Explorer",
                "A barra de tarefas e a área de trabalho somem por alguns segundos e as janelas de pastas abertas são fechadas " +
                "(seus programas continuam abertos). Salve o que estiver aberto no Explorer antes de continuar.",
                "Reiniciar o Explorer"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            await ExplorerRestarter.RestartAsync();
            NeedsExplorerRestart = false;
        }
        catch (Exception ex)
        {
            await _services.Dialogs.ErrorAsync("Não foi possível reiniciar o Explorer", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RefreshMenuAsync()
    {
        var items = await Task.Run(() => _menu.List());
        MenuItems.Clear();
        foreach (var item in items)
        {
            MenuItems.Add(new ContextMenuRowViewModel(item, IsAdministrator, this));
        }

        RefreshMenuView();
    }

    // ---------- Serviços ----------

    public ObservableCollection<ServiceRowViewModel> Services { get; } = new();
    public ICollectionView ServicesView { get; }

    [ObservableProperty] private string _serviceSearch = string.Empty;
    [ObservableProperty] private bool _showWindowsServices;
    [ObservableProperty] private string _servicesSummary = "Carregando…";

    partial void OnServiceSearchChanged(string value) => RefreshServicesView();

    partial void OnShowWindowsServicesChanged(bool value) => RefreshServicesView();

    private bool MatchesService(ServiceRowViewModel row)
    {
        if (!ShowWindowsServices && row.Entry.Origin != PublisherOrigin.ThirdParty)
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(ServiceSearch)
            || row.DisplayName.Contains(ServiceSearch, StringComparison.CurrentCultureIgnoreCase)
            || row.Name.Contains(ServiceSearch, StringComparison.CurrentCultureIgnoreCase)
            || row.Description.Contains(ServiceSearch, StringComparison.CurrentCultureIgnoreCase)
            || row.Company.Contains(ServiceSearch, StringComparison.CurrentCultureIgnoreCase);
    }

    private void RefreshServicesView()
    {
        ServicesView.Refresh();
        UpdateServicesSummary();
    }

    private void UpdateServicesSummary()
    {
        int shown = ServicesView.Cast<object>().Count();
        int thirdParty = Services.Count(r => r.Entry.Origin == PublisherOrigin.ThirdParty);
        int running = Services.Count(r => r.Entry.Origin == PublisherOrigin.ThirdParty && r.IsRunning);
        ServicesSummary = $"{thirdParty} serviço(s) de terceiros, {running} em execução. Mostrando {shown}.";
    }

    private async Task RefreshServicesAsync()
    {
        var entries = await Task.Run(() => _serviceManager.List());
        Services.Clear();
        foreach (var entry in entries)
        {
            Services.Add(new ServiceRowViewModel(entry, IsAdministrator, this));
        }

        RefreshServicesView();
    }

    internal async Task ChangeStartTypeAsync(ServiceRowViewModel row, ServiceStartType type)
    {
        string title = $"Alterar \"{row.DisplayName}\"";
        string typeText = ServiceRowViewModel.StartTypeOptions.First(o => o.Value == type).Text;

        if (!row.CanChange)
        {
            row.Revert();
            await ShowBlockedAsync(row);
            return;
        }

        if (type == ServiceStartType.Disabled || row.IsSecuritySoftware)
        {
            string message = $"Mudar o início de \"{row.DisplayName}\" para {typeText}?\n\n" +
                             "Você pode voltar ao valor original a qualquer momento com \"Restaurar original\".";
            if (row.IsSecuritySoftware)
            {
                message += "\n\nATENÇÃO: este serviço parece ser de um programa de segurança. Desativá-lo pode deixar o PC desprotegido.";
            }

            if (!await _services.Dialogs.ConfirmAsync(title, message, "Alterar", danger: row.IsSecuritySoftware))
            {
                row.Revert();
                return;
            }
        }

        await RunServiceActionAsync(row, title, confirmed => Task.Run(() => _serviceManager.SetStartType(row.Name, type, confirmed)));
    }

    [RelayCommand]
    private async Task ToggleRunAsync(ServiceRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        if (!row.CanChange)
        {
            await ShowBlockedAsync(row);
            return;
        }

        string title = $"{row.RunActionText} \"{row.DisplayName}\"";
        if (row.IsRunning)
        {
            string extra = row.IsSecuritySoftware ? "\n\nATENÇÃO: este serviço parece ser de um programa de segurança." : string.Empty;
            if (!await _services.Dialogs.ConfirmAsync(title,
                    $"Parar o serviço \"{row.DisplayName}\" agora? Se o início for Automático, ele volta a iniciar no próximo boot.{extra}",
                    "Parar", danger: row.IsSecuritySoftware))
            {
                return;
            }

            await RunServiceActionAsync(row, title, confirmed => Task.Run(() => _serviceManager.Stop(row.Name, confirmed)));
        }
        else
        {
            await RunServiceActionAsync(row, title, _ => Task.Run(() => _serviceManager.Start(row.Name)));
        }
    }

    [RelayCommand]
    private async Task RestoreOriginalAsync(ServiceRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        await RunServiceActionAsync(row, $"Restaurar \"{row.DisplayName}\"", _ => Task.Run(() => _serviceManager.RestoreOriginal(row.Name)));
    }

    private async Task RunServiceActionAsync(ServiceRowViewModel row, string title, Func<bool, Task<ServiceChangeResult>> action)
    {
        IsBusy = true;
        try
        {
            var result = await action(false);
            if (result.Outcome == ServiceChangeOutcome.NeedsConfirmation)
            {
                IsBusy = false;
                string names = string.Join("\n", (result.Dependents ?? []).Select(d => "• " + d.DisplayName));
                bool go = await _services.Dialogs.ConfirmAsync(title,
                    $"Estes serviços em execução dependem de \"{row.DisplayName}\" e podem parar de funcionar:\n\n{names}\n\nContinuar mesmo assim?",
                    "Continuar", danger: true);
                if (!go)
                {
                    row.Revert();
                    return;
                }

                IsBusy = true;
                result = await action(true);
            }

            if (!result.Succeeded)
            {
                row.Revert();
                await _services.Dialogs.InfoAsync(title, result.Message ?? "Não foi possível concluir a operação.");
            }
        }
        catch (Exception ex)
        {
            row.Revert();
            await _services.Dialogs.ErrorAsync("Não foi possível alterar o serviço", ex);
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshServicesAsync();
    }

    private Task ShowBlockedAsync(ServiceRowViewModel row) =>
        _services.Dialogs.InfoAsync("Não é possível alterar", row.Note ?? "Este serviço não pode ser alterado.");

    // ---------- Geral ----------

    public async void OnActivated()
    {
        if (!_loaded)
        {
            _loaded = true;
            await RefreshAllAsync();
        }
    }

    [RelayCommand]
    private async Task RefreshAllAsync()
    {
        IsBusy = true;
        try
        {
            await RefreshMenuAsync();
            await RefreshServicesAsync();
        }
        catch (Exception ex)
        {
            await _services.Dialogs.ErrorAsync("Falha ao ler menu e serviços", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenLocation(object? row)
    {
        string? path = row switch
        {
            ContextMenuRowViewModel m => m.Item.BinaryPath,
            ServiceRowViewModel s => s.Entry.BinaryPath,
            _ => null,
        };

        if (path is not null && File.Exists(path))
        {
            _services.Shell.OpenInExplorer(path);
        }
    }
}
