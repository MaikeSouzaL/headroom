using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Headroom.App.Services;
using Headroom.Core.Programs;

namespace Headroom.App.ViewModels;

public enum UpdateRowState
{
    Idle,
    Waiting,
    Running,
    Succeeded,
    Failed,
}

/// <summary>Linha de programa com atualização disponível.</summary>
public sealed partial class UpdateRowViewModel : ObservableObject
{
    public UpdateRowViewModel(WingetPackage package)
    {
        Package = package;
        Status = package.RequiresExplicit ? "Atualização explícita (versão fixada ou especial)" : string.Empty;
    }

    public WingetPackage Package { get; }
    public string Name => Package.Name;
    public string Id => Package.Id;
    public string Version => Package.Version;
    public string Available => Package.Available;
    public string Source => Package.Source;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _status;

    [ObservableProperty]
    private UpdateRowState _state;

    public void SetState(UpdateRowState state, string status)
    {
        State = state;
        Status = status;
    }
}

/// <summary>Atualização de programas pelo winget: lista o que tem versão nova e atualiza um por vez.</summary>
public sealed partial class UpdatesViewModel : ObservableObject, IPageActivated
{
    private readonly AppServices _services;
    private bool _loaded;
    private string? _wingetPath;
    private CancellationTokenSource? _cts;

    public UpdatesViewModel(AppServices services)
    {
        _services = services;
        Items.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is not null)
            {
                foreach (UpdateRowViewModel row in e.NewItems)
                {
                    row.PropertyChanged += OnRowChanged;
                }
            }

            OnPropertyChanged(nameof(HasItems));
            RefreshCommands();
        };
    }

    public ObservableCollection<UpdateRowViewModel> Items { get; } = new();

    public bool HasItems => Items.Count > 0;

    public bool CanInteract => !IsSearching && !IsUpdating;

    public string SelectedText
    {
        get
        {
            int n = Items.Count(i => i.IsSelected);
            return n == 0 ? "Nenhum programa marcado" : n == 1 ? "1 programa marcado" : $"{n} programas marcados";
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInteract))]
    [NotifyPropertyChangedFor(nameof(IsWorking))]
    private bool _isSearching;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInteract))]
    [NotifyPropertyChangedFor(nameof(IsWorking))]
    private bool _isUpdating;

    public bool IsWorking => IsSearching || IsUpdating;

    [ObservableProperty]
    private bool _wingetMissing;

    [ObservableProperty]
    private string _statusText = "Procurando atualizações…";

    [ObservableProperty]
    private string _summaryText = string.Empty;

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private double _progressMaximum = 1;

    [ObservableProperty]
    private string _progressText = string.Empty;

    [ObservableProperty]
    private bool _isCancelling;

    public void OnActivated()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        _ = SearchAsync();
    }

    private void OnRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UpdateRowViewModel.IsSelected))
        {
            OnPropertyChanged(nameof(SelectedText));
            RefreshCommands();
        }
    }

    private void RefreshCommands()
    {
        UpdateSelectedCommand.NotifyCanExecuteChanged();
        UpdateAllCommand.NotifyCanExecuteChanged();
        SearchCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsSearchingChanged(bool value) => RefreshCommands();

    partial void OnIsUpdatingChanged(bool value) => RefreshCommands();

    // ---------- Procurar ----------

    [RelayCommand(CanExecute = nameof(CanInteract))]
    private async Task SearchAsync()
    {
        _wingetPath = ProgramUpdates.FindWinget();
        WingetMissing = _wingetPath is null;
        SummaryText = string.Empty;
        if (_wingetPath is null)
        {
            Items.Clear();
            StatusText = "O winget (Gerenciador de Pacotes do Windows) não foi encontrado neste PC.";
            return;
        }

        IsSearching = true;
        StatusText = "Procurando atualizações (pode levar alguns segundos)…";
        try
        {
            var result = await ProgramUpdates.ListAsync(_wingetPath);
            Items.Clear();
            foreach (var package in result.Packages)
            {
                Items.Add(new UpdateRowViewModel(package));
            }

            OnPropertyChanged(nameof(SelectedText));
            StatusText = result.Error ?? (result.Packages.Count == 0
                ? "Tudo em dia: nenhum programa com atualização disponível."
                : result.Packages.Count == 1
                    ? "1 programa com atualização disponível."
                    : $"{result.Packages.Count} programas com atualização disponível.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            StatusText = "Não foi possível consultar o winget: " + ex.Message;
        }
        finally
        {
            IsSearching = false;
        }
    }

    [RelayCommand]
    private void OpenStore()
    {
        try
        {
            _services.Shell.OpenUrlOrFile(ProgramUpdates.StoreUri);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _ = _services.Dialogs.InfoAsync("Não foi possível abrir a Microsoft Store",
                "Procure por \"Instalador de Aplicativo\" na Microsoft Store e instale-o para ter o winget.");
        }
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in Items)
        {
            item.IsSelected = true;
        }
    }

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var item in Items)
        {
            item.IsSelected = false;
        }
    }

    // ---------- Atualizar ----------

    private bool CanUpdateSelected() => CanInteract && Items.Any(i => i.IsSelected && i.State != UpdateRowState.Succeeded);

    private bool CanUpdateAll() => CanInteract && Items.Any(i => i.State != UpdateRowState.Succeeded);

    [RelayCommand(CanExecute = nameof(CanUpdateSelected))]
    private Task UpdateSelectedAsync() =>
        RunUpdatesAsync(Items.Where(i => i.IsSelected && i.State != UpdateRowState.Succeeded).ToList());

    [RelayCommand(CanExecute = nameof(CanUpdateAll))]
    private Task UpdateAllAsync() =>
        RunUpdatesAsync(Items.Where(i => i.State != UpdateRowState.Succeeded).ToList());

    [RelayCommand]
    private void Cancel()
    {
        if (_cts is { IsCancellationRequested: false })
        {
            _cts.Cancel();
            IsCancelling = true;
            ProgressText = "Cancelando: o programa em andamento termina de atualizar e os demais não serão tocados…";
        }
    }

    private async Task RunUpdatesAsync(List<UpdateRowViewModel> rows)
    {
        if (rows.Count == 0 || _wingetPath is null)
        {
            return;
        }

        string quantity = rows.Count == 1 ? "1 programa" : $"{rows.Count} programas";
        bool ok = await _services.Dialogs.ConfirmAsync("Atualizar programas",
            $"Atualizar {quantity} agora?\n\n" +
            "Os instaladores rodam em segundo plano, um de cada vez, mas alguns podem abrir janelas, pedir permissão " +
            "de administrador ou fechar o programa que está sendo atualizado. Salve seu trabalho e feche os programas " +
            "da lista antes de continuar; os que estiverem abertos podem falhar ou exigir reiniciar o Windows.",
            "Atualizar");
        if (!ok)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        IsCancelling = false;
        IsUpdating = true;
        SummaryText = string.Empty;
        ProgressMaximum = rows.Count;
        ProgressValue = 0;
        foreach (var row in rows)
        {
            row.SetState(UpdateRowState.Waiting, "Na fila");
        }

        var byId = rows.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
        var progress = new Progress<UpdateProgress>(p =>
        {
            ProgressText = $"Atualizando {p.Index} de {p.Total}: {p.Current.Name}";
            ProgressValue = p.Index - 1;
            if (byId.TryGetValue(p.Current.Id, out var row))
            {
                row.SetState(UpdateRowState.Running, "Atualizando…");
            }
        });
        var results = new Progress<UpdateResult>(r =>
        {
            if (byId.TryGetValue(r.Package.Id, out var row))
            {
                row.SetState(r.Success ? UpdateRowState.Succeeded : UpdateRowState.Failed,
                    r.Success ? (r.Outcome == UpdateOutcome.SucceededRestartNeeded ? "Atualizado (reinicie o Windows)" : "Atualizado")
                              : "Falhou: " + r.Message);
                row.IsSelected = false;
            }
        });

        IReadOnlyList<UpdateResult> done;
        try
        {
            done = await ProgramUpdates.UpdateAsync(_wingetPath, rows.Select(r => r.Package).ToList(), progress, results, _cts.Token);
        }
        finally
        {
            IsUpdating = false;
            IsCancelling = false;
        }

        // Os que ficaram na fila foram cancelados.
        foreach (var row in rows.Where(r => r.State == UpdateRowState.Waiting))
        {
            row.SetState(UpdateRowState.Idle, "Cancelado");
        }

        _cts.Dispose();
        _cts = null;
        ProgressValue = done.Count;
        ProgressText = string.Empty;

        int succeeded = done.Count(r => r.Success);
        int failed = done.Count - succeeded;
        int skipped = rows.Count - done.Count;
        bool restart = done.Any(r => r.Outcome == UpdateOutcome.SucceededRestartNeeded);
        SummaryText = $"{succeeded} atualizado(s), {failed} com falha" +
                      (skipped > 0 ? $", {skipped} não executado(s) (cancelado)" : string.Empty) + "." +
                      (restart ? " Reinicie o Windows para concluir algumas atualizações." : string.Empty) +
                      (failed > 0 ? " Veja o motivo em cada linha." : string.Empty);
        RefreshCommands();
    }
}
