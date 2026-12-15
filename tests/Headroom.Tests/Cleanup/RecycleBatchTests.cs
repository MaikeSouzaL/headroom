using Headroom.Core.Cleanup.Deletion;
using Headroom.Core.Cleanup.Safety;
using Headroom.Tests.TestHelpers;

namespace Headroom.Tests.Cleanup;

/// <summary>Lixeira em lotes: uma chamada para vários itens, com o que falhar tentado sozinho.</summary>
public class RecycleBatchTests
{
    /// <summary>"Lixeira" falsa com lote: move para uma pasta e registra as chamadas; pode recusar caminhos.</summary>
    private sealed class BatchRecycler(string binPath, Func<string, bool>? refuse = null) : IRecycler
    {
        public List<int> BatchSizes { get; } = new();
        public int SingleCalls { get; private set; }

        public void RecycleFile(string path)
        {
            SingleCalls++;
            Move(path, isDirectory: false);
        }

        public void RecycleDirectory(string path)
        {
            SingleCalls++;
            Move(path, isDirectory: true);
        }

        public void RecycleMany(IReadOnlyList<string> paths)
        {
            BatchSizes.Add(paths.Count);
            foreach (string path in paths)
            {
                if (refuse?.Invoke(path) == true)
                {
                    return; // como o Shell: para no primeiro erro, o resto do lote fica
                }

                Move(path, Directory.Exists(path));
            }
        }

        private void Move(string path, bool isDirectory)
        {
            if (refuse?.Invoke(path) == true)
            {
                throw new IOException("O processo não pode acessar o arquivo porque ele está sendo usado.", unchecked((int)0x80070020));
            }

            string destination = Path.Combine(binPath, Guid.NewGuid().ToString("N"));
            if (isDirectory)
            {
                Directory.Move(path, destination);
            }
            else
            {
                File.Move(path, destination);
            }
        }
    }

    private static DeletionOptions Options(TempDirectory temp) => new()
    {
        Mode = DeletionMode.RecycleBin,
        AllowedRoots = new[] { new AllowedRoot(temp.Combine("alvo")) },
    };

    [Fact]
    public void ManyFiles_GoInBatches_NotOneCallEach()
    {
        using var temp = new TempDirectory();
        var targets = Enumerable.Range(0, 600)
            .Select(i => new DeletionTarget(temp.CreateFile($@"alvo\f{i:D3}.tmp", 10), false))
            .ToList();
        var recycler = new BatchRecycler(temp.CreateDirectory("lixeira"));

        var result = new FileDeleter(recycler: recycler).Delete(targets, Options(temp));

        Assert.Equal(new[] { 256, 256, 88 }, recycler.BatchSizes);
        Assert.Equal(0, recycler.SingleCalls);
        Assert.Equal(600, result.FilesDeleted);
        Assert.Equal(6000, result.BytesDeleted);
        Assert.Empty(Directory.EnumerateFiles(temp.Combine("alvo")));
    }

    [Fact]
    public void ItemThatFailsInTheBatch_IsRetriedAloneAndReported()
    {
        using var temp = new TempDirectory();
        var targets = Enumerable.Range(0, 5)
            .Select(i => new DeletionTarget(temp.CreateFile($@"alvo\f{i}.tmp", 100), false))
            .ToList();
        string stuck = targets[2].Path;
        var recycler = new BatchRecycler(temp.CreateDirectory("lixeira"), refuse: p => p == stuck);

        var result = new FileDeleter(recycler: recycler).Delete(targets, Options(temp));

        // O lote parou no terceiro: o terceiro falha sozinho (em uso); o quarto e o quinto saem sozinhos.
        Assert.Equal(new[] { 5 }, recycler.BatchSizes);
        Assert.Equal(3, recycler.SingleCalls);
        Assert.Equal(1, result.SkippedInUse);
        Assert.Equal(4, result.FilesDeleted);
        Assert.Equal(400, result.BytesDeleted);
        Assert.True(File.Exists(stuck));
    }

    [Fact]
    public void FolderGoingItemByItem_IsRemovedOnlyAfterItsFilesLeave()
    {
        using var temp = new TempDirectory();
        temp.CreateFile(@"alvo\pasta\a.tmp", 100);
        temp.CreateFile(@"alvo\pasta\b.tmp", 200);
        string locked = temp.CreateFile(@"alvo\pasta\travado.tmp", 50);
        var recycler = new BatchRecycler(temp.CreateDirectory("lixeira"));

        DeletionResult result;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = new FileDeleter(recycler: recycler).Delete(
                new[] { new DeletionTarget(temp.Combine("alvo", "pasta"), true) }, Options(temp));
        }

        Assert.Equal(1, result.SkippedInUse);
        Assert.Equal(300, result.BytesDeleted);
        Assert.True(File.Exists(locked));
        Assert.Single(Directory.EnumerateFileSystemEntries(temp.Combine("alvo", "pasta")));
    }

    [Fact]
    public void HardLinksInTheSameBatch_CountOnce_LikeOneByOne()
    {
        using var temp = new TempDirectory();
        string original = temp.CreateFile(@"alvo\original.bin", 1000);
        string link = temp.Combine("alvo", "link.bin");
        TempDirectory.CreateHardLink(link, original);

        var both = new BatchRecycler(temp.CreateDirectory("lixeira1"));
        var result = new FileDeleter(recycler: both).Delete(
            new[] { new DeletionTarget(original, false), new DeletionTarget(link, false) }, Options(temp));
        Assert.Equal(1000, result.BytesDeleted);
        Assert.Equal(2, result.FilesDeleted);

        // O primeiro link falha no lote: a contagem antecipada dele é desfeita e o arquivo conta uma vez, pelo link que
        // saiu (o mesmo resultado da exclusão um a um, sem lote).
        string original2 = temp.CreateFile(@"alvo\original2.bin", 1000);
        string link2 = temp.Combine("alvo", "link2.bin");
        TempDirectory.CreateHardLink(link2, original2);
        var partial = new BatchRecycler(temp.CreateDirectory("lixeira2"), refuse: p => p == original2);
        var result2 = new FileDeleter(recycler: partial).Delete(
            new[] { new DeletionTarget(original2, false), new DeletionTarget(link2, false) }, Options(temp));
        Assert.Equal(1, result2.SkippedInUse);
        Assert.Equal(1, result2.FilesDeleted);
        Assert.Equal(1000, result2.BytesDeleted);
        Assert.True(File.Exists(original2));
        Assert.False(File.Exists(link2));
    }

    [Fact]
    public void ShellDelete_HandlesSeveralPathsInOneCall()
    {
        // Confere a lista de caminhos passada ao Windows (sem tocar na Lixeira: exclusão definitiva de arquivos de teste).
        using var temp = new TempDirectory();
        var files = Enumerable.Range(0, 3).Select(i => temp.CreateFile($@"alvo\shell{i}.tmp", 10)).ToList();
        string folder = temp.CreateDirectory(@"alvo\pasta");
        temp.CreateFile(@"alvo\pasta\dentro.tmp", 10);

        int code = ShellRecycler.ShellDelete(files.Append(folder).ToList(), recycle: false);

        Assert.Equal(0, code);
        Assert.All(files, f => Assert.False(File.Exists(f)));
        Assert.False(Directory.Exists(folder));
    }

    /// <summary>Roda numa thread STA com prazo: se o Windows abrisse uma janela, o teste falharia em vez de travar.</summary>
    private static T WithoutWindowsDialog<T>(Func<T> work)
    {
        var task = StaThread.RunAsync(work);
        Assert.True(task.Wait(TimeSpan.FromSeconds(30)), "Travou: o Windows abriu uma janela (\"Arquivo em Uso\"?).");
        return task.Result;
    }

    [Fact]
    public void ShellRecycler_FileInUse_ThrowsInUse_WithoutDialog()
    {
        using var temp = new TempDirectory();
        string locked = temp.CreateFile(@"alvo\travado.tmp", 10);
        var recycler = new ShellRecycler(recycle: false); // mesmo caminho da Lixeira, sem encher a Lixeira real

        Exception? error;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            error = WithoutWindowsDialog(() => Record.Exception(() => recycler.RecycleFile(locked)));
        }

        var io = Assert.IsType<IOException>(error);
        Assert.Equal(32, io.HResult & 0xFFFF);
        Assert.True(File.Exists(locked));
    }

    [Fact]
    public void FolderWithFileOpenInAnotherProgram_SkipsThatFile_WithoutDialog()
    {
        // Como o cache do Chrome com o navegador aberto: a pasta não sai inteira, o resto sai e o arquivo aberto fica.
        using var temp = new TempDirectory();
        string free = temp.CreateFile(@"alvo\cache\livre.tmp", 100);
        string locked = temp.CreateFile(@"alvo\cache\index", 50);
        var deleter = new FileDeleter(recycler: new ShellRecycler(recycle: false));

        DeletionResult result;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = WithoutWindowsDialog(() =>
                deleter.Delete(new[] { new DeletionTarget(temp.Combine("alvo", "cache"), true) }, Options(temp)));
        }

        Assert.Equal(1, result.SkippedInUse);
        Assert.Equal(0, result.Errors);
        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(free));
    }

    [Fact]
    public void ShellFailureCodes_MapToInUse_Denied_OrError()
    {
        Assert.Equal(32, Assert.IsType<IOException>(ShellRecycler.FailureFor(32, @"C:\x\a")).HResult & 0xFFFF);
        Assert.Equal(33, Assert.IsType<IOException>(ShellRecycler.FailureFor(33, @"C:\x\a")).HResult & 0xFFFF);
        Assert.IsType<UnauthorizedAccessException>(ShellRecycler.FailureFor(0x78, @"C:\x\pasta"));
        Assert.IsType<UnauthorizedAccessException>(ShellRecycler.FailureFor(5, @"C:\x\a"));
        Assert.IsType<PathTooLongException>(ShellRecycler.FailureFor(0x7C, @"C:\" + new string('a', 300)));
        Assert.Contains("0x402", ShellRecycler.FailureFor(0x402, @"C:\x\a").Message);
    }

    [Fact]
    public void CapacityWarning_OnlyWhenItDoesNotFit()
    {
        const long gb = 1L << 30;
        var capacity = new RecycleBinCapacity(MaxBytes: 50 * gb, UsedBytes: 10 * gb, Disabled: false);

        Assert.Null(RecycleBinCapacity.Warning("C:", 30 * gb, capacity));
        Assert.Null(RecycleBinCapacity.Warning("C:", 300 * gb, null));
        Assert.Null(RecycleBinCapacity.Warning("C:", 0, capacity));

        string? overflow = RecycleBinCapacity.Warning("C:", 210 * gb, capacity);
        Assert.NotNull(overflow);
        Assert.Contains("Lixeira do C:", overflow);
        Assert.Contains("não poderá ser restaurado", overflow);

        string? disabled = RecycleBinCapacity.Warning("D:", 1 * gb, capacity with { Disabled = true });
        Assert.Contains("desativada", disabled);
    }

    [Fact]
    public void Capacity_ReadsThisPcWithoutThrowing()
    {
        string root = Path.GetPathRoot(Path.GetTempPath())!;
        var capacity = RecycleBinCapacity.For(root);
        if (capacity is not null)
        {
            Assert.True(capacity.MaxBytes >= 0);
            Assert.True(capacity.UsedBytes >= 0);
        }
    }
}
