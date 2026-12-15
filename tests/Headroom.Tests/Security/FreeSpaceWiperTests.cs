using Headroom.Core.Security;
using Headroom.Tests.TestHelpers;

namespace Headroom.Tests.Security;

/// <summary>Todos os testes gravam só numa pasta temporária e com limite pequeno de bytes: nunca enchem o disco.</summary>
public class FreeSpaceWiperTests
{
    private static FreeSpaceWipeOptions Options(TempDirectory temp, long maxBytes, WipePattern pattern = WipePattern.Zeros,
        long fileSize = 1024 * 1024) => new()
    {
        DriveRoot = Path.GetPathRoot(temp.Path)!,
        TargetFolder = temp.Path,
        MaxBytes = maxBytes,
        Pattern = pattern,
        FileSizeBytes = fileSize,
        ProgressInterval = TimeSpan.Zero,
    };

    [Theory]
    [InlineData(WipePattern.Zeros)]
    [InlineData(WipePattern.Random)]
    public void Wipe_WritesUpToTheLimit_ThenRemovesEverything(WipePattern pattern)
    {
        using var temp = new TempDirectory();
        var reports = new List<FreeSpaceWipeProgress>();

        var result = FreeSpaceWiper.Wipe(Options(temp, 3_500_000, pattern), new SyncProgress(reports.Add));

        Assert.Equal(3_500_000, result.BytesWritten);
        Assert.True(result.FilesCreated >= 4);
        Assert.True(result.CleanedUp);
        Assert.False(result.Cancelled);
        Assert.Null(result.Error);
        Assert.Empty(Directory.GetFileSystemEntries(temp.Path));
        Assert.Equal(1.0, reports[^1].Fraction);
        Assert.Equal(3_500_000, reports[^1].BytesToWrite);
    }

    [Fact]
    public void Wipe_Cancelled_StillRemovesFillFiles()
    {
        using var temp = new TempDirectory();
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p =>
        {
            if (p.BytesWritten > 0)
            {
                cts.Cancel();
            }
        });

        var result = FreeSpaceWiper.Wipe(Options(temp, 50L * 1024 * 1024), progress, cts.Token);

        Assert.True(result.Cancelled);
        Assert.True(result.CleanedUp);
        Assert.True(result.BytesWritten < 50L * 1024 * 1024);
        Assert.Empty(Directory.GetFileSystemEntries(temp.Path));
    }

    [Fact]
    public void Wipe_ReserveLargerThanFreeSpace_WritesNothing()
    {
        using var temp = new TempDirectory();
        var options = new FreeSpaceWipeOptions
        {
            DriveRoot = Path.GetPathRoot(temp.Path)!,
            TargetFolder = temp.Path,
            MaxBytes = 5_000_000,
            ReserveBytes = long.MaxValue / 2,
        };

        var result = FreeSpaceWiper.Wipe(options);

        Assert.Equal(0, result.BytesWritten);
        Assert.True(result.CleanedUp);
        Assert.Empty(Directory.GetFileSystemEntries(temp.Path));
    }

    [Fact]
    public void Wipe_InvalidTarget_ReportsErrorAndLeavesNothing()
    {
        using var temp = new TempDirectory();
        string blocker = temp.CreateFile("arquivo.txt", 10);
        var options = new FreeSpaceWipeOptions
        {
            DriveRoot = Path.GetPathRoot(temp.Path)!,
            TargetFolder = blocker, // uma pasta não pode ser criada dentro de um arquivo
            MaxBytes = 1_000_000,
        };

        var result = FreeSpaceWiper.Wipe(options);

        Assert.NotNull(result.Error);
        Assert.Equal(0, result.BytesWritten);
        Assert.DoesNotContain(Directory.GetFileSystemEntries(temp.Path), p => Path.GetFileName(p).StartsWith("HeadroomWipe-"));
    }

    [Fact]
    public void CleanupLeftovers_RemovesOnlyWipeFolders()
    {
        using var temp = new TempDirectory();
        string leftover1 = temp.CreateDirectory("HeadroomWipe-" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(Path.Combine(leftover1, "fill-000001.tmp"), new byte[10_000]);
        string leftover2 = temp.CreateDirectory("HeadroomWipe-" + Guid.NewGuid().ToString("N"));
        File.SetAttributes(leftover2, FileAttributes.Hidden | FileAttributes.Directory);
        string similar = temp.CreateDirectory("HeadroomWipe-minha-pasta");
        string other = temp.CreateDirectory("Documentos");
        temp.CreateFile(Path.Combine("Documentos", "a.txt"), 10);

        int removed = FreeSpaceWiper.CleanupLeftovers([temp.Path]);

        Assert.Equal(2, removed);
        Assert.False(Directory.Exists(leftover1));
        Assert.False(Directory.Exists(leftover2));
        Assert.True(Directory.Exists(similar));
        Assert.True(File.Exists(Path.Combine(other, "a.txt")));
    }

    [Fact]
    public void CleanupLeftovers_DoesNotFollowLinkNamedLikeWipeFolder()
    {
        using var temp = new TempDirectory();
        using var outside = new TempDirectory();
        string important = outside.CreateFile("importante.txt", 100);
        TempDirectory.CreateJunction(temp.Combine("HeadroomWipe-" + Guid.NewGuid().ToString("N")), outside.Path);

        int removed = FreeSpaceWiper.CleanupLeftovers([temp.Path]);

        Assert.Equal(0, removed);
        Assert.True(File.Exists(important));
    }

    [Fact]
    public void CleanupLeftovers_MissingFolder_IsIgnored() =>
        Assert.Equal(0, FreeSpaceWiper.CleanupLeftovers([@"Z:\nao\existe"]));

    private sealed class SyncProgress(Action<FreeSpaceWipeProgress> action) : IProgress<FreeSpaceWipeProgress>
    {
        public void Report(FreeSpaceWipeProgress value) => action(value);
    }
}
