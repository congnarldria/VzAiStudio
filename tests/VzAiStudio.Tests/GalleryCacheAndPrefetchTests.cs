using System.Diagnostics;
using VzAiStudio.Core.Gallery;
using VzAiStudio.Core.Imaging;
using Xunit;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>圖庫 LRU、磁碟縮圖快取鍵、失效、預讀視窗與取消邏輯。</summary>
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
    public void GrayBmp_StrideAndThumbnail_DoNotReadPastRowPadding()
    {
        var dir = CreateTempDir();
        try
        {
            // 寬度 5 會產生 stride=8 的填充，用來確認不會把填充位元組當成像素。
            var path = Path.Combine(dir, "stride.bmp");
            var pixels = GrayBmpCodec.CreatePattern(5, 3, 9);
            GrayBmpCodec.Write(path, 5, 3, pixels);
            var read = GrayBmpCodec.Read(path);
            Assert.Equal(5, read.Width);
            Assert.Equal(3, read.Height);
            Assert.Equal(pixels, read.Pixels);
            Assert.Equal(8, GrayBmpCodec.Stride(5));

            var thumb = GrayBmpThumbnail.Create(path, 4);
            Assert.Equal(5, thumb.OriginalWidth);
            Assert.Equal(3, thumb.OriginalHeight);
            Assert.True(thumb.ThumbWidth <= 4);
            Assert.Equal(CachedThumbnail.FormatGray8, thumb.PixelFormat);
            Assert.Equal(thumb.ThumbWidth * thumb.ThumbHeight, thumb.Pixels.Length);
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
    public void Measure_FiveHundredGrayBmps_FirstAndSecondPass()
    {
        const int count = 500;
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

            var pipeline = new GalleryThumbnailPipeline(new DiskThumbnailCache(Path.Combine(dir, "thumbs")));
            var first = Stopwatch.StartNew();
            for (int i = 0; i < count; i++)
                pipeline.LoadGrayBmp(paths[i], decodeWidth);
            first.Stop();
            var firstSnap = pipeline.Stats.Snapshot();

            pipeline.ClearMemory();
            pipeline.Stats.Reset();
            var second = Stopwatch.StartNew();
            for (int i = 0; i < count; i++)
                pipeline.LoadGrayBmp(paths[i], decodeWidth);
            second.Stop();
            var secondSnap = pipeline.Stats.Snapshot();

            _output.WriteLine($"第一次載入 {count} 張 {width}×{height} 灰階 BMP：{first.Elapsed.TotalMilliseconds:F1} ms，未命中 {firstSnap.Misses}，平均解碼 {firstSnap.AverageDecodeMs:F2} ms");
            _output.WriteLine($"第二次載入（清記憶體、留磁碟快取）：{second.Elapsed.TotalMilliseconds:F1} ms，磁碟命中 {secondSnap.DiskHits}，命中率 {secondSnap.HitRate:P0}");

            Assert.Equal(count, firstSnap.Misses);
            Assert.Equal(count, firstSnap.DecodeCount);
            Assert.Equal(count, secondSnap.DiskHits);
            Assert.Equal(0, secondSnap.Misses);
            Assert.Equal(0, secondSnap.DecodeCount);
            Assert.Equal(1.0, secondSnap.HitRate);
            // 牆鐘時間受機器負載影響，只寫入輸出供參考，不以第二次比較快作為通過條件。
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
