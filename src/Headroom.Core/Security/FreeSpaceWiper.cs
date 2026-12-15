using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Headroom.Core.Security;

/// <summary>
/// Limpa o espaço livre de um disco: grava arquivos de zeros (ou dados aleatórios) numa pasta oculta
/// <c>HeadroomWipe-&lt;guid&gt;</c> até sobrar só uma reserva, depois apaga tudo. Assim o que já foi apagado antes
/// deixa de ser recuperável. A pasta é sempre removida (ao concluir, cancelar ou falhar) e, se o app fechar no meio,
/// <see cref="CleanupLeftovers()"/> a remove na próxima abertura.
/// </summary>
/// <remarks>
/// Em SSDs a sobrescrita não é garantida (nivelamento de desgaste); o TRIM do Windows já torna os dados apagados
/// irrecuperáveis na maioria dos casos.
/// </remarks>
public static partial class FreeSpaceWiper
{
    public const long DefaultReserveBytes = 200L * 1024 * 1024;

    /// <summary>Prefixo da pasta temporária de preenchimento.</summary>
    public const string FolderPrefix = "HeadroomWipe-";

    private const int ChunkSize = 1024 * 1024;
    private const long FreeSpaceCheckInterval = 32L * 1024 * 1024;

    [GeneratedRegex("^HeadroomWipe-[0-9a-f]{32}$", RegexOptions.IgnoreCase)]
    private static partial Regex WipeFolderName();

    public static Task<FreeSpaceWipeResult> WipeAsync(FreeSpaceWipeOptions options,
        IProgress<FreeSpaceWipeProgress>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Wipe(options, progress, cancellationToken), CancellationToken.None);

    public static FreeSpaceWipeResult Wipe(FreeSpaceWipeOptions options,
        IProgress<FreeSpaceWipeProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var result = new FreeSpaceWipeResult();
        var clock = Stopwatch.StartNew();
        string root = Path.GetPathRoot(Path.GetFullPath(options.DriveRoot)) ?? options.DriveRoot;
        string parent = options.TargetFolder ?? root;
        string folder = Path.Combine(parent, FolderPrefix + Guid.NewGuid().ToString("N"));

        try
        {
            long free = AvailableFreeSpace(root);
            long toWrite = Math.Max(0, free - Math.Max(0, options.ReserveBytes));
            if (options.MaxBytes is long max)
            {
                toWrite = Math.Min(toWrite, Math.Max(0, max));
            }

            var reporter = new Reporter(progress, toWrite, clock, options.ProgressInterval);
            reporter.Report(0, force: true);
            if (toWrite == 0)
            {
                result.CleanedUp = true;
                result.Duration = clock.Elapsed;
                return result;
            }

            Directory.CreateDirectory(folder);
            File.SetAttributes(folder, File.GetAttributes(folder) | FileAttributes.Hidden);
            WriteFillFiles(options, root, folder, toWrite, reporter, result, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            result.Cancelled = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            result.Error = ex.Message;
        }
        finally
        {
            result.CleanedUp = DeleteFolder(folder);
            result.Duration = clock.Elapsed;
        }

        return result;
    }

    private static void WriteFillFiles(FreeSpaceWipeOptions options, string root, string folder, long toWrite,
        Reporter reporter, FreeSpaceWipeResult result, CancellationToken ct)
    {
        byte[] buffer = new byte[ChunkSize];
        long fileLimit = Math.Max(ChunkSize, options.FileSizeBytes);
        long sinceCheck = 0;
        int fileIndex = 0;

        while (result.BytesWritten < toWrite)
        {
            ct.ThrowIfCancellationRequested();
            string path = Path.Combine(folder, $"fill-{++fileIndex:D6}.tmp");
            long fileWritten = 0;
            bool full = false;
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1,
                       FileOptions.WriteThrough))
            {
                result.FilesCreated++;
                while (result.BytesWritten < toWrite && fileWritten < fileLimit)
                {
                    ct.ThrowIfCancellationRequested();
                    int chunk = (int)Math.Min(ChunkSize, Math.Min(toWrite - result.BytesWritten, fileLimit - fileWritten));
                    if (options.Pattern == WipePattern.Random)
                    {
                        RandomNumberGenerator.Fill(buffer.AsSpan(0, chunk));
                    }

                    try
                    {
                        stream.Write(buffer, 0, chunk);
                    }
                    catch (IOException ex) when (IsDiskFull(ex))
                    {
                        full = true;
                        break;
                    }

                    fileWritten += chunk;
                    result.BytesWritten += chunk;
                    sinceCheck += chunk;
                    reporter.Report(result.BytesWritten, force: false);

                    // Outros programas também gravam no disco: confere o espaço de tempos em tempos e respeita a reserva.
                    if (sinceCheck >= FreeSpaceCheckInterval)
                    {
                        sinceCheck = 0;
                        if (AvailableFreeSpace(root) <= options.ReserveBytes)
                        {
                            full = true;
                            break;
                        }
                    }
                }

                try
                {
                    stream.Flush(true);
                }
                catch (IOException ex) when (IsDiskFull(ex))
                {
                    full = true;
                }
            }

            if (full)
            {
                break;
            }
        }

        reporter.Report(result.BytesWritten, force: true);
    }

    /// <summary>
    /// Remove as pastas <c>HeadroomWipe-*</c> deixadas por uma limpeza interrompida (app fechado, queda de energia),
    /// procurando na raiz de cada disco fixo. Chame na abertura do app. Devolve quantas pastas foram removidas.
    /// </summary>
    public static int CleanupLeftovers() =>
        CleanupLeftovers(DriveInfo.GetDrives().Where(IsFixedAndReady).Select(d => d.RootDirectory.FullName));

    /// <summary>Remove as pastas <c>HeadroomWipe-*</c> encontradas diretamente dentro de cada pasta indicada.</summary>
    public static int CleanupLeftovers(IEnumerable<string> searchFolders)
    {
        int removed = 0;
        foreach (string parent in searchFolders)
        {
            try
            {
                if (!Directory.Exists(parent))
                {
                    continue;
                }

                foreach (string candidate in Directory.EnumerateDirectories(parent, FolderPrefix + "*"))
                {
                    if (!WipeFolderName().IsMatch(Path.GetFileName(candidate)))
                    {
                        continue;
                    }

                    // Nunca segue links: se o nome for um link, não é uma pasta nossa.
                    if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    if (DeleteFolder(candidate))
                    {
                        removed++;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Disco indisponível ou sem permissão: segue para o próximo.
            }
        }

        return removed;
    }

    private static bool IsFixedAndReady(DriveInfo drive)
    {
        try
        {
            return drive.DriveType == DriveType.Fixed && drive.IsReady;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Apaga a pasta de preenchimento (só se o nome for o nosso). true se ela não existe mais.</summary>
    private static bool DeleteFolder(string folder)
    {
        if (!WipeFolderName().IsMatch(Path.GetFileName(folder)))
        {
            return false;
        }

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!Directory.Exists(folder))
                {
                    return true;
                }

                foreach (string file in Directory.EnumerateFiles(folder))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                    File.Delete(file);
                }

                Directory.Delete(folder, recursive: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100 * (attempt + 1));
            }
        }

        return !Directory.Exists(folder);
    }

    private static long AvailableFreeSpace(string root) => new DriveInfo(root).AvailableFreeSpace;

    /// <summary>ERROR_DISK_FULL (112) ou ERROR_HANDLE_DISK_FULL (39).</summary>
    private static bool IsDiskFull(IOException ex) => (ex.HResult & 0xFFFF) is 112 or 39;

    private sealed class Reporter(IProgress<FreeSpaceWipeProgress>? progress, long total, Stopwatch clock, TimeSpan interval)
    {
        private long _lastTicks = long.MinValue;

        public void Report(long written, bool force)
        {
            if (progress is null)
            {
                return;
            }

            long now = Environment.TickCount64;
            if (!force && _lastTicks != long.MinValue && now - _lastTicks < interval.TotalMilliseconds)
            {
                return;
            }

            _lastTicks = now;
            double seconds = clock.Elapsed.TotalSeconds;
            double speed = seconds > 0.5 ? written / seconds : 0;
            TimeSpan? remaining = speed > 0 && total > written ? TimeSpan.FromSeconds((total - written) / speed) : null;
            progress.Report(new FreeSpaceWipeProgress(written, total, speed, remaining));
        }
    }
}
