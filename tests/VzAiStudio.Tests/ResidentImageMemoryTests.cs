using System.Diagnostics;
using System.Runtime.InteropServices;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Gallery;
using VzAiStudio.Core.Imaging;
using Xunit;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>影像記憶體預載：上限、失效、停止、唯讀區段、租約，以及灰圖／彩圖混合。</summary>
public sealed class ResidentImageMemoryTests
{
    private readonly ITestOutputHelper _output;

    public ResidentImageMemoryTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void Estimator_UsesActualFormatAndStride()
    {
        Assert.Equal(1024L * 1024L, ImageMemoryEstimator.EstimateDecodedBytes(1024, 1024, 1));
        Assert.Equal(1024L * 3L * 1024L, ImageMemoryEstimator.EstimateDecodedBytes(1024, 1024, 3));
        Assert.Equal(1024L * 4L * 1024L, ImageMemoryEstimator.EstimateDecodedBytes(1024, 1024, 4));
        var message = ImageMemoryEstimator.BuildInsufficientMessage(3L * 1024 * 1024 * 1024, 2L * 1024 * 1024 * 1024, 12);
        Assert.StartsWith("⚠", message);
        Assert.Contains("記憶體不足：預計需要", message);
        Assert.Contains("可用", message);
        Assert.Contains("將只預載 12 張", message);
        Assert.Contains("其餘換圖時從硬碟讀取", message);
    }

    [Fact]
    public void MixedFormatWarning_StartsWithMark_AndExplainsColorLoss()
    {
        string text = ImageMemoryEstimator.BuildMixedFormatMessage(3, 2);
        Assert.StartsWith("⚠", text);
        Assert.Contains("彩色 3 張", text);
        Assert.Contains("灰階 2 張", text);
        Assert.StartsWith("⚠", ImageMemoryEstimator.MixedFormatTooltip);
        Assert.Contains("紅鏽", ImageMemoryEstimator.MixedFormatTooltip);
        Assert.Contains("不建議", ImageMemoryEstimator.MixedFormatTooltip);
        Assert.Contains("三通道", ImageMemoryEstimator.MixedFormatTooltip);
        Assert.DoesNotContain("很蠢", ImageMemoryEstimator.MixedFormatTooltip);
    }

    [Fact]
    public void GrayscaleModel_WithColorImages_RequiresConfirmAndDoesNotConvertByDefault()
    {
        Assert.True(MixedFormatTrainingAdvice.NeedsColorDiscardConfirm(modelIsGrayscale: true, colorImageCount: 4));
        Assert.False(MixedFormatTrainingAdvice.NeedsColorDiscardConfirm(modelIsGrayscale: false, colorImageCount: 4));
        Assert.False(MixedFormatTrainingAdvice.NeedsColorDiscardConfirm(modelIsGrayscale: true, colorImageCount: 0));
        string confirm = MixedFormatTrainingAdvice.BuildColorDiscardConfirmMessage(4);
        Assert.StartsWith("⚠", confirm);
        Assert.Contains("4 張彩圖", confirm);
        Assert.Contains("不建議", confirm);
        Assert.Contains("是否仍要繼續？", confirm);
        Assert.True(MixedFormatTrainingAdvice.DefaultIsCancel);
    }

    [Fact]
    public void Policy_DefaultBudgetIsHalfOfAvailableRam_AndSettingCannotExceedIt()
    {
        Assert.Equal(500, ResidentImageMemoryPolicy.ResolveBudgetBytes(1000, 0));
        Assert.Equal(200, ResidentImageMemoryPolicy.ResolveBudgetBytes(1000, 200));
        Assert.Equal(500, ResidentImageMemoryPolicy.ResolveBudgetBytes(1000, 800));
    }

    [Fact]
    public void LoadOrder_PrefersCurrentAndNeighbors_ThenListOrder()
    {
        Assert.Equal([2, 1, 3, 0, 4], ResidentLoadOrder.Build(5, 2));
    }

    [Fact]
    public void Preload_StopsWhenCacheWouldExceedLimit()
    {
        var cache = new ResidentMemoryCache();
        var items = Enumerable.Range(0, 6)
            .Select(i => new ResidentPreloadItem("img" + i, 100))
            .ToList();

        var result = ResidentPreloadRunner.Run(
            items,
            0,
            item =>
            {
                cache.Set(item.Path, 1, 1, new byte[100]);
                return cache.UsedBytes;
            },
            () => cache.UsedBytes,
            () => 1000,
            configuredLimitBytes: 250,
            CancellationToken.None);

        Assert.True(result.StoppedByLimit);
        Assert.False(result.CompletedAll);
        Assert.Equal(2, result.LoadedCount);
        Assert.Equal(6, result.TotalCount);
        Assert.Contains("上限", result.Reason);
    }

    [Fact]
    public void Preload_StopReturnsPartialCount_AndDoesNotClaimComplete()
    {
        using var cts = new CancellationTokenSource();
        int decoded = 0;
        var items = Enumerable.Range(0, 8)
            .Select(i => new ResidentPreloadItem("stop" + i, 10))
            .ToList();

        var result = ResidentPreloadRunner.Run(
            items,
            0,
            item =>
            {
                decoded++;
                if (decoded == 3)
                    cts.Cancel();
                return decoded * 10;
            },
            () => decoded * 10L,
            () => 10_000,
            0,
            cts.Token);

        Assert.True(result.StoppedByUser);
        Assert.False(result.CompletedAll);
        Assert.InRange(result.LoadedCount, 1, 3);
        Assert.True(result.LoadedCount < result.TotalCount);
    }

    [Fact]
    public void Cache_InvalidatesWhenFileStampChanges()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "零件.bmp");
            File.WriteAllBytes(path, [1, 2, 3, 4]);
            var info = new FileInfo(path);
            var cache = new ResidentMemoryCache();
            cache.Set(path, info.LastWriteTimeUtc.Ticks, info.Length, [9, 9]);

            Assert.True(cache.TryGet(path, info.LastWriteTimeUtc.Ticks, info.Length, out var hit));
            Assert.Equal(new byte[] { 9, 9 }, hit);

            File.WriteAllBytes(path, [5, 6, 7, 8, 9]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(2));
            var changed = new FileInfo(path);
            Assert.True(cache.InvalidateIfChanged(path, changed.LastWriteTimeUtc.Ticks, changed.Length));
            Assert.False(cache.TryGet(path, changed.LastWriteTimeUtc.Ticks, changed.Length, out _));
            Assert.Equal(0, cache.Count);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void ImportEstimate_CountsHowManyImagesFitRemainingBudget()
    {
        long one = ImageMemoryEstimator.EstimateDecodedBytes(1024, 1024, 1);
        int fit = ImageMemoryEstimator.CountThatFit(Enumerable.Repeat(one, 10), one * 3);
        Assert.Equal(3, fit);
    }

    [Fact]
    public void SharedCache_GrayAndColor_StayBitExact_AndReadOnly()
    {
        var dir = NewDir();
        try
        {
            string gray = Path.Combine(dir, "gray.bmp");
            string color = Path.Combine(dir, "color.bmp");
            WriteGrayBmp(gray, 16, 8, 3);
            WriteColorBmp(color, 16, 8, 5);

            var loader = new ImageLoaderService();
            var cache = new FullImageCache();
            var grayImage = loader.LoadForCache(gray);
            var colorImage = loader.LoadForCache(color);
            Assert.True(grayImage.UsesSharedSection);
            Assert.True(colorImage.UsesSharedSection);
            cache.Adopt(gray, grayImage);
            cache.Adopt(color, colorImage);

            Assert.True(cache.TryGetInfo(gray, out var grayFormat, out int grayChannels, out int grayStride, out long grayBytes));
            Assert.True(cache.TryGetInfo(color, out var colorFormat, out int colorChannels, out int colorStride, out long colorBytes));
            Assert.Equal("Gray8", grayFormat);
            Assert.Equal(1, grayChannels);
            Assert.Equal(16, grayStride);
            Assert.Equal(16 * 8, grayBytes);
            Assert.Equal("Bgr24", colorFormat);
            Assert.Equal(3, colorChannels);
            Assert.Equal(16 * 3, colorStride);
            Assert.Equal(16 * 3 * 8, colorBytes);

            Assert.False(cache.TryMapWriteForTest(gray));
            Assert.False(cache.TryMapWriteForTest(color));

            Assert.True(cache.TryAcquire(gray, out var grayLease));
            Assert.True(cache.TryAcquire(color, out var colorLease));
            using (grayLease)
            using (colorLease)
            {
                Assert.True(grayLease.Bitmap.IsFrozen);
                Assert.True(colorLease.Bitmap.IsFrozen);
                AssertPixelsMatchDecoded(gray, grayLease, channels: 1);
                AssertPixelsMatchDecoded(color, colorLease, channels: 3);
                Assert.NotEqual(IntPtr.Zero, grayLease.Pixels);
                Assert.Equal(grayLease.Pixels, grayLease.Pixels);
                byte first = Marshal.ReadByte(grayLease.Pixels);
                Assert.False(cache.TryMapWriteForTest(gray));
                Assert.Equal(first, Marshal.ReadByte(grayLease.Pixels));
            }

            cache.Clear();
            Assert.Equal(0, cache.Count);
            Assert.Equal(0, cache.LiveSectionCount);
            Assert.Equal(0, cache.LiveMappedBytes);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void SharedCache_MixedList_KeepsEachImageFormat()
    {
        var dir = NewDir();
        try
        {
            string gray = Path.Combine(dir, "gray.bmp");
            string color = Path.Combine(dir, "color.bmp");
            WriteGrayBmp(gray, 12, 6, 1);
            WriteColorBmp(color, 12, 6, 2);
            var estimate = ImageMemoryEstimator.EstimateFiles([gray, color]);
            Assert.True(estimate.IsMixed);
            Assert.Equal(1, estimate.GrayCount);
            Assert.Equal(1, estimate.ColorCount);
            Assert.Equal(12 * 6 + 12 * 3 * 6, estimate.DecodedBytes);

            var loader = new ImageLoaderService();
            var cache = new FullImageCache();
            cache.Adopt(gray, loader.LoadForCache(gray));
            cache.Adopt(color, loader.LoadForCache(color));
            Assert.True(cache.TryGetInfo(gray, out var grayFormat, out _, out _, out _));
            Assert.True(cache.TryGetInfo(color, out var colorFormat, out _, out _, out _));
            Assert.Equal("Gray8", grayFormat);
            Assert.Equal("Bgr24", colorFormat);
            cache.Clear();
            Assert.Equal(0, cache.LiveSectionCount);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void Lease_RemoveDoesNotUnmapUntilLastRelease_AndCloseReturnsMemory()
    {
        var dir = NewDir();
        try
        {
            string path = Path.Combine(dir, "hold.bmp");
            WriteColorBmp(path, 10, 4, 9);
            var cache = new FullImageCache();
            cache.Adopt(path, new ImageLoaderService().LoadForCache(path));
            Assert.True(cache.TryAcquire(path, out var lease));

            cache.Remove(path);
            Assert.Equal(0, cache.Count);
            Assert.Equal(1, cache.LiveSectionCount);
            var pixels = new byte[checked((int)lease.ByteLength)];
            lease.CopyPixels(pixels);
            Assert.Contains(pixels, b => b != 0);

            // 模擬關專案：快取已清空，但畫面租約還在，區段不可先解除。
            cache.Clear();
            Assert.Equal(1, cache.LiveSectionCount);
            lease.Dispose();
            Assert.Equal(0, cache.LiveSectionCount);
            Assert.Equal(0, cache.LiveMappedBytes);
            Assert.Throws<ObjectDisposedException>(() => lease.CopyPixels(pixels));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void Measure_GrayAndColor_OneThousand_1024()
    {
        MeasureBatch("灰階", gray: true);
        MeasureBatch("彩色", gray: false);
    }

    private void MeasureBatch(string label, bool gray)
    {
        const int count = 1000;
        const int size = 1024;
        var dir = NewDir();
        try
        {
            var paths = new string[count];
            var write = Stopwatch.StartNew();
            for (int i = 0; i < count; i++)
            {
                paths[i] = Path.Combine(dir, $"{label}_{i:0000}.bmp");
                if (gray) WriteGrayBmp(paths[i], size, size, i);
                else WriteColorBmp(paths[i], size, size, i);
            }
            write.Stop();

            var estimate = ImageMemoryEstimator.EstimateFiles(paths);
            int channels = gray ? 1 : 3;
            long theoreticalOne = ImageMemoryEstimator.EstimateDecodedBytes(size, size, channels);
            Assert.Equal(count, estimate.KnownCount);
            Assert.Equal(count * theoreticalOne, estimate.DecodedBytes);

            var loader = new ImageLoaderService();
            long budget = estimate.DecodedBytes + 64L * 1024 * 1024;
            var cache = new FullImageCache(budgetBytes: Math.Max(FullImageCache.DefaultBudgetBytes, budget));
            long before = GC.GetTotalMemory(forceFullCollection: true);
            long workingBefore = Process.GetCurrentProcess().WorkingSet64;
            var load = Stopwatch.StartNew();
            int shared = 0;
            for (int i = 0; i < count; i++)
            {
                var image = loader.LoadForCache(paths[i]);
                if (image.UsesSharedSection) shared++;
                cache.Adopt(paths[i], image);
            }
            load.Stop();
            long after = GC.GetTotalMemory(forceFullCollection: false);
            long workingAfter = Process.GetCurrentProcess().WorkingSet64;

            Assert.True(cache.TryAcquire(paths[0], out var sample));
            long actualOne;
            string format;
            using (sample)
            {
                actualOne = sample.ByteLength;
                format = sample.PixelFormatName;
            }

            int hits = 0;
            var switchWatch = Stopwatch.StartNew();
            for (int i = 0; i < count; i++)
            {
                if (cache.TryAcquire(paths[i], out var lease))
                {
                    using (lease)
                    {
                        if (lease.Width == size)
                            hits++;
                    }
                }
            }
            switchWatch.Stop();

            _output.WriteLine($"{label} 寫入 {count} 張：{write.Elapsed.TotalSeconds:F1} 秒");
            _output.WriteLine($"{label} 全部載入耗時：{load.Elapsed.TotalMilliseconds:F0} ms，共用區段 {shared}/{count}");
            _output.WriteLine($"{label} 格式 {format}，每張實際佔用 {actualOne} bytes，理論像素大小 {theoreticalOne} bytes");
            _output.WriteLine($"{label} 快取合計：{cache.UsedBytes / (1024d * 1024d):F1} MB，對應中 {cache.LiveMappedBytes / (1024d * 1024d):F1} MB");
            _output.WriteLine($"{label} 託管堆積增量：{(after - before) / (1024d * 1024d):F1} MB");
            _output.WriteLine($"{label} 行程工作集：載入前 {workingBefore / (1024d * 1024d):F1} MB，載入後 {workingAfter / (1024d * 1024d):F1} MB");
            _output.WriteLine($"{label} 換圖平均延遲：{switchWatch.Elapsed.TotalMilliseconds / count:F3} ms，命中 {hits}/{count}");

            Assert.Equal(count, cache.Count);
            Assert.Equal(count, hits);
            Assert.Equal(theoreticalOne, actualOne);
            cache.Clear();
            Assert.Equal(0, cache.LiveSectionCount);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    private static void AssertPixelsMatchDecoded(string path, PixelLease lease, int channels)
    {
        var decoded = new ImageLoaderService().LoadFullImage(path);
        var normalized = ImageLoaderService.NormalizeForCache(decoded);
        int stride = normalized.PixelWidth * channels;
        var expected = new byte[stride * normalized.PixelHeight];
        normalized.CopyPixels(expected, stride, 0);
        var actual = new byte[expected.Length];
        lease.CopyPixels(actual);
        Assert.Equal(expected, actual);
    }

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "VzAiStudioResident", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private static void WriteGrayBmp(string path, int width, int height, int seed)
    {
        int stride = (width + 3) & ~3;
        int pixelBytes = stride * height;
        int paletteBytes = 256 * 4;
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)'B');
        writer.Write((byte)'M');
        writer.Write(54 + paletteBytes + pixelBytes);
        writer.Write(0);
        writer.Write(54 + paletteBytes);
        writer.Write(40);
        writer.Write(width);
        writer.Write(height);
        writer.Write((short)1);
        writer.Write((short)8);
        writer.Write(0);
        writer.Write(pixelBytes);
        writer.Write(0);
        writer.Write(0);
        writer.Write(256);
        writer.Write(256);
        for (int i = 0; i < 256; i++)
        {
            writer.Write((byte)i);
            writer.Write((byte)i);
            writer.Write((byte)i);
            writer.Write((byte)0);
        }

        var row = new byte[stride];
        for (int y = height - 1; y >= 0; y--)
        {
            for (int x = 0; x < width; x++)
                row[x] = (byte)((x + y + seed) & 0xFF);
            writer.Write(row);
        }
    }

    private static void WriteColorBmp(string path, int width, int height, int seed)
    {
        int stride = (width * 3 + 3) & ~3;
        int pixelBytes = stride * height;
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)'B');
        writer.Write((byte)'M');
        writer.Write(54 + pixelBytes);
        writer.Write(0);
        writer.Write(54);
        writer.Write(40);
        writer.Write(width);
        writer.Write(height);
        writer.Write((short)1);
        writer.Write((short)24);
        writer.Write(0);
        writer.Write(pixelBytes);
        writer.Write(0);
        writer.Write(0);
        writer.Write(0);
        writer.Write(0);
        var row = new byte[stride];
        for (int y = height - 1; y >= 0; y--)
        {
            for (int x = 0; x < width; x++)
            {
                int i = x * 3;
                row[i] = (byte)((x + seed) & 0xFF);
                row[i + 1] = (byte)((y + seed * 3) & 0xFF);
                row[i + 2] = (byte)((x + y + seed * 7) & 0xFF);
            }
            writer.Write(row);
        }
    }
}
