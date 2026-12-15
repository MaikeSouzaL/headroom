using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Headroom.App.Services;
using Headroom.Core.Cleanup;
using Headroom.Core.Cleanup.Deletion;
using Headroom.Core.Drives;
using Headroom.Core.History;
using Headroom.Core.Formatting;
using Headroom.Core.Scanning;
using Wpf.Ui.Controls;

namespace Headroom.App.ViewModels;

/// <summary>Cartão de um disco na tela inicial.</summary>
public sealed partial class DriveCardViewModel : ObservableObject
{
    public DriveCardViewModel(DriveSummary drive)
    {
        Drive = drive;
    }

    public DriveSummary Drive { get; }

    [ObservableProperty]
    private bool _isSelected;

    /// <summary>"Última análise: 15/10/2026 14:20 · 109 GB" quando há análise salva deste disco.</summary>
    [ObservableProperty]
    private string? _savedText;

    public string Letter => Drive.Letter;
    public string Title => $"{Drive.DisplayName} ({Drive.Letter})";
    public string MediaKind => Drive.MediaKindText;
    public string FileSystem => Drive.FileSystem;
    public string? Model => Drive.Model;
    public double UsedFraction => Drive.UsedFraction;
    public bool IsCritical => Drive.IsCritical;
    public string TotalText => ByteSize.Format(Drive.TotalBytes);
    public string UsedText => $"Usado: {ByteSize.Format(Drive.UsedBytes)} ({ByteSize.FormatPercent(Drive.UsedFraction)})";
    public string FreeText => $"{ByteSize.Format(Drive.FreeBytes)} livres de {ByteSize.Format(Drive.TotalBytes)}";
    public bool IsSystemDrive => Drive.IsSystemDrive;

    public SymbolRegular Icon => Drive.MediaKind switch
    {
        DriveMediaKind.Usb or DriveMediaKind.Removable => SymbolRegular.UsbStick24,
        DriveMediaKind.Network => SymbolRegular.Globe24,
        DriveMediaKind.Optical => SymbolRegular.Cd16,
        _ => SymbolRegular.HardDrive20,
    };
}

/// <summary>Tela inicial: escolha dos discos (um ou vários) ou de uma pasta a escanear.</summary>
public sealed partial class HomeViewModel : ObservableObject, IPageActivated
{
    private readonly AppServices _services;
    private readonly Dictionary<string, SavedScanInfo> _saved = new(StringComparer.OrdinalIgnoreCase);
    private bool _updatingSelection;

    public HomeViewModel(AppServices services)
    {
        _services = services;
        IsAdministrator = services.IsAdministrator;
        RefreshDrives();
    }

    /// <summary>Ao voltar para o Início, relê as análises salvas (podem ter sido criadas ou atualizadas).</summary>
    public async void OnActivated()
    {
        var infos = await Task.Run(() => ScanArchive.List());
        _saved.Clear();
        foreach (var info in infos)
        {
            _saved[Normalize(info.RootPath)] = info;
        }

        foreach (var card in Drives)
        {
            card.SavedText = _saved.TryGetValue(Normalize(card.Drive.RootPath), out var info)
                ? $"Última análise: {info.ScannedAt:dd/MM/yyyy HH:mm} · {ByteSize.Format(info.TotalBytes)}"
                : null;
        }

        UpdateTargets();
    }

    private static string Normalize(string path) => path.TrimEnd('\\').ToUpperInvariant();

    /// <summary>Todos os discos/pastas escolhidos já têm análise salva (dá para abrir sem escanear).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenSavedCommand))]
    private bool _hasSavedForAll;

    [ObservableProperty]
    private string _openSavedButtonText = "Abrir análise salva";

    private bool CanOpenSaved() => HasSavedForAll;

    [RelayCommand(CanExecute = nameof(CanOpenSaved))]
    private Task OpenSavedAsync() => _services.Navigator.OpenSavedAsync(Targets);

    public ObservableCollection<DriveCardViewModel> Drives { get; } = new();

    public bool IsAdministrator { get; }

    /// <summary>Pasta escolhida em "Escolher uma pasta…" (exclusiva: desmarca os discos).</summary>
    [ObservableProperty]
    private string? _folderPath;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    private IReadOnlyList<string> _targets = Array.Empty<string>();

    [ObservableProperty]
    private string _targetText = "Nenhum disco ou pasta selecionado.";

    [ObservableProperty]
    private string _scanButtonText = "Escanear";

    [ObservableProperty]
    private string? _lowSpaceWarning;

    [RelayCommand]
    private void RefreshDrives()
    {
        var previous = Drives.Where(d => d.IsSelected).Select(d => d.Drive.RootPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool firstLoad = Drives.Count == 0 && FolderPath is null;

        _updatingSelection = true;
        Drives.Clear();
        foreach (var drive in DriveService.GetDrives())
        {
            var card = new DriveCardViewModel(drive) { IsSelected = previous.Contains(drive.RootPath) };
            card.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DriveCardViewModel.IsSelected))
                {
                    OnDriveSelectionChanged(card);
                }
            };
            Drives.Add(card);
        }

        // Primeira abertura: vêm marcados os discos da última análise; sem análise anterior, o disco do sistema.
        if (firstLoad)
        {
            var last = Drives.Where(d => _services.Settings.LastAnalysisRoots.Contains(d.Drive.RootPath, StringComparer.OrdinalIgnoreCase)).ToList();
            if (last.Count > 0)
            {
                last.ForEach(d => d.IsSelected = true);
            }
            else if ((Drives.FirstOrDefault(d => d.IsSystemDrive) ?? Drives.FirstOrDefault()) is { } suggested)
            {
                suggested.IsSelected = true;
            }
        }

        _updatingSelection = false;
        UpdateTargets();
        UpdateLowSpaceWarning();
    }

    private void OnDriveSelectionChanged(DriveCardViewModel card)
    {
        if (_updatingSelection)
        {
            return;
        }

        // Marcar um disco descarta a pasta escolhida (são alternativas).
        if (card.IsSelected)
        {
            FolderPath = null;
        }

        UpdateTargets();
    }

    [RelayCommand]
    private void SelectAllDrives() => SetAllDrives(true);

    [RelayCommand]
    private void ClearDriveSelection() => SetAllDrives(false);

    private void SetAllDrives(bool value)
    {
        _updatingSelection = true;
        foreach (var drive in Drives)
        {
            drive.IsSelected = value;
        }

        _updatingSelection = false;
        if (value)
        {
            FolderPath = null;
        }

        UpdateTargets();
    }

    [RelayCommand]
    private void ChooseFolder()
    {
        string? folder = _services.Dialogs.PickFolder("Escolha a pasta a escanear", FolderPath);
        if (folder is null)
        {
            return;
        }

        _updatingSelection = true;
        foreach (var drive in Drives)
        {
            drive.IsSelected = false;
        }

        _updatingSelection = false;
        FolderPath = folder;
        UpdateTargets();
    }

    private void UpdateTargets()
    {
        UpdateTargetsCore();

        var saved = Targets.Select(t => _saved.TryGetValue(Normalize(t), out var info) ? info : null).ToList();
        HasSavedForAll = saved.Count > 0 && saved.All(s => s is not null);
        OpenSavedButtonText = saved.Count > 1 ? $"Abrir {saved.Count} análises salvas" : "Abrir análise salva";
        if (HasSavedForAll)
        {
            ScanButtonText = "Nova análise";
            var oldest = saved.Min(s => s!.ScannedAt);
            TargetText = TargetText.TrimEnd('.') + "." + (saved.Count == 1
                ? $" Há uma análise salva de {oldest:dd/MM/yyyy HH:mm}: abra sem escanear ou faça uma nova."
                : $" Todos têm análise salva (a mais antiga de {oldest:dd/MM/yyyy HH:mm}).");
        }
    }

    private void UpdateTargetsCore()
    {
        if (FolderPath is not null)
        {
            Targets = new[] { FolderPath };
            TargetText = $"Pasta selecionada: {FolderPath}";
            ScanButtonText = "Escanear pasta";
            return;
        }

        var selected = Drives.Where(d => d.IsSelected).ToList();
        Targets = selected.Select(d => d.Drive.RootPath).ToList();
        long used = selected.Sum(d => d.Drive.UsedBytes);
        TargetText = selected.Count switch
        {
            0 => "Nenhum disco ou pasta selecionado. Marque um ou mais discos.",
            1 => $"Selecionado: {selected[0].Letter} ({ByteSize.Format(used)} usados)",
            _ => $"Selecionados: {string.Join(", ", selected.Select(d => d.Letter))} ({ByteSize.Format(used)} usados no total). " +
                 "Os discos são escaneados um após o outro.",
        };
        ScanButtonText = selected.Count > 1 ? $"Escanear {selected.Count} discos" : "Escanear";
    }

    private bool CanScan() => Targets.Count > 0;

    [RelayCommand(CanExecute = nameof(CanScan))]
    private Task ScanAsync() => _services.Navigator.StartScanAsync(Targets);

    [RelayCommand]
    private async Task RestartAsAdminAsync()
    {
        if (!_services.Shell.RestartAsAdministrator())
        {
            await _services.Dialogs.InfoAsync("Elevação cancelada",
                "O Headroom continua sem privilégios de administrador. Algumas pastas do sistema serão puladas no scan.");
        }
    }

    // ---------- Limpeza turbo ----------

    private CancellationTokenSource? _turboCts;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TurboCleanCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelTurboCommand))]
    private bool _isTurboRunning;

    [ObservableProperty]
    private string _turboStatus = string.Empty;

    [ObservableProperty]
    private string _turboPercentText = string.Empty;

    [ObservableProperty]
    private double _turboProgress;

    /// <summary>Resultado da última limpeza turbo (barra verde abaixo do cartão).</summary>
    [ObservableProperty]
    private string? _turboResult;

    private bool CanTurboClean() => !IsTurboRunning;

    /// <summary>
    /// Limpeza turbo: analisa só as limpezas seguras (sem escanear o disco), mostra quanto vai liberar e limpa.
    /// Programas abertos não são fechados e a Lixeira não é esvaziada.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanTurboClean))]
    private async Task TurboCleanAsync()
    {
        if (_services.TurboRunning)
        {
            await _services.Dialogs.InfoAsync("Limpeza turbo",
                "A limpeza automática do monitor na bandeja está rodando agora. Tente de novo em alguns instantes.");
            return;
        }

        _services.TurboRunning = true;
        IsTurboRunning = true;
        TurboResult = null;
        _turboCts = new CancellationTokenSource();
        var token = _turboCts.Token;
        try
        {
            var turbo = new TurboCleanup(new CleanupContext(_services.Settings, _services.IsAdministrator, _services.Session.Result));
            int analyzed = 0;
            SetTurboProgress("Procurando temporários e caches…", 0);
            var analysisProgress = new Progress<CleanupProgress>(p =>
            {
                // As regras são analisadas em paralelo e os avisos chegam fora de ordem: o contador só avança.
                if (p.StepsDone > analyzed)
                {
                    analyzed = p.StepsDone;
                    SetTurboProgress($"Procurando temporários e caches… ({analyzed} de {p.StepsTotal})",
                        analyzed / (double)Math.Max(1, p.StepsTotal));
                }
            });

            var plan = await turbo.AnalyzeAsync(_services.CreateRuleCatalog().Rules, analysisProgress, token);
            if (plan.IsEmpty)
            {
                TurboResult = "Nada para limpar: temporários e caches já estão limpos.";
                return;
            }

            var choice = await _services.Dialogs.ChooseAsync("Limpeza turbo",
                $"Encontrei {ByteSize.Format(plan.TotalBytes)} em {plan.Analyses.Count} limpeza(s) segura(s):\n\n{plan.Describe()}\n\n" +
                "Programas abertos não são fechados (o que estiver em uso é pulado) e a Lixeira não é esvaziada.\n\n" +
                "Mandar para a Lixeira: dá para recuperar, mas o espaço só volta quando você esvaziá-la.\n" +
                "Excluir de vez: libera o espaço na hora.",
                "Mandar para a Lixeira", "Excluir de vez");
            if (choice == DialogChoice.Cancel)
            {
                return;
            }

            var mode = choice == DialogChoice.Secondary ? DeletionMode.Permanent : DeletionMode.RecycleBin;
            SetTurboProgress("Limpando…", 0);
            var cleanProgress = new Progress<CleanupProgress>(p =>
                SetTurboProgress(CleanupProgressText.CleaningTitle(p) + " — " + CleanupProgressText.CleaningDetail(p), p.Fraction));
            var summary = await turbo.CleanAsync(plan, mode, _services.IsAdministrator, cleanProgress, token);

            _ = Task.Run(() => _services.History.AddCleanup(new CleanupHistoryEntry(DateTime.Now, summary.TotalBytesFreed,
                summary.BytesMovedToRecycleBin, summary.Results.Count, summary.TotalSkipped, summary.TotalErrors, summary.LogPath, "Limpeza turbo")));
            TurboResult = summary.Headline +
                          (summary.TotalSkipped > 0 ? $" {summary.TotalSkipped} item(ns) em uso foram pulados." : string.Empty) +
                          (summary.TotalErrors > 0 ? $" {summary.TotalErrors} erro(s): veja o log em Histórico." : string.Empty);
            RefreshDrives();
        }
        catch (OperationCanceledException)
        {
            TurboResult = "Limpeza turbo cancelada. O que já tinha sido limpo continua limpo.";
            RefreshDrives();
        }
        catch (Exception ex)
        {
            await _services.Dialogs.ErrorAsync("Limpeza turbo", ex);
        }
        finally
        {
            _turboCts.Dispose();
            _turboCts = null;
            _services.TurboRunning = false;
            IsTurboRunning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(IsTurboRunning))]
    private void CancelTurbo() => _turboCts?.Cancel();

    private void SetTurboProgress(string status, double fraction)
    {
        TurboStatus = status;
        TurboProgress = Math.Clamp(fraction, 0, 1);
        TurboPercentText = CleanupProgressText.Percent(TurboProgress);
    }

    private void UpdateLowSpaceWarning()
    {
        if (!_services.Settings.FreeSpaceAlertEnabled)
        {
            LowSpaceWarning = null;
            return;
        }

        double threshold = _services.Settings.FreeSpaceAlertPercent / 100.0;
        var low = Drives
            .Where(d => d.Drive.DriveType == DriveType.Fixed && d.Drive.FreeFraction < threshold)
            .Select(d => $"{d.Letter} ({ByteSize.FormatPercent(d.Drive.FreeFraction)} livre)")
            .ToList();

        LowSpaceWarning = low.Count == 0
            ? null
            : $"{string.Join(", ", low)} — abaixo de {_services.Settings.FreeSpaceAlertPercent:0}%. " +
              "Use a Limpeza turbo logo abaixo, ou escaneie o disco para ver o que ocupa espaço.";
    }
}
