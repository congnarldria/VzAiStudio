using System.IO.Compression;
using System.Text.Json.Nodes;
using VzAiStudio.Core.Deployment;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Inference;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Runtime;
using VzAiStudio.Runtime.Pipeline;
using VzAiStudio.Tests.TestSupport;
using Kind = VzAiStudio.Runtime.VzPipelineStageKind;

namespace VzAiStudio.Tests;

/// <summary>整條流程 .vzmodel：匯出、座標換算、矩形、相容性、版本與取消。</summary>
public sealed partial class FlowModelPipelineTests : IDisposable
{
    private const int W = 123, H = 90; // 寬度不是 4 的倍數
    private readonly TempWorkspace _tmp = new();
    private readonly OpenProjectState _project;
    private string Path1 => Path.Combine(_tmp.Root, "流程.vzmodel");

    public FlowModelPipelineTests()
    {
        _tmp.CreateWorkspaceFolder();
        _project = _tmp.Session.CreateProject("流程匯出");
        _project.Flow = FlowGraph.CreateDefault();
    }
    public void Dispose() => _tmp.Dispose();

    /// <summary>第一段把亮度 ≥100 當前景，之後的模型只把 ≥200 當前景。</summary>
    private sealed class PixelBackend : IVzInferenceBackend
    {
        public int Calls, MaxBatch;
        public List<int> Channels = [];
        public List<string> Configs = [];
        public Action? OnCall;
        public string Segment(string config, byte[] images, int count, int width, int height, int channels, float[] p)
        {
            Calls++; MaxBatch = Math.Max(MaxBatch, count); Channels.Add(channels); Configs.Add(config);
            OnCall?.Invoke();
            byte min = config.Contains("stage1_") ? (byte)100 : (byte)200;
            Fill(images, count, width * height, channels, min, p);
            return "{\"elapsedMs\":1,\"modelCacheHit\":true}";
        }
        public static void Fill(byte[] img, int count, int plane, int ch, byte min, float[] p)
        {
            for (int n = 0; n < count; n++)
                for (int i = 0; i < plane; i++)
                {
                    bool fg = img[(n * plane + i) * ch] >= min;
                    p[n * 2 * plane + i] = fg ? 0.1f : 0.9f;
                    p[n * 2 * plane + plane + i] = fg ? 0.9f : 0.1f;
                }
        }
        public string Run(Kind kind, string config, byte[] image, int width, int height, int channels, float[]? map) =>
            "{\"elapsedMs\":1,\"boxes\":[{\"classId\":1,\"score\":0.8,\"x\":2,\"y\":3,\"w\":6,\"h\":5}]}";
    }

    private string Add(string id, string type, string? from)
    {
        from ??= _project.Flow.Nodes[0].Id;
        _project.Flow.Nodes.Add(new FlowNodeRecord { Id = id, TypeId = type, DisplayName = "節點" + id });
        _project.Flow.Edges.Add(new FlowEdgeRecord { Id = "e" + id, FromNodeId = from, ToNodeId = id });
        if (type == "segment")
        {
            _tmp.Session.Training.SaveMeta(_project.RootPath, new ModelMetaDocument { NodeId = id, NumClasses = 2, InputWidth = 64, InputHeight = 64 });
            File.WriteAllBytes(SegmentationTrainingService.WeightsWritePath(_project.RootPath, id), [1, 2, 3]);
        }
        return id;
    }

    private void TwoStage(int padding = 4)
    {
        Add("vc1", "view-converter", null); Add("seg1", "segment", "vc1");
        Add("vc2", "view-converter", "seg1"); Add("seg2", "segment", "vc2");
        var doc = _tmp.Session.ViewConverters.PeekOrDefault(_project.RootPath, "vc2");
        doc.DynamicCrop.Padding = padding;
        _tmp.Session.ViewConverters.Save(_project.RootPath, doc);
    }

    private void Judge(JudgmentLogic logic, params JudgmentCondition[] conditions)
    {
        Add("judge", "integration", "seg2");
        var doc = _tmp.Session.Judgments.LoadOrCreate(_project, "judge");
        doc.Classes[0].BetweenConditions = logic;
        doc.Classes[0].Conditions = conditions.ToList();
        _tmp.Session.Judgments.Save(_project.RootPath, doc);
    }

    private static void Paint(byte[] img, int x, int y, int w, int h, byte v)
    {
        for (int j = y; j < y + h; j++) for (int i = x; i < x + w; i++) img[j * W + i] = v;
    }

    private static byte[] Scene()
    {
        var img = new byte[W * H];
        Paint(img, 10, 8, 30, 20, 120);
        Paint(img, 70, 50, 40, 30, 120);
        Paint(img, 80, 60, 8, 6, 220);
        return img;
    }

    private VzModelSession Open(PixelBackend b) { VzFlowModelExporter.Export(_project, Path1); return VzModelSession.OpenCore(Path1, null, null, 1, b); }
    private static VzCameraImage Img(byte[] g) => new(W, H, 1, g);

    [Fact]
    public void Run_兩段流程_缺陷矩形換算回原圖()
    {
        TwoStage(4);
        var b = new PixelBackend();
        using var s = Open(b);
        var r = s.Run(Img(Scene()), new VzRunOptions { ReturnMasks = true });
        Assert.False(r.IsOk);
        Assert.Equal("NG", r.Decision);
        Assert.Equal(2, r.Instances.Count);
        Assert.Equal(0, r.Instances[0].Index);
        Assert.Equal(new VzRect(10, 8, 30, 20), r.Instances[0].Rect);
        Assert.Equal(600, r.Instances[0].Area);
        Assert.InRange(r.Instances[0].Score, 0.89, 0.91);
        Assert.Equal(new VzRect(66, 46, 48, 38), r.Instances[1].CropRect);
        var d = Assert.Single(r.Defects);
        Assert.Equal(1, d.InstanceIndex);
        Assert.Equal("seg2", d.StageId);
        Assert.Equal(new VzRect(80, 60, 8, 6), d.Rect);
        Assert.Equal(48, d.Area);
        Assert.Equal(1, r.Instances[1].DefectCount);
        Assert.True(d.Mask!.Contains(80, 60));
        Assert.False(d.Mask.Contains(79, 60));
        Assert.Equal(new[] { "vc1", "seg1", "vc2", "seg2" }, r.StageTimings.Select(t => t.StageId));
        Assert.All(r.StageTimings, t => Assert.True(t.ElapsedMs >= 0));
        Assert.Equal(2, r.StageTimings[3].ViewCount);
        Assert.All(b.Channels, c => Assert.Equal(1, c));
        Assert.Contains("\"precisionMode\":\"fp32\"", b.Configs[0]);
        Assert.Contains("\"cpuThreads\":1", b.Configs[0]);
        Assert.Null(s.Run(Img(Scene())).Defects[0].Mask);
    }

    [Fact]
    public void Run_動態裁切最小面積會從個體清單拿掉過小區塊()
    {
        TwoStage(4);
        var doc = _tmp.Session.ViewConverters.PeekOrDefault(_project.RootPath, "vc2");
        doc.DynamicCrop.MinComponentArea = 200;
        _tmp.Session.ViewConverters.Save(_project.RootPath, doc);
        var img = Scene();
        Paint(img, 2, 70, 8, 8, 120); // 面積 64，低於動態裁切最小面積 200
        using var s = Open(new PixelBackend());
        var r = s.Run(Img(img), new VzRunOptions { ReturnMasks = true });
        Assert.Equal(2, r.Instances.Count);
        Assert.DoesNotContain(r.Instances, inst => inst.Area < 200);
        Assert.All(r.Instances, inst => Assert.True(inst.CropRect.Width > 0 && inst.CropRect.Height > 0));
        Assert.Equal(2, r.StageTimings.Single(t => t.StageId == "seg2").ViewCount);
    }

    [Fact]
    public void Run_同尺寸裁切合併批次且支援帶補位的列()
    {
        TwoStage(0);
        var b = new PixelBackend();
        using var s = Open(b);
        s.UpdateRuntimeConfig(c => { var k = c.GetStageConfig("vc2"); k.FixedCropWidth = 32; k.FixedCropHeight = 32; });
        var g = Scene();
        int stride = 124;
        var padded = new byte[stride * H];
        for (int y = 0; y < H; y++) Array.Copy(g, y * W, padded, y * stride, W);
        var r = s.Run(new VzCameraImage(W, H, 1, padded, stride));
        Assert.Equal(2, b.MaxBatch);
        Assert.Equal(new VzRect(80, 60, 8, 6), Assert.Single(r.Defects).Rect);
    }

    [Fact]
    public void Run_旋轉裁切後仍映回原圖()
    {
        TwoStage(4);
        using var s = Open(new PixelBackend());
        s.UpdateRuntimeConfig(c => c.GetStageConfig("vc2").EnableRotationDeskew = true);
        var g = new byte[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                double u = (x - 60 + y - 45) / Math.Sqrt(2), v = (y - 45 - (x - 60)) / Math.Sqrt(2);
                if (Math.Abs(u) < 30 && Math.Abs(v) < 10) g[y * W + x] = u is > 5 and < 20 && Math.Abs(v) < 5 ? (byte)220 : (byte)120;
            }
        var r = s.Run(Img(g), new VzRunOptions { ReturnMasks = true });
        Assert.True(Math.Abs(Assert.Single(r.Instances).AngleDeg) > 10);
        var d = Assert.Single(r.Defects);
        var actual = Enumerable.Range(0, g.Length).Where(i => g[i] == 220).ToList();
        Assert.InRange(d.X, actual.Min(i => i % W) - 2, actual.Min(i => i % W) + 2);
        Assert.InRange(d.Y, actual.Min(i => i / W) - 2, actual.Min(i => i / W) + 2);
        Assert.True(actual.Count(i => d.Mask!.Contains(i % W, i / W)) > actual.Count * 0.8);
    }

    [Fact]
    public void Transform_多層平移與旋轉可往返()
    {
        var t = VzViewTransform.Identity(200, 200).Translate(20, 30, 100, 100).Translate(5, 6, 50, 50);
        Assert.Equal(new VzRect(26, 38, 10, 5), t.MapRect(1, 2, 10, 5, 200, 200));
        var r = t.Child(25, 25, 40, 10, 90);
        Assert.Equal(new VzRect(45, 41, 10, 40), r.MapRect(0, 0, 40, 10, 200, 200));
        r.ToOriginal(3, 4, out double x, out double y);
        r.ToView(x, y, out double bx, out double by);
        Assert.Equal(3, bx, 6); Assert.Equal(4, by, 6);
        Assert.Equal(new VzRect(0, 0, 5, 5), VzViewTransform.Identity(50, 50).Translate(-5, -5, 20, 20).MapRect(0, 0, 10, 10, 50, 50));
    }

    [Fact]
    public void 工作站與SDK裁切結果一致()
    {
        TwoStage(6);
        var g = Scene();
        var scores = new float[2 * W * H];
        PixelBackend.Fill(g, 1, W * H, 1, 100, scores);
        _tmp.Session.Training.SavePrediction(_project.RootPath, "seg1", "img1", new ProbabilityMap { Width = W, Height = H, NumClasses = 2, Scores = scores });
        var rgb = new RgbImageBuffer(W, H, g.SelectMany(v => new[] { v, v, v }).ToArray(), true);
        var prepared = new OneClickInferenceService(_tmp.Session).Prepare(_project, "seg2", "img1", rgb);
        Assert.Equal(2, prepared.Views.Count);
        using var s = Open(new PixelBackend());
        var r = s.Run(Img(g));
        for (int i = 0; i < 2; i++)
            Assert.Equal(r.Instances[i].CropRect, DynamicCropResolver.ToTransform(W, H, prepared.Views[i].View!).MapRect(0, 0, prepared.Views[i].Image.Width, prepared.Views[i].Image.Height, W, H));

        var label = g.Select(v => (ushort)(v == 220 ? 1 : 0)).ToArray();
        var samples = DynamicCropResolver.CropSamples(new SegmentationTrainSample { ImageId = "img1", Width = W, Height = H, Channels = 1, Image = g, Label = label }, prepared.Views.Select(v => v.View!).ToList());
        Assert.Equal(48, samples[1].Label.Count(v => v == 1));
        for (int i = 0; i < samples[1].Label.Length; i++) Assert.Equal(samples[1].Image[i] == 220, samples[1].Label[i] == 1);
    }

    [Theory]
    [InlineData(JudgmentLogic.And, true)]
    [InlineData(JudgmentLogic.Or, false)]
    public void Run_綜合判定規則含AND與OR(JudgmentLogic logic, bool expectOk)
    {
        TwoStage();
        Judge(logic,
            new JudgmentCondition { ModuleNodeId = "seg2", Area = new JudgmentNumericRange { Enabled = true, Op = JudgmentCompareOp.GreaterThan, Min = 10 } },
            new JudgmentCondition { ModuleNodeId = "seg2", Count = new JudgmentNumericRange { Enabled = true, Op = JudgmentCompareOp.GreaterOrEqual, Min = 5 } });
        using var s = Open(new PixelBackend());
        var r = s.Run(Img(Scene()));
        Assert.Equal(expectOk, r.IsOk);
        Assert.Equal(expectOk ? "OK" : "NG", r.DecisionClass);
        Assert.Equal("Judgment", r.StageTimings[^1].StageKind);
    }

    [Fact]
    public void 找不到個體時判NG並可關閉()
    {
        TwoStage();
        using var s = Open(new PixelBackend());
        s.Warmup();
        var empty = Img(new byte[W * H]);
        Assert.False(s.Run(empty).IsOk);
        s.UpdateRuntimeConfig(c => c.NgWhenNoInstance = false);
        Assert.True(s.Run(empty).IsOk);
    }

    private static string ReadEntry(string path, string name)
    {
        using var z = ZipFile.OpenRead(path);
        using var r = new StreamReader(z.GetEntry(name)!.Open());
        return r.ReadToEnd();
    }

    [Fact]
    public void Manifest版本為2_回存參數後清單不變()
    {
        TwoStage();
        using (var s = Open(new PixelBackend()))
        {
            var text = ReadEntry(Path1, "manifest.json");
            Assert.Equal(2, JsonNode.Parse(text)!["formatVersion"]!.GetValue<int>());
            Assert.True(s.IsFlowPackage);
            Assert.Equal(VzCropMode.Components, s.Manifest.Stages[2].Flow!.Crop!.Mode);
            Assert.False(s.RuntimeConfig.GetStageConfig("vc2").EnableRotationDeskew);
            Assert.Equal(2, s.Manifest.Stages.Where(x => x.Kind == Kind.Segmentation).Select(x => x.WeightsFile).Distinct().Count());
            Assert.Throws<VzReadOnlyManifestException>(() => s.UpdateRuntimeConfig(c => c.StageConfigs!.Add(new VzFlowStageConfig { StageId = "new" })));
            s.UpdateRuntimeConfig(c => c.GetStageConfig("vc2").CropPadding = 9);
            s.SaveRuntimeConfig();
            Assert.Equal(text, ReadEntry(Path1, "manifest.json"));
        }
        using (var s = VzModelSession.Open(Path1, VzAiStudio.Runtime.VzDeviceMode.Cpu, true))
        {
            Assert.False(s.UsedFp16);
            Assert.Equal(9, s.RuntimeConfig.GetStageConfig("vc2").CropPadding);
        }
        // 舊版單模組載入器要明確拒絕。
        Assert.Contains("VzModelSession", Assert.Throws<VzModelException>(() => VzModelPackager.ReadManifest(Path1)).Message);

        var node = JsonNode.Parse(ReadEntry(Path1, "manifest.json"))!;
        node["formatVersion"] = 99;
        using (var z = ZipFile.Open(Path1, ZipArchiveMode.Update))
        {
            z.GetEntry("manifest.json")!.Delete();
            using var w = new StreamWriter(z.CreateEntry("manifest.json").Open());
            w.Write(node.ToJsonString());
        }
        Assert.Contains("99", Assert.Throws<VzRuntimeException>(() => VzModelSession.Open(Path1)).Message);
    }

    [Fact]
    public void 舊版單模組封裝仍可載入()
    {
        TwoStage();
        VzModuleModelExporter.ExportNode(_project, "seg1", Path1);
        using var s = VzModelSession.Open(Path1, VzAiStudio.Runtime.VzDeviceMode.Cpu);
        Assert.False(s.IsFlowPackage);
        Assert.Equal(1, s.Manifest.FormatVersion);
        Assert.Null(s.Manifest.Flow);
        Assert.ThrowsAny<OperationCanceledException>(() => s.Run(Img(Scene()), new VzRunOptions { CancellationToken = new CancellationToken(true) }));
    }

    [Fact]
    public void 匯出與執行都可取消()
    {
        TwoStage();
        File.WriteAllText(Path1, "原檔");
        using var cts = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => VzFlowModelExporter.Export(_project, Path1, (_, n, _) => { if (n == 1) cts.Cancel(); }, cts.Token));
        Assert.Equal("原檔", File.ReadAllText(Path1));
        Assert.Empty(Directory.GetFiles(_tmp.Root, "*.tmp"));

        using var run = new CancellationTokenSource();
        var b = new PixelBackend { OnCall = run.Cancel };
        using var s = Open(b);
        Assert.ThrowsAny<OperationCanceledException>(() => s.Run(Img(Scene()), new VzRunOptions { CancellationToken = run.Token }));
        Assert.Equal(1, b.Calls);
    }

    [Fact]
    public void 多末端會提示且檢測框也映回原圖()
    {
        Add("vc1", "view-converter", null); Add("seg1", "segment", "vc1");
        Assert.False(VzFlowModelExporter.Inspect(_project).HasMultipleEndpoints);
        Add("vc2", "view-converter", "seg1"); Add("det", "detection", "vc2");
        Add("seg3", "segment", "vc1");
        string dir = DetectionTrainingService.NodeDir(_project.RootPath, "det");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, StudioFormat.DetectionWeightsFileName), [1]);
        Assert.NotEmpty(VzFlowModelExporter.Inspect(_project).Warnings);
        var doc = _tmp.Session.ViewConverters.PeekOrDefault(_project.RootPath, "vc2");
        doc.DynamicCrop.Enabled = true;
        _tmp.Session.ViewConverters.Save(_project.RootPath, doc);
        var plan = VzFlowModelExporter.Inspect(_project);
        Assert.True(plan.CanExport, plan.Error);
        Assert.True(plan.HasMultipleEndpoints);
        Assert.Contains("2 個末端", plan.EndpointWarning);
        using var s = Open(new PixelBackend());
        var r = s.Run(Img(Scene()));
        Assert.Equal(new VzRect(12, 11, 6, 5), r.Defects.First(d => d.StageId == "det").Rect);
    }

    [Fact]
    public void 缺少權重時拒絕匯出()
    {
        TwoStage();
        File.Delete(SegmentationTrainingService.WeightsWritePath(_project.RootPath, "seg2"));
        Assert.Contains("權重", VzFlowModelExporter.Inspect(_project).Error);
        Assert.Throws<VzModelException>(() => VzFlowModelExporter.Export(_project, Path1));
    }
}
