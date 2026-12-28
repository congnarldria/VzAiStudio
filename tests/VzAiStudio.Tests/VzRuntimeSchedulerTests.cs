using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using VzAiStudio.Runtime;
using Xunit;

namespace VzAiStudio.Tests;

public sealed class VzRuntimeSchedulerTests
{
    [Fact]
    public void VzCameraImage_TightBuffer_IsZeroCopy()
    {
        var raw = new byte[10 * 4 * 3];
        raw[0] = 77;
        var img = new VzCameraImage(10, 4, 3, raw);

        Assert.Same(raw, img.Pixels);
        Assert.False(img.HadRowPaddingStripped);
        Assert.Equal(30, img.Stride);
        Assert.Equal(30, img.SourceStride);
    }

    [Fact]
    public void VzCameraImage_Bmp4ByteStride_AutoStripsPadding()
    {
        // 寬度 5 像素 × 3ch = 15 bytes，BMP 4-byte 對齊列距為 16 bytes
        int w = 5, h = 3, ch = 3;
        int tightRow = 15, alignedRow = 16;
        var padded = new byte[alignedRow * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < tightRow; x++)
                padded[y * alignedRow + x] = (byte)(y * 30 + x + 1);
            padded[y * alignedRow + 15] = 0xFF; // padding byte
        }

        var img = new VzCameraImage(w, h, ch, padded, stride: 0);
        Assert.True(img.HadRowPaddingStripped);
        Assert.Equal(tightRow, img.Stride);
        Assert.Equal(alignedRow, img.SourceStride);
        Assert.Equal(tightRow * h, img.Pixels.Length);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < tightRow; x++)
                Assert.Equal((byte)(y * 30 + x + 1), img.Pixels[y * tightRow + x]);
        }
    }

    [Fact]
    public void VzCameraImage_FromPointer_StripsExplicitStride()
    {
        int w = 3, h = 2, ch = 1, stride = 4;
        var src = new byte[] { 10, 20, 30, 0xAA, 40, 50, 60, 0xBB };
        IntPtr ptr = Marshal.AllocHGlobal(src.Length);
        try
        {
            Marshal.Copy(src, 0, ptr, src.Length);
            var img = VzCameraImage.FromPointer(w, h, ch, ptr, stride);
            Assert.Equal(new byte[] { 10, 20, 30, 40, 50, 60 }, img.Pixels);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    [Fact]
    public void VzCpuTopology_DetectsPhysicalCores_AndComputesSweetSpot()
    {
        int phys = VzCpuTopology.GetPhysicalCoreCount();
        Assert.InRange(phys, 1, VzCpuTopology.LogicalCoreCount);

        Assert.Equal(1, VzCpuTopology.ComputeRecommendedWorkers(1));
        Assert.Equal(1, VzCpuTopology.ComputeRecommendedWorkers(2));
        Assert.Equal(3, VzCpuTopology.ComputeRecommendedWorkers(4));
        Assert.Equal(4, VzCpuTopology.ComputeRecommendedWorkers(8));
        Assert.Equal(10, VzCpuTopology.ComputeRecommendedWorkers(12));
        Assert.Equal(6, VzCpuTopology.ComputeRecommendedWorkers(8, reservedCores: 2));
    }

    [Fact]
    public void VzNativeBridge_AsciiTempDirectory_IsPureAscii()
    {
        string dir = VzNativeBridge.CreateAsciiTempDirectory("test_ascii");
        try
        {
            Assert.True(Directory.Exists(dir));
            Assert.All(dir, ch => Assert.True(ch <= 127));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void VzNativeBridge_SetAndGetCpuThreads_Works()
    {
        var probe = VzNativeBridge.ProbeDevice();
        if (!probe.DllLoaded || !probe.HasLibTorch)
            return;

        var (prevIntra, _) = VzNativeBridge.GetCpuThreads();
        try
        {
            VzNativeBridge.SetCpuThreads(1, 1);
            var (intra, inter) = VzNativeBridge.GetCpuThreads();
            Assert.Equal(1, intra);
            Assert.True(inter >= 1);
        }
        finally
        {
            // 恢復原本執行緒設定，避免影響同行程中並行的其他 CPU 延遲測試。
            VzNativeBridge.SetCpuThreads(Math.Max(1, prevIntra), 0);
        }
    }

    [Fact]
    public async Task VzRuntimeScheduler_ExecutesLockFreeConcurrently_AndRespectsWorkerCap()
    {
        using var scheduler = new VzRuntimeScheduler(new VzSchedulerOptions
        {
            MaxConcurrency = 3,
            DisableInternalOpenMp = false
        });

        Assert.InRange(scheduler.MaxConcurrency, 1, Math.Min(3, scheduler.PhysicalCoreCount));

        int concurrentNow = 0;
        int peakConcurrent = 0;
        var tasks = Enumerable.Range(0, 12).Select(i => scheduler.EnqueueAsync(() =>
        {
            int cur = Interlocked.Increment(ref concurrentNow);
            int prev;
            do
            {
                prev = Volatile.Read(ref peakConcurrent);
                if (cur <= prev) break;
            } while (Interlocked.CompareExchange(ref peakConcurrent, cur, prev) != prev);

            Thread.Sleep(25);
            Interlocked.Decrement(ref concurrentNow);
            return i * 2;
        })).ToArray();

        int[] results = await Task.WhenAll(tasks);
        Assert.Equal(12, scheduler.CompletedCount);
        Assert.Equal(Enumerable.Range(0, 12).Select(i => i * 2).ToArray(), results);
        Assert.True(peakConcurrent <= scheduler.MaxConcurrency);
        if (scheduler.MaxConcurrency >= 2)
            Assert.True(peakConcurrent >= 2, $"應實際並行執行，但峰值僅 {peakConcurrent}");
    }

    [Fact]
    public void VzModelSession_OpenUpdateSave_AndReadOnlyManifestGuard()
    {
        string tempDir = VzNativeBridge.CreateAsciiTempDirectory("test_session");
        try
        {
            string modelPath = Path.Combine(tempDir, "測試中文路徑模型.vzmodel");
            var manifest = new VzModelManifest
            {
                Backbone = "repvgg_narrow",
                InputChannels = 1,
                ClassCount = 2,
                TrainInputWidth = 64,
                TrainInputHeight = 64,
                Classes = new List<VzModelClassSpec>
                {
                    new() { Id = 0, Name = "背景" },
                    new() { Id = 1, Name = "牙傷" }
                },
                Stages = new List<VzPipelineStageSpec>
                {
                    new()
                    {
                        Id = "s1",
                        Name = "分割",
                        Kind = VzPipelineStageKind.Segmentation,
                        WeightsFile = "中文權重.vzseg.pt",
                        Backbone = "repvgg_narrow",
                        InputChannels = 1
                    }
                }
            };
            var cfg = new VzRuntimeConfig
            {
                DeviceMode = VzDeviceMode.Cpu,
                FastDecisionMode = false,
                ScoreThreshold = 0.5,
                MinDefectArea = 10,
                InputWidth = 64,
                InputHeight = 64
            };
            var opts = new JsonSerializerSettings
            {
                ContractResolver = new CamelCasePropertyNamesContractResolver(),
                Formatting = Formatting.Indented,
                NullValueHandling = NullValueHandling.Ignore
            };
            using (var fs = File.Create(modelPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteZipText(zip, "manifest.json", JsonConvert.SerializeObject(manifest, opts));
                WriteZipText(zip, "runtime_config.json", JsonConvert.SerializeObject(cfg, opts));
                var w = zip.CreateEntry("weights/中文權重.vzseg.pt", CompressionLevel.NoCompression);
                using var ws = w.Open();
                ws.Write(new byte[] { 1, 2, 3, 4 });
            }

            using (var session = VzModelSession.Open(modelPath))
            {
                Assert.Equal(VzDeviceMode.Cpu, session.ResolvedDevice);
                Assert.False(session.UsedFp16);

                // 修改可調參數並回存
                session.UpdateRuntimeConfig(c =>
                {
                    c.ScoreThreshold = 0.72;
                    c.MinDefectArea = 25;
                    c.FastDecisionMode = true;
                });
                session.SaveRuntimeConfig();

                // 企圖修改唯讀骨幹應被拒絕
                Assert.Throws<VzReadOnlyManifestException>(() =>
                    session.UpdateRuntimeConfig(c => c.Backbone = "StandardUNet"));
            }

            // 重新開啟驗證回存生效
            using (var reopened = VzModelSession.Open(modelPath))
            {
                Assert.Equal(0.72, reopened.RuntimeConfig.ScoreThreshold, 3);
                Assert.Equal(25, reopened.RuntimeConfig.MinDefectArea);
                Assert.True(reopened.RuntimeConfig.FastDecisionMode);
                Assert.Equal("repvgg_narrow", reopened.Manifest.Backbone);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private static void WriteZipText(ZipArchive zip, string name, string content)
    {
        var e = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var sw = new StreamWriter(e.Open(), new UTF8Encoding(false));
        sw.Write(content);
    }
}
