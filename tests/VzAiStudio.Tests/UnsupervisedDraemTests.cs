using System.Diagnostics;
using System.Text.Json;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using Xunit;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

[Collection("NativeSeed")]
public sealed class UnsupervisedDraemTests
{
    private readonly ITestOutputHelper _output;

    public UnsupervisedDraemTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void LegacyDefault_RemainsAutoencoder_AndOldProjectLoadsAutoencoder()
    {
        var defaultCfg = new UnsupervisedSegTrainConfig();
        Assert.Equal(UnsupervisedSegModelMode.Autoencoder, defaultCfg.ModelMode);
        Assert.Equal("Simple", defaultCfg.ResolveNativeArchitecture());

        using var tmp = new TempSession();
        var (project, nodeId) = CreateUnsuperSegProject(tmp, "legacy_ae");

        // 舊專案資料夾尚無 unsuper-seg-train-config.json，應預設為快速重建模式
        var loadedBefore = tmp.Session.UnsuperSegTraining.LoadTrainConfigOrDefault(project.RootPath, nodeId);
        Assert.Equal(UnsupervisedSegModelMode.Autoencoder, loadedBefore.ModelMode);

        var samples = BuildOkSamples(4, 48, 48);
        var train = tmp.Session.UnsuperSegTraining.Train(
            project,
            nodeId,
            new UnsupervisedSegTrainConfig
            {
                Epochs = 2,
                BatchSize = 2,
                InputWidth = 32,
                InputHeight = 32,
                Seed = 11,
                DeviceMode = ComputeDeviceMode.Cpu,
                CpuThreads = 2
            },
            samples);
        Assert.True(train.Success, train.Message);

        var metaPath = Path.Combine(UnsupervisedSegTrainingService.NodeDir(project.RootPath, nodeId), StudioFormat.ModelMetaFileName);
        using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
        Assert.Equal("Simple", doc.RootElement.GetProperty("architecture").GetString());

        var infer = tmp.Session.UnsuperSegTraining.InferImage(
            project,
            nodeId,
            "ok_probe",
            samples[0].Image,
            samples[0].Width,
            samples[0].Height,
            3,
            new UnsupervisedSegInferConfig { DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2 });
        Assert.True(infer.Success, infer.Message);
    }

    [Fact]
    public void Draem_SameSeedReproducible_LossFinite_MetaAndExportSaved()
    {
        using var tmp = new TempSession();
        var (projA, nodeA) = CreateUnsuperSegProject(tmp, "draem_seed_a");
        var (projB, nodeB) = CreateUnsuperSegProject(tmp, "draem_seed_b");
        var samples = BuildOkSamples(4, 64, 64);

        UnsupervisedSegTrainConfig MakeCfg() => new()
        {
            ModelMode = UnsupervisedSegModelMode.Draem,
            Epochs = 5,
            BatchSize = 2,
            InputWidth = 64,
            InputHeight = 64,
            MaxPrecision = 1,
            Seed = 42,
            DeviceMode = ComputeDeviceMode.Cpu,
            CpuThreads = 2
        };

        var resA = tmp.Session.UnsuperSegTraining.Train(projA, nodeA, MakeCfg(), samples);
        var resB = tmp.Session.UnsuperSegTraining.Train(projB, nodeB, MakeCfg(), samples);
        Assert.True(resA.Success, resA.Message);
        Assert.True(resB.Success, resB.Message);

        var lossesA = ReadLosses(resA.Json);
        var lossesB = ReadLosses(resB.Json);
        Assert.Equal(5, lossesA.Count);
        Assert.Equal(lossesA.Count, lossesB.Count);
        for (int i = 0; i < lossesA.Count; i++)
        {
            Assert.True(double.IsFinite(lossesA[i]), $"第 {i + 1} 輪 loss 非有限值");
            Assert.Equal(lossesA[i], lossesB[i], precision: 4);
        }

        // 確認 model-meta.json 寫入 draem，且節點設定可正確還原
        var nodeDirA = UnsupervisedSegTrainingService.NodeDir(projA.RootPath, nodeA);
        using (var metaDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(nodeDirA, StudioFormat.ModelMetaFileName))))
        {
            Assert.Equal("draem", metaDoc.RootElement.GetProperty("architecture").GetString());
        }
        var restored = tmp.Session.UnsuperSegTraining.LoadTrainConfigOrDefault(projA.RootPath, nodeA);
        Assert.Equal(UnsupervisedSegModelMode.Draem, restored.ModelMode);

        // 驗證模型匯出包含 model-meta.json、權重與訓練設定
        var exportDir = Path.Combine(tmp.Root, "exported_draem");
        var exporter = new ModelExportService();
        exporter.Export(projA, nodeA, UnsupervisedSegTrainingService.TypeId, "非監督分割", exportDir);
        var manifest = exporter.ReadManifest(exportDir);
        Assert.Contains(StudioFormat.ModelMetaFileName, manifest.Files);
        Assert.Contains(StudioFormat.UnsuperSegWeightsFileName, manifest.Files);
        Assert.Contains(StudioFormat.UnsuperSegTrainConfigFileName, manifest.Files);

        // 確認同種子推論熱圖一致
        var probe = MakeNgImage(64, 64, phase: 9, defX0: 24, defY0: 24, defSize: 12);
        var inferCfg = new UnsupervisedSegInferConfig { DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2 };
        Assert.True(tmp.Session.UnsuperSegTraining.InferImage(projA, nodeA, "probe", probe, 64, 64, 3, inferCfg).Success);
        Assert.True(tmp.Session.UnsuperSegTraining.InferImage(projB, nodeB, "probe", probe, 64, 64, 3, inferCfg).Success);

        var cacheA = tmp.Session.UnsuperSegTraining.TryLoadScoreCache(projA.RootPath, nodeA, "probe");
        var cacheB = tmp.Session.UnsuperSegTraining.TryLoadScoreCache(projB.RootPath, nodeB, "probe");
        Assert.NotNull(cacheA);
        Assert.NotNull(cacheB);
        Assert.Equal(cacheA!.Scores.Length, cacheB!.Scores.Length);
        for (int i = 0; i < cacheA.Scores.Length; i++)
            Assert.InRange(Math.Abs(cacheA.Scores[i] - cacheB.Scores[i]), 0f, 1e-4f);
    }

    [Fact]
    public void Draem_OkOnlyTraining_SeparatesUnseenOkFromLocalizedNgDefect()
    {
        using var tmp = new TempSession();
        var (project, nodeId) = CreateUnsuperSegProject(tmp, "draem_sep");
        const int W = 64, H = 64;
        var okSamples = BuildOkSamples(8, W, H);

        var trainRes = tmp.Session.UnsuperSegTraining.Train(
            project,
            nodeId,
            new UnsupervisedSegTrainConfig
            {
                ModelMode = UnsupervisedSegModelMode.Draem,
                Epochs = 24,
                BatchSize = 4,
                InputWidth = 64,
                InputHeight = 64,
                MaxPrecision = 1,
                Seed = 101,
                DeviceMode = ComputeDeviceMode.Cpu,
                CpuThreads = 4
            },
            okSamples);
        Assert.True(trainRes.Success, trainRes.Message);

        var losses = ReadLosses(trainRes.Json);
        Assert.True(losses[^1] < losses[0], $"DRAEM 損失未收斂：first={losses[0]:F4}, last={losses[^1]:F4}");

        var unseenOk = MakeOkImage(W, H, phase: 19);
        const int defX0 = 24, defY0 = 24, defSize = 14;
        var unseenNg = MakeNgImage(W, H, phase: 19, defX0: defX0, defY0: defY0, defSize: defSize);
        var inferCfg = new UnsupervisedSegInferConfig { DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 4 };

        var okCall = tmp.Session.UnsuperSegTraining.InferImage(project, nodeId, "unseen_ok", unseenOk, W, H, 3, inferCfg);
        var ngCall = tmp.Session.UnsuperSegTraining.InferImage(project, nodeId, "unseen_ng", unseenNg, W, H, 3, inferCfg);
        Assert.True(okCall.Success, okCall.Message);
        Assert.True(ngCall.Success, ngCall.Message);

        var okCache = tmp.Session.UnsuperSegTraining.TryLoadScoreCache(project.RootPath, nodeId, "unseen_ok")!;
        var ngCache = tmp.Session.UnsuperSegTraining.TryLoadScoreCache(project.RootPath, nodeId, "unseen_ng")!;

        double defectSum = 0, bgSum = 0;
        int defectCnt = 0, bgCnt = 0;
        int peakX = 0, peakY = 0;
        float peakScore = -1f;
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                float s = ngCache.Scores[y * W + x];
                if (s > peakScore) { peakScore = s; peakX = x; peakY = y; }
                bool inDefect = x >= defX0 && x < defX0 + defSize && y >= defY0 && y < defY0 + defSize;
                if (inDefect) { defectSum += s; defectCnt++; }
                else { bgSum += s; bgCnt++; }
            }
        }
        double defectMean = defectSum / defectCnt;
        double bgMean = bgSum / bgCnt;
        double okMean = okCache.Scores.Average();

        _output.WriteLine($"DRAEM loss: first={losses[0]:F4} -> last={losses[^1]:F4}");
        _output.WriteLine($"OK imageScore={okCache.ImageScore:F4}, okMean={okMean:F4} | NG imageScore={ngCache.ImageScore:F4}, defectMean={defectMean:F4}, bgMean={bgMean:F4}, peak=({peakX},{peakY})");

        Assert.True(ngCache.ImageScore > okCache.ImageScore + 0.15,
            $"NG 最高分({ngCache.ImageScore:F4}) 應明顯高於 OK 最高分({okCache.ImageScore:F4})");
        Assert.True(defectMean > bgMean + 0.15,
            $"NG 瑕疵區均分({defectMean:F4}) 應明顯高於背景均分({bgMean:F4})");
        Assert.InRange(peakX, defX0 - 3, defX0 + defSize + 2);
        Assert.InRange(peakY, defY0 - 3, defY0 + defSize + 2);
    }

    [Fact]
    public void Draem_ResumeTraining_ContinuesEpochsAndUsesModelCache()
    {
        using var tmp = new TempSession();
        var (project, nodeId) = CreateUnsuperSegProject(tmp, "draem_resume");
        var samples = BuildOkSamples(4, 64, 64);

        var first = tmp.Session.UnsuperSegTraining.Train(
            project,
            nodeId,
            new UnsupervisedSegTrainConfig
            {
                ModelMode = UnsupervisedSegModelMode.Draem,
                Epochs = 3,
                BatchSize = 2,
                InputWidth = 64,
                InputHeight = 64,
                Seed = 77,
                DeviceMode = ComputeDeviceMode.Cpu,
                CpuThreads = 2
            },
            samples);
        Assert.True(first.Success, first.Message);

        var resumed = tmp.Session.UnsuperSegTraining.Train(
            project,
            nodeId,
            new UnsupervisedSegTrainConfig
            {
                ModelMode = UnsupervisedSegModelMode.Draem,
                TrainMode = TrainMode.Resume,
                ExtraEpochs = 2,
                Epochs = 3,
                BatchSize = 2,
                InputWidth = 64,
                InputHeight = 64,
                Seed = 77,
                DeviceMode = ComputeDeviceMode.Cpu,
                CpuThreads = 2
            },
            samples);
        Assert.True(resumed.Success, resumed.Message);

        var resumePath = Path.Combine(UnsupervisedSegTrainingService.NodeDir(project.RootPath, nodeId), StudioFormat.ResumeMetaFileName);
        Assert.True(File.Exists(resumePath));
        using (var rdoc = JsonDocument.Parse(File.ReadAllText(resumePath)))
        {
            Assert.Equal(5, rdoc.RootElement.GetProperty("completedEpochs").GetInt32());
            Assert.Equal("draem", rdoc.RootElement.GetProperty("architecture").GetString());
        }

        var inferCfg = new UnsupervisedSegInferConfig { DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2 };
        var c1 = tmp.Session.UnsuperSegTraining.InferImage(project, nodeId, "r1", samples[0].Image, 64, 64, 3, inferCfg);
        var c2 = tmp.Session.UnsuperSegTraining.InferImage(project, nodeId, "r2", samples[0].Image, 64, 64, 3, inferCfg);
        Assert.True(c1.Success, c1.Message);
        Assert.True(c2.Success, c2.Message);

        using var d1 = JsonDocument.Parse(c1.Json);
        using var d2 = JsonDocument.Parse(c2.Json);
        Assert.Equal("draem", d2.RootElement.GetProperty("architecture").GetString());
        Assert.False(d1.RootElement.GetProperty("modelCacheHit").GetBoolean());
        Assert.True(d2.RootElement.GetProperty("modelCacheHit").GetBoolean());
    }

    [Fact]
    public void Draem_CpuInferenceLatency_Under150Ms()
    {
        using var tmp = new TempSession();
        var (project, nodeId) = CreateUnsuperSegProject(tmp, "draem_perf");
        var samples = BuildOkSamples(2, 128, 128);

        var train = tmp.Session.UnsuperSegTraining.Train(
            project,
            nodeId,
            new UnsupervisedSegTrainConfig
            {
                ModelMode = UnsupervisedSegModelMode.Draem,
                Epochs = 1,
                BatchSize = 2,
                InputWidth = 128,
                InputHeight = 128,
                MaxPrecision = 1,
                Seed = 5,
                DeviceMode = ComputeDeviceMode.Cpu,
                CpuThreads = 0
            },
            samples);
        Assert.True(train.Success, train.Message);

        var probe = MakeNgImage(256, 256, phase: 3, defX0: 96, defY0: 96, defSize: 32);
        var inferCfg = new UnsupervisedSegInferConfig { DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 0 };

        // 暖機 1 次（載入權重進入模型快取）
        var warmup = tmp.Session.UnsuperSegTraining.InferImage(project, nodeId, "warmup", probe, 256, 256, 3, inferCfg);
        Assert.True(warmup.Success, warmup.Message);

        var nativeTimes = new List<double>();
        for (int i = 0; i < 5; i++)
        {
            var sw = Stopwatch.StartNew();
            var call = tmp.Session.UnsuperSegTraining.InferImage(project, nodeId, $"bench_{i}", probe, 256, 256, 3, inferCfg);
            sw.Stop();
            Assert.True(call.Success, call.Message);
            using var doc = JsonDocument.Parse(call.Json);
            nativeTimes.Add(doc.RootElement.GetProperty("elapsedMs").GetDouble());
        }
        nativeTimes.Sort();
        double medianMs = nativeTimes[nativeTimes.Count / 2];
        double meanMs = nativeTimes.Average();
        _output.WriteLine($"DRAEM CPU (128x128 input, 256x256 image) native elapsedMs: median={medianMs:F2} ms, mean={meanMs:F2} ms, samples=[{string.Join(", ", nativeTimes.Select(t => t.ToString("F2")))}]");
        Assert.True(medianMs < 150.0, $"DRAEM 純 CPU 推論中位數耗時過高：{medianMs:F2} ms（門檻 < 150 ms）");
    }

    private static (OpenProjectState Project, string NodeId) CreateUnsuperSegProject(TempSession tmp, string name)
    {
        var project = tmp.Session.CreateProject(name, Path.Combine(tmp.Root, name));
        var input = project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.InputTypeId);
        var node = new FlowNodeRecord
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            TypeId = UnsupervisedSegTrainingService.TypeId,
            DisplayName = "非監督分割",
            Enabled = true
        };
        project.Flow.Nodes.Add(node);
        project.Flow.Edges.Add(new FlowEdgeRecord { FromNodeId = input.Id, ToNodeId = node.Id });
        tmp.Session.Flows.Save(project.RootPath, project.Flow);
        return (project, node.Id);
    }

    private static List<UnsupervisedTrainSample> BuildOkSamples(int count, int w, int h)
    {
        var list = new List<UnsupervisedTrainSample>(count);
        for (int i = 0; i < count; i++)
        {
            list.Add(new UnsupervisedTrainSample
            {
                ImageId = $"ok_{i}",
                Width = w,
                Height = h,
                Channels = 3,
                Image = MakeOkImage(w, h, phase: i * 2),
                Status = UnsupervisedImageStatus.Ok
            });
        }
        return list;
    }

    private static byte[] MakeOkImage(int w, int h, int phase)
    {
        var img = new byte[w * h * 3];
        double cx = w * 0.5, cy = h * 0.5, rad = Math.Min(w, h) * 0.44;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double dx = x - cx, dy = y - cy;
                int idx = (y * w + x) * 3;
                if (dx * dx + dy * dy > rad * rad)
                {
                    // 外部純黑背景（模擬環形打光金屬工件外框）
                    img[idx] = 0; img[idx + 1] = 0; img[idx + 2] = 0;
                    continue;
                }
                double sheen = Math.Sin((y + phase * 0.5) * 0.25) * 8.0 + Math.Cos((x - phase * 0.3) * 0.15) * 6.0;
                int baseV = Math.Clamp((int)Math.Round(176 + sheen + (phase % 3) * 2), 140, 215);
                img[idx] = (byte)baseV;
                img[idx + 1] = (byte)Math.Clamp(baseV - 4, 0, 255);
                img[idx + 2] = (byte)Math.Clamp(baseV - 8, 0, 255);
            }
        }
        return img;
    }

    private static byte[] MakeNgImage(int w, int h, int phase, int defX0, int defY0, int defSize)
    {
        var img = MakeOkImage(w, h, phase);
        for (int y = defY0; y < Math.Min(h, defY0 + defSize); y++)
        {
            for (int x = defX0; x < Math.Min(w, defX0 + defSize); x++)
            {
                int idx = (y * w + x) * 3;
                // 模擬深色銹斑／油污局部瑕疵
                img[idx] = (byte)(85 + ((x + y) % 15));
                img[idx + 1] = (byte)(32 + (x % 10));
                img[idx + 2] = (byte)(18 + (y % 8));
            }
        }
        return img;
    }

    private sealed class TempSession : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "vz_draem_test_" + Guid.NewGuid().ToString("N")[..10]);
        public StudioSession Session { get; }

        public TempSession()
        {
            Directory.CreateDirectory(Root);
            Session = new StudioSession(Path.Combine(Root, "recent-projects.json"));
            Session.CreateWorkspace(Root, "DRAEMTest");
        }

        public void Dispose()
        {
            try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch { }
        }
    }

    private static List<double> ReadLosses(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<double>();
        foreach (var pt in doc.RootElement.GetProperty("curves").EnumerateArray())
            list.Add(pt.GetProperty("loss").GetDouble());
        return list;
    }
}
