using System.Runtime.InteropServices;
using Headroom.Core.Cleanup.Logging;
using Headroom.Core.Cleanup.Rules;
using Headroom.Core.Cleanup.Safety;

namespace Headroom.Core.Cleanup.Deletion;

/// <summary>Envia itens para a Lixeira (abstração para permitir testes sem tocar na Lixeira real).</summary>
public interface IRecycler
{
    void RecycleFile(string path);

    void RecycleDirectory(string path);

    /// <summary>
    /// Manda vários itens (arquivos ou pastas, caminhos completos) numa chamada só. Pode parar no primeiro erro:
    /// quem chama confere depois o que ainda existe e trata esses itens um a um. Padrão: um por um.
    /// </summary>
    void RecycleMany(IReadOnlyList<string> paths)
    {
        foreach (string path in paths)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    RecycleDirectory(path);
                }
                else
                {
                    RecycleFile(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException)
            {
                // Fica para a tentativa individual, que registra o motivo.
            }
        }
    }
}

/// <summary>
/// Lixeira do Windows pelo SHFileOperation, sempre sem janelas. O que não sai (em uso, sem permissão) vira exceção e o
/// <see cref="FileDeleter"/> pula o item ou tenta a pasta item a item. Um item sozinho ia pelo
/// Microsoft.VisualBasic.FileIO com diálogos de erro: uma pasta com arquivo aberto pelo Chrome (que deixa apagar o
/// arquivo, mas não mover a pasta) abria a janela "Arquivo em Uso" do Windows no meio da limpeza.
/// </summary>
public sealed class ShellRecycler : IRecycler
{
    private readonly bool _recycle;

    public ShellRecycler()
        : this(recycle: true)
    {
    }

    /// <param name="recycle">false = o Shell apaga de vez, com o mesmo caminho e as mesmas flags (só para testes).</param>
    internal ShellRecycler(bool recycle) => _recycle = recycle;

    public void RecycleFile(string path) => RecycleOne(path);

    public void RecycleDirectory(string path) => RecycleOne(path);

    /// <summary>
    /// Uma operação de Shell para o lote inteiro: cada chamada custa ~0,2 s, então mandar item por item deixava
    /// pastas como a %TEMP% (milhares de arquivos pequenos) em ~4 itens por segundo. Sem diálogos: o que falhar
    /// continua existindo e o <see cref="FileDeleter"/> tenta de novo, sozinho.
    /// </summary>
    public void RecycleMany(IReadOnlyList<string> paths) => ShellDelete(paths, _recycle);

    private void RecycleOne(string path)
    {
        int code = ShellDelete(new[] { path }, _recycle);
        if (Path.Exists(path))
        {
            throw FailureFor(code, path);
        }
    }

    /// <summary>Exceção equivalente ao código do SHFileOperation: em uso, sem permissão ou outro erro.</summary>
    internal static Exception FailureFor(int code, string path) => code switch
    {
        // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION: o FileDeleter conta como "em uso" e pula.
        32 or 33 => new IOException($"Em uso por outro programa: {path}", unchecked((int)0x80070000) | code),
        // ERROR_ACCESS_DENIED / DE_ACCESSDENIEDSRC (também quando algo dentro da pasta está aberto).
        5 or 0x78 => new UnauthorizedAccessException(
            $"Sem permissão, ou algo dentro está aberto em outro programa (código 0x{code:X}): {path}"),
        _ when path.Length > MaxShellPath => new PathTooLongException(
            $"Caminho longo demais para a Lixeira do Windows; use a exclusão permanente: {path}"),
        _ => new IOException($"O Windows não mandou o item para a Lixeira (código 0x{code:X}): {path}"),
    };

    private const int MaxShellPath = 259;

    /// <summary>FO_DELETE com vários caminhos; <paramref name="recycle"/> = false apaga de vez (usado nos testes).</summary>
    internal static int ShellDelete(IReadOnlyList<string> paths, bool recycle)
    {
        if (paths.Count == 0)
        {
            return 0;
        }

        var operation = new ShFileOpStruct
        {
            wFunc = FoDelete,
            // Lista separada por \0 e terminada em \0\0 (o marshaling acrescenta o último \0).
            pFrom = string.Join('\0', paths) + '\0',
            fFlags = (ushort)(FofSilent | FofNoConfirmation | FofNoErrorUi | FofNoConnectedElements | (recycle ? FofAllowUndo : 0)),
        };
        return SHFileOperationW(ref operation);
    }

    private const uint FoDelete = 0x0003;
    private const int FofSilent = 0x0004;
    private const int FofNoConfirmation = 0x0010;
    private const int FofAllowUndo = 0x0040;
    private const int FofNoErrorUi = 0x0400;
    private const int FofNoConnectedElements = 0x2000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref ShFileOpStruct fileOp);
}

public sealed class DeletionOptions
{
    public DeletionMode Mode { get; init; } = DeletionMode.RecycleBin;

    /// <summary>Pastas onde é permitido apagar (null = exclusão manual: vale só a lista negra).</summary>
    public IReadOnlyList<AllowedRoot>? AllowedRoots { get; init; }

    /// <summary>Libera histórico/cookies/sessões de navegadores (regras opcionais).</summary>
    public bool AllowBrowserPrivacyData { get; init; }

    /// <summary>Rótulo usado no log (ex.: nome da regra).</summary>
    public string? LogLabel { get; init; }
}

/// <summary>
/// Executa exclusões com segurança: passa tudo pelo <see cref="DeletionGuard"/>, nunca entra em
/// junctions/links, pula arquivos em uso (sem travar e sem diálogos), registra cada item no log
/// e devolve um resumo com bytes liberados e itens pulados.
/// </summary>
/// <remarks>
/// Bytes liberados contam cada arquivo uma vez por chamada de <see cref="Delete"/>, como a análise: apagar vários
/// hardlinks do mesmo arquivo (uv, pnpm, conda) não soma o tamanho de novo. Em NTFS local o file ID vem da listagem
/// da pasta (sem abrir o arquivo) ou, para um arquivo indicado diretamente, do próprio teste de exclusão.
/// </remarks>
public sealed class FileDeleter
{
    /// <summary>Itens por chamada à Lixeira (cada chamada tem um custo fixo alto no Windows).</summary>
    internal const int RecycleBatchSize = 256;

    /// <summary>Caminhos deste tamanho ou maiores vão sozinhos (o SHFileOperation não aceita caminhos longos).</summary>
    private const int MaxBatchPathLength = 259;

    private readonly DeletionGuard _guard;
    private readonly IRecycler _recycler;
    private readonly CleanupLog _log;

    public FileDeleter(DeletionGuard? guard = null, IRecycler? recycler = null, CleanupLog? log = null)
    {
        _guard = guard ?? DeletionGuard.Default;
        _recycler = recycler ?? new ShellRecycler();
        _log = log ?? CleanupLog.Null();
    }

    /// <summary>Executa em uma thread STA dedicada (a Lixeira usa a API de Shell do Windows).</summary>
    public Task<DeletionResult> DeleteAsync(IReadOnlyList<DeletionTarget> targets, DeletionOptions options,
        IProgress<DeletionProgress>? progress = null, CancellationToken cancellationToken = default) =>
        StaThread.RunAsync(() => Delete(targets, options, progress, cancellationToken));

    public DeletionResult Delete(IReadOnlyList<DeletionTarget> targets, DeletionOptions options,
        IProgress<DeletionProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var result = new DeletionResult();
        var run = new Run(options, result, cancellationToken);
        if (!string.IsNullOrEmpty(options.LogLabel))
        {
            _log.Section($"{options.LogLabel} ({(options.Mode == DeletionMode.RecycleBin ? "Lixeira" : "exclusão permanente")})");
        }

        for (int i = 0; i < targets.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                result.Cancelled = true;
                _log.Info("Cancelado pelo usuário.");
                break;
            }

            var target = targets[i];
            progress?.Report(new DeletionProgress(i, targets.Count, target.Path, result.BytesDeleted));
            DeleteTarget(target.Path, run);
        }

        Flush(run);
        progress?.Report(new DeletionProgress(targets.Count, targets.Count, string.Empty, result.BytesDeleted));
        return result;
    }

    private void DeleteTarget(string path, Run run)
    {
        var options = run.Options;
        var result = run.Result;
        var check = _guard.Check(path, options.AllowedRoots, options.AllowBrowserPrivacyData);
        if (check.IsProtected)
        {
            result.AddProtected(path, check.Reason);
            _log.Item("BLOQUEADO", 0, path, check.Reason);
            return;
        }

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            result.AddNotFound();
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.AddDenied(path);
            _log.Item("SEM PERMISSÃO", 0, path, ex.Message);
            return;
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            RemoveLinkOnly(path, (attributes & FileAttributes.Directory) != 0, result);
            return;
        }

        if (options.Mode == DeletionMode.RecycleBin && !FileProbe.SupportsRecycleBin(path))
        {
            result.AddNoRecycleBin(path);
            _log.Item("SEM LIXEIRA", 0, path, "Este disco não tem Lixeira; use a exclusão permanente.");
            return;
        }

        if ((attributes & FileAttributes.Directory) != 0)
        {
            string directory;
            try
            {
                directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                result.AddError(path, ex.Message);
                _log.Item("ERRO", 0, path, ex.Message);
                return;
            }

            // Links nunca são seguidos, então tudo dentro da pasta fica no mesmo volume.
            DeleteDirectory(directory, DirectoryReader.LocalNtfsVolume(directory), run);
        }
        else
        {
            DeleteFile(path, SafeLength(path), key: null, run);
        }
    }

    /// <param name="key">Volume e file ID vindos da listagem da pasta; null = descobrir pelo teste de exclusão.</param>
    private void DeleteFile(string path, long size, FileKey? key, Run run)
    {
        var mode = run.Options.Mode;
        var result = run.Result;
        FileIdentity identity = default;
        var probe = key is null ? FileProbe.Probe(path, out identity) : FileProbe.Probe(path);
        switch (probe)
        {
            case ProbeResult.InUse:
                result.AddInUse(path);
                _log.Item("EM USO (PULADO)", size, path);
                return;
            case ProbeResult.AccessDenied:
                result.AddDenied(path);
                _log.Item("SEM PERMISSÃO", size, path);
                return;
            case ProbeResult.NotFound:
                result.AddNotFound();
                return;
        }

        var fileKey = key ?? run.KeyOf(path, identity);
        if (mode == DeletionMode.RecycleBin)
        {
            var pending = PendingRecycle.ForFile(path, size, fileKey, run.Freed);
            if (path.Length > MaxBatchPathLength)
            {
                RecycleFileNow(pending.Undo(run.Freed), run);
            }
            else
            {
                Enqueue(pending, run);
            }

            return;
        }

        try
        {
            ClearReadOnly(path);
            File.Delete(path);
            long freed = run.Count(size, fileKey);
            LogDeletedFile("EXCLUÍDO", path, freed, size);
            result.AddDeletedFile(freed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException)
        {
            RecordFileFailure(path, size, ex, result);
        }
    }

    /// <summary>Um arquivo sozinho para a Lixeira (caminho longo ou item que não saiu no lote).</summary>
    private void RecycleFileNow(PendingRecycle item, Run run)
    {
        try
        {
            _recycler.RecycleFile(item.Path);
            long freed = run.Count(item.Size, item.Key);
            LogDeletedFile("LIXEIRA", item.Path, freed, item.Size);
            run.Result.AddDeletedFile(freed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException)
        {
            RecordFileFailure(item.Path, item.Size, ex, run.Result);
        }
    }

    private void LogDeletedFile(string action, string path, long freed, long size) =>
        _log.Item(action, freed, path, freed == size ? null : "Outro hardlink deste arquivo já foi contado");

    private void RecordFileFailure(string path, long size, Exception ex, DeletionResult result)
    {
        switch (ex)
        {
            case IOException io when IsSharingViolation(io):
                result.AddInUse(path);
                _log.Item("EM USO (PULADO)", size, path);
                break;
            case UnauthorizedAccessException:
                result.AddDenied(path);
                _log.Item("SEM PERMISSÃO", size, path, ex.Message);
                break;
            default:
                result.AddError(path, ex.Message);
                _log.Item("ERRO", size, path, ex.Message);
                break;
        }
    }

    /// <summary>Guarda o item no lote e manda o lote quando ele enche.</summary>
    private void Enqueue(PendingRecycle item, Run run)
    {
        run.Pending.Add(item);
        if (run.Pending.Count >= RecycleBatchSize)
        {
            Flush(run);
        }
    }

    /// <summary>
    /// Manda o lote para a Lixeira numa chamada só e confere item a item: o que sumiu foi para a Lixeira; o que
    /// ainda existe desfaz a contagem antecipada e é tentado sozinho, com o mesmo tratamento de erro de antes.
    /// </summary>
    private void Flush(Run run)
    {
        if (run.Pending.Count == 0)
        {
            return;
        }

        var batch = run.Pending.ToList();
        run.Pending.Clear();
        if (run.Ct.IsCancellationRequested)
        {
            // Cancelado: o que estava no lote fica onde está.
            run.Result.Cancelled = true;
            return;
        }

        try
        {
            _recycler.RecycleMany(batch.Select(b => b.Path).ToList());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or
                                       InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _log.Info($"Lote de {batch.Count} item(ns) não foi inteiro para a Lixeira ({ex.Message}); tentando um a um.");
        }

        foreach (var item in batch)
        {
            if (!Path.Exists(item.Path))
            {
                if (item.IsDirectory)
                {
                    run.Result.AddDeletedDirectory(item.Bytes, item.Files);
                    _log.Item("LIXEIRA (PASTA)", item.Bytes, item.Path, $"{item.Files} arquivo(s)");
                }
                else
                {
                    run.Result.AddDeletedFile(item.Bytes);
                    LogDeletedFile("LIXEIRA", item.Path, item.Bytes, item.Size);
                }

                continue;
            }

            var single = item.Undo(run.Freed);
            if (single.IsDirectory)
            {
                RecycleDirectoryNow(single, run);
            }
            else
            {
                RecycleFileNow(single, run);
            }
        }
    }

    /// <param name="path">Pasta (caminho completo e normalizado).</param>
    /// <param name="volume">Serial do volume NTFS local (file IDs na listagem) ou null.</param>
    private void DeleteDirectory(string path, uint? volume, Run run)
    {
        var options = run.Options;
        var result = run.Result;
        if (options.Mode == DeletionMode.RecycleBin)
        {
            // Se nada dentro da pasta impede, envia a pasta inteira de uma vez (muito mais rápido).
            var survey = FolderSurvey.Run(path, volume,
                p => _guard.Check(p, options.AllowedRoots, options.AllowBrowserPrivacyData).IsProtected,
                run.Freed, ContentWalker.ThreadsFor(path), run.Ct);
            if (survey.Clean)
            {
                var pending = PendingRecycle.ForDirectory(path, survey, volume, run.Freed);
                if (path.Length > MaxBatchPathLength)
                {
                    RecycleDirectoryNow(pending.Undo(run.Freed), run);
                }
                else
                {
                    Enqueue(pending, run);
                }

                return;
            }
        }

        DeleteDirectoryItemByItem(path, volume, run);
    }

    /// <summary>Uma pasta sozinha para a Lixeira; se não der, item a item (pula só o que não pode sair).</summary>
    private void RecycleDirectoryNow(PendingRecycle item, Run run)
    {
        try
        {
            _recycler.RecycleDirectory(item.Path);
            run.Freed.UnionWith(item.Seen!);
            run.Result.AddDeletedDirectory(item.Bytes, item.Files);
            _log.Item("LIXEIRA (PASTA)", item.Bytes, item.Path, $"{item.Files} arquivo(s)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException)
        {
            // Algo mudou entre a verificação e a exclusão: cai para o modo item a item.
            _log.Info($"Pasta não pôde ir inteira para a Lixeira ({ex.Message}); tentando item a item: {item.Path}");
            DeleteDirectoryItemByItem(item.Path, item.Volume, run);
        }
    }

    private void DeleteDirectoryItemByItem(string path, uint? volume, Run run)
    {
        var options = run.Options;
        var result = run.Result;
        List<FolderEntry> entries;
        try
        {
            // Sem cancelamento no meio da listagem: ele é conferido entre os itens, como antes.
            entries = FolderListing.List(path, volume, ref run.Buffer, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.AddDenied(path);
            _log.Item("SEM PERMISSÃO", 0, path, ex.Message);
            return;
        }

        foreach (var entry in entries)
        {
            if (run.Ct.IsCancellationRequested)
            {
                result.Cancelled = true;
                return;
            }

            string full = Path.Join(path, entry.Name);
            var check = _guard.Check(full, options.AllowedRoots, options.AllowBrowserPrivacyData);
            if (check.IsProtected)
            {
                result.AddProtected(full, check.Reason);
                _log.Item("BLOQUEADO", 0, full, check.Reason);
                continue;
            }

            if (entry.IsLink)
            {
                RemoveLinkOnly(full, entry.IsDirectory, result);
                continue;
            }

            if (entry.IsDirectory)
            {
                DeleteDirectory(full, volume, run);
            }
            else
            {
                DeleteFile(full, entry.Length, volume is uint v ? new FileKey(v, entry.FileId) : FileKey.PerPath, run);
            }
        }

        // O que está no lote precisa sair antes de conferir se a pasta ficou vazia.
        Flush(run);

        // Remove a pasta se ficou vazia (pasta vazia não ocupa espaço; não precisa ir para a Lixeira).
        try
        {
            if (!Directory.EnumerateFileSystemEntries(path).Any())
            {
                var info = new DirectoryInfo(path);
                if ((info.Attributes & FileAttributes.ReadOnly) != 0)
                {
                    info.Attributes &= ~FileAttributes.ReadOnly;
                }

                info.Delete(false);
                result.AddDeletedEmptyDirectory();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A pasta continua existindo (ex.: um arquivo em uso ficou dentro): sem problema.
        }
    }

    private void RemoveLinkOnly(string path, bool isDirectory, DeletionResult result)
    {
        // Links nunca são seguidos: o destino fica intacto; só o atalho do sistema de arquivos sai.
        try
        {
            if (isDirectory)
            {
                Directory.Delete(path, recursive: false);
            }
            else
            {
                File.Delete(path);
            }

            result.AddLink(path);
            _log.Item("LINK REMOVIDO", 0, path, "Destino não foi tocado");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.AddLink(path);
            _log.Item("LINK MANTIDO", 0, path, ex.Message);
        }
    }

    private static long SafeLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static void ClearReadOnly(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }
    }

    private static bool IsSharingViolation(IOException ex)
    {
        int code = ex.HResult & 0xFFFF;
        return code is 32 or 33;
    }

    /// <summary>Arquivo pela listagem da pasta: volume e file ID (file ID 0 = conta por caminho).</summary>
    private readonly record struct FileKey(uint Volume, long FileId)
    {
        /// <summary>Sem file ID (outro sistema de arquivos): o caminho conta o tamanho inteiro, como antes.</summary>
        public static readonly FileKey PerPath = new(0, 0);
    }

    /// <summary>
    /// Item que passou em todas as verificações e espera o lote ir para a Lixeira. Já entra contado (bytes e
    /// hardlinks), para que outro link do mesmo arquivo no mesmo lote valha zero; se não sair, <see cref="Undo"/>
    /// desfaz a contagem e ele é tentado sozinho.
    /// </summary>
    private sealed record PendingRecycle(string Path, bool IsDirectory, long Bytes, int Files, long Size, FileKey Key,
        bool CountedKey, HardLinkSet? Seen, uint? Volume)
    {
        public static PendingRecycle ForFile(string path, long size, FileKey key, HardLinkSet freed)
        {
            bool counted = key.FileId != 0 && freed.TryAdd(key.Volume, key.FileId);
            long bytes = key.FileId == 0 || counted ? size : 0;
            return new PendingRecycle(path, false, bytes, 1, size, key, counted, null, null);
        }

        public static PendingRecycle ForDirectory(string path, FolderSurvey.Result survey, uint? volume, HardLinkSet freed)
        {
            freed.UnionWith(survey.Seen);
            int files = (int)Math.Min(int.MaxValue, survey.Files);
            return new PendingRecycle(path, true, survey.Bytes, files, survey.Bytes, default, false, survey.Seen, volume);
        }

        /// <summary>Desfaz a contagem antecipada (o item não saiu no lote e vai ser tentado sozinho).</summary>
        public PendingRecycle Undo(HardLinkSet freed)
        {
            if (CountedKey)
            {
                freed.Remove(Key.Volume, Key.FileId);
            }

            if (Seen is not null)
            {
                freed.ExceptWith(Seen);
            }

            return this with { CountedKey = false };
        }
    }

    /// <summary>Estado de uma chamada de <see cref="Delete"/>.</summary>
    private sealed class Run(DeletionOptions options, DeletionResult result, CancellationToken ct)
    {
        private readonly Dictionary<string, uint?> _ntfsByRoot = new(StringComparer.OrdinalIgnoreCase);

        public DeletionOptions Options { get; } = options;
        public DeletionResult Result { get; } = result;
        public CancellationToken Ct { get; } = ct;

        /// <summary>Arquivos (volume + file ID) já contados como liberados nesta exclusão.</summary>
        public HardLinkSet Freed { get; } = new();

        /// <summary>Itens conferidos esperando a próxima chamada à Lixeira (lote).</summary>
        public List<PendingRecycle> Pending { get; } = new();

        /// <summary>Buffer da listagem nativa (a exclusão item a item roda numa thread só).</summary>
        public byte[]? Buffer;

        /// <summary>Bytes que apagar este caminho libera: zero se outro hardlink do mesmo arquivo já foi contado.</summary>
        public long Count(long size, FileKey key) =>
            key.FileId == 0 || Freed.TryAdd(key.Volume, key.FileId) ? size : 0;

        /// <summary>Chave de um arquivo indicado diretamente, pelo handle do teste de exclusão (só em NTFS local).</summary>
        public FileKey KeyOf(string path, FileIdentity identity)
        {
            if (identity.FileIndex == 0)
            {
                return FileKey.PerPath;
            }

            string? root;
            try
            {
                root = Path.GetPathRoot(Path.GetFullPath(path));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return FileKey.PerPath;
            }

            if (string.IsNullOrEmpty(root))
            {
                return FileKey.PerPath;
            }

            if (!_ntfsByRoot.TryGetValue(root, out uint? volume))
            {
                volume = DirectoryReader.LocalNtfsVolume(root);
                _ntfsByRoot[root] = volume;
            }

            // Serial diferente: o arquivo está atrás de um ponto de montagem de outro volume; conta por caminho.
            return volume == identity.VolumeSerial ? new FileKey(identity.VolumeSerial, identity.FileIndex) : FileKey.PerPath;
        }
    }
}

/// <summary>Executa trabalho em uma thread STA dedicada (exigência de algumas APIs de Shell).</summary>
public static class StaThread
{
    public static Task<T> RunAsync<T>(Func<T> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.SetResult(work());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Headroom STA",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }
}
