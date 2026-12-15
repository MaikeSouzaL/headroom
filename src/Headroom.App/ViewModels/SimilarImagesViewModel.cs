using System.Collections.ObjectModel;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Headroom.App.Services;
using Headroom.Core.Cleanup.Deletion;
using Headroom.Core.Duplicates;
using Headroom.Core.Formatting;
using Headroom.Core.Scanning;

namespace Headroom.App.ViewModels;

/// <summary>Sensibilidade escolhida na tela.</summary>
public sealed record SimilarityOption(SimilarityLevel Level, string Name, string Description);

/// <summary>Uma foto dentro de um grupo; o usuário marca as que quer mandar para a Lixeira.</summary>
public sealed partial class SimilarPhotoViewModel : ObservableObject, IFileItem
{
    // Quantas miniaturas são decodificadas ao mesmo tempo (a lista virtualizada pede só as visíveis).
    private static readonly SemaphoreSlim ThumbnailGate = new(3);

    private readonly SimilarGroupViewModel _group;
    private readonly SimilarImagesViewModel _owner;
    private WeakReference<BitmapSource>? _thumbnail;
    private bool _loading;
    private bool _failed;

    public SimilarPhotoViewModel(SimilarImageFile file, SimilarGroupViewModel group, SimilarImagesViewModel owner, bool isSuggestedKeep)
    {
        File = file;
        _group = group;
        _owner = owner;
        IsSuggestedKeep = isSuggestedKeep;
    }

    public SimilarImageFile File { get; }
    public string FullPath => File.Path;
    public string Name => File.Name;
    public string Folder => File.Folder;
    public bool IsDirectory => false;
    public long Size => File.Size;
    public ScanNode? Node => null;

    public bool IsSuggestedKeep { get; }

    /// <summary>Bytes idênticos aos da foto sugerida para manter (cópia exata).</summary>
    public bool IsIdentical => File.IsIdenticalToKeep;

    public string ResolutionText => File.Width > 0
        ? $"{File.Width} × {File.Height} · {File.Pixels / 1_000_000.0:0.#} MP"
        : "Resolução desconhecida";

    public string SizeText => ByteSize.Format(File.Size);

    public string DateText => File.LastWriteUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");

    public string DetailsText => $"{ResolutionText}\n{SizeText} · {DateText}";

    /// <summary>Marcada para ir para a Lixeira.</summary>
    [ObservableProperty]
    private bool _isChecked;

    partial void OnIsCheckedChanged(bool value) => _group.OnCheckedChanged();

    /// <summary>
    /// Miniatura (pequena, decodificada sob demanda quando a linha aparece). Fica só por referência fraca: ao rolar a
    /// lista, o que saiu da tela pode ser liberado, e a memória não cresce com centenas de grupos.
    /// </summary>
    public BitmapSource? Thumbnail
    {
        get
        {
            if (_thumbnail is not null && _thumbnail.TryGetTarget(out var current))
            {
                return current;
            }

            if (!_loading && !_failed)
            {
                _loading = true;
                _ = LoadThumbnailAsync();
            }

            return null;
        }
    }

    private async Task LoadThumbnailAsync()
    {
        BitmapSource? image = null;
        await ThumbnailGate.WaitAsync();
        try
        {
            image = await Task.Run(() => ImageDecoder.LoadThumbnail(FullPath));
        }
        finally
        {
            ThumbnailGate.Release();
        }

        _loading = false;
        if (image is null)
        {
            _failed = true;
            return;
        }

        _thumbnail = new WeakReference<BitmapSource>(image);
        OnPropertyChanged(nameof(Thumbnail));
    }

    [RelayCommand]
    private void Open() => _owner.OpenPhoto(this);

    [RelayCommand]
    private void ShowInFolder() => _owner.ShowPhotoInFolder(this);
}

/// <summary>Grupo de fotos parecidas.</summary>
public sealed partial class SimilarGroupViewModel : ObservableObject
{
    private readonly SimilarImagesViewModel _owner;

    public SimilarGroupViewModel(SimilarImageGroup group, SimilarImagesViewModel owner)
    {
        Group = group;
        _owner = owner;
        string keep = group.Keep.Path;
        Photos = new ObservableCollection<SimilarPhotoViewModel>(
            group.Files.Select(f => new SimilarPhotoViewModel(f, this, owner, f.Path == keep)));
        ApplySuggestion();
    }

    public SimilarImageGroup Group { get; }
    public ObservableCollection<SimilarPhotoViewModel> Photos { get; }

    public string Header => $"{Photos.Count} fotos parecidas";

    public string Subtitle => $"{Photos.Count - 1} para remover liberam {ByteSize.Format(ReclaimableBytes)}";

    /// <summary>Espaço que volta ao remover todas menos a sugerida.</summary>
    public long ReclaimableBytes => Photos.Where(p => !p.IsSuggestedKeep).Sum(p => p.Size);

    /// <summary>Todas as fotos estão marcadas: remover faria perder a foto.</summary>
    public bool AllChecked => Photos.Count > 0 && Photos.All(p => p.IsChecked);

    public string FirstName => Photos.FirstOrDefault()?.Name ?? string.Empty;

    /// <summary>Marca todas menos a sugerida para manter.</summary>
    public void ApplySuggestion()
    {
        foreach (var photo in Photos)
        {
            photo.IsChecked = !photo.IsSuggestedKeep;
        }
    }

    internal void OnCheckedChanged()
    {
        OnPropertyChanged(nameof(AllChecked));
        _owner.RefreshChecked();
    }

    internal void NotifyPhotosChanged()
    {
        OnPropertyChanged(nameof(Header));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(ReclaimableBytes));
        OnPropertyChanged(nameof(AllChecked));
    }

    public IEnumerable<SimilarPhotoViewModel> ToRemove => Photos.Where(p => p.IsChecked);
}

/// <summary>Página "Fotos parecidas": acha fotos quase iguais nas pastas escolhidas e manda as sobras para a Lixeira.</summary>
public sealed partial class SimilarImagesViewModel : FileActionsViewModel
{
    private CancellationTokenSource? _cts;

    public SimilarImagesViewModel(AppServices services) : base(services)
    {
        Levels = new[]
        {
            new SimilarityOption(SimilarityLevel.VeryClose, "Muito parecidas",
                "Só cópias da mesma foto: redimensionadas ou salvas de novo com outra compressão."),
            new SimilarityOption(SimilarityLevel.Close, "Parecidas",
                "Também pequenas edições de brilho e cor e cortes leves."),
            new SimilarityOption(SimilarityLevel.Loose, "Semelhantes",
                "Inclui fotos em sequência (rajada) e enquadramentos próximos. Confira antes de apagar."),
        };
        _selectedLevel = Levels[1];

        string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (!string.IsNullOrEmpty(pictures) && Directory.Exists(pictures))
        {
            Folders.Add(pictures);
        }

        _summary = DefaultSummary;
    }

    private const string DefaultSummary =
        "Encontra fotos quase iguais (rajadas, cópias redimensionadas ou salvas de novo, pequenas edições), além das cópias " +
        "idênticas que a página Duplicados já mostra. Escolha as pastas e clique em Procurar. Nada é apagado sem a sua confirmação.";

    public ObservableCollection<string> Folders { get; } = new();

    public ObservableCollection<SimilarGroupViewModel> Groups { get; } = new();

    public IReadOnlyList<SimilarityOption> Levels { get; }

    public override string CheckAllLabel => "Marcar sugestão";

    public override string CheckHint => "Sugestão: manter a foto de maior resolução (depois o maior arquivo, depois o mais antigo) e remover as outras";

    [ObservableProperty] private SimilarityOption _selectedLevel;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FindCommand))]
    private bool _isSearching;

    [ObservableProperty] private string _progressText = string.Empty;
    [ObservableProperty] private string _percentText = string.Empty;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty] private string _summary;
    [ObservableProperty] private string _totalsText = string.Empty;
    [ObservableProperty] private bool _hasGroups;
    [ObservableProperty] private bool _hasFolders = true;

    private bool CanFind() => !IsSearching && Folders.Count > 0;

    [RelayCommand]
    private void AddFolder()
    {
        string? initial = Folders.LastOrDefault();
        string? folder = Services.Dialogs.PickFolder("Escolha uma pasta com fotos", initial);
        if (!string.IsNullOrEmpty(folder) && !Folders.Contains(folder, StringComparer.OrdinalIgnoreCase))
        {
            Folders.Add(folder);
            UpdateFolders();
        }
    }

    [RelayCommand]
    private void RemoveFolder(string? folder)
    {
        if (folder is not null && Folders.Remove(folder))
        {
            UpdateFolders();
        }
    }

    private void UpdateFolders()
    {
        HasFolders = Folders.Count > 0;
        FindCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanFind))]
    private async Task FindAsync()
    {
        IsSearching = true;
        IsIndeterminate = true;
        ClearGroups();
        _cts = new CancellationTokenSource();
        var progress = new Progress<SimilarImageProgress>(p =>
        {
            ProgressText = p.Total > 0
                ? $"{p.Stage}: {ByteSize.FormatCount(p.Processed)} de {ByteSize.FormatCount(p.Total)}"
                : p.Stage + (p.Processed > 0 ? $": {ByteSize.FormatCount(p.Processed)}" : "…");
            IsIndeterminate = p.Total == 0;
            ProgressValue = p.Total == 0 ? 0 : p.Processed / (double)p.Total;
            PercentText = p.Total == 0 ? string.Empty : ByteSize.FormatPercent(ProgressValue);
        });

        try
        {
            var options = new SimilarImageOptions { Level = SelectedLevel.Level, CachePath = Core.Settings.AppPaths.SimilarImagesCacheFile };
            var result = await new SimilarImageFinder().FindAsync(Folders.ToList(), options, progress, _cts.Token);

            BatchChecked(() =>
            {
                foreach (var group in result.Groups)
                {
                    Groups.Add(new SimilarGroupViewModel(group, this));
                }
            });

            UpdateSummary(result);
        }
        catch (OperationCanceledException)
        {
            Summary = "Busca cancelada. O que já foi analisado fica guardado e acelera a próxima busca.";
        }
        catch (Exception ex)
        {
            await Services.Dialogs.ErrorAsync("Falha ao procurar fotos parecidas", ex);
        }
        finally
        {
            IsSearching = false;
            IsIndeterminate = false;
            ProgressText = string.Empty;
            PercentText = string.Empty;
            ProgressValue = 0;
        }
    }

    [RelayCommand]
    private void CancelSearch() => _cts?.Cancel();

    private void ClearGroups()
    {
        Groups.Clear();
        HasGroups = false;
        TotalsText = string.Empty;
        RefreshChecked();
    }

    protected override IReadOnlyList<IFileItem> GetCheckedItems() =>
        Groups.SelectMany(g => g.ToRemove).Cast<IFileItem>().ToList();

    protected override void SetAllChecked(bool value)
    {
        foreach (var group in Groups)
        {
            if (value)
            {
                group.ApplySuggestion();
            }
            else
            {
                foreach (var photo in group.Photos)
                {
                    photo.IsChecked = false;
                }
            }
        }
    }

    /// <summary>Nunca remove todas as fotos de um grupo: pelo menos uma precisa ficar.</summary>
    protected override async Task<bool> ValidateCheckedAsync(IReadOnlyList<IFileItem> items)
    {
        var allChecked = Groups.Where(g => g.AllChecked).ToList();
        if (allChecked.Count == 0)
        {
            return true;
        }

        await Services.Dialogs.InfoAsync("Mantenha pelo menos uma foto",
            $"Em {ByteSize.FormatCount(allChecked.Count)} grupo(s) todas as fotos estão marcadas, " +
            $"por exemplo \"{allChecked[0].FirstName}\". Desmarque pelo menos uma foto de cada grupo " +
            "(ou use \"Marcar sugestão\") para não perder a foto.");
        return false;
    }

    protected override void OnItemsDeleted(IReadOnlyList<IFileItem> items, DeletionResult result)
    {
        BatchChecked(() =>
        {
            foreach (var group in Groups.ToList())
            {
                foreach (var photo in group.Photos.Where(p => !System.IO.File.Exists(p.FullPath)).ToList())
                {
                    group.Photos.Remove(photo);
                }

                if (group.Photos.Count < 2)
                {
                    Groups.Remove(group);
                }
                else
                {
                    group.NotifyPhotosChanged();
                }
            }
        });

        RefreshTotals();
    }

    private void UpdateSummary(SimilarImageResult result)
    {
        RefreshTotals();
        var notes = new List<string>
        {
            $"{ByteSize.FormatCount(result.ImagesFound)} foto(s) analisada(s) em {ByteSize.FormatDuration(result.Elapsed)}" +
            (result.FromCache > 0 ? $" ({ByteSize.FormatCount(result.FromCache)} já conhecidas)." : "."),
        };
        if (result.Unreadable > 0)
        {
            notes.Add($"{ByteSize.FormatCount(result.Unreadable)} arquivo(s) não puderam ser lidos como imagem.");
        }

        if (result.SkippedFlat > 0)
        {
            notes.Add($"{ByteSize.FormatCount(result.SkippedFlat)} imagem(ns) lisa(s) demais para comparar foram ignoradas.");
        }

        if (result.SkippedOnlineOnly > 0)
        {
            notes.Add($"{ByteSize.FormatCount(result.SkippedOnlineOnly)} arquivo(s) só na nuvem não foram baixados.");
        }

        if (result.SkippedFolders > 0)
        {
            notes.Add($"{ByteSize.FormatCount(result.SkippedFolders)} pasta(s) protegida(s) ou inacessível(is) ficaram de fora.");
        }

        Summary = string.Join(" ", notes);
    }

    private void RefreshTotals()
    {
        HasGroups = Groups.Count > 0;
        long reclaimable = Groups.Sum(g => g.ReclaimableBytes);
        TotalsText = Groups.Count == 0
            ? "Nenhum grupo de fotos parecidas encontrado. Tente uma sensibilidade maior."
            : $"{ByteSize.FormatCount(Groups.Count)} grupo(s), {ByteSize.Format(reclaimable)} podem ser liberados " +
              "(já vem marcado: todas menos a de maior resolução de cada grupo).";
    }

    internal void OpenPhoto(SimilarPhotoViewModel photo) => RunShell(() => Services.Shell.OpenUrlOrFile(photo.FullPath));

    internal void ShowPhotoInFolder(SimilarPhotoViewModel photo) => RunShell(() => Services.Shell.OpenInExplorer(photo.FullPath));

    private async void RunShell(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            await Services.Dialogs.ErrorAsync("Não foi possível concluir a ação", ex);
        }
    }
}
