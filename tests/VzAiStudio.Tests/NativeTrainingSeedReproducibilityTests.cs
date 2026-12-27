using System.Text.Json;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 原生訓練隨機種子可重現性回歸測試：
/// 原生引擎在建構模型（權重初始化）之前會呼叫 torch::manual_seed(seed)，
/// 因此相同 Seed 連訓兩次，最終 loss 與推理分數應高度一致。
/// 全程 CPU-only、小圖少輪數，保持快速。
/// </summary>
[Collection("NativeSeed")]
public sealed class NativeTrainingSeedReproducibilityTests
{
    private const int W = 32;
    private const int H = 32;

    private static List<double> CurveLosses(string json)
    {
        var list = new List<double>();
        using var doc = JsonDocument.Parse(json);
        foreach (var p in doc.RootElement.GetProperty("curves").EnumerateArray())
            list.Add(p.GetProperty("loss").GetDouble());
        return list;
    }

    private static byte[] MakeSegImage(int seed, bool defect)
    {
        var rng = new Random(seed);
        var rgb = new byte[W * H * 3];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int p = (y * W + x) * 3;
                int b = 100 + rng.Next(-8, 9);
                bool d = defect && x >= 12 && x < 20 && y >= 12 && y < 20;
                rgb[p] = (byte)(d ? 200 : b);
                rgb[p + 1] = (byte)(d ? 70 : b);
                rgb[p + 2] = (byte)(d ? 40 : b + 3);
            }
        }
        return rgb;
    }

    private static SegmentationTrainSample MakeSegSample(string id, int seed, bool defect)
    {
        var label = new ushort[W * H];
        if (defect)
            for (int y = 12; y < 20; y++)
                for (int x = 12; x < 20; x++)
                    label[y * W + x] = 1;
        return new SegmentationTrainSample
        {
            ImageId = id,
            Width = W,
            Height = H,
            Channels = 3,
            Image = MakeSegImage(seed, defect),
            Label = label,
            Focus = new byte[W * H],
            Ignore = new byte[W * H]
        };
    }

    private sealed record SegRun(List<double> Losses, float[] Scores);

    private static SegRun TrainSegmentationOnce()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("分割種子可重現");
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var nodeId = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        var svc = new SegmentationTrainingService();

        var samples = new List<SegmentationTrainSample>
        {
            MakeSegSample("ng1", 1, true),
            MakeSegSample("ng2", 2, true),
            MakeSegSample("ok1", 3, false),
            MakeSegSample("ok2", 4, false)
        };
        var cfg = new SegmentationTrainConfig
        {
            Architecture = SegmentationArchitecture.SmallDefect,
            ChannelMode = ChannelMode.Color,
            Epochs = 6,
            BatchSize = 2,
            Seed = 1234,
            PrecisionMode = PrecisionLevelMode.Manual,
            CustomInputWidth = W,
            CustomInputHeight = H,
            DeviceMode = ComputeDeviceMode.Cpu,
            PreferCuda = false,
            CpuThreads = 2
        };
        var train = svc.Train(project, nodeId, cfg, samples);
        Assert.True(train.Success, train.Message);

        var infer = new SegmentationInferConfig
        {
            DeviceMode = ComputeDeviceMode.Cpu,
            PreferCuda = false,
            CpuThreads = 2,
            PixelThreshold = 0.5,
            RegionThreshold = 0.5
        };
        var res = svc.InferImage(project, nodeId, "probe", MakeSegImage(9, true), W, H, 3, infer, writeProbCache: false);
        Assert.True(res.Success, res.Message);
        var map = svc.TryLoadPrediction(project.RootPath, nodeId, "probe")!;
        return new SegRun(CurveLosses(train.Json), (float[])map.Scores.Clone());
    }

    [Fact]
    public void Segmentation_SameSeed_TwoTrainings_GiveSameLossAndScores_CpuOnly()
    {
        if (!new SegmentationTrainingService().Native.Probe().HasLibTorch) return;
        var a = TrainSegmentationOnce();
        var b = TrainSegmentationOnce();

        Assert.Equal(6, a.Losses.Count);
        Assert.Equal(a.Losses.Count, b.Losses.Count);
        for (int i = 0; i < a.Losses.Count; i++)
            Assert.True(Math.Abs(a.Losses[i] - b.Losses[i]) <= 1e-6,
                $"第 {i + 1} 輪 loss 不一致：{a.Losses[i]:R} vs {b.Losses[i]:R}");

        Assert.Equal(a.Scores.Length, b.Scores.Length);
        double maxDiff = 0;
        for (int i = 0; i < a.Scores.Length; i++)
            maxDiff = Math.Max(maxDiff, Math.Abs(a.Scores[i] - b.Scores[i]));
        // 容許浮點運算順序造成的極小尾數差，但不同初始權重造成的差異會遠大於此。
        Assert.True(maxDiff <= 1e-5, $"相同 Seed 兩次訓練的推理分數不一致，最大差異 {maxDiff:R}");
    }

    private static byte[] SolidRgb(byte r, byte g, byte b, int noiseSeed)
    {
        var rng = new Random(noiseSeed);
        var buf = new byte[W * H * 3];
        for (int i = 0; i < W * H; i++)
        {
            buf[i * 3] = (byte)Math.Clamp(r + rng.Next(-10, 11), 0, 255);
            buf[i * 3 + 1] = (byte)Math.Clamp(g + rng.Next(-10, 11), 0, 255);
            buf[i * 3 + 2] = (byte)Math.Clamp(b + rng.Next(-10, 11), 0, 255);
        }
        return buf;
    }

    private sealed record ClsRun(List<double> Losses, List<double> OkScores, List<double> NgScores);

    private static List<double> InferScores(ClassificationTrainingService svc, OpenProjectState project, string nodeId, string id, byte[] img)
    {
        var infer = new ClassificationInferConfig { DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2 };
        var res = svc.InferImage(project, nodeId, id, img, W, H, 3, infer);
        Assert.True(res.Success, res.Message);
        using var doc = JsonDocument.Parse(res.Json);
        var list = new List<double>();
        foreach (var s in doc.RootElement.GetProperty("scores").EnumerateArray())
            list.Add(s.GetDouble());
        Assert.NotEmpty(list);
        return list;
    }

    private static ClsRun TrainClassificationOnce()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("分類種子可重現");
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("classify", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var nodeId = project.Flow.Nodes.First(n => n.TypeId == "classify").Id;

        var clsDoc = tmp.Session.Classifications.LoadOrCreate(project, nodeId);
        clsDoc.Palette.Classes =
        [
            new ClassificationLabelClass { Id = 1, Name = "OK", Color = "#2ECC71" },
            new ClassificationLabelClass { Id = 2, Name = "NG", Color = "#E74C3C" }
        ];
        tmp.Session.Classifications.SaveDocument(project.RootPath, clsDoc);

        var samples = new List<ClassificationTrainSample>
        {
            new() { ImageId = "ok1", Image = SolidRgb(40, 180, 60, 1), Width = W, Height = H, Channels = 3, ClassId = 1 },
            new() { ImageId = "ok2", Image = SolidRgb(50, 170, 70, 2), Width = W, Height = H, Channels = 3, ClassId = 1 },
            new() { ImageId = "ng1", Image = SolidRgb(210, 70, 30, 3), Width = W, Height = H, Channels = 3, ClassId = 2 },
            new() { ImageId = "ng2", Image = SolidRgb(200, 80, 40, 4), Width = W, Height = H, Channels = 3, ClassId = 2 }
        };
        var svc = tmp.Session.ClassificationTraining;
        // 只訓練 3 輪，模型尚未收斂，最終 loss 與分數會明顯受初始權重影響，最適合驗證種子是否生效。
        var train = svc.Train(project, nodeId, new ClassificationTrainConfig
        {
            DeviceMode = ComputeDeviceMode.Cpu,
            Epochs = 3,
            BatchSize = 2,
            InputWidth = W,
            InputHeight = H,
            Seed = 7,
            CpuThreads = 2
        }, clsDoc, samples);
        Assert.True(train.Success, train.Message);

        return new ClsRun(
            CurveLosses(train.Json),
            InferScores(svc, project, nodeId, "probeOk", SolidRgb(45, 175, 65, 5)),
            InferScores(svc, project, nodeId, "probeNg", SolidRgb(205, 75, 35, 6)));
    }

    [Fact]
    public void Classification_SameSeed_TwoTrainings_GiveSameLossAndScores_CpuOnly()
    {
        if (!new SegmentationTrainingService().Native.Probe().HasLibTorch) return;
        var a = TrainClassificationOnce();
        var b = TrainClassificationOnce();

        Assert.Equal(3, a.Losses.Count);
        Assert.Equal(a.Losses.Count, b.Losses.Count);
        for (int i = 0; i < a.Losses.Count; i++)
            Assert.True(Math.Abs(a.Losses[i] - b.Losses[i]) <= 1e-6,
                $"第 {i + 1} 輪分類 loss 不一致：{a.Losses[i]:R} vs {b.Losses[i]:R}");

        foreach (var (sa, sb, name) in new[] { (a.OkScores, b.OkScores, "OK"), (a.NgScores, b.NgScores, "NG") })
        {
            Assert.Equal(sa.Count, sb.Count);
            for (int i = 0; i < sa.Count; i++)
                Assert.True(Math.Abs(sa[i] - sb[i]) <= 1e-5,
                    $"相同 Seed 兩次訓練的 {name} 推理分數不一致：{sa[i]:R} vs {sb[i]:R}");
        }
    }
}
