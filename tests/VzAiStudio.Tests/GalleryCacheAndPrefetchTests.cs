using System.Diagnostics;
using VzAiStudio.Core.Gallery;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Segmentation;
using Xunit;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>縮圖快取命中與失效、預讀視窗，以及只有 dirty 才存檔。</summary>
public sealed class GalleryCacheAndPrefetchTests
{
    private readonly ITestOutputHelper _output;

    public GalleryCacheAndPrefetchTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void LruCache_EvictsLeastRecentlyUsed()
    {
        var evicted = new List<string>();
        var cache = new LruCache<string, int>(2, onEvict: (k, _) => evicted.Add(k));
        cache.Set("a", 1);
        cache.Set("b", 2);
        Assert.True(cache.TryGet("a", out var a) && a == 1);
        cache.Set("c", 3);

        Assert.False(cache.TryGet("b", out _));
        Assert.True(cache.TryGet("a", out _));
        Assert.True(cache.TryGet("c", out var c) && c == 3);
        Assert.Equal(["b"], evicted);
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public void ThumbnailCacheKey_ChangesWhenFileIsRewritten()
    {
        var dir = CreateTempDir();
        try
        {
            var path = Path.Combine(dir, "零件 圖.bmp");
            GrayBmpCodec.Write(path, 16, 12, GrayBmpCodec.CreatePattern(16, 12, 1));
            var first = ThumbnailCacheKey.FromFile(path, 96);

            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));
            var second = ThumbnailCacheKey.FromFile(path, 96);
            Assert.NotEqual(first.ToFileName(), second.ToFileName());

            GrayBmpCodec.Write(path, 20, 12, GrayBmpCodec.CreatePattern(20, 12, 2));
            var third = ThumbnailCacheKey.FromFile(path, 96);
            Assert.NotEqual(second.FileSizeBytes, third.FileSizeBytes);
            Assert.NotEqual(second.ToFileName(), third.ToFileName());

            var otherWidth = ThumbnailCacheKey.FromFile(path, 128);
            Assert.NotEqual(third.ToFileName(), otherWidth.ToFileName());
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void DiskThumbnailCache_RoundTripAndClear()
    {
        var dir = CreateTempDir();
        try
        {
            var cache = new DiskThumbnailCache(Path.Combine(dir, "thumbs"));
            var key = ThumbnailCacheKey.FromMetadata(@"C:\data\img 01.bmp", new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), 1234, 128);
            var thumb = new CachedThumbnail
            {
                OriginalWidth = 782,
                OriginalHeight = 582,
                ThumbWidth = 4,
                ThumbHeight = 2,
                PixelFormat = CachedThumbnail.FormatGray8,
                Pixels = [1, 2, 3, 4, 5, 6, 7, 8],
                PixelFormatName = "Gray8",
                BitsPerPixel = 8
            };

            cache.Write(key, thumb);
            Assert.True(cache.TryRead(key, out var loaded));
            Assert.Equal(thumb.Pixels, loaded.Pixels);
            Assert.Equal(782, loaded.OriginalWidth);

            var stale = ThumbnailCacheKey.FromMetadata(@"C:\data\img 01.bmp", new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc), 1234, 128);
            Assert.False(cache.TryRead(stale, out _));

            Assert.True(cache.Clear() >= 1);
            Assert.False(cache.TryRead(key, out _));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void PrefetchWindow_ReturnsNeighborsWithinBounds()
    {
        Assert.Equal([1, 3, 0, 4], PrefetchWindow.NeighborIndices(2, 5, 2));
        Assert.Equal([1], PrefetchWindow.NeighborIndices(0, 2, 2));
        Assert.Empty(PrefetchWindow.NeighborIndices(0, 0, 2));
        Assert.Equal((0, 9), PrefetchWindow.VisibleRangeWithBuffer(2, 5, 20, 4));
        Assert.Equal((0, 4), PrefetchWindow.VisibleRangeWithBuffer(0, 1, 5, 4));
    }

    [Fact]
    public void LatestWinsGate_CancelsPreviousAndIgnoresStaleGeneration()
    {
        var gate = new LatestWinsGate();
        var first = gate.Begin();
        Assert.False(first.Token.IsCancellationRequested);
        var second = gate.Begin();
        Assert.True(first.Token.IsCancellationRequested);
        Assert.False(gate.IsCurrent(first.Generation));
        Assert.True(gate.IsCurrent(second.Generation));
        Assert.False(second.Token.IsCancellationRequested);
        gate.Cancel();
        Assert.True(second.Token.IsCancellationRequested);
    }

    [Fact]
    public void Pipeline_SecondLoadHitsDiskCacheWithoutDecodingAgain()
    {
        var dir = CreateTempDir();
        try
        {
            var image = Path.Combine(dir, "one.bmp");
            GrayBmpCodec.Write(image, 64, 48, GrayBmpCodec.CreatePattern(64, 48, 3));
            var pipeline = new GalleryThumbnailPipeline(new DiskThumbnailCache(Path.Combine(dir, "thumbs")));

            var first = pipeline.LoadGrayBmp(image, 32);
            var afterFirst = pipeline.Stats.Snapshot();
            Assert.Equal(1, afterFirst.Misses);
            Assert.Equal(0, afterFirst.DiskHits);

            pipeline.ClearMemory();
            var second = pipeline.LoadGrayBmp(image, 32);
            var afterSecond = pipeline.Stats.Snapshot();
            Assert.Equal(1, afterSecond.DiskHits);
            Assert.Equal(first.Pixels, second.Pixels);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void Prefetch_LoadsNeighborsOnce_AndSecondSwitchHitsCache()
    {
        var keys = Enumerable.Range(0, 8).Select(i => "img-" + i).ToList();
        var cache = new FullImagePrefetchCache();
        Assert.False(cache.GetOrLoad(keys[3], () => [3], out _));
        int loaded = cache.PrefetchNeighbors(keys, 3, key => [(byte)key[^1]]);
        Assert.Equal(4, loaded);
        Assert.Equal(5, cache.DecodeCount);

        Assert.True(cache.GetOrLoad(keys[4], () => [99], out var hit));
        Assert.Equal((byte)'4', hit[0]);
        Assert.Equal(5, cache.DecodeCount);
    }

    [Fact]
    public void DirtyGate_SkipsCleanSwitch_AndWritesOnlyAfterEdit()
    {
        var gate = new AnnotationDirtySaveGate();
        var writes = 0;
        for (int i = 0; i < 20; i++)
        {
            if (gate.ShouldSave())
                writes++;
        }

        Assert.Equal(0, writes);
        Assert.Equal(0, gate.WriteCount);
        Assert.Equal(20, gate.SkippedCleanCount);

        gate.MarkDirty();
        Assert.True(gate.ShouldSave());
        gate.RecordSuccessfulWrite();
        Assert.Equal(1, gate.WriteCount);
        Assert.False(gate.IsDirty);
        Assert.False(gate.ShouldSave());
    }

    [Fact]
    public void SaveQueue_DoesNotBlockCaller_AndFlushPersistsDirtyCanvas()
    {
        var dir = CreateTempDir();
        try
        {
            var path = Path.Combine(dir, "mask.bin");
            var queue = new AnnotationSaveQueue();
            var started = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            var sw = Stopwatch.StartNew();
            queue.Enqueue(() =>
            {
                started.Set();
                release.Wait();
                File.WriteAllText(path, "saved");
            });
            Assert.True(started.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), "排入存檔不應阻塞呼叫端。");
            Assert.False(File.Exists(path));
            release.Set();
            queue.Flush();
            Assert.Equal("saved", File.ReadAllText(path));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void Measure_ThreeHundredGrayBmps_FirstAndSecondPass()
    {
        const int count = 300;
        const int width = 782;
        const int height = 582;
        const int decodeWidth = 128;
        var dir = CreateTempDir();
        try
        {
            var imageDir = Path.Combine(dir, "images");
            Directory.CreateDirectory(imageDir);
            var paths = new string[count];
            for (int i = 0; i < count; i++)
            {
                paths[i] = Path.Combine(imageDir, $"img_{i:000}.bmp");
                GrayBmpCodec.Write(paths[i], width, height, GrayBmpCodec.CreatePattern(width, height, i));
            }

            var pipeline = new GalleryThumbnailPipeline(new DiskThumbnailCache(Path.Combine(dir, "cache", "thumbs")));
            var visible = PrefetchWindow.VisibleRangeWithBuffer(0, 11, count, 4);
            var first = Stopwatch.StartNew();
            for (int i = visible.Start; i <= visible.EndInclusive; i++)
                pipeline.LoadGrayBmp(paths[i], decodeWidth);
            first.Stop();
            var firstSnap = pipeline.Stats.Snapshot();

            pipeline.ClearMemory();
            pipeline.Stats.Reset();
            var second = Stopwatch.StartNew();
            for (int i = visible.Start; i <= visible.EndInclusive; i++)
                pipeline.LoadGrayBmp(paths[i], decodeWidth);
            second.Stop();
            var secondSnap = pipeline.Stats.Snapshot();

            // 對照：若一次把全部縮圖都解碼（舊行為），第二次應全部命中磁碟快取。
            pipeline.ClearMemory();
            pipeline.Stats.Reset();
            var fullFirst = Stopwatch.StartNew();
            for (int i = 0; i < count; i++)
                pipeline.LoadGrayBmp(paths[i], decodeWidth);
            fullFirst.Stop();
            var fullFirstSnap = pipeline.Stats.Snapshot();
            pipeline.ClearMemory();
            pipeline.Stats.Reset();
            var fullSecond = Stopwatch.StartNew();
            for (int i = 0; i < count; i++)
                pipeline.LoadGrayBmp(paths[i], decodeWidth);
            fullSecond.Stop();
            var fullSecondSnap = pipeline.Stats.Snapshot();

            var fullCache = new FullImagePrefetchCache(16);
            var keys = paths.ToList();
            var switchWatch = Stopwatch.StartNew();
            int switches = 20;
            for (int i = 0; i < switches; i++)
            {
                fullCache.GetOrLoad(keys[i], () => GrayBmpCodec.Read(keys[i]).Pixels, out _);
                fullCache.PrefetchNeighbors(keys, i, key => GrayBmpCodec.Read(key).Pixels);
            }
            switchWatch.Stop();

            var gate = new AnnotationDirtySaveGate();
            int annotationWrites = 0;
            for (int i = 0; i < switches; i++)
            {
                if (gate.ShouldSave())
                    annotationWrites++;
            }

            _output.WriteLine($"第一次開專案，可見縮圖 {visible.EndInclusive - visible.Start + 1} 張：{first.Elapsed.TotalMilliseconds:F1} ms，未命中 {firstSnap.Misses}");
            _output.WriteLine($"第二次開專案（磁碟快取）：{second.Elapsed.TotalMilliseconds:F1} ms，磁碟命中 {secondSnap.DiskHits}，命中率 {secondSnap.HitRate:P0}");
            _output.WriteLine($"全部 {count} 張第一次：{fullFirst.Elapsed.TotalMilliseconds:F1} ms，未命中 {fullFirstSnap.Misses}，磁碟命中 {fullFirstSnap.DiskHits}");
            _output.WriteLine($"全部 {count} 張第二次：{fullSecond.Elapsed.TotalMilliseconds:F1} ms，磁碟命中 {fullSecondSnap.DiskHits}，命中率 {fullSecondSnap.HitRate:P0}");
            _output.WriteLine($"連續換圖 {switches} 張平均：{switchWatch.Elapsed.TotalMilliseconds / switches:F2} ms，解碼次數 {fullCache.DecodeCount}");
            _output.WriteLine($"換 {switches} 張未修改影像的標註寫檔次數：{annotationWrites}");

            Assert.Equal(visible.EndInclusive - visible.Start + 1, firstSnap.Misses);
            Assert.Equal(firstSnap.Misses, secondSnap.DiskHits);
            Assert.Equal(0, secondSnap.Misses);
            Assert.Equal(count, fullSecondSnap.DiskHits);
            Assert.Equal(0, fullSecondSnap.Misses);
            Assert.Equal(0, annotationWrites);
            Assert.True(fullCache.DecodeCount < switches * 5);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "VzAiStudioGalleryTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}
