using Headroom.Core.Security;
using Headroom.Tests.TestHelpers;

namespace Headroom.Tests.Security;

public class FileShredderTests
{
    private static readonly ShredOptions Fast = new() { ProgressInterval = TimeSpan.Zero };
    private readonly FileShredder _shredder = new();

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void OverwriteInPlace_ReplacesTheWholeContent(int passes)
    {
        using var temp = new TempDirectory();
        byte[] original = new byte[2_500_000];
        new Random(7).NextBytes(original);
        string file = temp.CreateFileWithContent("segredo.bin", original);

        FileShredder.OverwriteInPlace(file, passes);

        byte[] after = File.ReadAllBytes(file);
        Assert.Equal(original.Length, after.Length);
        Assert.NotEqual(original, after);
        // Nenhum bloco de 1 KB do original sobrou no lugar.
        for (int offset = 0; offset < original.Length; offset += 4096)
        {
            Assert.False(original.AsSpan(offset, 64).SequenceEqual(after.AsSpan(offset, 64)), $"Bloco em {offset} não foi sobrescrito");
        }
    }

    [Fact]
    public void Shred_RemovesFile_AndReportsBytes()
    {
        using var temp = new TempDirectory();
        string file = temp.CreateFile("a.txt", 300_000);

        var result = _shredder.Shred([file]);

        Assert.False(File.Exists(file));
        Assert.Equal(1, result.FilesShredded);
        Assert.Equal(300_000, result.BytesShredded);
        Assert.Equal(0, result.TotalSkipped + result.Errors);
        // Nenhum arquivo com nome aleatório ficou para trás.
        Assert.Empty(Directory.GetFileSystemEntries(temp.Path));
    }

    [Fact]
    public void Shred_ThreePasses_RemovesFileAndEmptyAndReadOnlyFiles()
    {
        using var temp = new TempDirectory();
        string readOnly = temp.CreateFile("ro.txt", 5000);
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        string empty = temp.CreateFileWithContent("vazio.txt", []);

        var result = _shredder.Shred([readOnly, empty], new ShredOptions { Passes = 3 });

        Assert.False(File.Exists(readOnly));
        Assert.False(File.Exists(empty));
        Assert.Equal(2, result.FilesShredded);
    }

    [Fact]
    public void Shred_Folder_ShredsEveryFileAndRemovesEmptiedFolders()
    {
        using var temp = new TempDirectory();
        string root = temp.CreateDirectory("alvo");
        temp.CreateFile(Path.Combine("alvo", "a.txt"), 1000);
        temp.CreateFile(Path.Combine("alvo", "sub", "b.txt"), 2000);
        temp.CreateFile(Path.Combine("alvo", "sub", "fundo", "c.txt"), 3000);
        temp.CreateDirectory(Path.Combine("alvo", "vazia"));
        temp.CreateFile("fora.txt", 10);

        var result = _shredder.Shred([root]);

        Assert.False(Directory.Exists(root));
        Assert.True(File.Exists(temp.Combine("fora.txt")));
        Assert.Equal(3, result.FilesShredded);
        Assert.Equal(6000, result.BytesShredded);
        Assert.Equal(4, result.DirectoriesRemoved);
    }

    [Fact]
    public void Shred_ProtectedPath_IsRefused()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string kernel = Path.Combine(windows, "System32", "kernel32.dll");

        var result = _shredder.Shred([kernel, windows, @"C:\"]);

        Assert.Equal(3, result.SkippedProtected);
        Assert.Equal(0, result.FilesShredded);
        Assert.True(File.Exists(kernel));
    }

    [Fact]
    public void Shred_FolderLink_IsRemovedWithoutTouchingTarget()
    {
        using var temp = new TempDirectory();
        using var outside = new TempDirectory();
        string important = outside.CreateFile("importante.txt", 4096, seed: 11);
        byte[] before = File.ReadAllBytes(important);
        string folder = temp.CreateDirectory("pasta");
        temp.CreateFile(Path.Combine("pasta", "x.txt"), 100);
        TempDirectory.CreateJunction(Path.Combine(folder, "atalho"), outside.Path);

        var result = _shredder.Shred([folder]);

        Assert.False(Directory.Exists(folder));
        Assert.Equal(1, result.LinksRemoved);
        Assert.Equal(1, result.FilesShredded);
        Assert.True(File.Exists(important));
        Assert.Equal(before, File.ReadAllBytes(important));
    }

    [Fact]
    public void Shred_JunctionGivenDirectly_IsRemovedWithoutTouchingTarget()
    {
        using var temp = new TempDirectory();
        using var outside = new TempDirectory();
        string important = outside.CreateFile("importante.txt", 4096, seed: 12);
        byte[] before = File.ReadAllBytes(important);
        string link = temp.Combine("atalho");
        TempDirectory.CreateJunction(link, outside.Path);

        var result = _shredder.Shred([link]);

        Assert.False(Directory.Exists(link));
        Assert.Equal(1, result.LinksRemoved);
        Assert.Equal(0, result.FilesShredded);
        Assert.Equal(before, File.ReadAllBytes(important));
    }

    [Fact]
    public void Shred_LockedFile_IsSkippedAndKeptIntact()
    {
        using var temp = new TempDirectory();
        string file = temp.CreateFile("preso.txt", 5000, seed: 3);
        byte[] before = File.ReadAllBytes(file);
        string free = temp.CreateFile("livre.txt", 5000);

        ShredResult result;
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = _shredder.Shred([file, free]);
        }

        Assert.Equal(1, result.SkippedInUse);
        Assert.Equal(1, result.FilesShredded);
        Assert.False(File.Exists(free));
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Fact]
    public void Shred_HardLinkedFile_IsSkippedAndOtherLinkSurvives()
    {
        using var temp = new TempDirectory();
        string file = temp.CreateFile("a.bin", 8000, seed: 5);
        string link = temp.Combine("b.bin");
        TempDirectory.CreateHardLink(link, file);
        byte[] before = File.ReadAllBytes(file);

        var result = _shredder.Shred([file]);

        Assert.Equal(1, result.SkippedHardLinks);
        Assert.Equal(0, result.FilesShredded);
        Assert.True(File.Exists(file));
        Assert.Equal(before, File.ReadAllBytes(link));
        Assert.Contains(result.Messages, m => m.Contains("hardlink", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Shred_MissingPath_IsCountedAsNotFound()
    {
        using var temp = new TempDirectory();

        var result = _shredder.Shred([temp.Combine("nao-existe.txt")]);

        Assert.Equal(1, result.NotFound);
        Assert.Equal(0, result.Errors);
    }

    [Fact]
    public void Shred_CancelledBeforeStart_TouchesNothing()
    {
        using var temp = new TempDirectory();
        string file = temp.CreateFile("a.txt", 1000, seed: 9);
        byte[] before = File.ReadAllBytes(file);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = _shredder.Shred([file], null, null, cts.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Fact]
    public void Shred_CancelledBetweenFiles_StopsAndKeepsRemainingFiles()
    {
        using var temp = new TempDirectory();
        string first = temp.CreateFile("1.txt", 1000);
        string second = temp.CreateFile("2.txt", 1000);
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p =>
        {
            if (p.FilesDone >= 1)
            {
                cts.Cancel();
            }
        });

        var result = _shredder.Shred([first, second], Fast, progress, cts.Token);

        Assert.True(result.Cancelled);
        Assert.False(File.Exists(first));
        Assert.True(File.Exists(second));
    }

    [Fact]
    public void Shred_CancelledBetweenChunks_KeepsPartiallyOverwrittenFile()
    {
        using var temp = new TempDirectory();
        string file = temp.CreateFile("grande.bin", 6L * 1024 * 1024, seed: 21);
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p =>
        {
            if (p.BytesDone > 0)
            {
                cts.Cancel();
            }
        });

        var result = _shredder.Shred([file], Fast, progress, cts.Token);

        Assert.True(result.Cancelled);
        Assert.True(File.Exists(file));
        Assert.Equal(0, result.FilesShredded);
        Assert.Equal(6L * 1024 * 1024, new FileInfo(file).Length);
    }

    [Fact]
    public void Shred_ReportsProgressUpToTheTotal()
    {
        using var temp = new TempDirectory();
        string file = temp.CreateFile("a.bin", 3L * 1024 * 1024);
        var reports = new List<ShredProgress>();

        _shredder.Shred([file], new ShredOptions { Passes = 3, ProgressInterval = TimeSpan.Zero }, new SyncProgress(reports.Add));

        var last = reports[^1];
        Assert.Equal(9L * 1024 * 1024, last.BytesTotal);
        Assert.Equal(last.BytesTotal, last.BytesDone);
        Assert.Equal(1.0, last.Fraction);
    }

    private sealed class SyncProgress(Action<ShredProgress> action) : IProgress<ShredProgress>
    {
        public void Report(ShredProgress value) => action(value);
    }
}
