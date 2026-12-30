using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Deployment;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using Xunit;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;
using Rt = VzAiStudio.Runtime;

namespace VzAiStudio.Tests;

/// <summary>沒有可用的 LibTorch 原生引擎時標示為略過，不假裝通過。</summary>
public sealed class PatchCoreNativeFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> Ready = new(() => new NativeSegmentationBridge().Probe().SupportsPatchCore);
    public PatchCoreNativeFactAttribute() { if (!Ready.Value) Skip = "找不到支援 PatchCore 的 LibTorch 原生引擎。"; }
}

public sealed class PatchCoreTests : IDisposable
{
    private const int S = 97; // 非 4 的倍數，用來驗證 BMP stride 補齊
    private readonly TempWorkspace _tmp = new();
    private readonly OpenProjectState _project;
    private readonly string _backbone;

    public PatchCoreTests()
    {
        _tmp.CreateWorkspaceFolder();
        _project = _tmp.Session.CreateProject("PatchCore");
        _project.Flow = FlowGraph.CreateDefault();
        _backbone = Path.Combine(_tmp.Root, "tiny.vzbb");
    }

    public void Dispose() => _tmp.Dispose();

    private string AddNode(string id, string type)
    {
        _project.Flow.Nodes.Add(new FlowNodeRecord { Id = id, TypeId = type, DisplayName = id, Enabled = true });
        _project.Flow.Edges.Add(new FlowEdgeRecord { Id = "e" + id, FromNodeId = _project.Flow.Nodes[0].Id, ToNodeId = id });
        _tmp.Session.Flows.Save(_project.RootPath, _project.Flow);
        return id;
    }

    /// <summary>產生固定亂數的迷你骨幹，只驗證流程，不代表真實預訓練權重。</summary>
    private void WriteBackbone()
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
        using var f = new BinaryWriter(File.Create(_backbone));
        f.Write(Encoding.ASCII.GetBytes("VZPATCH1"));
        f.Write(header.Length);
        f.Write(header);
        f.Write(data.ToArray());
    }

    private static byte[] Image(int seed, int ch, bool defect = false)
    {
        var rng = new Random(seed);
        var img = new byte[S * S * ch];
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                int v = 120 + (int)(20 * Math.Sin(x * 0.4)) + rng.Next(-3, 4);
                if (defect && x is >= 56 and < 84 && y is >= 56 and < 84) v = ((x / 4 + y / 4) % 2) * 255;
                for (int c = 0; c < ch; c++) img[(y * S + x) * ch + c] = (byte)v;
            }
        return img;
    }

    private static List<UnsupervisedTrainSample> Samples(int ch, int n = 8) =>
        Enumerable.Range(0, n).Select(i => new UnsupervisedTrainSample { ImageId = "ok" + i, Width = S, Height = S, Channels = ch, Image = Image(i, ch) }).ToList();

    private PatchCoreConfig Cfg() => new() { Backbone = PatchCoreConfig.TestBackbone, BackboneWeightsPath = _backbone, InputWidth = 96, InputHeight = 96, CoresetRatio = 0.2, MaxMemoryBank = 200 };

    private UnsupervisedSegTrainConfig SegCfg() => new() { ModelMode = UnsupervisedSegModelMode.PatchCore, PatchCore = Cfg(), DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2, Seed = 3 };

    [Fact]
    public void Config_DefaultsClampAndRoundTrip()
    {
        Assert.DoesNotContain("patchCore", JsonSerializer.Serialize(new UnsupervisedSegTrainConfig(), JsonFileStore.Options));
        Assert.DoesNotContain("patchCore", JsonSerializer.Serialize(new UnsupervisedClsTrainConfig(), JsonFileStore.Options));
        var c = new UnsupervisedSegTrainConfig { ModelMode = UnsupervisedSegModelMode.PatchCore };
        c.Clamp();
        Assert.Equal("patchcore", c.ResolveNativeArchitecture());
        Assert.Equal(0.1, c.PatchCore!.CoresetRatio);
        Assert.Equal(3000, c.PatchCore.MaxMemoryBank);
        c.PatchCore.CoresetRatio = 9; c.PatchCore.Backbone = "unknown"; c.PatchCore.MaxMemoryBank = 1; c.PatchCore.InputWidth = 256;
        c.Clamp();
        Assert.Equal(1, c.PatchCore.CoresetRatio);
        Assert.Equal(PatchCoreConfig.ResNet18, c.PatchCore.Backbone);
        Assert.Equal(16, c.PatchCore.MaxMemoryBank);
        Assert.Equal(0, c.PatchCore.InputWidth);
        var back = JsonSerializer.Deserialize<UnsupervisedSegTrainConfig>(JsonSerializer.Serialize(c, JsonFileStore.Options), JsonFileStore.Options)!;
        Assert.Equal(UnsupervisedSegModelMode.PatchCore, back.ModelMode);
        Assert.Equal("patchcore", new UnsupervisedClsTrainConfig { PatchCore = new() }.ResolveNativeArchitecture());
    }

    [Fact]
    public void Support_AutoSizeMissingWeightsAndMessages()
    {
        Assert.Equal((256, 256), PatchCoreSupport.ResolveInputSize(new(), 500, 480));
        Assert.Equal((512, 128), PatchCoreSupport.ResolveInputSize(new(), 1024, 256));
        Assert.Equal((128, 512), PatchCoreSupport.ResolveInputSize(new(), 100, 1000));
        Assert.Null(PatchCoreSupport.FindBackbone(Cfg()));
        Assert.Contains(_backbone, PatchCoreSupport.MissingBackboneMessage(Cfg()));
        Assert.False(PatchCoreSupport.IsPatchCoreFile(_backbone));
        Assert.Contains("coreset", PatchCoreSupport.DescribeProgress(70, 100));
        Assert.Contains("自動改用 CPU", PatchCoreSupport.DescribeTrainResult("{\"totalMs\":1500,\"device\":\"CPU\",\"deviceMessage\":\"自動改用 CPU\",\"patchcore\":{\"memoryBankSize\":10}}"));
        var mask = new byte[25];
        mask[12] = 255;
        var o = PatchCoreSupport.OverlayRegions(new byte[75], 5, 5, mask);
        Assert.Equal(230, o[12 * 3 + 1]);
        Assert.Equal(0, o[1]);
    }

    [Fact]
    public void Train_RejectsNgSamples()
    {
        var id = AddNode("u1", "unsuper-segment");
        var s = Samples(3, 2);
        s[1].Status = UnsupervisedImageStatus.Ng;
        var r = _tmp.Session.UnsuperSegTraining.Train(_project, id, SegCfg(), s);
        Assert.False(r.Success);
        Assert.Contains("OK", r.Message);
    }

    [PatchCoreNativeFact]
    public void Seg_GrayWithStride_LocatesDefect_AndExportsToSdk()
    {
        WriteBackbone();
        var id = AddNode("u1", "unsuper-segment");
        var svc = _tmp.Session.UnsuperSegTraining;
        int stride = (S + 3) & ~3;
        var samples = Samples(1);
        foreach (var s in samples)
        {
            var padded = Enumerable.Repeat((byte)255, stride * S).ToArray();
            for (int y = 0; y < S; y++) Array.Copy(s.Image, y * S, padded, y * stride, S);
            s.Image = padded; s.Stride = stride;
        }
        var steps = new List<int>();
        var train = svc.Train(_project, id, SegCfg(), samples, null, () => false, (e, _, _, _, _) => steps.Add(e));
        Assert.True(train.Success, train.Message);
        Assert.Equal(100, steps[^1]);
        var dir = UnsupervisedSegTrainingService.NodeDir(_project.RootPath, id);
        var info = PatchCoreSupport.ReadModelInfo(dir, StudioFormat.UnsuperSegWeightsFileName)!;
        Assert.Equal("Gray", info.ChannelMode);
        Assert.InRange(info.MemoryBankSize, 64, 200);

        var infer = new UnsupervisedSegInferConfig { DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2 };
        Assert.True(svc.InferImage(_project, id, "good", Image(50, 1), S, S, 1, infer).Success);
        var bad = svc.InferImage(_project, id, "bad", Image(51, 1, true), S, S, 1, infer);
        Assert.True(bad.Success, bad.Message);
        Assert.Contains("\"modelCacheHit\":true", bad.Json);
        var good = svc.TryLoadScoreCache(_project.RootPath, id, "good")!;
        var hit = svc.TryLoadScoreCache(_project.RootPath, id, "bad")!;
        Assert.True(hit.ImageScore > good.ImageScore);
        Assert.False(svc.RecalcFromCache(_project.RootPath, id, "good", infer).IsNg);
        var post = svc.RecalcFromCache(_project.RootPath, id, "bad", infer);
        Assert.True(post.IsNg);
        Assert.NotEqual(0, post.Mask[70 * S + 70]);
        Assert.Equal(0, post.Mask[10 * S + 10]);

        // 同一張灰階圖以 R=G=B 送入，結果應一致。
        Assert.True(svc.InferImage(_project, id, "bad3", Image(51, 3, true), S, S, 3, infer).Success);
        Assert.Equal(hit.ImageScore, svc.TryLoadScoreCache(_project.RootPath, id, "bad3")!.ImageScore, 3);

        // 整條流程匯出後由 SDK 以帶 stride 的影像執行。
        var file = Path.Combine(_tmp.Root, "pc.vzmodel");
        VzFlowModelExporter.Export(_project, file);
        using (var rt = Rt.VzModelSession.Open(file, Rt.VzDeviceMode.Cpu, null, 2))
        {
            Assert.True(rt.Run(new Rt.VzCameraImage(S, S, 1, Image(50, 1))).IsOk);
            var src = Image(51, 1, true);
            var padded = new byte[stride * S];
            for (int y = 0; y < S; y++) Array.Copy(src, y * S, padded, y * stride, S);
            var r = rt.Run(new Rt.VzCameraImage(S, S, 1, padded, stride));
            Assert.False(r.IsOk);
            Assert.Contains(r.Defects, d => d.X <= 70 && d.X + d.Width > 70 && d.Y <= 70 && d.Y + d.Height > 70 && d.AreaPixels > 0);
        }

        // 刪掉訓練設定仍可由 model-meta 還原模式。
        File.Delete(Path.Combine(dir, StudioFormat.UnsuperSegTrainConfigFileName));
        Assert.Equal(UnsupervisedSegModelMode.PatchCore, svc.LoadTrainConfigOrDefault(_project.RootPath, id).ModelMode);
    }

    [PatchCoreNativeFact]
    public void Cls_Color_TrainsIncrementally_AndExports()
    {
        WriteBackbone();
        var id = AddNode("c1", "unsuper-classify");
        var svc = _tmp.Session.UnsuperClsTraining;
        var cfg = new UnsupervisedClsTrainConfig { PatchCore = Cfg(), DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2 };
        var r = svc.Train(_project, id, cfg, Samples(3));
        Assert.True(r.Success, r.Message);
        cfg.TrainMode = TrainMode.Incremental;
        r = svc.Train(_project, id, cfg, Samples(3, 4));
        Assert.True(r.Success, r.Message);
        var infer = new UnsupervisedClsInferConfig { DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2 };
        Assert.True(svc.InferImage(_project, id, "good", Image(60, 3), S, S, 3, infer).Success);
        Assert.True(svc.InferImage(_project, id, "bad", Image(61, 3, true), S, S, 3, infer).Success);
        Assert.Equal("OK", svc.TryLoadPrediction(_project.RootPath, id, "good")!.Judgment);
        Assert.Equal("NG", svc.TryLoadPrediction(_project.RootPath, id, "bad")!.Judgment);

        var file = Path.Combine(_tmp.Root, "c.vzmodel");
        VzFlowModelExporter.Export(_project, file);
        using var rt = Rt.VzModelSession.Open(file, Rt.VzDeviceMode.Cpu, null, 2);
        var res = rt.Run(new Rt.VzCameraImage(S, S, 1, Image(61, 1, true)));
        Assert.True(Assert.Single(res.Classifications).IsNg);
    }

    [PatchCoreNativeFact]
    public void Stop_KeepsOldModel_AndErrorsAreReported()
    {
        var id = AddNode("u1", "unsuper-segment");
        var svc = _tmp.Session.UnsuperSegTraining;
        var missing = svc.Train(_project, id, SegCfg(), Samples(3));
        Assert.False(missing.Success);
        Assert.Contains("找不到", missing.Message);

        File.WriteAllBytes(_backbone, [.. Encoding.ASCII.GetBytes("VZPATCH1"), 9, 0, 0, 0, 1]);
        var broken = svc.Train(_project, id, SegCfg(), Samples(3));
        Assert.False(broken.Success);
        Assert.Contains("PatchCore", broken.Message);

        WriteBackbone();
        var cfg = SegCfg();
        cfg.TrainMode = TrainMode.Resume;
        Assert.Contains("續訓", svc.Train(_project, id, cfg, Samples(3)).Message);
        cfg.TrainMode = TrainMode.Regular;
        Assert.True(svc.Train(_project, id, cfg, Samples(3, 1)).Success);
        var weights = Path.Combine(UnsupervisedSegTrainingService.NodeDir(_project.RootPath, id), StudioFormat.UnsuperSegWeightsFileName);
        var before = File.ReadAllBytes(weights);
        bool stop = false;
        var stopped = svc.Train(_project, id, cfg, Samples(3), null, () => stop, (_, _, _, _, _) => stop = true);
        Assert.True(stopped.Success, stopped.Message);
        Assert.False(NativeSegmentationBridge.DidSaveCheckpoint(stopped.Json));
        Assert.Equal(before, File.ReadAllBytes(weights));

        // 改回舊架構後，推論不可再讀到殘留的 PatchCore 最佳檢查點。
        var legacy = new UnsupervisedSegTrainConfig { Epochs = 1, InputWidth = 32, InputHeight = 32, DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2 };
        Assert.True(svc.Train(_project, id, legacy, Samples(3, 2)).Success);
        var infer = svc.InferImage(_project, id, "x", Image(1, 3), S, S, 3, new UnsupervisedSegInferConfig { DeviceMode = ComputeDeviceMode.Cpu });
        Assert.True(infer.Success, infer.Message);
        Assert.Contains("Simple", infer.Json);
    }
}
