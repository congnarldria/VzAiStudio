using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Training;
using Xunit;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>
/// P2-2：訓練前推理速度預估純 CPU 實測測試。
/// 驗證原生真實前向耗時、參數量遞增、切片整圖換算、無磁碟副作用與錯誤保護。
/// </summary>
[Collection("NativeSeed")]
public sealed class InferenceSpeedEstimatorTests
{
    private readonly ITestOutputHelper _output;

    public InferenceSpeedEstimatorTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void EstimateSegmentation_Cpu_ResolutionScalingAndTiling()
    {
        var svc = new InferenceSpeedEstimatorService();

        var lowCfg = new SegmentationTrainConfig
        {
            Architecture = SegmentationArchitecture.SmallDefect,
            ChannelMode = ChannelMode.Color,
            DeviceMode = ComputeDeviceMode.Cpu,
            PreferCuda = false,
            PrecisionMode = PrecisionLevelMode.Manual,
            CustomInputWidth = 128,
            CustomInputHeight = 128,
            EnableTiling = false
        };

        var highCfg = new SegmentationTrainConfig
        {
            Architecture = SegmentationArchitecture.SmallDefect,
            ChannelMode = ChannelMode.Color,
            DeviceMode = ComputeDeviceMode.Cpu,
            PreferCuda = false,
            PrecisionMode = PrecisionLevelMode.Manual,
            CustomInputWidth = 256,
            CustomInputHeight = 256,
            EnableTiling = false
        };

        var tileCfg = new SegmentationTrainConfig
        {
            Architecture = SegmentationArchitecture.SmallDefect,
            ChannelMode = ChannelMode.Color,
            DeviceMode = ComputeDeviceMode.Cpu,
            PreferCuda = false,
            PrecisionMode = PrecisionLevelMode.AutoRecommend,
            PrecisionLevel = 1,
            EnableTiling = true,
            TileWidth = 256,
            TileHeight = 256,
            TileOverlap = 64
        };

        var lowRes = svc.EstimateSegmentation(lowCfg, sampleImageWidth: 512, sampleImageHeight: 512, numClasses: 2, warmupRuns: 2, runs: 6);
        var highRes = svc.EstimateSegmentation(highCfg, sampleImageWidth: 512, sampleImageHeight: 512, numClasses: 2, warmupRuns: 2, runs: 6);
        var tileRes = svc.EstimateSegmentation(tileCfg, sampleImageWidth: 640, sampleImageHeight: 640, numClasses: 2, warmupRuns: 2, runs: 6);

        Assert.True(lowRes.Success, lowRes.ErrorMessage);
        Assert.True(highRes.Success, highRes.ErrorMessage);
        Assert.True(tileRes.Success, tileRes.ErrorMessage);

        _output.WriteLine($"[SEG 128x128 CPU] params={lowRes.ParamCount}, median={lowRes.MedianMs:F3} ms, min={lowRes.MinMs:F3} ms, p90={lowRes.P90Ms:F3} ms, fps={lowRes.Fps:F2}, fused={lowRes.ConvBnFused}");
        _output.WriteLine($"[SEG 256x256 CPU] params={highRes.ParamCount}, median={highRes.MedianMs:F3} ms, min={highRes.MinMs:F3} ms, p90={highRes.P90Ms:F3} ms, fps={highRes.Fps:F2}, fused={highRes.ConvBnFused}");
        _output.WriteLine($"[SEG TILING 640x640 -> {tileRes.InputWidth}x{tileRes.InputHeight} x {tileRes.TileCount} tiles] tileMedian={tileRes.MedianMs:F3} ms, fullImage={tileRes.EstimatedFullImageMs:F2} ms, fullFps={tileRes.EstimatedFps:F2}");

        Assert.Equal("cpu", lowRes.ActualDevice);
        Assert.Equal("cpu", highRes.ActualDevice);
        Assert.True(lowRes.ConvBnFused);
        Assert.True(highRes.ConvBnFused);
        Assert.True(lowRes.ParamCount > 0);
        Assert.Equal(lowRes.ParamCount, highRes.ParamCount);
        Assert.True(lowRes.MedianMs > 0);
        Assert.True(highRes.MedianMs > 0);
        Assert.True(lowRes.Fps > 0);
        Assert.True(highRes.Fps > 0);
        Assert.True(highRes.MedianMs > lowRes.MedianMs,
            $"預期 256x256 ({highRes.MedianMs:F3} ms) 耗時高於 128x128 ({lowRes.MedianMs:F3} ms)。");

        Assert.True(tileRes.TilingEnabled);
        Assert.True(tileRes.TileCount > 1);
        Assert.InRange(tileRes.EstimatedFullImageMs, tileRes.MedianMs * tileRes.TileCount * 0.999, tileRes.MedianMs * tileRes.TileCount * 1.001);
        Assert.Contains("實測前向估算", tileRes.SummaryText);
    }

    [Fact]
    public void EstimateDetection_Cpu_ThreePresets_ParamCountAndSpeedOrder()
    {
        var svc = new InferenceSpeedEstimatorService();

        DetectionTrainConfig MakeDet(DetectionSpeedPreset preset, int size) => new()
        {
            Architecture = DetectionArchitecture.Medium,
            SpeedPreset = preset,
            ChannelMode = ChannelMode.Color,
            DeviceMode = ComputeDeviceMode.Cpu,
            CustomInputWidth = size,
            CustomInputHeight = size
        };

        var fast = svc.EstimateDetection(MakeDet(DetectionSpeedPreset.Fast, 256), 256, 256, numClasses: 3, warmupRuns: 2, runs: 6);
        var balanced = svc.EstimateDetection(MakeDet(DetectionSpeedPreset.Balanced, 320), 320, 320, numClasses: 3, warmupRuns: 2, runs: 6);
        var hp = svc.EstimateDetection(MakeDet(DetectionSpeedPreset.HighPrecision, 384), 384, 384, numClasses: 3, warmupRuns: 2, runs: 6);

        Assert.True(fast.Success, fast.ErrorMessage);
        Assert.True(balanced.Success, balanced.ErrorMessage);
        Assert.True(hp.Success, hp.ErrorMessage);

        _output.WriteLine($"[DET Fast 256x256]          params={fast.ParamCount}, median={fast.MedianMs:F3} ms, min={fast.MinMs:F3} ms, p90={fast.P90Ms:F3} ms, fps={fast.Fps:F2}, fused={fast.ConvBnFused}");
        _output.WriteLine($"[DET Balanced 320x320]      params={balanced.ParamCount}, median={balanced.MedianMs:F3} ms, min={balanced.MinMs:F3} ms, p90={balanced.P90Ms:F3} ms, fps={balanced.Fps:F2}, fused={balanced.ConvBnFused}");
        _output.WriteLine($"[DET HighPrecision 384x384] params={hp.ParamCount}, median={hp.MedianMs:F3} ms, min={hp.MinMs:F3} ms, p90={hp.P90Ms:F3} ms, fps={hp.Fps:F2}, fused={hp.ConvBnFused}");

        Assert.Equal("cpu", fast.ActualDevice);
        Assert.Equal("cpu", balanced.ActualDevice);
        Assert.Equal("cpu", hp.ActualDevice);
        Assert.True(fast.ConvBnFused);
        Assert.True(balanced.ConvBnFused);
        Assert.True(hp.ConvBnFused);

        Assert.True(fast.ParamCount > 0);
        Assert.True(fast.ParamCount < balanced.ParamCount,
            $"預期 Fast 參數量 ({fast.ParamCount}) < Balanced ({balanced.ParamCount})。");
        Assert.True(balanced.ParamCount < hp.ParamCount,
            $"預期 Balanced 參數量 ({balanced.ParamCount}) < HighPrecision ({hp.ParamCount})。");

        Assert.True(fast.MedianMs > 0 && fast.Fps > 0);
        Assert.True(balanced.MedianMs > 0 && balanced.Fps > 0);
        Assert.True(hp.MedianMs > 0 && hp.Fps > 0);
        Assert.True(fast.MedianMs < hp.MedianMs,
            $"預期 Fast ({fast.MedianMs:F3} ms) 快於 HighPrecision ({hp.MedianMs:F3} ms)。");
    }

    [Fact]
    public void EstimateSpeed_NoDiskSideEffects_AndInvalidInputsFailHonestly()
    {
        var svc = new InferenceSpeedEstimatorService();

        var tempDir = Path.Combine(Path.GetTempPath(), "vz_speed_est_check_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string origCwd = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = tempDir;

            var okCfg = new SegmentationTrainConfig
            {
                Architecture = SegmentationArchitecture.SmallDefect,
                DeviceMode = ComputeDeviceMode.Cpu,
                PreferCuda = false,
                PrecisionMode = PrecisionLevelMode.Manual,
                CustomInputWidth = 64,
                CustomInputHeight = 64
            };
            var okRes = svc.EstimateSegmentation(okCfg, 64, 64, numClasses: 2, warmupRuns: 1, runs: 3);
            Assert.True(okRes.Success, okRes.ErrorMessage);
            Assert.Empty(Directory.GetFileSystemEntries(tempDir));

            // 非法寬高（<= 0）
            var badSize = svc.BenchmarkRawJson("{\"module\":\"segment\",\"inputWidth\":0,\"inputHeight\":-16,\"device\":\"cpu\"}");
            Assert.False(badSize.Success);
            Assert.False(string.IsNullOrWhiteSpace(badSize.ErrorMessage));
            _output.WriteLine($"[Invalid Size Error] {badSize.ErrorMessage}");

            // 非法運算裝置字串
            var badDev = svc.BenchmarkRawJson("{\"module\":\"detection\",\"inputWidth\":128,\"inputHeight\":128,\"device\":\"quantum_tpu\"}");
            Assert.False(badDev.Success);
            Assert.False(string.IsNullOrWhiteSpace(badDev.ErrorMessage));
            _output.WriteLine($"[Invalid Device Error] {badDev.ErrorMessage}");

            // 非法模組名稱
            var badMod = svc.BenchmarkRawJson("{\"module\":\"unknown_mod\",\"inputWidth\":128,\"inputHeight\":128,\"device\":\"cpu\"}");
            Assert.False(badMod.Success);
            Assert.False(string.IsNullOrWhiteSpace(badMod.ErrorMessage));
            _output.WriteLine($"[Invalid Module Error] {badMod.ErrorMessage}");

            Assert.Empty(Directory.GetFileSystemEntries(tempDir));
        }
        finally
        {
            Environment.CurrentDirectory = origCwd;
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
