using System.Diagnostics;
using Headroom.Core.Cleanup.Safety;
using Headroom.Core.Scanning;

namespace Headroom.Core.Duplicates;

/// <summary>Quão parecidas duas fotos precisam ser. O valor é a distância máxima (bits de 64) entre os dHash.</summary>
public enum SimilarityLevel
{
    /// <summary>Muito parecidas: cópias, redimensionadas ou recomprimidas (até 4 bits).</summary>
    VeryClose = 4,

    /// <summary>Parecidas: também pequenas edições de brilho/cor e cortes leves (até 8 bits).</summary>
    Close = 8,

    /// <summary>Semelhantes: fotos em sequência (rajada) e enquadramentos próximos (até 12 bits).</summary>
    Loose = 12,
}

/// <summary>Uma foto dentro de um grupo de fotos parecidas.</summary>
public sealed class SimilarImageFile
{
    public SimilarImageFile(string path, long size, DateTime lastWriteUtc, DateTime creationUtc, int width, int height, ImageHash hash)
    {
        Path = path;
        Size = size;
        LastWriteUtc = lastWriteUtc;
        CreationUtc = creationUtc;
        Width = width;
        Height = height;
        Hash = hash;
    }

    public string Path { get; }
    public long Size { get; }
    public DateTime LastWriteUtc { get; }
    public DateTime CreationUtc { get; }

    /// <summary>Dimensões em pé (já com a orientação EXIF aplicada).</summary>
    public int Width { get; }

    public int Height { get; }
    public ImageHash Hash { get; }

    /// <summary>Verdadeiro se os bytes são idênticos aos da foto sugerida para manter (cópia exata).</summary>
    public bool IsIdenticalToKeep { get; internal set; }

    public string Name => System.IO.Path.GetFileName(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? string.Empty;
    public long Pixels => (long)Width * Height;

    /// <summary>A data mais antiga entre criação e modificação (cópias costumam ter a criação mais nova).</summary>
    public DateTime OldestUtc => CreationUtc < LastWriteUtc ? CreationUtc : LastWriteUtc;
}

/// <summary>Grupo de fotos parecidas. A primeira (<see cref="Keep"/>) é a sugerida para manter.</summary>
public sealed class SimilarImageGroup
{
    public SimilarImageGroup(IReadOnlyList<SimilarImageFile> files)
    {
        Files = files;
    }

    /// <summary>Fotos do grupo, a sugerida para manter primeiro; as demais em ordem decrescente de qualidade.</summary>
    public IReadOnlyList<SimilarImageFile> Files { get; }

    /// <summary>Maior resolução; empate: maior arquivo; empate: mais antiga.</summary>
    public SimilarImageFile Keep => Files[0];

    public IEnumerable<SimilarImageFile> Others => Files.Skip(1);

    /// <summary>Espaço que volta ao remover todas menos a sugerida.</summary>
    public long ReclaimableBytes => Others.Sum(f => f.Size);

    /// <summary>Ordem de "qualidade": quem fica em primeiro é a foto a manter.</summary>
    internal static readonly IComparer<SimilarImageFile> KeepOrder = Comparer<SimilarImageFile>.Create((a, b) =>
    {
        int c = b.Pixels.CompareTo(a.Pixels);
        if (c == 0)
        {
            c = b.Size.CompareTo(a.Size);
        }

        if (c == 0)
        {
            c = a.OldestUtc.CompareTo(b.OldestUtc);
        }

        return c != 0 ? c : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
    });
}

public sealed class SimilarImageOptions
{
    /// <summary>Ignora arquivos menores que isto (ícones, miniaturas). Padrão: 20 KB.</summary>
    public long MinimumSize { get; init; } = 20 * 1024;

    public SimilarityLevel Level { get; init; } = SimilarityLevel.Close;

    /// <summary>Imagens decodificadas ao mesmo tempo. Padrão: metade dos núcleos (entre 2 e 8), para o PC continuar usável.</summary>
    public int MaxParallelism { get; init; } = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

    /// <summary>Arquivo do cache de hashes (null = sem cache). O app usa <see cref="ImageHashCache.DefaultPath"/>.</summary>
    public string? CachePath { get; init; }
}

public sealed record SimilarImageProgress(string Stage, int Processed, int Total, string CurrentPath);

/// <summary>Resultado de uma busca de fotos parecidas.</summary>
public sealed class SimilarImageResult
{
    public IReadOnlyList<SimilarImageGroup> Groups { get; init; } = Array.Empty<SimilarImageGroup>();

    /// <summary>Imagens encontradas nas pastas (acima do tamanho mínimo).</summary>
    public int ImagesFound { get; init; }

    /// <summary>Imagens cujo hash veio do cache (não precisaram ser decodificadas).</summary>
    public int FromCache { get; init; }

    /// <summary>Arquivos que não puderam ser lidos como imagem (corrompidos, sem codec, em uso).</summary>
    public int Unreadable { get; init; }

    /// <summary>Imagens lisas demais (fundo uniforme) para comparar com segurança.</summary>
    public int SkippedFlat { get; init; }

    /// <summary>Arquivos só na nuvem (OneDrive "sob demanda"): não são baixados só para comparar.</summary>
    public int SkippedOnlineOnly { get; init; }

    /// <summary>Pastas protegidas ou inacessíveis que ficaram de fora.</summary>
    public int SkippedFolders { get; init; }

    public TimeSpan Elapsed { get; init; }

    public long ReclaimableBytes => Groups.Sum(g => g.ReclaimableBytes);
}

/// <summary>
/// Encontra fotos quase iguais (rajadas, cópias redimensionadas ou recomprimidas, pequenas edições), além das
/// cópias idênticas que a página Duplicados já acha. Cada foto vira um hash perceptual de uma decodificação
/// pequena; as parecidas são agrupadas pela distância de Hamming.
/// </summary>
public sealed class SimilarImageFinder
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".heic", ".heif",
    };

    // FILE_ATTRIBUTE_RECALL_ON_OPEN (0x40000) e RECALL_ON_DATA_ACCESS (0x400000): arquivo só na nuvem (OneDrive etc.).
    private static readonly FileAttributes OnlineOnly = FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000;

    public static bool IsImageFile(string path) => Extensions.Contains(Path.GetExtension(path));

    public async Task<SimilarImageResult> FindAsync(
        IEnumerable<string> folders,
        SimilarImageOptions? options = null,
        IProgress<SimilarImageProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new SimilarImageOptions();
        var folderList = folders.ToList();
        return await Task.Run(() => Find(folderList, options, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private SimilarImageResult Find(List<string> folders, SimilarImageOptions options,
        IProgress<SimilarImageProgress>? progress, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var stats = new EnumerationStats();

        progress?.Report(new SimilarImageProgress("Listando fotos", 0, 0, string.Empty));
        var entries = Enumerate(folders, options, stats, progress, ct);

        var cache = new ImageHashCache(options.CachePath);
        cache.Load();

        // Quem já está no cache não precisa ser decodificado.
        var hashed = new List<SimilarImageFile>(entries.Count);
        var pending = new List<ImageEntry>();
        int flat = 0;
        foreach (var e in entries)
        {
            if (cache.TryGet(e.Path, e.Size, e.LastWriteUtc.Ticks, out var cached))
            {
                if (cached.Hash is { } h)
                {
                    hashed.Add(new SimilarImageFile(e.Path, e.Size, e.LastWriteUtc, e.CreationUtc, cached.Width, cached.Height, h));
                }
                else
                {
                    flat++;
                }
            }
            else
            {
                pending.Add(e);
            }
        }

        int fromCache = entries.Count - pending.Count;
        int unreadable = 0;
        int processed = fromCache;
        var gate = new object();
        progress?.Report(new SimilarImageProgress("Analisando fotos", processed, entries.Count, string.Empty));

        try
        {
            Parallel.ForEach(pending,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.MaxParallelism), CancellationToken = ct },
                e =>
                {
                    var (hash, width, height, readable) = ImageDecoder.Compute(e.Path);
                    int done = Interlocked.Increment(ref processed);
                    if (!readable)
                    {
                        Interlocked.Increment(ref unreadable);
                    }
                    else
                    {
                        cache.Set(e.Path, new CachedImage(e.Size, e.LastWriteUtc.Ticks, hash, width, height));
                        lock (gate)
                        {
                            if (hash is { } h)
                            {
                                hashed.Add(new SimilarImageFile(e.Path, e.Size, e.LastWriteUtc, e.CreationUtc, width, height, h));
                            }
                            else
                            {
                                flat++;
                            }
                        }
                    }

                    if (done % 8 == 0 || done == entries.Count)
                    {
                        progress?.Report(new SimilarImageProgress("Analisando fotos", done, entries.Count, e.Path));
                    }
                });
        }
        finally
        {
            // Mesmo cancelada, a busca guarda o que já decodificou (a próxima começa de onde parou).
            cache.Save();
        }

        ct.ThrowIfCancellationRequested();

        progress?.Report(new SimilarImageProgress("Comparando fotos", 0, 0, string.Empty));
        var groups = SimilarImageGrouper.Group(hashed, (int)options.Level, ct);

        progress?.Report(new SimilarImageProgress("Verificando cópias idênticas", 0, groups.Count, string.Empty));
        groups = MarkIdentical(groups, progress, ct);

        return new SimilarImageResult
        {
            Groups = groups.OrderByDescending(g => g.ReclaimableBytes).ToList(),
            ImagesFound = entries.Count,
            FromCache = fromCache,
            Unreadable = unreadable,
            SkippedFlat = flat,
            SkippedOnlineOnly = stats.OnlineOnly,
            SkippedFolders = stats.Folders,
            Elapsed = stopwatch.Elapsed,
        };
    }

    private sealed record ImageEntry(string Path, long Size, DateTime LastWriteUtc, DateTime CreationUtc);

    private sealed class EnumerationStats
    {
        public int OnlineOnly;
        public int Folders;
    }

    /// <summary>
    /// Lista as imagens das pastas sem seguir links/junctions, sem entrar em pastas protegidas do sistema nem na Lixeira,
    /// e sem repetir arquivos quando uma pasta escolhida contém outra.
    /// </summary>
    private static List<ImageEntry> Enumerate(IEnumerable<string> folders, SimilarImageOptions options,
        EnumerationStats stats, IProgress<SimilarImageProgress>? progress, CancellationToken ct)
    {
        var result = new List<ImageEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var enumeration = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            // Pontos de reanálise não são pulados por atributo: placeholders do OneDrive também são (e são fotos reais).
            // Links e junctions são reconhecidos abaixo por LinkTarget.
            AttributesToSkip = FileAttributes.System,
            ReturnSpecialDirectories = false,
        };

        var pending = new Stack<string>();
        foreach (string folder in folders.Where(f => !string.IsNullOrWhiteSpace(f)))
        {
            pending.Push(folder);
        }

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string dir = pending.Pop();
            try
            {
                string full = Path.GetFullPath(dir);
                if (!Directory.Exists(full))
                {
                    stats.Folders++;
                    continue;
                }

                // O ponto de partida também não pode ser um link (junction escolhida à mão).
                if (new DirectoryInfo(full).LinkTarget is not null || RecycleBinPath.Contains(full + "\\") || IsProtectedFolder(full))
                {
                    stats.Folders++;
                    continue;
                }

                foreach (var info in new DirectoryInfo(full).EnumerateFileSystemInfos("*", enumeration))
                {
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0 && info.LinkTarget is not null)
                    {
                        continue; // link simbólico ou junction: nunca segue
                    }

                    if (info is DirectoryInfo sub)
                    {
                        pending.Push(sub.FullName);
                        continue;
                    }

                    if (info is not FileInfo file || !Extensions.Contains(file.Extension) || file.Length < options.MinimumSize)
                    {
                        continue;
                    }

                    if ((file.Attributes & OnlineOnly) != 0)
                    {
                        stats.OnlineOnly++;
                        continue;
                    }

                    if (ProtectedPaths.Default.Check(file.FullName).IsProtected)
                    {
                        continue;
                    }

                    if (seen.Add(file.FullName))
                    {
                        result.Add(new ImageEntry(file.FullName, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                stats.Folders++;
            }

            if (result.Count % 256 == 0)
            {
                progress?.Report(new SimilarImageProgress("Listando fotos", result.Count, 0, dir));
            }
        }

        return result;
    }

    /// <summary>
    /// Pasta dentro de uma área protegida do sistema (Windows, Program Files, perfis de navegador...). A política protege
    /// a própria pasta Imagens de ser APAGADA, mas o conteúdo dela é do usuário; por isso testa um arquivo-sonda dentro da pasta.
    /// </summary>
    private static bool IsProtectedFolder(string folder) =>
        ProtectedPaths.Default.Check(Path.Combine(folder, "foto.jpg")).IsProtected;

    /// <summary>
    /// Marca, em cada grupo, as fotos com bytes idênticos aos da sugerida para manter (comparação do conteúdo inteiro,
    /// só entre arquivos do mesmo tamanho). Hardlinks da mesma foto saem do grupo: apagá-los não libera espaço.
    /// </summary>
    internal static List<SimilarImageGroup> MarkIdentical(IReadOnlyList<SimilarImageGroup> groups,
        IProgress<SimilarImageProgress>? progress, CancellationToken ct)
    {
        var result = new List<SimilarImageGroup>(groups.Count);
        int done = 0;
        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            var keep = group.Keep;
            var files = new List<SimilarImageFile> { keep };
            string? keepHash = null;
            var keepId = default((uint, ulong)?);
            foreach (var other in group.Others)
            {
                if (other.Size == keep.Size)
                {
                    keepHash ??= DuplicateFinder.FullHash(keep.Path, ct);
                    if (keepHash is not null && DuplicateFinder.FullHash(other.Path, ct) == keepHash)
                    {
                        keepId ??= DuplicateFinder.TryGetFileId(keep.Path);
                        var otherId = DuplicateFinder.TryGetFileId(other.Path);
                        if (keepId is not null && otherId is not null && keepId == otherId)
                        {
                            continue; // mesmo arquivo físico (hardlink)
                        }

                        other.IsIdenticalToKeep = true;
                    }
                }

                files.Add(other);
            }

            if (files.Count > 1)
            {
                result.Add(files.Count == group.Files.Count ? group : new SimilarImageGroup(files));
            }

            progress?.Report(new SimilarImageProgress("Verificando cópias idênticas", ++done, groups.Count, keep.Path));
        }

        return result;
    }
}

/// <summary>Agrupamento de fotos por distância de Hamming (separado da leitura de arquivos para ser testável).</summary>
public static class SimilarImageGrouper
{
    /// <summary>Diferença máxima de aHash aceita além do limite do dHash (segunda confirmação contra falsos positivos).</summary>
    internal const int AverageSlack = 6;

    /// <summary>
    /// Forma grupos em torno da melhor foto de cada um: a de maior qualidade ainda sem grupo vira a "semente" e leva as
    /// ainda sem grupo a até <paramref name="maxDistance"/> bits dela. Assim toda foto do grupo é parecida com a sugerida
    /// para manter (sem o efeito corrente, em que A~B e B~C juntariam A e C que não se parecem).
    /// </summary>
    public static List<SimilarImageGroup> Group(IReadOnlyList<SimilarImageFile> files, int maxDistance, CancellationToken ct = default)
    {
        var ordered = files.OrderBy(f => f, SimilarImageGroup.KeepOrder).ToArray();
        var index = new HashIndex(ordered.Select(f => f.Hash.DHash).ToArray());
        var assigned = new bool[ordered.Length];
        var groups = new List<SimilarImageGroup>();
        var neighbors = new List<int>();

        for (int i = 0; i < ordered.Length; i++)
        {
            if (assigned[i])
            {
                continue;
            }

            ct.ThrowIfCancellationRequested();
            var seed = ordered[i];
            neighbors.Clear();
            index.Query(seed.Hash.DHash, maxDistance, neighbors,
                j => j != i && !assigned[j] && seed.Hash.AverageDistanceTo(ordered[j].Hash) <= maxDistance + AverageSlack);
            if (neighbors.Count == 0)
            {
                continue;
            }

            neighbors.Sort();
            assigned[i] = true;
            var members = new List<SimilarImageFile>(neighbors.Count + 1) { seed };
            foreach (int j in neighbors)
            {
                assigned[j] = true;
                members.Add(ordered[j]);
            }

            groups.Add(new SimilarImageGroup(members));
        }

        return groups;
    }
}
