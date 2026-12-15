using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Headroom.App.Services;
using Headroom.Core.Cleanup.Safety;
using Headroom.Core.Drives;
using Headroom.Core.Formatting;
using Headroom.Core.Security;

namespace Headroom.App.ViewModels;

/// <summary>Arquivo ou pasta na lista de trituração.</summary>
public sealed partial class ShredItemViewModel : ObservableObject
{
    public ShredItemViewModel(string path, bool isDirectory, long size)
    {
        FullPath = path;
        IsDirectory = isDirectory;
        _size = size;
        Name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(Name))
        {
            Name = path;
        }
    }

    public string FullPath { get; }
    public string Name { get; }
    public bool IsDirectory { get; }
    public string Kind => IsDirectory ? "Pasta" : "Arquivo";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeText))]
    private long _size;

    /// <summary>Verdadeiro enquanto o tamanho da pasta ainda está sendo calculado.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeText))]
    private bool _isMeasuring;

    public string SizeText => IsMeasuring ? "calculando…" : ByteSize.Format(Size);
}

/// <summary>Disco da lista de limpeza de espaço livre.</summary>
public sealed class WipeDriveItem
{
    public WipeDriveItem(DriveSummary drive)
    {
        Drive = drive;
    }

    public DriveSummary Drive { get; }
    public string RootPath => Drive.RootPath;
    public bool IsSsd => Drive.MediaKind == DriveMediaKind.Ssd;

    /// <summary>Espaço que a limpeza usaria (livre menos a reserva).</summary>
    public long Usable => Math.Max(0, Drive.FreeBytes - FreeSpaceWiper.DefaultReserveBytes);

    public string Display => $"{Drive.Letter} · {Drive.DisplayName} · {Drive.MediaKindText} · {ByteSize.Format(Drive.FreeBytes)} livres";
}

/// <summary>Triturador: apaga arquivos/pastas de forma irrecuperável e limpa o espaço livre de um disco.</summary>
public sealed partial class ShredderViewModel : ObservableObject, IPageActivated
{
    private readonly AppServices _services;
    private CancellationTokenSource? _shredCts;
    private CancellationTokenSource? _wipeCts;

    public ShredderViewModel(AppServices services)
    {
        _services = services;
        Items.CollectionChanged += (_, _) => RefreshItemSummary();
    }

    // ---------- Seção 1: triturar arquivos e pastas ----------

    public ObservableCollection<ShredItemViewModel> Items { get; } = new();

    public bool HasItems => Items.Count > 0;

    public string ItemsSummary => Items.Count == 0
        ? "Nenhum item na lista"
        : $"{Items.Count} item(ns) · {ByteSize.Format(Items.Sum(i => i.Size))}";

    /// <summary>0 = 1 passagem (aleatório); 1 = 3 passagens (zeros, uns e aleatório).</summary>
    [ObservableProperty]
    private int _passesIndex;

    public IReadOnlyList<string> PassesOptions { get; } =
        ["1 passagem (dados aleatórios, mais rápido)", "3 passagens (zeros, uns e aleatório, mais lento)"];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ShredCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartWipeCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddFilesCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearItemsCommand))]
    private bool _isShredding;

    [ObservableProperty]
    private double _shredFraction;

    [ObservableProperty]
    private string _shredPercentText = "0%";

    [ObservableProperty]
    private string _shredStatus = string.Empty;

    [ObservableProperty]
    private string _shredSummary = string.Empty;

    [ObservableProperty]
    private string _shredWarnings = string.Empty;

    [ObservableProperty]
    private string _addNotice = string.Empty;

    public bool CanEditList => !IsShredding;

    partial void OnIsShreddingChanged(bool value) => OnPropertyChanged(nameof(CanEditList));

    /// <summary>Adiciona caminhos à lista (botões e arrastar-e-soltar). Protegidos e repetidos são ignorados.</summary>
    public void AddPaths(IEnumerable<string> paths)
    {
        if (IsShredding)
        {
            return;
        }

        var notices = new List<string>();
        foreach (string raw in paths)
        {
            string full;
            try
            {
                full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (Items.Any(i => string.Equals(i.FullPath, full, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            bool isDirectory = Directory.Exists(full);
            if (!isDirectory && !File.Exists(full))
            {
                continue;
            }

            var check = DeletionGuard.Default.Check(full);
            if (check.IsProtected)
            {
                notices.Add($"{Path.GetFileName(full)}: {check.Reason}");
                continue;
            }

            long size = 0;
            if (!isDirectory)
            {
                try
                {
                    size = new FileInfo(full).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    size = 0;
                }
            }

            var item = new ShredItemViewModel(full, isDirectory, size) { IsMeasuring = isDirectory };
            Items.Add(item);
            if (isDirectory)
            {
                _ = MeasureAsync(item);
            }
        }

        AddNotice = notices.Count == 0 ? string.Empty : "Não adicionado (protegido): " + string.Join("; ", notices);
        ShredSummary = string.Empty;
        ShredWarnings = string.Empty;
    }

    private async Task MeasureAsync(ShredItemViewModel item)
    {
        long size = await Task.Run(() => MeasureDirectory(item.FullPath));
        item.Size = size;
        item.IsMeasuring = false;
        RefreshItemSummary();
    }

    /// <summary>Soma os arquivos da pasta sem seguir links.</summary>
    private static long MeasureDirectory(string path)
    {
        long total = 0;
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", options))
            {
                total += file.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Mostra o que deu para somar.
        }

        return total;
    }

    private void RefreshItemSummary()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(ItemsSummary));
        ShredCommand.NotifyCanExecuteChanged();
        ClearItemsCommand.NotifyCanExecuteChanged();
    }

    private bool CanEdit() => !IsShredding;

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void AddFiles()
    {
        var files = _services.Dialogs.PickFiles("Escolha os arquivos a triturar");
        AddPaths(files);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void AddFolder()
    {
        string? folder = _services.Dialogs.PickFolder("Escolha a pasta a triturar");
        if (folder is not null)
        {
            AddPaths([folder]);
        }
    }

    [RelayCommand]
    private void RemoveItem(ShredItemViewModel? item)
    {
        if (item is not null && !IsShredding)
        {
            Items.Remove(item);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void ClearItems()
    {
        Items.Clear();
        AddNotice = string.Empty;
    }

    private bool CanShred() => !IsShredding && !IsWiping && Items.Count > 0;

    [RelayCommand(CanExecute = nameof(CanShred))]
    private async Task ShredAsync()
    {
        int passes = PassesIndex == 1 ? 3 : 1;
        var paths = Items.Select(i => i.FullPath).ToList();
        bool confirmed = await _services.Dialogs.ConfirmAsync(
            "Triturar permanentemente?",
            $"{Items.Count} item(ns) ({ByteSize.Format(Items.Sum(i => i.Size))}) serão sobrescritos e apagados DEFINITIVAMENTE.\n\n" +
            "Isso não pode ser desfeito e os arquivos NÃO vão para a Lixeira: não haverá como recuperá-los, nem com programas de recuperação.\n\n" +
            (passes == 3 ? "Serão feitas 3 passagens (zeros, uns e dados aleatórios); pode demorar." : "Será feita 1 passagem de dados aleatórios."),
            "Triturar", "Cancelar", danger: true);
        if (!confirmed)
        {
            return;
        }

        IsShredding = true;
        ShredFraction = 0;
        ShredPercentText = "0%";
        ShredSummary = string.Empty;
        ShredWarnings = string.Empty;
        ShredStatus = "Preparando…";
        _shredCts = new CancellationTokenSource();
        var progress = new Progress<ShredProgress>(p =>
        {
            ShredFraction = p.Fraction;
            ShredPercentText = ByteSize.FormatPercent(p.Fraction);
            ShredStatus = string.IsNullOrEmpty(p.CurrentPath)
                ? "Concluindo…"
                : $"Arquivo {Math.Min(p.FilesDone + 1, Math.Max(1, p.FilesTotal))} de {p.FilesTotal}: {p.CurrentPath}";
        });

        try
        {
            var result = await new FileShredder().ShredAsync(paths, new ShredOptions { Passes = passes }, progress, _shredCts.Token);
            ShowShredResult(result);
        }
        catch (Exception ex)
        {
            await _services.Dialogs.ErrorAsync("Não foi possível triturar", ex);
        }
        finally
        {
            IsShredding = false;
            _shredCts.Dispose();
            _shredCts = null;
            ShredStatus = string.Empty;
        }
    }

    private void ShowShredResult(ShredResult result)
    {
        ShredSummary = (result.Cancelled ? "Cancelado. " : "Concluído. ") +
            $"{result.FilesShredded} arquivo(s) triturado(s) ({ByteSize.Format(result.BytesShredded)})" +
            (result.DirectoriesRemoved > 0 ? $", {result.DirectoriesRemoved} pasta(s) removida(s)" : string.Empty) +
            (result.LinksRemoved > 0 ? $", {result.LinksRemoved} atalho(s) removido(s) (o destino não foi tocado)" : string.Empty) + ".";

        var skipped = new List<string>();
        if (result.SkippedInUse > 0) skipped.Add($"{result.SkippedInUse} em uso");
        if (result.SkippedProtected > 0) skipped.Add($"{result.SkippedProtected} protegido(s)");
        if (result.SkippedHardLinks > 0) skipped.Add($"{result.SkippedHardLinks} com hardlink");
        if (result.SkippedAccessDenied > 0) skipped.Add($"{result.SkippedAccessDenied} sem permissão");
        if (result.Errors > 0) skipped.Add($"{result.Errors} com erro");
        ShredWarnings = skipped.Count == 0
            ? string.Empty
            : "Pulados: " + string.Join(", ", skipped) + ".\n" + string.Join("\n", result.Messages.Take(8));

        // Tira da lista o que não existe mais; o que foi pulado continua para o usuário ver.
        foreach (var item in Items.Where(i => !File.Exists(i.FullPath) && !Directory.Exists(i.FullPath)).ToList())
        {
            Items.Remove(item);
        }
    }

    [RelayCommand]
    private void CancelShred() => _shredCts?.Cancel();

    // ---------- Seção 2: limpar espaço livre ----------

    public ObservableCollection<WipeDriveItem> Drives { get; } = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartWipeCommand))]
    [NotifyPropertyChangedFor(nameof(WipeNote))]
    [NotifyPropertyChangedFor(nameof(WipeEstimate))]
    private WipeDriveItem? _selectedDrive;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartWipeCommand))]
    [NotifyCanExecuteChangedFor(nameof(ShredCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshDrivesCommand))]
    private bool _isWiping;

    [ObservableProperty]
    private double _wipeFraction;

    [ObservableProperty]
    private string _wipePercentText = "0%";

    [ObservableProperty]
    private string _wipeStatus = string.Empty;

    [ObservableProperty]
    private string _wipeSummary = string.Empty;

    public bool CanChooseDrive => !IsWiping;

    partial void OnIsWipingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanChooseDrive));
        ShredCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Aviso sobre SSDs: a sobrescrita não é garantida, mas o TRIM do Windows costuma bastar.</summary>
    public string WipeNote => SelectedDrive switch
    {
        null => string.Empty,
        { IsSsd: true } => "Este disco é um SSD: por causa do nivelamento de desgaste, sobrescrever o espaço livre não garante que os dados antigos sumam. " +
                           "O TRIM do Windows já torna os dados apagados irrecuperáveis na maioria dos casos; esta limpeza é opcional e gasta ciclos de gravação do SSD.",
        _ => "Em SSDs a sobrescrita não é garantida (nivelamento de desgaste); o TRIM do Windows já torna os dados apagados irrecuperáveis na maioria dos casos.",
    };

    public string WipeEstimate => SelectedDrive is null
        ? string.Empty
        : SelectedDrive.Usable > 0
            ? $"Serão gravados cerca de {ByteSize.Format(SelectedDrive.Usable)} (mantendo uma reserva de {ByteSize.Format(FreeSpaceWiper.DefaultReserveBytes)} livres)."
            : "Este disco tem pouco espaço livre: não há o que limpar.";

    public void OnActivated() => _ = LoadDrivesAsync();

    private bool CanRefreshDrives() => !IsWiping;

    [RelayCommand(CanExecute = nameof(CanRefreshDrives))]
    private Task RefreshDrivesAsync() => LoadDrivesAsync();

    private async Task LoadDrivesAsync()
    {
        if (IsWiping)
        {
            return;
        }

        var drives = await Task.Run(() => DriveService.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed && d.FreeBytes > 0)
            .Select(d => new WipeDriveItem(d))
            .ToList());

        string? previous = SelectedDrive?.RootPath;
        Drives.Clear();
        foreach (var drive in drives)
        {
            Drives.Add(drive);
        }

        SelectedDrive = Drives.FirstOrDefault(d => string.Equals(d.RootPath, previous, StringComparison.OrdinalIgnoreCase))
                        ?? Drives.FirstOrDefault();
    }

    private bool CanStartWipe() => !IsWiping && !IsShredding && SelectedDrive is { Usable: > 0 };

    [RelayCommand(CanExecute = nameof(CanStartWipe))]
    private async Task StartWipeAsync()
    {
        var drive = SelectedDrive;
        if (drive is null)
        {
            return;
        }

        bool confirmed = await _services.Dialogs.ConfirmAsync(
            "Limpar o espaço livre?",
            $"O Headroom vai gravar dados temporários no espaço livre de {drive.Drive.Letter} (cerca de {ByteSize.Format(drive.Usable)}) e depois apagá-los, " +
            "para que arquivos já excluídos não possam mais ser recuperados.\n\n" +
            "Pode demorar bastante (de minutos a horas, conforme o tamanho e a velocidade do disco). Enquanto isso o disco ficará quase cheio: " +
            "outros programas e o Windows podem avisar que há pouco espaço. Mantemos uma reserva de " + ByteSize.Format(FreeSpaceWiper.DefaultReserveBytes) + " livres. " +
            "Você pode cancelar a qualquer momento; os arquivos temporários são sempre removidos.",
            "Limpar espaço livre", "Cancelar", danger: false);
        if (!confirmed)
        {
            return;
        }

        IsWiping = true;
        WipeFraction = 0;
        WipePercentText = "0%";
        WipeSummary = string.Empty;
        WipeStatus = "Preparando…";
        _wipeCts = new CancellationTokenSource();
        var progress = new Progress<FreeSpaceWipeProgress>(p =>
        {
            WipeFraction = p.Fraction;
            WipePercentText = ByteSize.FormatPercent(p.Fraction);
            string speed = p.BytesPerSecond > 0 ? $"{ByteSize.Format((long)p.BytesPerSecond)}/s" : "calculando velocidade…";
            string remaining = p.Remaining is { } r ? $" · faltam cerca de {ByteSize.FormatDuration(r)}" : string.Empty;
            WipeStatus = $"{ByteSize.Format(p.BytesWritten)} de {ByteSize.Format(p.BytesToWrite)} · {speed}{remaining}";
        });

        try
        {
            var result = await FreeSpaceWiper.WipeAsync(new FreeSpaceWipeOptions { DriveRoot = drive.RootPath, Pattern = WipePattern.Zeros },
                progress, _wipeCts.Token);
            WipeSummary = result.Error is not null
                ? $"A limpeza parou: {result.Error}. Os arquivos temporários {(result.CleanedUp ? "foram removidos" : "ainda serão removidos na próxima abertura do Headroom")}."
                : (result.Cancelled ? "Cancelado. " : "Concluído. ") +
                  $"{ByteSize.Format(result.BytesWritten)} de espaço livre limpos em {ByteSize.FormatDuration(result.Duration)}." +
                  (result.CleanedUp ? " Arquivos temporários removidos." : " Alguns arquivos temporários não puderam ser removidos agora; o Headroom os removerá na próxima abertura.");
        }
        catch (Exception ex)
        {
            await _services.Dialogs.ErrorAsync("Não foi possível limpar o espaço livre", ex);
        }
        finally
        {
            IsWiping = false;
            _wipeCts.Dispose();
            _wipeCts = null;
            WipeStatus = string.Empty;
            await LoadDrivesAsync();
        }
    }

    [RelayCommand]
    private void CancelWipe() => _wipeCts?.Cancel();
}
