using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Headroom.Core.Cleanup.Safety;
using Microsoft.Win32.SafeHandles;

namespace Headroom.Core.Security;

/// <summary>
/// Tritura arquivos e pastas: sobrescreve todo o conteúdo (1 passagem aleatória ou 3: zeros, uns e aleatória),
/// grava no disco, zera o tamanho, renomeia para um nome aleatório e só então apaga.
/// </summary>
/// <remarks>
/// Segurança: tudo passa pelo <see cref="DeletionGuard"/> (lista negra, sem pastas-raiz permitidas, como nas exclusões
/// manuais); links e junctions nunca são seguidos (o atalho sai, o destino fica intacto); arquivos em uso e arquivos com
/// hardlinks (sobrescrever destruiria os dados dos outros nomes) são pulados e relatados. Nada vai para a Lixeira.
/// </remarks>
public sealed class FileShredder
{
    internal const int ChunkSize = 1024 * 1024;

    private readonly DeletionGuard _guard;

    public FileShredder(DeletionGuard? guard = null)
    {
        _guard = guard ?? DeletionGuard.Default;
    }

    public Task<ShredResult> ShredAsync(IReadOnlyList<string> paths, ShredOptions? options = null,
        IProgress<ShredProgress>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Shred(paths, options, progress, cancellationToken), CancellationToken.None);

    public ShredResult Shred(IReadOnlyList<string> paths, ShredOptions? options = null,
        IProgress<ShredProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        int passes = (options?.Passes ?? 1) >= 3 ? 3 : 1;
        var result = new ShredResult();
        var plan = BuildPlan(paths, result, cancellationToken);
        if (cancellationToken.IsCancellationRequested)
        {
            result.Cancelled = true;
            return result;
        }

        long totalBytes = plan.Sum(op => op.Kind == OpKind.File ? op.Size : 0) * passes;
        int totalFiles = plan.Count(op => op.Kind == OpKind.File);
        var state = new RunState(progress, totalBytes, totalFiles, options?.ProgressInterval ?? TimeSpan.FromMilliseconds(100));
        state.Report(string.Empty, force: true);

        foreach (var op in plan)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                result.Cancelled = true;
                break;
            }

            switch (op.Kind)
            {
                case OpKind.File:
                    state.BeginFile(op.Path);
                    ShredFile(op.Path, passes, result, state, cancellationToken);
                    if (!result.Cancelled)
                    {
                        state.EndFile(op.Size * passes);
                    }

                    break;
                case OpKind.Link:
                    RemoveLinkOnly(op.Path, op.IsDirectory, result);
                    break;
                case OpKind.Directory:
                    RemoveDirectoryIfEmpty(op.Path, result);
                    break;
            }

            if (result.Cancelled)
            {
                break;
            }
        }

        state.Report(string.Empty, force: true);
        return result;
    }

    // ---------- Plano ----------

    private enum OpKind { File, Link, Directory }

    private readonly record struct Op(OpKind Kind, string Path, long Size = 0, bool IsDirectory = false);

    private List<Op> BuildPlan(IReadOnlyList<string> paths, ShredResult result, CancellationToken ct)
    {
        var plan = new List<Op>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in paths)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            string path;
            try
            {
                path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                result.AddError(raw, "Caminho inválido.");
                continue;
            }

            if (!seen.Add(path))
            {
                continue;
            }

            var check = _guard.Check(path);
            if (check.IsProtected)
            {
                result.AddProtected(path, check.Reason);
                continue;
            }

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                result.AddNotFound();
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result.AddDenied(path);
                continue;
            }

            bool isDirectory = (attributes & FileAttributes.Directory) != 0;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                plan.Add(new Op(OpKind.Link, path, IsDirectory: isDirectory));
            }
            else if (isDirectory)
            {
                PlanDirectory(path, plan, result, ct);
            }
            else
            {
                plan.Add(new Op(OpKind.File, path, SafeLength(path)));
            }
        }

        return plan;
    }

    private void PlanDirectory(string directory, List<Op> plan, ShredResult result, CancellationToken ct)
    {
        List<FileSystemInfo> entries;
        try
        {
            entries = new DirectoryInfo(directory).EnumerateFileSystemInfos().ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.AddDenied(directory);
            return;
        }

        foreach (var entry in entries)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            var check = _guard.Check(entry.FullName);
            if (check.IsProtected)
            {
                result.AddProtected(entry.FullName, check.Reason);
                continue;
            }

            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                plan.Add(new Op(OpKind.Link, entry.FullName, IsDirectory: entry is DirectoryInfo));
            }
            else if (entry is DirectoryInfo)
            {
                PlanDirectory(entry.FullName, plan, result, ct);
            }
            else
            {
                plan.Add(new Op(OpKind.File, entry.FullName, ((FileInfo)entry).Length));
            }
        }

        // Depois do conteúdo: remove a pasta se ficou vazia (se algo foi pulado, ela continua existindo).
        plan.Add(new Op(OpKind.Directory, directory));
    }

    // ---------- Execução ----------

    private void ShredFile(string path, int passes, ShredResult result, RunState state, CancellationToken ct)
    {
        bool clearedReadOnly = false;
        FileAttributes originalAttributes = default;
        long shreddedLength;
        try
        {
            originalAttributes = File.GetAttributes(path);
            using (var stream = OpenExclusive(path, originalAttributes, ref clearedReadOnly))
            {
                if (QueryLinkCount(stream.SafeFileHandle) > 1)
                {
                    stream.Dispose();
                    RestoreAttributes(path, originalAttributes, clearedReadOnly);
                    result.AddHardLink(path);
                    return;
                }

                shreddedLength = stream.Length;
                try
                {
                    Overwrite(stream, shreddedLength, passes, state.AddBytes, ct);
                    stream.SetLength(0);
                    stream.Flush(true);
                }
                catch (OperationCanceledException)
                {
                    result.Cancelled = true;
                    result.AddInfo($"Interrompido: {path} foi sobrescrito só em parte e não foi removido.");
                    return;
                }
            }

            string finalPath = RenameRandomly(path);
            File.Delete(finalPath);
            result.AddShredded(shreddedLength);
        }
        catch (IOException ex) when (IsSharingViolation(ex))
        {
            RestoreAttributes(path, originalAttributes, clearedReadOnly);
            result.AddInUse(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            result.AddNotFound();
        }
        catch (UnauthorizedAccessException)
        {
            RestoreAttributes(path, originalAttributes, clearedReadOnly);
            result.AddDenied(path);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            result.AddError(path, ex.Message);
        }
    }

    private static FileStream OpenExclusive(string path, FileAttributes attributes, ref bool clearedReadOnly)
    {
        if ((attributes & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            clearedReadOnly = true;
        }

        return new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None, bufferSize: 1,
            FileOptions.WriteThrough);
    }

    private static void RestoreAttributes(string path, FileAttributes original, bool cleared)
    {
        if (!cleared)
        {
            return;
        }

        try
        {
            File.SetAttributes(path, original);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sem como restaurar: o arquivo continua intacto, só sem o atributo somente leitura.
        }
    }

    /// <summary>
    /// Sobrescreve os <paramref name="length"/> primeiros bytes do arquivo com as passagens pedidas
    /// (1: aleatório; 3: zeros, uns, aleatório) e grava tudo no disco ao fim de cada passagem.
    /// </summary>
    internal static void Overwrite(FileStream stream, long length, int passes, Action<long>? onBytes, CancellationToken ct)
    {
        byte[] buffer = new byte[(int)Math.Min(ChunkSize, Math.Max(1, length))];
        var patterns = passes >= 3
            ? new[] { Pattern.Zeros, Pattern.Ones, Pattern.Random }
            : new[] { Pattern.Random };

        foreach (var pattern in patterns)
        {
            if (pattern == Pattern.Zeros)
            {
                Array.Clear(buffer);
            }
            else if (pattern == Pattern.Ones)
            {
                Array.Fill(buffer, (byte)0xFF);
            }

            stream.Position = 0;
            long remaining = length;
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (pattern == Pattern.Random)
                {
                    RandomNumberGenerator.Fill(buffer);
                }

                int chunk = (int)Math.Min(remaining, buffer.Length);
                stream.Write(buffer, 0, chunk);
                remaining -= chunk;
                onBytes?.Invoke(chunk);
            }

            stream.Flush(true);
        }
    }

    /// <summary>Sobrescreve um arquivo no lugar, sem apagá-lo (usado nos testes para conferir o conteúdo).</summary>
    internal static void OverwriteInPlace(string path, int passes, CancellationToken ct = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough);
        Overwrite(stream, stream.Length, passes, null, ct);
    }

    private enum Pattern { Zeros, Ones, Random }

    private static string RenameRandomly(string path)
    {
        string directory = Path.GetDirectoryName(path)!;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            string candidate = Path.Combine(directory, Guid.NewGuid().ToString("N")[..12]);
            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                continue;
            }

            try
            {
                File.Move(path, candidate);
                return candidate;
            }
            catch (IOException)
            {
                // Tenta outro nome; no pior caso apaga com o nome original.
            }
        }

        return path;
    }

    private void RemoveLinkOnly(string path, bool isDirectory, ShredResult result)
    {
        // Links nunca são seguidos: o destino fica intacto; só o atalho sai.
        try
        {
            if (isDirectory)
            {
                Directory.Delete(path, recursive: false);
            }
            else
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                }

                File.Delete(path);
            }

            result.AddLinkRemoved(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.AddError(path, "Não foi possível remover o link: " + ex.Message);
        }
    }

    private static void RemoveDirectoryIfEmpty(string path, ShredResult result)
    {
        try
        {
            var info = new DirectoryInfo(path);
            if (!info.Exists || info.EnumerateFileSystemInfos().Any())
            {
                return;
            }

            if ((info.Attributes & FileAttributes.ReadOnly) != 0)
            {
                info.Attributes &= ~FileAttributes.ReadOnly;
            }

            info.Delete(false);
            result.AddDirectory();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A pasta continua existindo (algo dentro foi pulado): sem problema.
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

    private static bool IsSharingViolation(IOException ex)
    {
        int code = ex.HResult & 0xFFFF;
        return code is 32 or 33;
    }

    /// <summary>Número de nomes (hardlinks) do arquivo; 1 se não der para saber.</summary>
    private static int QueryLinkCount(SafeFileHandle handle) =>
        GetFileInformationByHandle(handle, out var info) ? (int)info.NumberOfLinks : 1;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    /// <summary>BY_HANDLE_FILE_INFORMATION (FILETIMEs como pares de DWORD: alinhamento de 4 bytes).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct ByHandleFileInformation
    {
        [FieldOffset(40)] public uint NumberOfLinks;
    }

    private sealed class RunState(IProgress<ShredProgress>? progress, long totalBytes, int totalFiles, TimeSpan interval)
    {
        private long _bytesDone;
        private long _fileStart;
        private long _lastReportTicks = long.MinValue;

        public int FilesDone;
        public string Current = string.Empty;

        public void BeginFile(string path)
        {
            Current = path;
            _fileStart = _bytesDone;
            Report(path, force: true);
        }

        /// <summary>Fecha o arquivo: arquivos pulados ou menores que o previsto também avançam a barra.</summary>
        public void EndFile(long plannedBytes)
        {
            _bytesDone = _fileStart + plannedBytes;
            FilesDone++;
            Report(Current, force: true);
        }

        public void AddBytes(long bytes)
        {
            _bytesDone += bytes;
            Report(Current, force: false);
        }

        public void Report(string path, bool force)
        {
            if (progress is null)
            {
                return;
            }

            long now = Environment.TickCount64;
            if (!force && _lastReportTicks != long.MinValue && now - _lastReportTicks < interval.TotalMilliseconds)
            {
                return;
            }

            _lastReportTicks = now;
            progress.Report(new ShredProgress(Math.Min(_bytesDone, totalBytes), totalBytes, FilesDone, totalFiles, path));
        }
    }
}
