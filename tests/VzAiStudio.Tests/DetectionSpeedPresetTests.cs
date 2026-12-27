using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>P2-1：檢測模組 CNN 速度／精度三檔預設（高速／均衡／高精度）純 CPU 實測與保護測試。</summary>
[Collection("NativeSeed")]
public sealed class DetectionSpeedPresetTests
{
    private readonly ITestOutputHelper _output;

    public DetectionSpeedPresetTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void ThreePresets_EndToEndCpuTrainInfer_AndLegacyMetaFallback()
    {
        // 1. 驗證輔助方法解析與預設參數套用（含舊字串與未知字串回退 Balanced）
        Assert.Equal(DetectionSpeedPreset.Balanced, DetectionSpeedPresetHelper.ParseOrDefault(null));
        Assert.Equal(DetectionSpeedPreset.Balanced, DetectionSpeedPresetHelper.ParseOrDefault(""));
        Assert.Equal(DetectionSpeedPreset.Balanced, DetectionSpeedPresetHelper.ParseOrDefault("legacy_unknown"));
        Assert.Equal(DetectionSpeedPreset.Fast, DetectionSpeedPresetHelper.ParseOrDefault("fast"));
        Assert.Equal(DetectionSpeedPreset.HighPrecision, DetectionSpeedPresetHelper.ParseOrDefault("high_precision"));

        var cfgCheck = new DetectionTrainConfig();
        Assert.Equal(DetectionSpeedPreset.Balanced, cfgCheck.SpeedPreset);
        cfgCheck.ApplySpeedPreset(DetectionSpeedPreset.Fast);
        Assert.Equal(256, cfgCheck.MaxSide);
        Assert.Equal(8, cfgCheck.BatchSize);
        cfgCheck.MaxSide = 320; // 套用預設後仍允許使用者手動微調
        Assert.Equal(320, cfgCheck.MaxSide);

        using var tmp = new TempWorkspace();
        var (project, nodes) = CreateProjectWithThreeDetectionNodes(tmp);
        var samples = BuildSyntheticSmallDefectSamples(256, 256);
        var evalSample = samples[0];
        var svc = tmp.Session.DetectionTraining;

        var presets = new[]
        {
            (Preset: DetectionSpeedPreset.Fast, NodeId: nodes[0], Wire: "fast", Label: "高速"),
            (Preset: DetectionSpeedPreset.Balanced, NodeId: nodes[1], Wire: "balanced", Label: "均衡（預設）"),
            (Preset: DetectionSpeedPreset.HighPrecision, NodeId: nodes[2], Wire: "high_precision", Label: "高精度")
        };

        var weightSizes = new Dictionary<DetectionSpeedPreset, long>();

        foreach (var item in presets)
        {
            var trainCfg = new DetectionTrainConfig
            {
                Architecture = DetectionArchitecture.Simple,
                DeviceMode = ComputeDeviceMode.Cpu,
                Epochs = 15,
                Seed = 20261228
            };
            trainCfg.ApplySpeedPreset(item.Preset);
            trainCfg.BatchSize = 2;
            trainCfg.CustomInputWidth = 128;
            trainCfg.CustomInputHeight = 128;

            var trainRes = svc.Train(project, item.NodeId, trainCfg, samples);
            Assert.True(trainRes.Success, $"{item.Preset} 訓練失敗：{trainRes.Message}");

            var dir = DetectionTrainingService.NodeDir(project.RootPath, item.NodeId);
            var weightsPath = Path.Combine(dir, StudioFormat.DetectionWeightsFileName);
            var metaPath = Path.Combine(dir, StudioFormat.ModelMetaFileName);
            Assert.True(File.Exists(weightsPath));
            Assert.True(File.Exists(metaPath));

            weightSizes[item.Preset] = new FileInfo(weightsPath).Length;

            using (var trainDoc = JsonDocument.Parse(trainRes.Json))
            {
                Assert.Equal(item.Wire, trainDoc.RootElement.GetProperty("speedPreset").GetString());
                var curves = trainDoc.RootElement.GetProperty("curves");
                Assert.True(curves.GetArrayLength() >= 2);
                double firstLoss = curves[0].GetProperty("loss").GetDouble();
                double lastLoss = curves[curves.GetArrayLength() - 1].GetProperty("loss").GetDouble();
                Assert.True(lastLoss < firstLoss, $"{item.Preset} 訓練未收斂：first={firstLoss:F4}, last={lastLoss:F4}");
            }

            using (var metaDoc = JsonDocument.Parse(File.ReadAllText(metaPath)))
            {
                Assert.Equal(item.Wire, metaDoc.RootElement.GetProperty("speedPreset").GetString());
            }

            var summary = svc.ReadModelPresetSummary(project.RootPath, item.NodeId);
            Assert.Contains(item.Label, summary);

            var inferCfg = new DetectionInferConfig { DeviceMode = ComputeDeviceMode.Cpu, ConfidenceThreshold = 0.2 };
            var inferRes = svc.InferImage(project, item.NodeId, "eval-" + item.Wire, evalSample.Image, evalSample.Width, evalSample.Height, evalSample.Channels, inferCfg);
            Assert.True(inferRes.Success, $"{item.Preset} 推論失敗：{inferRes.Message}");

            using var inferDoc = JsonDocument.Parse(inferRes.Json);
            Assert.Equal(item.Wire, inferDoc.RootElement.GetProperty("speedPreset").GetString());
            var cache = svc.TryLoadPrediction(project.RootPath, item.NodeId, "eval-" + item.Wire);
            Assert.NotNull(cache);
            Assert.NotEmpty(cache!.RawBoxes);
        }

        _output.WriteLine($"權重檔大小：Fast={weightSizes[DetectionSpeedPreset.Fast]} B, Balanced={weightSizes[DetectionSpeedPreset.Balanced]} B, HighPrecision={weightSizes[DetectionSpeedPreset.HighPrecision]} B");
        Assert.True(weightSizes[DetectionSpeedPreset.Fast] < weightSizes[DetectionSpeedPreset.Balanced], "Fast 模型容量應小於 Balanced");
        Assert.True(weightSizes[DetectionSpeedPreset.Balanced] < weightSizes[DetectionSpeedPreset.HighPrecision], "Balanced 模型容量應小於 HighPrecision");

        // 驗證舊版 model-meta.json 缺少 speedPreset 欄位時，自動回退 Balanced 且能正常推論
        var balMetaPath = Path.Combine(DetectionTrainingService.NodeDir(project.RootPath, nodes[1]), StudioFormat.ModelMetaFileName);
        var metaObj = JsonNode.Parse(File.ReadAllText(balMetaPath))!.AsObject();
        metaObj.Remove("speedPreset");
        File.WriteAllText(balMetaPath, metaObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        var legacyInfer = svc.InferImage(
            project, nodes[1], "eval-legacy", evalSample.Image, evalSample.Width, evalSample.Height, evalSample.Channels,
            new DetectionInferConfig { DeviceMode = ComputeDeviceMode.Cpu });
        Assert.True(legacyInfer.Success, $"舊版中繼檔回退 Balanced 推論失敗：{legacyInfer.Message}");
        using (var legacyDoc = JsonDocument.Parse(legacyInfer.Json))
        {
            Assert.Equal("balanced", legacyDoc.RootElement.GetProperty("speedPreset").GetString());
        }
    }

    [Fact]
    public void ThreePresets_ReleaseCpuInferenceLatencyBenchmark()
    {
        using var tmp = new TempWorkspace();
        var (project, nodes) = CreateProjectWithThreeDetectionNodes(tmp);
        var samples = BuildSyntheticSmallDefectSamples(256, 256);
        var evalSample = samples[0];
        var svc = tmp.Session.DetectionTraining;

        var presets = new[]
        {
            (Preset: DetectionSpeedPreset.Fast, NodeId: nodes[0], DefaultSize: DetectionSpeedPresetHelper.DefaultInputSize(DetectionSpeedPreset.Fast)),
            (Preset: DetectionSpeedPreset.Balanced, NodeId: nodes[1], DefaultSize: DetectionSpeedPresetHelper.DefaultInputSize(DetectionSpeedPreset.Balanced)),
            (Preset: DetectionSpeedPreset.HighPrecision, NodeId: nodes[2], DefaultSize: DetectionSpeedPresetHelper.DefaultInputSize(DetectionSpeedPreset.HighPrecision))
        };

        var sameResMedian = new Dictionary<DetectionSpeedPreset, double>();
        var defaultResMedian = new Dictionary<DetectionSpeedPreset, double>();

        foreach (var item in presets)
        {
            var trainCfg = new DetectionTrainConfig
            {
                Architecture = DetectionArchitecture.Simple,
                DeviceMode = ComputeDeviceMode.Cpu,
                Epochs = 12,
                Seed = 20261228
            };
            trainCfg.ApplySpeedPreset(item.Preset);
            trainCfg.BatchSize = 2;
            trainCfg.CustomInputWidth = 128;
            trainCfg.CustomInputHeight = 128;

            var trainRes = svc.Train(project, item.NodeId, trainCfg, samples);
            Assert.True(trainRes.Success, $"{item.Preset} 訓練失敗：{trainRes.Message}");

            var dir = DetectionTrainingService.NodeDir(project.RootPath, item.NodeId);
            long weightBytes = new FileInfo(Path.Combine(dir, StudioFormat.DetectionWeightsFileName)).Length;

            // A. 同解析度（256x256）純骨幹推論耗時量測
            SetMetaInputSize(dir, 256, 256);
            var (sameMs, sameBoxes, sameMaxScore) = MeasureCpuInferMedianMs(svc, project, item.NodeId, evalSample, warmup: 2, runs: 12);
            sameResMedian[item.Preset] = sameMs;

            // B. 各自預設解析度（Fast=256, Balanced=320, HighPrecision=384）推論耗時量測
            SetMetaInputSize(dir, item.DefaultSize, item.DefaultSize);
            var (defMs, defBoxes, defMaxScore) = MeasureCpuInferMedianMs(svc, project, item.NodeId, evalSample, warmup: 2, runs: 12);
            defaultResMedian[item.Preset] = defMs;

            _output.WriteLine(
                $"[{item.Preset}] 權重={weightBytes:N0} B | 同解析度(256x256)中位數={sameMs:F2} ms (候選框={sameBoxes}, maxScore={sameMaxScore:F3}) | 預設解析度({item.DefaultSize}x{item.DefaultSize})中位數={defMs:F2} ms (候選框={defBoxes}, maxScore={defMaxScore:F3})");
        }

        Assert.True(sameResMedian[DetectionSpeedPreset.Fast] < sameResMedian[DetectionSpeedPreset.HighPrecision],
            $"同解析度下 Fast ({sameResMedian[DetectionSpeedPreset.Fast]:F2} ms) 應顯著快於 HighPrecision ({sameResMedian[DetectionSpeedPreset.HighPrecision]:F2} ms)");
        Assert.True(defaultResMedian[DetectionSpeedPreset.Fast] < defaultResMedian[DetectionSpeedPreset.HighPrecision],
            $"預設解析度下 Fast ({defaultResMedian[DetectionSpeedPreset.Fast]:F2} ms) 應顯著快於 HighPrecision ({defaultResMedian[DetectionSpeedPreset.HighPrecision]:F2} ms)");
        Assert.True(defaultResMedian[DetectionSpeedPreset.Balanced] < defaultResMedian[DetectionSpeedPreset.HighPrecision],
            $"預設解析度下 Balanced ({defaultResMedian[DetectionSpeedPreset.Balanced]:F2} ms) 應快於 HighPrecision ({defaultResMedian[DetectionSpeedPreset.HighPrecision]:F2} ms)");
    }

    [Fact]
    public void PresetMismatchProtection_InferUsesMetaPreset_AndResumeRejectsMismatch()
    {
        using var tmp = new TempWorkspace();
        var (project, nodes) = CreateProjectWithThreeDetectionNodes(tmp);
        var nodeId = nodes[0];
        var samples = BuildSyntheticSmallDefectSamples(128, 128);
        var svc = tmp.Session.DetectionTraining;

        // 1. 以 Fast 檔位訓練模型
        var fastCfg = new DetectionTrainConfig
        {
            Architecture = DetectionArchitecture.Simple,
            DeviceMode = ComputeDeviceMode.Cpu,
            Epochs = 6,
            Seed = 20261228
        };
        fastCfg.ApplySpeedPreset(DetectionSpeedPreset.Fast);
        fastCfg.BatchSize = 2;
        fastCfg.CustomInputWidth = 128;
        fastCfg.CustomInputHeight = 128;

        var trainRes = svc.Train(project, nodeId, fastCfg, samples);
        Assert.True(trainRes.Success, $"Fast 訓練失敗：{trainRes.Message}");

        // 2. 模擬使用者在 UI 將訓練檔位切換成 HighPrecision 後直接執行推論：必須仍依 model-meta.json 的 Fast 載入且不崩潰
        var uiSwitchedHint = new DetectionTrainConfig();
        uiSwitchedHint.ApplySpeedPreset(DetectionSpeedPreset.HighPrecision);

        var inferRes = svc.InferImage(
            project, nodeId, "mismatch-guard", samples[0].Image, samples[0].Width, samples[0].Height, samples[0].Channels,
            new DetectionInferConfig { DeviceMode = ComputeDeviceMode.Cpu },
            hint: uiSwitchedHint);
        Assert.True(inferRes.Success, $"檔位切換保護推論失敗：{inferRes.Message}");
        using (var doc = JsonDocument.Parse(inferRes.Json))
        {
            Assert.Equal("fast", doc.RootElement.GetProperty("speedPreset").GetString());
        }

        // 3. 若強行以不同檔位（HighPrecision）對既有 Fast 權重做續訓或增量訓練，必須安全回報繁體中文不相容提示，不可崩潰
        var mismatchResume = new DetectionTrainConfig
        {
            Architecture = DetectionArchitecture.Simple,
            DeviceMode = ComputeDeviceMode.Cpu,
            TrainMode = TrainMode.Resume,
            Epochs = 2,
            ExtraEpochs = 2,
            Seed = 20261228
        };
        mismatchResume.ApplySpeedPreset(DetectionSpeedPreset.HighPrecision);
        mismatchResume.BatchSize = 2;
        mismatchResume.CustomInputWidth = 128;
        mismatchResume.CustomInputHeight = 128;

        var resumeRes = svc.Train(project, nodeId, mismatchResume, samples);
        Assert.False(resumeRes.Success);
        Assert.Contains("不相容", resumeRes.Message);
        _output.WriteLine($"跨檔位續訓保護訊息：{resumeRes.Message}");
    }

    private static (OpenProjectState Project, string[] NodeIds) CreateProjectWithThreeDetectionNodes(TempWorkspace tmp)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("三檔檢測實測");
        var flow = new FlowEditorState(project.Flow);
        var rootId = flow.Document.Nodes[0].Id;
        Assert.True(flow.AddNode("detection", rootId).Success);
        Assert.True(flow.AddNode("detection", rootId).Success);
        Assert.True(flow.AddNode("detection", rootId).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var ids = project.Flow.Nodes.Where(n => n.TypeId == "detection").Select(n => n.Id).ToArray();
        Assert.Equal(3, ids.Length);
        return (project, ids);
    }

    private static List<DetectionTrainSample> BuildSyntheticSmallDefectSamples(int width, int height)
    {
        var list = new List<DetectionTrainSample>();
        var centers = new (int cx, int cy)[]
        {
            (width / 4, height / 4),
            (width * 3 / 4, height / 4),
            (width / 2, height / 2),
            (width / 4, height * 3 / 4),
            (width * 3 / 4, height * 3 / 4),
            (width * 3 / 5, height * 2 / 5)
        };
        int boxW = Math.Max(16, width / 12);
        int boxH = Math.Max(16, height / 12);

        for (int i = 0; i < centers.Length; i++)
        {
            var (cx, cy) = centers[i];
            int x0 = Math.Clamp(cx - boxW / 2, 4, width - boxW - 4);
            int y0 = Math.Clamp(cy - boxH / 2, 4, height - boxH - 4);
            var rgb = new byte[width * height * 3];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int idx = (y * width + x) * 3;
                    byte bg = (byte)(28 + ((x + y) & 15));
                    rgb[idx] = bg;
                    rgb[idx + 1] = bg;
                    rgb[idx + 2] = bg;
                }
            }

            for (int y = y0; y < y0 + boxH; y++)
            {
                for (int x = x0; x < x0 + boxW; x++)
                {
                    int idx = (y * width + x) * 3;
                    rgb[idx] = 240;
                    rgb[idx + 1] = 60;
                    rgb[idx + 2] = 60;
                }
            }

            list.Add(new DetectionTrainSample
            {
                ImageId = $"syn_{i}",
                Width = width,
                Height = height,
                Channels = 3,
                Image = rgb,
                Ignore = new byte[width * height],
                Boxes = [new DetectionBox { ClassId = 1, X = x0, Y = y0, Width = boxW, Height = boxH }]
            });
        }

        return list;
    }

    private static void SetMetaInputSize(string nodeDir, int width, int height)
    {
        var metaPath = Path.Combine(nodeDir, StudioFormat.ModelMetaFileName);
        var obj = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
        obj["inputWidth"] = width;
        obj["inputHeight"] = height;
        File.WriteAllText(metaPath, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static (double MedianMs, int BoxCount, double MaxScore) MeasureCpuInferMedianMs(
        DetectionTrainingService svc,
        OpenProjectState project,
        string nodeId,
        DetectionTrainSample sample,
        int warmup,
        int runs)
    {
        var inferCfg = new DetectionInferConfig { DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 0 };
        for (int i = 0; i < warmup; i++)
        {
            var w = svc.InferImage(project, nodeId, "bench", sample.Image, sample.Width, sample.Height, sample.Channels, inferCfg);
            Assert.True(w.Success, w.Message);
        }

        var times = new List<double>(runs);
        int lastBoxes = 0;
        double lastMaxScore = 0;
        for (int i = 0; i < runs; i++)
        {
            var sw = Stopwatch.StartNew();
            var r = svc.InferImage(project, nodeId, "bench", sample.Image, sample.Width, sample.Height, sample.Channels, inferCfg);
            sw.Stop();
            Assert.True(r.Success, r.Message);

            using var doc = JsonDocument.Parse(r.Json);
            double nativeMs = doc.RootElement.TryGetProperty("elapsedMs", out var em) ? em.GetDouble() : sw.Elapsed.TotalMilliseconds;
            times.Add(nativeMs);

            var boxes = doc.RootElement.GetProperty("boxes");
            lastBoxes = boxes.GetArrayLength();
            lastMaxScore = 0;
            foreach (var b in boxes.EnumerateArray())
            {
                double sc = b.GetProperty("score").GetDouble();
                if (sc > lastMaxScore) lastMaxScore = sc;
            }
        }

        times.Sort();
        double median = times.Count % 2 == 1
            ? times[times.Count / 2]
            : (times[times.Count / 2 - 1] + times[times.Count / 2]) * 0.5;
        return (median, lastBoxes, lastMaxScore);
    }
}