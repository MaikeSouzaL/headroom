using Headroom.Core.Cleanup;

namespace Headroom.Tests.Cleanup;

public class CleanupTimeEstimateTests
{
    private static CleanupItem Folder(int files) => new(@"C:\x\pasta", 1000, isDirectory: true, DateTime.Now, files);

    private static CleanupItem File() => new(@"C:\x\a.tmp", 10, isDirectory: false, DateTime.Now);

    [Fact]
    public void ManySmallFolders_AreSlowInTheRecycleBin_FastPermanently()
    {
        // Como o %TEMP%: milhares de pastas pequenas.
        var items = Enumerable.Range(0, 7000).Select(_ => (Folder(20), false));

        var (recycle, permanent) = CleanupTimeEstimate.Total(items, useRecycleBin: true);

        Assert.InRange(recycle.TotalMinutes, 30, 45);
        Assert.InRange(permanent.TotalMinutes, 1, 3);
    }

    [Fact]
    public void HugeFolder_TakesHoursEitherWay()
    {
        // Como o builds-v0 do uv: uma pasta com ~22 milhões de arquivos.
        var (recycle, permanent) = CleanupTimeEstimate.Total(new[] { (Folder(22_000_000), false) }, useRecycleBin: true);

        Assert.True(recycle.TotalHours > 2);
        Assert.True(permanent.TotalHours > 2);
    }

    [Fact]
    public void AlwaysPermanentRules_AndPermanentMode_UseThePermanentCost()
    {
        var items = new[] { (Folder(100), true), (File(), false) };

        var (chosenRecycle, permanent) = CleanupTimeEstimate.Total(items, useRecycleBin: true);
        var (chosenPermanent, _) = CleanupTimeEstimate.Total(items, useRecycleBin: false);

        Assert.Equal(permanent, chosenPermanent);
        Assert.True(chosenRecycle > permanent); // só o arquivo solto foi pela Lixeira
        Assert.True(chosenRecycle.TotalSeconds < 1);
    }
}
