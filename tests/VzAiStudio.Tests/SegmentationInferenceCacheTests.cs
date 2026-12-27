using System.IO.Compression;
using VzAiStudio.Core.Factory;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Inference;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Sdk;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 監督分割推理加速回歸測試（VZA-30）：
/// 1. 原生層常駐模型快取：同一模型連續推理結果一致。
/// 2. 重訓覆寫同一路徑權重後，快取自動失效並載入新權重。
/// 3. writeProbCache: false 不產生磁碟機率快取，且分數、遮罩、判定與 writeProbCache: true 完全一致。
/// 4. 工廠模式與 SDK 推論在免寫磁碟模式下正常通過。
/// </summary>
public sealed class SegmentationInferenceCacheTests
{
    private const int W = 64;
    private const int H = 48;

    private static byte[] MakeImage(int seed)
    {
        var rgb = new byte[W * H * 3];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int p = (y * W + x) * 3;
                bool defect = x >= 20 + seed && x < 34 + seed && y >= 16 && y < 30;
                rgb[p] = (byte)(defect ? 190 : 90);
                rgb[p + 1] = (byte)(defect ? 80 : 95);
                rgb[p + 2] = (byte)(defect ? 30 : 100);
            }
        }
        return rgb;
    }

    private static SegmentationTrainSample MakeSample(string id, int seed, bool withDefect)
    {
        var label = new ushort[W * H];
        if (withDefect)
        {
            for (int y = 16; y < 30; y++)
                for (int x = 20 + seed; x < 34 + seed; x++)
                    label[y * W + x] = 1;
        }
        return new SegmentationTrainSample
        {
            ImageId = id,
            Width = W,
            Height = H,
            Channels = 3,
            Image = MakeImage(seed),
            Label = label,
            Focus = new byte[W * H],
            Ignore = new byte[W * H]
        };
    }

    private static SegmentationTrainConfig TrainConfig(int epochs) => new()
    {
        Architecture = SegmentationArchitecture.SmallDefect,
        ChannelMode = ChannelMode.Color,
        Epochs = epochs,
        BatchSize = 2,
        Seed = 42,
        PrecisionMode = PrecisionLevelMode.Manual,
        CustomInputWidth = 64,
        CustomInputHeight = 48,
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
        var project = tmp.Session.CreateProject("分割推理快取");
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        return (project, project.Flow.Nodes.First(n => n.TypeId == "segment").Id);
    }

    private static List<SegmentationTrainSample> Samples(bool inverted = false) =>
    [
        MakeSample("s1", 0, !inverted),
        MakeSample("s2", 4, !inverted),
        MakeSample("s3", 8, inverted),
        MakeSample("s4", 2, inverted)
    ];

    private static bool NativeAvailable(SegmentationTrainingService svc) => svc.Native.Probe().HasLibTorch;

    [Fact]
    public void SameModel_ConsecutiveInference_CacheHitGivesIdenticalResult()
    {
        using var tmp = new TempWorkspace();
        var svc = new SegmentationTrainingService();
        if (!NativeAvailable(svc)) return;
        var (project, nodeId) = CreateProject(tmp);
        var train = svc.Train(project, nodeId, TrainConfig(3), Samples());
        Assert.True(train.Success, train.Message);

        var img = MakeImage(3);
        Assert.True(svc.InferImage(project, nodeId, "probe1", img, W, H, 3, InferConfig()).Success);
        var first = svc.TryLoadPrediction(project.RootPath, nodeId, "probe1")!;
        Assert.True(svc.InferImage(project, nodeId, "probe2", img, W, H, 3, InferConfig()).Success);
        var second = svc.TryLoadPrediction(project.RootPath, nodeId, "probe2")!;
        Assert.Equal(first.Scores.Length, second.Scores.Length);
        for (int i = 0; i < first.Scores.Length; i++)
            Assert.Equal(first.Scores[i], second.Scores[i]);
    }

    [Fact]
    public void Retrain_OverwritesWeights_InvalidatesNativeCache()
    {
        using var tmp = new TempWorkspace();
        var svc = new SegmentationTrainingService();
        if (!NativeAvailable(svc)) return;
        var (project, nodeId) = CreateProject(tmp);
        Assert.True(svc.Train(project, nodeId, TrainConfig(3), Samples()).Success);
        var weights = SegmentationTrainingService.WeightsPath(project.RootPath, nodeId);
        var before = File.ReadAllBytes(weights);

        var img = MakeImage(3);
        Assert.True(svc.InferImage(project, nodeId, "before", img, W, H, 3, InferConfig()).Success);
        var mapBefore = svc.TryLoadPrediction(project.RootPath, nodeId, "before")!;
        // 再推論一次，確保模型已進入常駐快取。
        Assert.True(svc.InferImage(project, nodeId, "before2", img, W, H, 3, InferConfig()).Success);

        // 以相反標注重訓並覆寫同一路徑權重。
        var retrain = svc.Train(project, nodeId, TrainConfig(6), Samples(inverted: true));
        Assert.True(retrain.Success, retrain.Message);
        var after = File.ReadAllBytes(weights);
        Assert.False(before.SequenceEqual(after), "重訓後權重檔應已改變。");

        Assert.True(svc.InferImage(project, nodeId, "after", img, W, H, 3, InferConfig()).Success);
        var mapAfter = svc.TryLoadPrediction(project.RootPath, nodeId, "after")!;
        double diff = 0;
        for (int i = 0; i < mapBefore.Scores.Length; i++)
            diff = Math.Max(diff, Math.Abs(mapBefore.Scores[i] - mapAfter.Scores[i]));
        Assert.True(diff > 1e-4, $"重訓後推理結果應改變（最大差異 {diff}），否則代表仍讀到舊的常駐模型。");

        // 以全新服務實例無法區分，但可用「把舊權重寫回」驗證 mtime／大小失效：寫回舊權重後應回到舊結果。
        File.WriteAllBytes(weights, before);
        File.SetLastWriteTimeUtc(weights, DateTime.UtcNow.AddMinutes(1));
        Assert.True(svc.InferImage(project, nodeId, "restored", img, W, H, 3, InferConfig()).Success);
        var restored = svc.TryLoadPrediction(project.RootPath, nodeId, "restored")!;
        for (int i = 0; i < mapBefore.Scores.Length; i++)
            Assert.Equal(mapBefore.Scores[i], restored.Scores[i], 5);
    }

    [Fact]
    public void WriteProbCacheFalse_WritesNoDiskFile_AndMatchesDiskMode()
    {
        using var tmp = new TempWorkspace();
        var svc = new SegmentationTrainingService();
        if (!NativeAvailable(svc)) return;
        var (project, nodeId) = CreateProject(tmp);
        Assert.True(svc.Train(project, nodeId, TrainConfig(3), Samples()).Success);

        var img = MakeImage(5);
        var disk = svc.InferImage(project, nodeId, "disk", img, W, H, 3, InferConfig());
        Assert.True(disk.Success, disk.Message);
        Assert.True(File.Exists(SegmentationTrainingService.PredictionPath(project.RootPath, nodeId, "disk")));
        var diskMap = svc.TryLoadPrediction(project.RootPath, nodeId, "disk")!;
        var diskApplied = svc.RecalcFromCache(project.RootPath, nodeId, "disk", InferConfig());

        var mem = svc.InferImage(project, nodeId, "mem", img, W, H, 3, InferConfig(), writeProbCache: false);
        Assert.True(mem.Success, mem.Message);
        Assert.False(File.Exists(SegmentationTrainingService.PredictionPath(project.RootPath, nodeId, "mem")));
        Assert.True(svc.HasPrediction(project.RootPath, nodeId, "mem"));
        var memMap = svc.TryLoadPrediction(project.RootPath, nodeId, "mem")!;
        var memApplied = svc.RecalcFromCache(project.RootPath, nodeId, "mem", InferConfig());

        Assert.Equal(diskMap.ElapsedMs >= 0, memMap.ElapsedMs >= 0);
        Assert.Equal(diskMap.Scores.Length, memMap.Scores.Length);
        for (int i = 0; i < diskMap.Scores.Length; i++)
        {
            // 磁碟模式與記憶體模式是兩次獨立的原生推理；CPU 多執行緒卷積的浮點加總順序可能不同，
            // 曾偶發出現 1 個 float32 ULP（約 6e-8，例如 0.52038759 與 0.52038765）的尾數差。
            // 快取編解碼以 BinaryWriter 原樣寫入 float，不會截斷精度，因此這裡用 1e-6 的絕對容差比對，
            // 仍足以抓出真正的記憶體／磁碟路徑差異。
            Assert.True(MathF.Abs(diskMap.Scores[i] - memMap.Scores[i]) <= 1e-6f,
                $"第 {i} 個機率值不一致：磁碟 {diskMap.Scores[i]:R}，記憶體 {memMap.Scores[i]:R}");
        }
        Assert.Equal(diskApplied.Mask, memApplied.Mask);
        Assert.Equal(diskApplied.Regions.Count, memApplied.Regions.Count);
        for (int i = 0; i < diskApplied.Regions.Count; i++)
        {
            Assert.Equal(diskApplied.Regions[i].Area, memApplied.Regions[i].Area);
            // 區域分數由上述機率值計算而來，同樣容許 1e-6 的浮點尾數差。
            Assert.True(Math.Abs(diskApplied.Regions[i].Score - memApplied.Regions[i].Score) <= 1e-6,
                $"第 {i} 個區域分數不一致：磁碟 {diskApplied.Regions[i].Score:R}，記憶體 {memApplied.Regions[i].Score:R}");
        }

        // 之後以 UI 模式寫入同一識別碼時，磁碟結果取代記憶體結果。
        Assert.True(svc.InferImage(project, nodeId, "mem", img, W, H, 3, InferConfig()).Success);
        Assert.True(File.Exists(SegmentationTrainingService.PredictionPath(project.RootPath, nodeId, "mem")));
    }

    [Fact]
    public void FactoryMode_DefaultProductionMode_WritesNoSegmentationDiskCache()
    {
        using var tmp = new TempWorkspace();
        var svc = tmp.Session.Training;
        if (!NativeAvailable(svc)) return;
        var (project, nodeId) = CreateProject(tmp);
        tmp.Session.ImportImages([tmp.WriteDummyImage("fac.png", EncodePng(MakeImage(1)))]);
        Assert.True(svc.Train(project, nodeId, TrainConfig(3), Samples()).Success);
        var imageId = project.Catalog.Images[0].Id;
        var imported = Assert.Single(tmp.Session.Factory.ImportFromRegularInput(project, [imageId]));
        var node = project.Flow.Nodes.First(n => n.Id == nodeId);

        var factory = new FactoryInferenceService(tmp.Session);
        var result = factory.InferOne(project, imported, node);
        Assert.True(result.Success, result.Message);
        Assert.False(File.Exists(SegmentationTrainingService.PredictionPath(project.RootPath, nodeId, imported.Id)));
        Assert.NotNull(svc.TryLoadPrediction(project.RootPath, nodeId, imported.Id));

        // 對照：明確要求寫磁碟時，結果項目應一致。
        var diskResult = factory.InferOne(project, imported, node, writeProbCache: true);
        Assert.True(diskResult.Success, diskResult.Message);
        Assert.True(File.Exists(SegmentationTrainingService.PredictionPath(project.RootPath, nodeId, imported.Id)));
        Assert.Equal(diskResult.PredictedOk, result.PredictedOk);
        Assert.Equal(diskResult.Items.Count, result.Items.Count);
    }

    [Fact]
    public void SdkInference_DefaultProductionMode_WritesNoSegmentationDiskCache()
    {
        using var tmp = new TempWorkspace();
        var svc = tmp.Session.Training;
        if (!NativeAvailable(svc)) return;
        var (project, nodeId) = CreateProject(tmp);
        Assert.True(svc.Train(project, nodeId, TrainConfig(3), Samples()).Success);

        using var runner = new VzInferenceRunner(new VzInferenceOptions { DeviceMode = VzDeviceMode.Cpu, MaxGpuCount = 0 });
        runner.LoadProject(project.RootPath);
        var rgb = MakeImage(2);
        var result = runner.Infer(VzImageInput.FromRawPixels(rgb, W, H, 3));
        Assert.True(result.Ok, result.ErrorMessage);
        var seg = result.Nodes.First(n => n.ToolType == "segment");
        Assert.Equal(VzNodeStatus.Completed, seg.Status);

        var predDir = Path.Combine(SegmentationTrainingService.NodeDir(project.RootPath, nodeId), "predictions");
        int files = Directory.Exists(predDir) ? Directory.GetFiles(predDir).Length : 0;
        Assert.Equal(0, files);

        // 與直接以 UI 模式推理的區域數一致。
        Assert.True(svc.InferImage(project, nodeId, "ref", rgb, W, H, 3, new SegmentationInferConfig { DeviceMode = ComputeDeviceMode.Cpu, PreferCuda = false }).Success);
        var applied = svc.RecalcFromCache(project.RootPath, nodeId, "ref", new SegmentationInferConfig());
        Assert.Equal(applied.Regions.Count, seg.Regions.Count);
    }

    private static byte[] EncodePng(byte[] rgb)
    {
        using var raw = new MemoryStream();
        for (int y = 0; y < H; y++)
        {
            raw.WriteByte(0);
            raw.Write(rgb, y * W * 3, W * 3);
        }
        using var z = new MemoryStream();
        z.WriteByte(0x78);
        z.WriteByte(0x01);
        using (var deflate = new DeflateStream(z, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(raw.ToArray());
        uint a = 1, b = 0;
        foreach (var v in raw.ToArray()) { a = (a + v) % 65521; b = (b + a) % 65521; }
        uint adler = (b << 16) | a;
        z.WriteByte((byte)(adler >> 24)); z.WriteByte((byte)(adler >> 16)); z.WriteByte((byte)(adler >> 8)); z.WriteByte((byte)adler);
        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var ihdr = new byte[13];
        WriteBe(ihdr, 0, W);
        WriteBe(ihdr, 4, H);
        ihdr[8] = 8; ihdr[9] = 2;
        WriteChunk(png, "IHDR", ihdr);
        WriteChunk(png, "IDAT", z.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteBe(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        WriteBe(len, 0, data.Length);
        s.Write(len);
        var body = System.Text.Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
        s.Write(body);
        var crc = new byte[4];
        WriteBe(crc, 0, unchecked((int)Crc32(body)));
        s.Write(crc);
    }

    private static uint Crc32(byte[] data)
    {
        uint c = 0xFFFFFFFF;
        foreach (var b in data)
        {
            c ^= b;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        }
        return c ^ 0xFFFFFFFF;
    }
}
