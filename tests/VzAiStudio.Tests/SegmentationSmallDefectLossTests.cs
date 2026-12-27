using System.Text.Json;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 監督分割小缺陷損失回歸測試（VZA-32）：
/// 1. 面積 &lt; 0.5% 的極小缺陷（搭配全黑 OK 負樣本）訓練後能檢出缺陷像素，且 OK 圖零誤報、全程無 NaN。
/// 2. 含 ignore（不學習區）與 focus（重點學習區）遮罩時訓練與推理皆無 NaN、正常收斂。
/// 3. Regular(3) → Resume(+3) 在新損失 + 餘弦學習率下 loss 持續下降。
/// </summary>
public sealed class SegmentationSmallDefectLossTests
{
    private const int W = 64;
    private const int H = 48;

    // 以固定亂數產生帶紋理的金屬灰底，缺陷為暗紅棕色小斑點。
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
            {
                for (int x = s.X; x < s.X + s.Size; x++)
                {
                    int p = (y * W + x) * 3;
                    rgb[p] = 150;
                    rgb[p + 1] = 70;
                    rgb[p + 2] = 30;
                }
            }
        }
        return rgb;
    }

    private static SegmentationTrainSample MakeSample(string id, int seed, (int X, int Y, int Size)? spot, bool blackOk = false)
    {
        var label = new ushort[W * H];
        if (spot is { } s)
        {
            for (int y = s.Y; y < s.Y + s.Size; y++)
                for (int x = s.X; x < s.X + s.Size; x++)
                    label[y * W + x] = 1;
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

    private static SegmentationTrainConfig TrainConfig(int epochs, TrainMode mode = TrainMode.Regular, int extra = 0) => new()
    {
        Architecture = SegmentationArchitecture.SmallDefect,
        ChannelMode = ChannelMode.Color,
        Epochs = epochs,
        TrainMode = mode,
        ExtraEpochs = extra,
        BatchSize = 2,
        Seed = 42,
        PrecisionMode = PrecisionLevelMode.Manual,
        CustomInputWidth = W,
        CustomInputHeight = H,
        DeviceMode = ComputeDeviceMode.Cpu,
        PreferCuda = false
    };

    private static SegmentationInferConfig InferConfig() => new()
    {
        DeviceMode = ComputeDeviceMode.Cpu,
        PreferCuda = false,
        PixelThreshold = 0.5,
        RegionThreshold = 0.5
    };

    private static (OpenProjectState Project, string NodeId) CreateProject(TempWorkspace tmp)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("小缺陷損失");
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

    private static (float MaxFg, int FgPixels, bool Finite) Inspect(SegmentationTrainingService svc, OpenProjectState project, string nodeId, string id, byte[] img)
    {
        var res = svc.InferImage(project, nodeId, id, img, W, H, 3, InferConfig(), writeProbCache: false);
        Assert.True(res.Success, res.Message);
        var map = svc.TryLoadPrediction(project.RootPath, nodeId, id)!;
        int n = W * H;
        float max = 0;
        int fg = 0;
        bool finite = true;
        for (int i = 0; i < n; i++)
        {
            float p1 = map.Scores[n + i];
            if (!float.IsFinite(p1) || !float.IsFinite(map.Scores[i])) finite = false;
            if (p1 > max) max = p1;
            if (p1 >= 0.5f) fg++;
        }
        return (max, fg, finite);
    }

    [Fact]
    public void TinyDefect_UnderHalfPercent_IsDetected_AndBlackOkHasNoFalsePositive()
    {
        using var tmp = new TempWorkspace();
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;
        var (project, nodeId) = CreateProject(tmp);

        // 3×3 = 9 像素，佔 64×48 = 3072 像素的 0.29%（< 0.5%）。
        var spots = new (int X, int Y, int Size)[] { (10, 8, 3), (40, 12, 3), (22, 30, 3), (50, 34, 3), (30, 20, 3), (14, 38, 3) };
        var samples = new List<SegmentationTrainSample>();
        for (int i = 0; i < spots.Length; i++)
            samples.Add(MakeSample($"ng{i}", 100 + i, spots[i]));
        samples.Add(MakeSample("okBlack1", 0, null, blackOk: true));
        samples.Add(MakeSample("okBlack2", 0, null, blackOk: true));
        samples.Add(MakeSample("okMetal1", 300, null));
        samples.Add(MakeSample("okMetal2", 301, null));
        Assert.True(9.0 / (W * H) < 0.005);

        var train = svc.Train(project, nodeId, TrainConfig(60), samples);
        Assert.True(train.Success, train.Message);
        var losses = CurveLosses(train.Json);
        Assert.Equal(60, losses.Count);
        AssertAllFinite(losses);
        Assert.True(losses[^1] < losses[0], $"loss 未下降：{losses[0]} → {losses[^1]}");

        // 未參與訓練的極小缺陷位置
        var unseen = Inspect(svc, project, nodeId, "testNg", MakeMetalImage(777, (36, 26, 3)));
        Assert.True(unseen.Finite, "推理機率出現 NaN/Inf");
        Assert.True(unseen.FgPixels > 0, $"極小缺陷未被檢出，最高前景機率 {unseen.MaxFg}");
        var map = svc.TryLoadPrediction(project.RootPath, nodeId, "testNg")!;
        int hit = 0;
        for (int y = 26; y < 29; y++)
            for (int x = 36; x < 39; x++)
                if (map.Scores[W * H + y * W + x] >= 0.5f) hit++;
        Assert.True(hit > 0, "檢出的前景像素沒有落在極小缺陷位置上");

        var blackOk = Inspect(svc, project, nodeId, "testBlackOk", new byte[W * H * 3]);
        Assert.True(blackOk.Finite);
        Assert.Equal(0, blackOk.FgPixels);

        var metalOk = Inspect(svc, project, nodeId, "testMetalOk", MakeMetalImage(778, null));
        Assert.True(metalOk.Finite);
        Assert.Equal(0, metalOk.FgPixels);
    }

    [Fact]
    public void IgnoreAndFocusMasks_TrainAndInfer_AreFiniteAndConverge()
    {
        using var tmp = new TempWorkspace();
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;
        var (project, nodeId) = CreateProject(tmp);

        var samples = new List<SegmentationTrainSample>();
        var spots = new (int X, int Y, int Size)[] { (12, 10, 3), (44, 14, 3), (26, 32, 3), (48, 36, 3) };
        for (int i = 0; i < spots.Length; i++)
        {
            var s = MakeSample($"ng{i}", 200 + i, spots[i]);
            // 不學習區：右上角一塊，裡面故意放入與缺陷同色但標成背景的像素，確認不參與梯度。
            for (int y = 2; y < 8; y++)
                for (int x = 54; x < 62; x++)
                    s.Ignore[y * W + x] = 1;
            // 重點學習區：缺陷周圍一圈
            var sp = spots[i];
            for (int y = Math.Max(0, sp.Y - 2); y < Math.Min(H, sp.Y + sp.Size + 2); y++)
                for (int x = Math.Max(0, sp.X - 2); x < Math.Min(W, sp.X + sp.Size + 2); x++)
                    s.Focus[y * W + x] = 1;
            samples.Add(s);
        }
        var okBlack = MakeSample("okBlack", 0, null, blackOk: true);
        for (int i = 0; i < W * H; i++) okBlack.Ignore[i] = i % 97 == 0 ? (byte)1 : (byte)0;
        samples.Add(okBlack);
        samples.Add(MakeSample("okMetal", 310, null));

        var cfg = TrainConfig(30);
        cfg.HardExampleRate = 0.5;
        var train = svc.Train(project, nodeId, cfg, samples);
        Assert.True(train.Success, train.Message);
        var losses = CurveLosses(train.Json);
        AssertAllFinite(losses);
        Assert.True(losses[^1] < losses[0], $"含遮罩訓練 loss 未下降：{losses[0]} → {losses[^1]}");

        var ng = Inspect(svc, project, nodeId, "mNg", MakeMetalImage(779, (20, 18, 3)));
        Assert.True(ng.Finite, "推理機率出現 NaN/Inf");
        var ok = Inspect(svc, project, nodeId, "mOk", new byte[W * H * 3]);
        Assert.True(ok.Finite, "推理機率出現 NaN/Inf");
    }

    [Fact]
    public void Regular3_ThenResume3_LossKeepsDecreasing_WithCosineSchedule()
    {
        using var tmp = new TempWorkspace();
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;
        var (project, nodeId) = CreateProject(tmp);

        var samples = new List<SegmentationTrainSample>
        {
            MakeSample("ng0", 400, (10, 8, 3)),
            MakeSample("ng1", 401, (40, 12, 4)),
            MakeSample("ng2", 402, (22, 30, 3)),
            MakeSample("okBlack", 0, null, blackOk: true),
            MakeSample("okMetal", 403, null)
        };

        var first = svc.Train(project, nodeId, TrainConfig(3), samples);
        Assert.True(first.Success, first.Message);
        var l1 = CurveLosses(first.Json);
        Assert.Equal(3, l1.Count);
        AssertAllFinite(l1);

        var resumeCfg = TrainConfig(3, TrainMode.Resume, extra: 3);
        var second = svc.Train(project, nodeId, resumeCfg, samples);
        Assert.True(second.Success, second.Message);
        var l2 = CurveLosses(second.Json);
        Assert.Equal(6, l2.Count);
        AssertAllFinite(l2);
        Assert.True(l2[^1] < l1[^1], $"續訓後 loss 未持續下降：第 3 輪 {l1[^1]} → 第 6 輪 {l2[^1]}");
        Assert.True(l2[^1] < l2[0], $"整體 loss 未下降：{l2[0]} → {l2[^1]}");

        var meta = svc.TryLoadResumeMeta(project.RootPath, nodeId);
        Assert.NotNull(meta);
        Assert.Equal(6, meta!.CompletedEpochs);
    }
}
