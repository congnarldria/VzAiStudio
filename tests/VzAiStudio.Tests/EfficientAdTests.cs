using System.Diagnostics;
using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Deployment;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;
using Xunit;
using Xunit.Abstractions;
using Rt = VzAiStudio.Runtime;

namespace VzAiStudio.Tests;

/// <summary>沒有可用的 LibTorch 原生引擎時標示為略過，不假裝通過。</summary>
public sealed class EfficientAdNativeFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> Ready = new(() => new NativeSegmentationBridge().Probe().SupportsEfficientAd);
    public EfficientAdNativeFactAttribute() { if (!Ready.Value) Skip = "找不到支援 EfficientAD 的 LibTorch 原生引擎。"; }
}

public sealed class EfficientAdTests : IDisposable
{
    private const int S = 256;
    private readonly TempWorkspace _tmp = new();
    private readonly OpenProjectState _project;
    private readonly ITestOutputHelper _output;

    public EfficientAdTests(ITestOutputHelper output)
    {
        _output = output;
        _tmp.CreateWorkspaceFolder();
        _project = _tmp.Session.CreateProject("EfficientAD");
        _project.Flow = FlowGraph.CreateDefault();
    }

    public void Dispose() => _tmp.Dispose();

    private string AddNode(string id, string type)
    {
        _project.Flow.Nodes.Add(new FlowNodeRecord { Id = id, TypeId = type, DisplayName = id, Enabled = true });
        _project.Flow.Edges.Add(new FlowEdgeRecord { Id = "e" + id, FromNodeId = _project.Flow.Nodes[0].Id, ToNodeId = id });
        _tmp.Session.Flows.Save(_project.RootPath, _project.Flow);
        return id;
    }

    private static byte[] Image(int seed, int ch, bool defect = false)
    {
        var rng = new Random(seed);
        var img = new byte[S * S * ch];
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                int v = 120 + (int)(20 * Math.Sin(x * 0.4)) + rng.Next(-3, 4);
                if (defect && x is >= 144 and < 208 && y is >= 144 and < 208) v = ((x / 4 + y / 4) % 2) * 255;
                for (int c = 0; c < ch; c++) img[(y * S + x) * ch + c] = (byte)v;
            }
        return img;
    }

    private static List<UnsupervisedTrainSample> Samples(int ch, int n = 6) =>
        Enumerable.Range(0, n).Select(i => new UnsupervisedTrainSample { ImageId = "ok" + i, Width = S, Height = S, Channels = ch, Image = Image(i, ch) }).ToList();

    private EfficientAdConfig Cfg() => new() { ModelSize = EfficientAdConfig.TestSize, InputWidth = 256, InputHeight = 256, TrainSteps = 12 };

    private UnsupervisedSegTrainConfig SegCfg() => new() { ModelMode = UnsupervisedSegModelMode.EfficientAd, EfficientAd = Cfg(), Epochs = 2, DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2, Seed = 3 };

    [Fact]
    public void Config_DefaultsClampAndRoundTrip()
    {
        Assert.DoesNotContain("efficientAd", JsonSerializer.Serialize(new UnsupervisedSegTrainConfig(), JsonFileStore.Options));
        var c = new UnsupervisedSegTrainConfig { ModelMode = UnsupervisedSegModelMode.EfficientAd };
        c.Clamp();
        Assert.Equal("efficientad", c.ResolveNativeArchitecture());
        Assert.Equal(EfficientAdConfig.Small, c.EfficientAd!.ModelSize);
        c.EfficientAd.ModelSize = "unknown";
        c.EfficientAd.InputWidth = 256;
        c.Clamp();
        Assert.Equal(EfficientAdConfig.Small, c.EfficientAd.ModelSize);
        Assert.Equal(0, c.EfficientAd.InputWidth);
        var back = JsonSerializer.Deserialize<UnsupervisedSegTrainConfig>(JsonSerializer.Serialize(c, JsonFileStore.Options), JsonFileStore.Options)!;
        Assert.Equal(UnsupervisedSegModelMode.EfficientAd, back.ModelMode);
        Assert.Equal("efficientad", new UnsupervisedClsTrainConfig { EfficientAd = new() }.ResolveNativeArchitecture());
        Assert.Equal((256, 256), EfficientAdSupport.ResolveInputSize(new()));
        Assert.Contains("EfficientAD", EfficientAdSupport.MissingTeacherMessage(new()));
        Assert.Contains("models", EfficientAdSupport.MissingTeacherMessage(new()));
        Assert.False(EfficientAdSupport.IsEfficientAdFile(Path.Combine(_tmp.Root, "nope.vzead")));
        Assert.Contains("分位數", EfficientAdSupport.DescribeProgress(90, 100));
    }

    [Fact]
    public void Train_RejectsNgAndMissingTeacher()
    {
        var id = AddNode("u1", "unsuper-segment");
        var s = Samples(3, 2);
        s[1].Status = UnsupervisedImageStatus.Ng;
        var r = _tmp.Session.UnsuperSegTraining.Train(_project, id, SegCfg(), s);
        Assert.False(r.Success);
        Assert.Contains("OK", r.Message);

        // 明確指定不存在的路徑。機器上即使已放置 teacher_small.vzead，也不可改用搜尋到的權重而回報成功。
        var missingPath = Path.Combine(_tmp.Root, "missing-teacher.vzead");
        var missing = new UnsupervisedSegTrainConfig
        {
            ModelMode = UnsupervisedSegModelMode.EfficientAd,
            EfficientAd = new EfficientAdConfig { ModelSize = EfficientAdConfig.Small, TeacherWeightsPath = missingPath },
            DeviceMode = ComputeDeviceMode.Cpu
        };
        var miss = _tmp.Session.UnsuperSegTraining.Train(_project, id, missing, Samples(3, 2));
        Assert.False(miss.Success, miss.Message);
        Assert.True(miss.Message.Contains("找不到") || miss.Message.Contains("不支援"), miss.Message);
        if (miss.Message.Contains("找不到"))
            Assert.Contains(missingPath, miss.Message);
    }

    [EfficientAdNativeFact]
    public void Seg_Gray_TrainsInfersAndExportsToSdk()
    {
        var id = AddNode("u1", "unsuper-segment");
        var svc = _tmp.Session.UnsuperSegTraining;
        var steps = new List<int>();
        var train = svc.Train(_project, id, SegCfg(), Samples(1), null, () => false, (e, _, _, _, _) => steps.Add(e));
        Assert.True(train.Success, train.Message);
        Assert.Equal(100, steps[^1]);
        var dir = UnsupervisedSegTrainingService.NodeDir(_project.RootPath, id);
        var info = EfficientAdSupport.ReadModelInfo(dir, StudioFormat.UnsuperSegWeightsFileName)!;
        Assert.Equal("Gray", info.ChannelMode);
        Assert.True(EfficientAdSupport.IsEfficientAdFile(Path.Combine(dir, StudioFormat.UnsuperSegWeightsFileName)));

        var infer = new UnsupervisedSegInferConfig { DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2 };
        Assert.True(svc.InferImage(_project, id, "good", Image(50, 1), S, S, 1, infer).Success);
        var sw = Stopwatch.StartNew();
        var bad = svc.InferImage(_project, id, "bad", Image(51, 1, true), S, S, 1, infer);
        sw.Stop();
        Assert.True(bad.Success, bad.Message);
        _output.WriteLine($"EfficientAD tiny CPU 單張推論 {sw.Elapsed.TotalMilliseconds:0.00} ms");
        var good = svc.TryLoadScoreCache(_project.RootPath, id, "good")!;
        var hit = svc.TryLoadScoreCache(_project.RootPath, id, "bad")!;
        Assert.True(hit.ImageScore >= good.ImageScore - 1e-4);
        Assert.Equal(S * S, hit.Scores.Length);

        var file = Path.Combine(_tmp.Root, "ead.vzmodel");
        VzFlowModelExporter.Export(_project, file);
        using (var rt = Rt.VzModelSession.Open(file, Rt.VzDeviceMode.Cpu, null, 2))
        {
            var r = rt.Run(new Rt.VzCameraImage(S, S, 1, Image(51, 1, true)));
            Assert.NotNull(r);
        }

        File.Delete(Path.Combine(dir, StudioFormat.UnsuperSegTrainConfigFileName));
        Assert.Equal(UnsupervisedSegModelMode.EfficientAd, svc.LoadTrainConfigOrDefault(_project.RootPath, id).ModelMode);
    }

    [EfficientAdNativeFact]
    public void Cls_Color_TrainsAndExports()
    {
        var id = AddNode("c1", "unsuper-classify");
        var svc = _tmp.Session.UnsuperClsTraining;
        var cfg = new UnsupervisedClsTrainConfig { EfficientAd = Cfg(), Epochs = 2, DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2 };
        var r = svc.Train(_project, id, cfg, Samples(3));
        Assert.True(r.Success, r.Message);
        var infer = new UnsupervisedClsInferConfig { DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2 };
        Assert.True(svc.InferImage(_project, id, "good", Image(60, 3), S, S, 3, infer).Success);
        Assert.True(svc.InferImage(_project, id, "bad", Image(61, 3, true), S, S, 3, infer).Success);

        var file = Path.Combine(_tmp.Root, "ead-c.vzmodel");
        VzFlowModelExporter.Export(_project, file);
        using var rt = Rt.VzModelSession.Open(file, Rt.VzDeviceMode.Cpu, null, 2);
        var res = rt.Run(new Rt.VzCameraImage(S, S, 3, Image(61, 3, true)));
        Assert.NotNull(res);
    }

    [EfficientAdNativeFact]
    public void Stop_KeepsOldModel_AndCpuTimingAgainstPatchCore()
    {
        var id = AddNode("u1", "unsuper-segment");
        var svc = _tmp.Session.UnsuperSegTraining;
        Assert.True(svc.Train(_project, id, SegCfg(), Samples(1, 4)).Success);
        var weights = Path.Combine(UnsupervisedSegTrainingService.NodeDir(_project.RootPath, id), StudioFormat.UnsuperSegWeightsFileName);
        var before = File.ReadAllBytes(weights);
        bool stop = false;
        var stopped = svc.Train(_project, id, SegCfg(), Samples(1, 4), null, () => stop, (_, _, _, _, _) => stop = true);
        Assert.True(stopped.Success, stopped.Message);
        Assert.False(NativeSegmentationBridge.DidSaveCheckpoint(stopped.Json));
        Assert.Equal(before, File.ReadAllBytes(weights));

        var infer = new UnsupervisedSegInferConfig { DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2 };
        var img = Image(7, 1);
        svc.InferImage(_project, id, "warm", img, S, S, 1, infer);
        var times = new List<double>();
        for (int i = 0; i < 8; i++)
        {
            var call = svc.InferImage(_project, id, "t" + i, img, S, S, 1, infer);
            Assert.True(call.Success, call.Message);
            using var doc = JsonDocument.Parse(call.Json);
            times.Add(doc.RootElement.GetProperty("elapsedMs").GetDouble());
        }
        times.Sort();
        double eadMs = times[times.Count / 2];
        _output.WriteLine($"EfficientAD tiny 256x256 灰階 CPU 推論中位數 {eadMs:0.00} ms");

        var pcId = AddNode("p1", "unsuper-segment");
        var backbone = Path.Combine(_tmp.Root, "tiny.vzbb");
        WriteTinyBackbone(backbone);
        var pcCfg = new UnsupervisedSegTrainConfig
        {
            ModelMode = UnsupervisedSegModelMode.PatchCore,
            PatchCore = new PatchCoreConfig { Backbone = PatchCoreConfig.TestBackbone, BackboneWeightsPath = backbone, InputWidth = 256, InputHeight = 256, CoresetRatio = 0.2, MaxMemoryBank = 200 },
            DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2, Seed = 3
        };
        var pcSamples = Samples(1, 4);
        foreach (var s in pcSamples) { s.Width = S; s.Height = S; }
        Assert.True(svc.Train(_project, pcId, pcCfg, pcSamples).Success);
        svc.InferImage(_project, pcId, "warm", img, S, S, 1, infer);
        var pcTimes = new List<double>();
        for (int i = 0; i < 8; i++)
        {
            var call = svc.InferImage(_project, pcId, "p" + i, img, S, S, 1, infer);
            Assert.True(call.Success, call.Message);
            using var doc = JsonDocument.Parse(call.Json);
            pcTimes.Add(doc.RootElement.GetProperty("elapsedMs").GetDouble());
        }
        pcTimes.Sort();
        _output.WriteLine($"PatchCore tiny 256x256 灰階 CPU 推論中位數 {pcTimes[pcTimes.Count / 2]:0.00} ms");
    }

    /// <summary>產生固定亂數的迷你骨幹，只驗證流程與耗時，不代表真實預訓練權重。</summary>
    private static void WriteTinyBackbone(string path)
    {
        var rng = new Random(5);
        var descs = new List<object>();
        var data = new MemoryStream();
        void Put(string name, float[] v, params int[] shape)
        {
            descs.Add(new { name, shape });
            var b = new byte[v.Length * 4];
            Buffer.BlockCopy(v, 0, b, 0, b.Length);
            data.Write(b);
        }
        void Conv(string p, int i, int o, int k)
        {
            double scale = Math.Sqrt(6.0 / (i * k * k));
            Put(p + ".weight", Enumerable.Range(0, i * o * k * k).Select(_ => (float)((rng.NextDouble() * 2 - 1) * scale)).ToArray(), o, i, k, k);
            Put(p + ".bias", new float[o], o);
        }
        Conv("conv1", 3, 8, 7);
        int cin = 8, w = 8;
        for (int l = 1; l <= 3; l++, w *= 2)
        {
            Conv($"layer{l}.0.conv1", cin, w, 3);
            Conv($"layer{l}.0.conv2", w, w, 3);
            if (cin != w) Conv($"layer{l}.0.down", cin, w, 1);
            cin = w;
        }
        var header = JsonSerializer.SerializeToUtf8Bytes(new { kind = "vz-patchcore-backbone", version = 1, backbone = PatchCoreConfig.TestBackbone, tensors = descs });
        using var f = new BinaryWriter(File.Create(path));
        f.Write(Encoding.ASCII.GetBytes("VZPATCH1"));
        f.Write(header.Length);
        f.Write(header);
        f.Write(data.ToArray());
    }
}
