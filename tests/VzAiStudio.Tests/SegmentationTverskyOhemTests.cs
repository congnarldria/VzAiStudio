using System.Text.Json;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// P1-1 監督分割原生 CNN 損失升級回歸測試（全程 CPU-only）：
/// 1. 預設 Focal + Dice、OHEM 關閉，舊版專案 JSON 向下相容，參數夾限與 NaN 防呆。
/// 2. Focal + Tversky（alpha=0.3、beta=0.7）同種子可重現、loss 正常收斂且無 NaN/Inf，model-meta.json 正確記錄。
/// 3. 像素級 OHEM（比例 0.25）在大面積背景＋極小瑕疵上正常收斂，檢出極小瑕疵且黑底不誤報。
/// 4. Focal + Tversky＋OHEM＋EMA＋驗證最佳檢查點組合訓練與中斷續訓。
/// </summary>
[Collection("NativeSeed")]
public sealed class SegmentationTverskyOhemTests
{
    private const int W = 64;
    private const int H = 48;

    // 帶紋理的金屬灰底；缺陷為暗紅棕色小斑點。
    private static byte[] MakeMetalImage(int seed, (int X, int Y, int Size)? spot)
    {
        var rng = new Random(seed);
        var rgb = new byte[W * H * 3];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int p = (y * W + x) * 3;
                int baseV = 120 + rng.Next(-12, 13) + (x % 6 == 0 ? 18 : 0);
                rgb[p] = (byte)baseV;
                rgb[p + 1] = (byte)baseV;
                rgb[p + 2] = (byte)(baseV + 4);
            }
        }
        if (spot is { } s)
        {
            for (int y = s.Y; y < s.Y + s.Size; y++)
                for (int x = s.X; x < s.X + s.Size; x++)
                {
                    int p = (y * W + x) * 3;
                    rgb[p] = 150;
                    rgb[p + 1] = 70;
                    rgb[p + 2] = 30;
                }
        }
        return rgb;
    }

    private static SegmentationTrainSample MakeSample(string id, int seed, (int X, int Y, int Size)? spot, bool blackOk = false, bool invertedLabel = false)
    {
        var label = new ushort[W * H];
        if (spot is { } s)
        {
            for (int y = s.Y; y < s.Y + s.Size; y++)
                for (int x = s.X; x < s.X + s.Size; x++)
                    label[y * W + x] = 1;
        }
        if (invertedLabel)
        {
            for (int i = 0; i < label.Length; i++)
                label[i] = (ushort)(label[i] == 0 ? 1 : 0);
        }
        return new SegmentationTrainSample
        {
            ImageId = id,
            Width = W,
            Height = H,
            Channels = 3,
            Image = blackOk ? new byte[W * H * 3] : MakeMetalImage(seed, spot),
            Label = label,
            Focus = new byte[W * H],
            Ignore = new byte[W * H]
        };
    }

    private static readonly (int X, int Y, int Size)[] Spots =
    {
        (10, 8, 3), (40, 12, 3), (22, 30, 3), (50, 34, 3), (30, 20, 3), (14, 38, 3)
    };

    /// <summary>大面積背景＋極小瑕疵（3×3＝9 像素，約 0.29%）訓練集，含全黑 OK 與金屬 OK。</summary>
    private static List<SegmentationTrainSample> TinyDefectTrainSet()
    {
        var samples = new List<SegmentationTrainSample>();
        for (int i = 0; i < Spots.Length; i++)
            samples.Add(MakeSample($"ng{i}", 100 + i, Spots[i]));
        samples.Add(MakeSample("okBlack1", 0, null, blackOk: true));
        samples.Add(MakeSample("okBlack2", 0, null, blackOk: true));
        samples.Add(MakeSample("okMetal1", 300, null));
        samples.Add(MakeSample("okMetal2", 301, null));
        return samples;
    }

    private static SegmentationTrainConfig MakeCpuConfig(int epochs, int seed) => new()
    {
        Architecture = SegmentationArchitecture.SmallDefect,
        ChannelMode = ChannelMode.Color,
        Epochs = epochs,
        BatchSize = 2,
        Seed = seed,
        PrecisionMode = PrecisionLevelMode.Manual,
        CustomInputWidth = W,
        CustomInputHeight = H,
        DeviceMode = ComputeDeviceMode.Cpu,
        PreferCuda = false,
        CpuThreads = 2
    };

    private static (OpenProjectState Project, string NodeId) CreateSegProject(TempWorkspace tmp, string name)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject(name);
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        return (project, project.Flow.Nodes.First(n => n.TypeId == "segment").Id);
    }

    private static List<double> CurveLosses(string json)
    {
        var list = new List<double>();
        using var doc = JsonDocument.Parse(json);
        foreach (var p in doc.RootElement.GetProperty("curves").EnumerateArray())
            list.Add(p.GetProperty("loss").GetDouble());
        return list;
    }

    private static void AssertAllFinite(IEnumerable<double> values)
    {
        foreach (var v in values)
            Assert.True(double.IsFinite(v), $"損失出現非有限值：{v}");
    }

    private static (float[] Scores, bool Finite) InferScores(SegmentationTrainingService svc, OpenProjectState project, string nodeId, string id, byte[] img)
    {
        var res = svc.InferImage(project, nodeId, id, img, W, H, 3, new SegmentationInferConfig
        {
            DeviceMode = ComputeDeviceMode.Cpu,
            PreferCuda = false,
            CpuThreads = 2,
            PixelThreshold = 0.5,
            RegionThreshold = 0.5
        }, writeProbCache: false);
        Assert.True(res.Success, res.Message);
        var map = svc.TryLoadPrediction(project.RootPath, nodeId, id)!;
        bool finite = map.Scores.All(float.IsFinite);
        return (map.Scores.ToArray(), finite);
    }

    private static int ForegroundCount(float[] scores)
    {
        int n = W * H;
        int fg = 0;
        for (int i = 0; i < n; i++)
            if (scores[n + i] >= 0.5f) fg++;
        return fg;
    }

    private static JsonDocument ReadJson(string path) => JsonDocument.Parse(File.ReadAllText(path));

    [Fact]
    public void Defaults_AndLegacyJson_AreBackwardCompatible_AndClampSafely()
    {
        var fresh = new SegmentationTrainConfig();
        Assert.Equal(SegmentationLossMode.FocalDice, fresh.LossMode);
        Assert.Equal(0.3, fresh.TverskyAlpha, 9);
        Assert.Equal(0.7, fresh.TverskyBeta, 9);
        Assert.False(fresh.UsePixelOhem);
        Assert.Equal(0.25, fresh.OhemTopKRatio, 9);

        // 舊版專案 JSON：沒有任何 P1-1 欄位
        const string oldTrainJson = """{"Epochs":15,"BatchSize":4,"Seed":7,"UseEma":true}""";
        var cfg = JsonSerializer.Deserialize<SegmentationTrainConfig>(oldTrainJson)!;
        Assert.Equal(SegmentationLossMode.FocalDice, cfg.LossMode);
        Assert.Equal(0.3, cfg.TverskyAlpha, 9);
        Assert.Equal(0.7, cfg.TverskyBeta, 9);
        Assert.False(cfg.UsePixelOhem);
        Assert.Equal(0.25, cfg.OhemTopKRatio, 9);
        Assert.Equal("focal_dice", cfg.GetLossSettings().LossMode);

        // 夾限
        cfg.TverskyAlpha = 2.0;
        cfg.TverskyBeta = -1.0;
        cfg.OhemTopKRatio = 0.0;
        cfg.Clamp();
        Assert.Equal(0.95, cfg.TverskyAlpha, 9);
        Assert.Equal(0.05, cfg.TverskyBeta, 9);
        Assert.Equal(0.05, cfg.OhemTopKRatio, 9);
        cfg.OhemTopKRatio = 5;
        cfg.Clamp();
        Assert.Equal(1.0, cfg.OhemTopKRatio, 9);

        // NaN／Inf 防呆回退預設
        cfg.TverskyAlpha = double.NaN;
        cfg.TverskyBeta = double.PositiveInfinity;
        cfg.OhemTopKRatio = double.NegativeInfinity;
        cfg.Clamp();
        Assert.Equal(0.3, cfg.TverskyAlpha, 9);
        Assert.Equal(0.7, cfg.TverskyBeta, 9);
        Assert.Equal(0.25, cfg.OhemTopKRatio, 9);

        // 舊 model-meta.json 與 resume-meta.json
        const string oldMetaJson = """{"nodeId":"seg1","architecture":"SmallDefect","numClasses":2,"epochsFinished":10}""";
        var meta = JsonSerializer.Deserialize<ModelMetaDocument>(oldMetaJson, VzAiStudio.Core.IO.JsonFileStore.Options)!;
        Assert.Equal("focal_dice", meta.LossMode);
        Assert.Equal(0.3, meta.TverskyAlpha, 9);
        Assert.Equal(0.7, meta.TverskyBeta, 9);
        Assert.False(meta.UsePixelOhem);
        Assert.Equal(0.25, meta.OhemTopKRatio, 9);

        const string oldResumeJson = """{"nodeId":"seg1","module":"segment","completedEpochs":3}""";
        var resume = JsonSerializer.Deserialize<VzAiStudio.Core.Detection.ResumeMetaDocument>(oldResumeJson, VzAiStudio.Core.IO.JsonFileStore.Options)!;
        Assert.Equal("focal_dice", resume.LossMode);
        Assert.Equal(0.3, resume.TverskyAlpha, 9);
        Assert.Equal(0.7, resume.TverskyBeta, 9);
        Assert.False(resume.UsePixelOhem);
        Assert.Equal(0.25, resume.OhemTopKRatio, 9);

        // 未知模式字串回退 focal_dice
        var unknown = new SegmentationLossSettings { LossMode = "something_else" };
        unknown.Clamp();
        Assert.Equal("focal_dice", unknown.LossMode);
    }

    [Fact]
    public void DefaultFocalDice_TrainsAndRecordsLossSettings_CpuOnly()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;

        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "預設FocalDice");
        var res = svc.Train(project, nodeId, MakeCpuConfig(6, 11), TinyDefectTrainSet());
        Assert.True(res.Success, res.Message);
        AssertAllFinite(CurveLosses(res.Json));

        var nodeDir = SegmentationTrainingService.NodeDir(project.RootPath, nodeId);
        using (var meta = ReadJson(Path.Combine(nodeDir, "model-meta.json")))
        {
            Assert.Equal("focal_dice", meta.RootElement.GetProperty("lossMode").GetString());
            Assert.False(meta.RootElement.GetProperty("usePixelOhem").GetBoolean());
            Assert.Equal(0.25, meta.RootElement.GetProperty("ohemTopKRatio").GetDouble(), 9);
        }
        using (var resume = ReadJson(Path.Combine(nodeDir, "resume-meta.json")))
        {
            Assert.Equal("focal_dice", resume.RootElement.GetProperty("lossMode").GetString());
            Assert.False(resume.RootElement.GetProperty("usePixelOhem").GetBoolean());
        }
        var saved = SegmentationLossSettings.TryLoadProjectSettings(nodeDir);
        Assert.NotNull(saved);
        Assert.Equal(SegmentationLossMode.FocalDice, saved!.Mode);
    }

    [Fact]
    public void FocalTversky_SameSeed_IsDeterministic_Converges_AndRecordsMeta_CpuOnly()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;

        (List<double> Losses, string MetaJson) RunOnce()
        {
            using var tmp = new TempWorkspace();
            var (project, nodeId) = CreateSegProject(tmp, "Tversky同種子");
            var cfg = MakeCpuConfig(30, 2027);
            cfg.LossMode = SegmentationLossMode.FocalTversky;
            cfg.TverskyAlpha = 0.3;
            cfg.TverskyBeta = 0.7;
            var res = svc.Train(project, nodeId, cfg, TinyDefectTrainSet());
            Assert.True(res.Success, res.Message);
            var nodeDir = SegmentationTrainingService.NodeDir(project.RootPath, nodeId);
            return (CurveLosses(res.Json), File.ReadAllText(Path.Combine(nodeDir, "model-meta.json")));
        }

        var a = RunOnce();
        var b = RunOnce();
        Assert.Equal(30, a.Losses.Count);
        Assert.Equal(a.Losses.Count, b.Losses.Count);
        AssertAllFinite(a.Losses);
        for (int i = 0; i < a.Losses.Count; i++)
            Assert.True(Math.Abs(a.Losses[i] - b.Losses[i]) <= 1e-6, $"第 {i + 1} 輪 loss 不一致：{a.Losses[i]:R} vs {b.Losses[i]:R}");
        Assert.True(a.Losses[^1] < a.Losses[0], $"Tversky loss 未下降：{a.Losses[0]} → {a.Losses[^1]}");

        using var meta = JsonDocument.Parse(a.MetaJson);
        Assert.Equal("focal_tversky", meta.RootElement.GetProperty("lossMode").GetString());
        Assert.Equal(0.3, meta.RootElement.GetProperty("tverskyAlpha").GetDouble(), 9);
        Assert.Equal(0.7, meta.RootElement.GetProperty("tverskyBeta").GetDouble(), 9);
    }

    [Fact]
    public void PixelOhem_TinyDefectOnLargeBackground_Converges_DetectsDefect_AndBlackOkNoFalsePositive_CpuOnly()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;

        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "OHEM極小瑕疵");
        var cfg = MakeCpuConfig(60, 42);
        cfg.UsePixelOhem = true;
        cfg.OhemTopKRatio = 0.25;
        var res = svc.Train(project, nodeId, cfg, TinyDefectTrainSet());
        Assert.True(res.Success, res.Message);
        var losses = CurveLosses(res.Json);
        Assert.Equal(60, losses.Count);
        AssertAllFinite(losses);
        Assert.True(losses[^1] < losses[0], $"OHEM loss 未下降：{losses[0]} → {losses[^1]}");

        var meta = svc.TryLoadMeta(project.RootPath, nodeId)!;
        Assert.True(meta.UsePixelOhem);
        Assert.Equal(0.25, meta.OhemTopKRatio, 9);
        Assert.Equal("focal_dice", meta.LossMode);

        var unseen = InferScores(svc, project, nodeId, "testNg", MakeMetalImage(777, (36, 26, 3)));
        Assert.True(unseen.Finite, "推理機率出現 NaN/Inf");
        int hit = 0;
        for (int y = 26; y < 29; y++)
            for (int x = 36; x < 39; x++)
                if (unseen.Scores[W * H + y * W + x] >= 0.5f) hit++;
        Assert.True(hit > 0, $"OHEM 訓練後極小缺陷未被檢出，前景像素數 {ForegroundCount(unseen.Scores)}");

        var black = InferScores(svc, project, nodeId, "testBlackOk", new byte[W * H * 3]);
        Assert.True(black.Finite);
        Assert.Equal(0, ForegroundCount(black.Scores));
    }

    [Fact]
    public void TverskyOhemEmaBest_ResumeKeepsSettings_AndDoesNotOverwriteBetterCheckpoint_CpuOnly()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;

        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "TverskyOHEM續訓");
        var train = TinyDefectTrainSet();
        var val = new List<SegmentationTrainSample>
        {
            MakeSample("val_ng1", 41, (18, 18, 3)),
            MakeSample("val_ok1", 42, null)
        };

        SegmentationTrainConfig MakeCombo(int epochs)
        {
            var c = MakeCpuConfig(epochs, 2026);
            c.LossMode = SegmentationLossMode.FocalTversky;
            c.TverskyAlpha = 0.3;
            c.TverskyBeta = 0.7;
            c.UsePixelOhem = true;
            c.OhemTopKRatio = 0.25;
            c.UseEma = true;
            c.EmaDecay = 0.99;
            c.KeepBestValidationCheckpoint = true;
            return c;
        }

        var r1 = svc.Train(project, nodeId, MakeCombo(8), train, validationSamples: val);
        Assert.True(r1.Success, r1.Message);
        AssertAllFinite(CurveLosses(r1.Json));
        Assert.True(svc.CanResume(project.RootPath, nodeId));
        var meta1 = svc.TryLoadMeta(project.RootPath, nodeId)!;
        var resume1 = svc.TryLoadResumeMeta(project.RootPath, nodeId)!;
        Assert.Equal("focal_tversky", meta1.LossMode);
        Assert.True(meta1.UsePixelOhem);
        Assert.Equal("focal_tversky", resume1.LossMode);
        Assert.True(resume1.UsePixelOhem);
        Assert.Equal(0.7, resume1.TverskyBeta, 9);
        Assert.True(resume1.EmaSteps > 0);
        Assert.True(meta1.BestValLoss.HasValue && double.IsFinite(meta1.BestValLoss.Value));
        var curves1 = svc.LoadCurvesOrDefault(project.RootPath, nodeId);
        Assert.All(curves1.Points, p => Assert.True(p.ValLoss.HasValue && double.IsFinite(p.ValLoss.Value)));

        var probe = MakeMetalImage(88, (36, 26, 3));
        var before = InferScores(svc, project, nodeId, "probe1", probe).Scores;

        // 續訓：驗證集標籤反轉，讓新輪次驗證損失變差，確認不覆蓋先前最佳權重。
        var degradedVal = new List<SegmentationTrainSample>
        {
            MakeSample("val_bad1", 41, (18, 18, 3), invertedLabel: true),
            MakeSample("val_bad2", 42, null, invertedLabel: true)
        };
        var cfg2 = MakeCombo(8);
        cfg2.TrainMode = TrainMode.Resume;
        cfg2.ExtraEpochs = 3;
        var r2 = svc.Train(project, nodeId, cfg2, train, validationSamples: degradedVal);
        Assert.True(r2.Success, r2.Message);
        AssertAllFinite(CurveLosses(r2.Json));

        var meta2 = svc.TryLoadMeta(project.RootPath, nodeId)!;
        var resume2 = svc.TryLoadResumeMeta(project.RootPath, nodeId)!;
        Assert.Equal(11, meta2.EpochsFinished);
        Assert.True(resume2.EmaSteps > resume1.EmaSteps);
        Assert.Equal("focal_tversky", meta2.LossMode);
        Assert.True(meta2.UsePixelOhem);
        Assert.Equal("focal_tversky", resume2.LossMode);
        Assert.Equal(meta1.BestEpoch, meta2.BestEpoch);
        Assert.True(Math.Abs(meta2.BestValLoss!.Value - meta1.BestValLoss!.Value) <= 1e-6,
            $"續訓未超越時應保留先前最佳驗證損失：{meta1.BestValLoss.Value:R} vs {meta2.BestValLoss.Value:R}");

        var after = InferScores(svc, project, nodeId, "probe2", probe).Scores;
        Assert.Equal(before.Length, after.Length);
        for (int i = 0; i < before.Length; i++)
            Assert.True(Math.Abs(before[i] - after[i]) <= 1e-5, "續訓未超越先前最佳時，最終輸出模型權重不得退化覆蓋。");
    }
}
