using System.Diagnostics;
using Headroom.Core.Duplicates;
using Headroom.Tests.TestHelpers;

namespace Headroom.Tests.Duplicates;

public sealed class SimilarImageTests
{
    private static SimilarImageOptions Options(SimilarityLevel level = SimilarityLevel.Close, string? cache = null) =>
        new() { Level = level, MinimumSize = 1, CachePath = cache };

    private static ImageHash HashOf(string path)
    {
        var (hash, _, _, readable) = ImageDecoder.Compute(path);
        Assert.True(readable);
        return hash!.Value;
    }

    private static string[] Names(SimilarImageGroup group) => group.Files.Select(f => f.Name).OrderBy(n => n).ToArray();

    // ---------- Hash ----------

    [Fact]
    public void Hash_IsStable_ForTheSameFile()
    {
        using var temp = new TempDirectory();
        using var scene = TestImages.Scene(1);
        string path = TestImages.SaveJpeg(scene, temp.Combine("a.jpg"));

        Assert.Equal(HashOf(path), HashOf(path));
    }

    [Fact]
    public void Hash_IsEqual_ForTheSameImageInDifferentCopies()
    {
        using var temp = new TempDirectory();
        using var scene = TestImages.Scene(2);
        string a = TestImages.SaveJpeg(scene, temp.Combine("a.jpg"));
        string b = TestImages.SaveJpeg(scene, temp.Combine("sub", "b.jpg"));

        Assert.Equal(HashOf(a), HashOf(b));
    }

    [Fact]
    public void Hash_ReadsOriginalDimensions_AndRespectsExifOrientation()
    {
        using var temp = new TempDirectory();
        using var scene = TestImages.Scene(3, 800, 500);
        string upright = TestImages.SaveJpeg(scene, temp.Combine("upright.jpg"));

        // Guardada deitada (girada 90° no sentido horário) com a marca EXIF 8: o visualizador gira de volta.
        using var rotated = (System.Drawing.Bitmap)scene.Clone();
        rotated.RotateFlip(System.Drawing.RotateFlipType.Rotate90FlipNone);
        string tagged = TestImages.SaveJpeg(rotated, temp.Combine("tagged.jpg"), exifOrientation: 8);

        var a = ImageDecoder.Compute(upright);
        var b = ImageDecoder.Compute(tagged);

        Assert.Equal((800, 500), (a.Width, a.Height));
        Assert.Equal((800, 500), (b.Width, b.Height));
        Assert.True(a.Hash!.Value.DistanceTo(b.Hash!.Value) <= 4);
    }

    [Theory]
    [InlineData(2, 2, 3)] // 1x2 -> hash independente; aqui só confere as dimensões e o mapeamento
    [InlineData(5, 3, 2)]
    public void ApplyOrientation_SwapsDimensionsOnlyForRotations(int orientation, int w, int h)
    {
        var pixels = Enumerable.Range(0, w * h).Select(i => (byte)i).ToArray();
        var (result, rw, rh) = ImageHash.ApplyOrientation(pixels, w, h, orientation);

        Assert.Equal(w * h, result.Length);
        Assert.Equal(orientation >= 5 ? (h, w) : (w, h), (rw, rh));
        Assert.Equal(pixels.OrderBy(x => x), result.OrderBy(x => x)); // só reordena pixels
    }

    [Fact]
    public void ApplyOrientation_Rotate90_MapsCornersLikeExif6()
    {
        // 3x2:  0 1 2 / 3 4 5. Girar 90° no sentido horário (EXIF 6) dá 2x3:  3 0 / 4 1 / 5 2.
        byte[] pixels = { 0, 1, 2, 3, 4, 5 };
        var (result, w, h) = ImageHash.ApplyOrientation(pixels, 3, 2, 6);

        Assert.Equal((2, 3), (w, h));
        Assert.Equal(new byte[] { 3, 0, 4, 1, 5, 2 }, result);
    }

    [Fact]
    public void FromGray_RejectsFlatImages()
    {
        var flat = new byte[160 * 120];
        Array.Fill(flat, (byte)128);

        Assert.Null(ImageHash.FromGray(flat, 160, 120));
    }

    // ---------- Miniaturas ----------

    [Fact]
    public void LoadThumbnail_IsSmall_Frozen_AndUpright()
    {
        using var temp = new TempDirectory();
        using var scene = TestImages.Scene(4, 1600, 1000);
        using var rotated = (System.Drawing.Bitmap)scene.Clone();
        rotated.RotateFlip(System.Drawing.RotateFlipType.Rotate90FlipNone); // guardada em pé (1000x1600)
        string path = TestImages.SaveJpeg(rotated, temp.Combine("a.jpg"), exifOrientation: 8); // EXIF manda girar de volta

        var thumbnail = ImageDecoder.LoadThumbnail(path, 240);

        Assert.NotNull(thumbnail);
        Assert.True(thumbnail!.IsFrozen); // pode ser usada na thread da interface
        Assert.True(Math.Max(thumbnail.PixelWidth, thumbnail.PixelHeight) <= 240); // reduzida, não a foto inteira
        Assert.True(thumbnail.PixelWidth > thumbnail.PixelHeight); // orientação EXIF aplicada: volta a ser paisagem
    }

    [Fact]
    public void LoadThumbnail_ReturnsNull_ForUnreadableFiles()
    {
        using var temp = new TempDirectory();
        string path = temp.CreateFile("lixo.jpg", 5_000, seed: 9);

        Assert.Null(ImageDecoder.LoadThumbnail(path));
        Assert.Null(ImageDecoder.LoadThumbnail(temp.Combine("nao-existe.jpg")));
    }

    // ---------- Agrupamento por sensibilidade ----------

    private sealed record Library(string Original, string Resized, string Recompressed, string Brighter, string Cropped, string HeavilyCropped, string[] Others);

    private static Library BuildLibrary(TempDirectory temp)
    {
        using var scene = TestImages.Scene(5);
        string original = TestImages.SaveJpeg(scene, temp.Combine("original.jpg"), 92);
        using var small = TestImages.Resize(scene, 600, 400);
        string resized = TestImages.SavePng(small, temp.Combine("redimensionada.png"));
        string recompressed = TestImages.SaveJpeg(scene, temp.Combine("recomprimida.jpg"), 25);
        using var bright = TestImages.Adjust(scene, 1.06f, 0.02f);
        string brighter = TestImages.SaveJpeg(bright, temp.Combine("clareada.jpg"), 90);
        using var cropped = TestImages.Crop(scene, 0.05);
        string croppedPath = TestImages.SaveJpeg(cropped, temp.Combine("cortada.jpg"), 90);
        using var heavy = TestImages.Crop(scene, 0.25);
        string heavyPath = TestImages.SaveJpeg(heavy, temp.Combine("muito-cortada.jpg"), 90);

        var others = new List<string>();
        foreach (int seed in new[] { 11, 12, 13, 14 })
        {
            using var other = TestImages.Scene(seed);
            others.Add(TestImages.SaveJpeg(other, temp.Combine($"outra{seed}.jpg")));
        }

        return new Library(original, resized, recompressed, brighter, croppedPath, heavyPath, others.ToArray());
    }

    [Theory]
    [InlineData(SimilarityLevel.VeryClose)]
    [InlineData(SimilarityLevel.Close)]
    [InlineData(SimilarityLevel.Loose)]
    public async Task Finder_GroupsResizedAndRecompressed_AtEverySensitivity_AndLeavesDifferentAlone(SimilarityLevel level)
    {
        using var temp = new TempDirectory();
        var lib = BuildLibrary(temp);

        var result = await new SimilarImageFinder().FindAsync(new[] { temp.Path }, Options(level));

        var group = Assert.Single(result.Groups, g => g.Files.Any(f => f.Name == "original.jpg"));
        Assert.Contains("redimensionada.png", Names(group));
        Assert.Contains("recomprimida.jpg", Names(group));
        foreach (string other in lib.Others)
        {
            Assert.DoesNotContain(Path.GetFileName(other), result.Groups.SelectMany(g => g.Files).Select(f => f.Name));
        }
    }

    [Theory]
    [InlineData(SimilarityLevel.Close)]
    [InlineData(SimilarityLevel.Loose)]
    public async Task Finder_GroupsSlightlyBrighterCopy_FromCloseUp(SimilarityLevel level)
    {
        using var temp = new TempDirectory();
        BuildLibrary(temp);

        var result = await new SimilarImageFinder().FindAsync(new[] { temp.Path }, Options(level));

        var group = Assert.Single(result.Groups, g => g.Files.Any(f => f.Name == "original.jpg"));
        Assert.Contains("clareada.jpg", Names(group));
    }

    [Fact]
    public async Task Finder_GroupsSlightCrop_AtTheLooseLevel_ButNotAHeavyCrop()
    {
        using var temp = new TempDirectory();
        BuildLibrary(temp);

        var loose = await new SimilarImageFinder().FindAsync(new[] { temp.Path }, Options(SimilarityLevel.Loose));

        var names = loose.Groups.SelectMany(g => g.Files).Select(f => f.Name).ToList();
        Assert.Contains("cortada.jpg", names);
        Assert.DoesNotContain("muito-cortada.jpg", names);
    }

    [Fact]
    public async Task Finder_MoreSensitivity_NeverFindsFewerPhotosInGroups()
    {
        using var temp = new TempDirectory();
        BuildLibrary(temp);

        int Grouped(SimilarImageResult r) => r.Groups.Sum(g => g.Files.Count);
        var a = await new SimilarImageFinder().FindAsync(new[] { temp.Path }, Options(SimilarityLevel.VeryClose));
        var b = await new SimilarImageFinder().FindAsync(new[] { temp.Path }, Options(SimilarityLevel.Close));
        var c = await new SimilarImageFinder().FindAsync(new[] { temp.Path }, Options(SimilarityLevel.Loose));

        Assert.True(Grouped(a) <= Grouped(b) && Grouped(b) <= Grouped(c));
    }

    [Fact]
    public async Task Finder_SuggestsLargestResolutionAsKeep_AndOthersReclaimBytes()
    {
        using var temp = new TempDirectory();
        BuildLibrary(temp);

        var result = await new SimilarImageFinder().FindAsync(new[] { temp.Path }, Options(SimilarityLevel.Close));

        var group = Assert.Single(result.Groups, g => g.Files.Any(f => f.Name == "original.jpg"));
        Assert.Equal("original.jpg", group.Keep.Name); // 1200x800 contra 600x400
        Assert.Equal((1200, 800), (group.Keep.Width, group.Keep.Height));
        Assert.Equal(group.Others.Sum(f => f.Size), group.ReclaimableBytes);
        Assert.Equal(result.Groups.Sum(g => g.ReclaimableBytes), result.ReclaimableBytes);
    }

    // ---------- Regra de sugestão ----------

    private static SimilarImageFile File(string name, int w, int h, long size, int ageDays = 0, int creationDays = 0) =>
        new($@"C:\fotos\{name}", size, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(-ageDays),
            new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(-creationDays), w, h, new ImageHash(0, 0));

    [Fact]
    public void KeepOrder_PrefersResolution_ThenSize_ThenOldest()
    {
        var bigger = File("grande", 4000, 3000, 1_000);
        var heavier = File("pesada", 2000, 1500, 9_000);
        var heavierOld = File("pesada-antiga", 2000, 1500, 9_000, ageDays: 30);
        var smaller = File("pequena", 1000, 750, 50_000);

        var ordered = new[] { smaller, heavier, bigger, heavierOld }.OrderBy(f => f, SimilarImageGroup.KeepOrder).Select(f => f.Name).ToArray();

        Assert.Equal(new[] { "grande", "pesada-antiga", "pesada", "pequena" }, ordered);
    }

    [Fact]
    public void Group_FirstFileIsAlwaysTheSuggestedKeep()
    {
        var files = new[]
        {
            File("b", 1000, 1000, 10), File("a", 2000, 2000, 5), File("c", 1000, 1000, 20),
        };

        var groups = SimilarImageGrouper.Group(files, 4);

        var group = Assert.Single(groups);
        Assert.Equal("a", group.Keep.Name);
        Assert.Equal(new[] { "a", "c", "b" }, group.Files.Select(f => f.Name));
    }

    // ---------- Complexidade do agrupamento ----------

    private static ulong NextUInt64(Random random) => ((ulong)random.NextInt64() << 1) ^ (ulong)random.NextInt64();

    private static List<SimilarImageFile> RandomFiles(int count, int seed, int planted = 0)
    {
        var random = new Random(seed);
        var files = new List<SimilarImageFile>(count);
        for (int i = 0; i < count; i++)
        {
            files.Add(new SimilarImageFile($@"C:\f\{i}.jpg", 1000 + i, DateTime.UnixEpoch, DateTime.UnixEpoch,
                1000 + random.Next(2000), 1000 + random.Next(2000), new ImageHash(NextUInt64(random), NextUInt64(random))));
        }

        // Quase-cópias plantadas: alguns bits do dHash alterados.
        for (int i = 0; i < planted; i++)
        {
            var source = files[random.Next(count)];
            ulong d = source.Hash.DHash;
            for (int bit = 0; bit < random.Next(1, 4); bit++)
            {
                d ^= 1UL << random.Next(64);
            }

            files.Add(new SimilarImageFile($@"C:\f\p{i}.jpg", 500 + i, DateTime.UnixEpoch, DateTime.UnixEpoch,
                800, 800, new ImageHash(d, source.Hash.AHash)));
        }

        return files;
    }

    /// <summary>Referência O(n²) com a mesma regra de agrupamento do algoritmo indexado.</summary>
    private static List<string[]> BruteForce(List<SimilarImageFile> files, int maxDistance)
    {
        var ordered = files.OrderBy(f => f, SimilarImageGroup.KeepOrder).ToList();
        var assigned = new bool[ordered.Count];
        var result = new List<string[]>();
        for (int i = 0; i < ordered.Count; i++)
        {
            if (assigned[i])
            {
                continue;
            }

            var members = new List<string> { ordered[i].Path };
            for (int j = i + 1; j < ordered.Count; j++)
            {
                if (!assigned[j] && ordered[i].Hash.DistanceTo(ordered[j].Hash) <= maxDistance &&
                    ordered[i].Hash.AverageDistanceTo(ordered[j].Hash) <= maxDistance + SimilarImageGrouper.AverageSlack)
                {
                    assigned[j] = true;
                    members.Add(ordered[j].Path);
                }
            }

            if (members.Count > 1)
            {
                assigned[i] = true;
                result.Add(members.ToArray());
            }
        }

        return result;
    }

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(12)]
    public void Group_MatchesBruteForce_OnRandomHashesWithPlantedNearCopies(int maxDistance)
    {
        var files = RandomFiles(1500, seed: 42, planted: 300);

        var fast = SimilarImageGrouper.Group(files, maxDistance).Select(g => g.Files.Select(f => f.Path).ToArray()).ToList();
        var slow = BruteForce(files, maxDistance);

        Assert.Equal(slow.Count, fast.Count);
        Assert.True(fast.Count >= 200); // as cópias plantadas realmente foram achadas
        for (int i = 0; i < slow.Count; i++)
        {
            Assert.Equal(slow[i], fast[i]);
        }
    }

    [Fact]
    public void Group_2000RandomHashes_IsFast()
    {
        var files = RandomFiles(2000, seed: 1);

        var stopwatch = Stopwatch.StartNew();
        var groups = SimilarImageGrouper.Group(files, 12);

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Levou {stopwatch.Elapsed}");
        Assert.True(groups.Count < 20); // hashes aleatórios quase nunca ficam a 12 bits
    }

    [Fact]
    public void Group_50000RandomHashes_ScalesBetterThanQuadratic()
    {
        var files = RandomFiles(50_000, seed: 7, planted: 2_000);

        var stopwatch = Stopwatch.StartNew();
        var groups = SimilarImageGrouper.Group(files, 12);

        // 50 mil^2 / 2 = 1,25 bilhão de comparações: o índice precisa ficar muito abaixo disso.
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(20), $"Levou {stopwatch.Elapsed}");
        Assert.True(groups.Count >= 1_500);
    }

    // ---------- Arquivos, filtros e cache ----------

    [Fact]
    public async Task Finder_SkipsSmallFilesNonImagesAndCountsUnreadable()
    {
        using var temp = new TempDirectory();
        using var scene = TestImages.Scene(21, 400, 300);
        TestImages.SaveJpeg(scene, temp.Combine("a.jpg"));
        TestImages.SaveJpeg(scene, temp.Combine("b.jpg"));
        temp.CreateFile("texto.txt", 50_000);                 // não é imagem
        temp.CreateFile("corrompida.jpg", 30_000, seed: 3);   // extensão de imagem, conteúdo lixo
        temp.CreateFile("icone.png", 500, seed: 4);           // abaixo do mínimo

        var result = await new SimilarImageFinder().FindAsync(new[] { temp.Path },
            new SimilarImageOptions { MinimumSize = 4 * 1024, Level = SimilarityLevel.Close });

        Assert.Equal(3, result.ImagesFound); // a.jpg, b.jpg e corrompida.jpg
        Assert.Equal(1, result.Unreadable);
        Assert.Single(result.Groups);
    }

    [Fact]
    public async Task Finder_DoesNotFollowJunctions_OrCountFilesTwice()
    {
        using var outside = new TempDirectory();
        using var temp = new TempDirectory();
        using var scene = TestImages.Scene(22, 400, 300);
        TestImages.SaveJpeg(scene, outside.Combine("fora.jpg"));
        TestImages.SaveJpeg(scene, temp.Combine("dentro.jpg"));
        TempDirectory.CreateJunction(temp.Combine("atalho"), outside.Path);

        // A pasta e uma subpasta dela escolhidas juntas não repetem arquivos.
        var result = await new SimilarImageFinder().FindAsync(new[] { temp.Path, temp.Path }, Options());

        Assert.Equal(1, result.ImagesFound);
        Assert.Empty(result.Groups);
        Assert.True(File2Exists(outside.Combine("fora.jpg"))); // o conteúdo do destino não foi tocado
    }

    private static bool File2Exists(string path) => System.IO.File.Exists(path);

    [Fact]
    public async Task Finder_RefusesAJunctionChosenAsTheStartingFolder()
    {
        using var outside = new TempDirectory();
        using var temp = new TempDirectory();
        using var scene = TestImages.Scene(23, 400, 300);
        TestImages.SaveJpeg(scene, outside.Combine("fora.jpg"));
        string link = temp.Combine("atalho");
        TempDirectory.CreateJunction(link, outside.Path);

        var result = await new SimilarImageFinder().FindAsync(new[] { link }, Options());

        Assert.Equal(0, result.ImagesFound);
        Assert.Equal(1, result.SkippedFolders);
    }

    [Fact]
    public async Task Finder_SkipsProtectedSystemFolders()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string system32 = Path.Combine(windows, "System32");

        var result = await new SimilarImageFinder().FindAsync(new[] { system32 }, Options());

        Assert.Equal(0, result.ImagesFound);
        Assert.Equal(1, result.SkippedFolders);
    }

    [Fact]
    public async Task Finder_MarksByteIdenticalCopies_AndDropsHardLinks()
    {
        using var temp = new TempDirectory();
        using var scene = TestImages.Scene(24, 800, 600);
        string original = TestImages.SaveJpeg(scene, temp.Combine("a.jpg"));
        System.IO.File.Copy(original, temp.Combine("copia.jpg"));
        TempDirectory.CreateHardLink(temp.Combine("link.jpg"), original);
        using var small = TestImages.Resize(scene, 400, 300);
        TestImages.SaveJpeg(small, temp.Combine("menor.jpg"));

        var result = await new SimilarImageFinder().FindAsync(new[] { temp.Path }, Options());

        var group = Assert.Single(result.Groups);
        var byName = group.Files.ToDictionary(f => f.Name);
        Assert.Equal("a.jpg", group.Keep.Name); // desempate por caminho: a.jpg e link.jpg são o mesmo arquivo; a.jpg vem antes
        Assert.True(byName["copia.jpg"].IsIdenticalToKeep);
        Assert.False(byName["menor.jpg"].IsIdenticalToKeep);
        Assert.DoesNotContain("link.jpg", byName.Keys); // hardlink do que ficará: apagá-lo não libera nada
    }

    [Fact]
    public async Task Finder_SecondScanUsesTheCache_AndFindsTheSameGroups()
    {
        using var temp = new TempDirectory();
        BuildLibrary(temp);
        using var cacheDir = new TempDirectory();
        string cache = cacheDir.Combine("hashes.bin");

        var first = await new SimilarImageFinder().FindAsync(new[] { temp.Path }, Options(cache: cache));
        var second = await new SimilarImageFinder().FindAsync(new[] { temp.Path }, Options(cache: cache));

        Assert.Equal(0, first.FromCache);
        Assert.Equal(first.ImagesFound, second.FromCache);
        Assert.Equal(
            first.Groups.Select(g => string.Join("|", g.Files.Select(f => f.Path))),
            second.Groups.Select(g => string.Join("|", g.Files.Select(f => f.Path))));
    }

    [Fact]
    public async Task Finder_CacheIsInvalidatedWhenTheFileChanges()
    {
        using var temp = new TempDirectory();
        using var cacheDir = new TempDirectory();
        string cache = cacheDir.Combine("hashes.bin");
        using var scene = TestImages.Scene(25, 400, 300);
        string path = TestImages.SaveJpeg(scene, temp.Combine("a.jpg"));
        await new SimilarImageFinder().FindAsync(new[] { temp.Path }, Options(cache: cache));

        using var other = TestImages.Scene(26, 400, 300);
        TestImages.SaveJpeg(other, path);
        var result = await new SimilarImageFinder().FindAsync(new[] { temp.Path }, Options(cache: cache));

        Assert.Equal(0, result.FromCache);
    }

    [Fact]
    public async Task Finder_CorruptCacheFileIsIgnored()
    {
        using var temp = new TempDirectory();
        using var cacheDir = new TempDirectory();
        string cache = cacheDir.CreateFileWithContent("hashes.bin", new byte[] { 1, 2, 3, 4, 5, 6, 7 });
        using var scene = TestImages.Scene(27, 400, 300);
        TestImages.SaveJpeg(scene, temp.Combine("a.jpg"));
        TestImages.SaveJpeg(scene, temp.Combine("b.jpg"));

        var result = await new SimilarImageFinder().FindAsync(new[] { temp.Path }, Options(cache: cache));

        Assert.Single(result.Groups);
        Assert.Equal(0, result.FromCache);
    }

    // ---------- Progresso e cancelamento ----------

    [Fact]
    public async Task Finder_ReportsProgressUpToTheTotal()
    {
        using var temp = new TempDirectory();
        for (int i = 0; i < 6; i++)
        {
            using var scene = TestImages.Scene(30 + i, 300, 200);
            TestImages.SaveJpeg(scene, temp.Combine($"{i}.jpg"));
        }

        var reports = new List<SimilarImageProgress>();
        var progress = new SyncProgress<SimilarImageProgress>(reports.Add);
        await new SimilarImageFinder().FindAsync(new[] { temp.Path }, Options(), progress);

        var analyzing = reports.Where(r => r.Stage == "Analisando fotos").ToList();
        Assert.Equal(6, analyzing.Max(r => r.Total));
        Assert.Equal(6, analyzing.Max(r => r.Processed));
    }

    [Fact]
    public async Task Finder_CancelsBeforeStarting()
    {
        using var temp = new TempDirectory();
        using var scene = TestImages.Scene(40, 300, 200);
        TestImages.SaveJpeg(scene, temp.Combine("a.jpg"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new SimilarImageFinder().FindAsync(new[] { temp.Path }, Options(), null, cts.Token));
    }

    [Fact]
    public async Task Finder_CancelsInTheMiddleOfTheAnalysis_KeepingWhatWasHashedInTheCache()
    {
        using var temp = new TempDirectory();
        using var cacheDir = new TempDirectory();
        string cache = cacheDir.Combine("hashes.bin");
        for (int i = 0; i < 40; i++)
        {
            using var scene = TestImages.Scene(50 + i, 300, 200);
            TestImages.SaveJpeg(scene, temp.Combine($"{i}.jpg"));
        }

        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress<SimilarImageProgress>(p =>
        {
            if (p.Stage == "Analisando fotos" && p.Processed >= 8)
            {
                cts.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new SimilarImageFinder().FindAsync(new[] { temp.Path },
                new SimilarImageOptions { MinimumSize = 1, CachePath = cache, MaxParallelism = 2 }, progress, cts.Token));

        Assert.True(System.IO.File.Exists(cache));
        var resumed = await new SimilarImageFinder().FindAsync(new[] { temp.Path }, Options(cache: cache));
        Assert.True(resumed.FromCache >= 8);
    }

    /// <summary>IProgress síncrono (Progress&lt;T&gt; posta no SynchronizationContext e os testes não esperam por isso).</summary>
    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        private readonly object _gate = new();

        public void Report(T value)
        {
            lock (_gate)
            {
                handler(value);
            }
        }
    }
}
