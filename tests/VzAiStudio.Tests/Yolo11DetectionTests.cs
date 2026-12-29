using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Training;
using Xunit;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>YOLO11 權重目錄、缺檔提示與（若本機已轉檔）CPU 自我測試。</summary>
public sealed class Yolo11DetectionTests
{
    private readonly ITestOutputHelper _output;

    public Yolo11DetectionTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void Catalog_HasOfficialSha256AndAgplLicense()
    {
        Assert.Equal("AGPL-3.0", YoloWeightCatalog.Yolo11n.License);
        Assert.Equal("0ebbc80d4a7680d14987a577cd21342b65ecfd94632bd9a8da63ae6417644ee1", YoloWeightCatalog.Yolo11n.Sha256);
        Assert.Equal("85a76fe86dd8afe384648546b56a7a78580c7cb7b404fc595f97969322d502d5", YoloWeightCatalog.Yolo11s.Sha256);
        Assert.Equal("55ed65c56c91713d23e8402371c6c49a6fd84f257f7dce452e8d70e41dcbe152", YoloWeightCatalog.Yolo11nSeg.Sha256);
        Assert.Equal("1caa81c0195412efa411b632bcfb8c184939dddb6ae41f6a80c41b211ff257c3", YoloWeightCatalog.Yolo11sSeg.Sha256);
        Assert.Contains("ultralytics/assets/releases/download/v8.3.0/yolo11n.pt", YoloWeightCatalog.Yolo11n.Url);
        Assert.True(YoloArchitectureHelper.IsYoloDetect(DetectionArchitecture.Yolo11n));
        Assert.True(YoloArchitectureHelper.IsYoloSeg(SegmentationArchitecture.Yolo11sSeg));
        Assert.Equal(3, (int)DetectionArchitecture.Yolo11n);
        Assert.Equal(4, (int)DetectionArchitecture.Yolo11s);
        Assert.Equal(3, (int)SegmentationArchitecture.Yolo11nSeg);
        Assert.Equal(4, (int)SegmentationArchitecture.Yolo11sSeg);
    }

    [Fact]
    public void Probe_MissingWeights_ShowsTraditionalChinesePathHint()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vz-yolo-missing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var status = YoloWeightCatalog.Probe(DetectionArchitecture.Yolo11n, dir);
            Assert.False(status.Ready);
            Assert.Contains("尚未找到", status.Message);
            Assert.Contains(dir, status.Message);
            Assert.Contains("yolo11n.pt", status.Message);
            Assert.Contains("AGPL-3.0", status.Message);
            Assert.Contains("convert_yolo_torchscript.py", status.Message);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 暫存清理失敗不影響測試結論 */ }
        }
    }

    [Fact]
    public void NativeSelfTest_Cpu_WhenWeightsAndLibTorchReady()
    {
        var models = YoloWeightCatalog.DefaultDirectory();
        var train = Path.Combine(models, YoloWeightCatalog.TrainTorchScriptFileName("Yolo11n"));
        var infer = Path.Combine(models, YoloWeightCatalog.InferTorchScriptFileName("Yolo11n"));
        if (!File.Exists(train) || !File.Exists(infer))
        {
            _output.WriteLine("略過原生 YOLO 自我測試：找不到已轉換的 Yolo11n TorchScript。目錄：" + models);
            return;
        }

        var bridge = new NativeSegmentationBridge();
        var ready = bridge.EnsureReadyForCompute();
        if (!ready.Success)
        {
            _output.WriteLine("略過原生 YOLO 自我測試：" + ready.Message);
            return;
        }

        var work = Path.Combine(Path.GetTempPath(), "vz-yolo-self-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var result = bridge.RunYoloSelfTest(work, "cpu");
            _output.WriteLine(result.Json);
            Assert.True(result.Success, result.Message);
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Json) ? "{}" : result.Json);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.True(root.GetProperty("lastLoss").GetDouble() < root.GetProperty("firstLoss").GetDouble());
            Assert.True(root.GetProperty("cpuTiming").GetProperty("medianMs").GetDouble() > 0);
            if (root.TryGetProperty("segLastLoss", out var segLast) && root.TryGetProperty("segFirstLoss", out var segFirst)
                && segFirst.GetDouble() > 0)
            {
                Assert.True(segLast.GetDouble() < segFirst.GetDouble());
            }
            if (root.TryGetProperty("bnEval", out var bn))
            {
                Assert.True(bn.GetProperty("ok").GetBoolean());
                Assert.True(bn.GetProperty("batch1vsBatch2LogitDiff").GetDouble() < 1e-3);
                Assert.Equal(0, bn.GetProperty("runningMeanDelta").GetDouble());
            }
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { /* 暫存清理失敗不影響測試結論 */ }
        }
    }

    [Fact]
    public void NativeBnEval_AfterTrain_BatchInvariantAndRunningMeanFrozen()
    {
        var models = YoloWeightCatalog.DefaultDirectory();
        var train = Path.Combine(models, YoloWeightCatalog.TrainTorchScriptFileName("Yolo11n"));
        var infer = Path.Combine(models, YoloWeightCatalog.InferTorchScriptFileName("Yolo11n"));
        if (!File.Exists(train) || !File.Exists(infer))
        {
            _output.WriteLine("略過 YOLO BatchNorm 測試：找不到已轉換的 Yolo11n TorchScript。目錄：" + models);
            return;
        }

        var bridge = new NativeSegmentationBridge();
        var ready = bridge.EnsureReadyForCompute();
        if (!ready.Success)
        {
            _output.WriteLine("略過 YOLO BatchNorm 測試：" + ready.Message);
            return;
        }

        var work = Path.Combine(Path.GetTempPath(), "vz-yolo-bn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var result = bridge.RunYoloBnEvalTest(work, "cpu");
            _output.WriteLine(result.Json);
            Assert.True(result.Success, result.Message);
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Json) ? "{}" : result.Json);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.True(root.GetProperty("batch1vsBatch2LogitDiff").GetDouble() < 1e-3);
            Assert.Equal(0, root.GetProperty("runningMeanDelta").GetDouble());
            Assert.True(root.GetProperty("runningMeanCount").GetInt32() > 0);
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { /* 暫存清理失敗不影響測試結論 */ }
        }
    }
}
