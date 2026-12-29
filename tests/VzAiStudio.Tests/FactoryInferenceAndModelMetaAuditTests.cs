using System.IO.Compression;
using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Factory;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Inference;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Tooling;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 驗證工廠模式推理改接共用 Core 管線，以及全模組 model-meta.json 推理參數與 seed 解析稽核：
/// 1. 工廠模式先解碼 PNG／BMP，解碼失敗或缺檔誠實回報失敗。
/// 2. 由常規 Input 匯入的工廠影像，以來源影像識別碼套用上游已套用視圖轉換；本機匯入或未套用時回退整張原圖。
/// 3. 工廠模式定位使用會寫入推理快取的路徑，結果對應優先讀取推理快取。
/// 4. OCR 推理讀取訓練寫入的 model-meta.json；定位推理讀取 channelMode。
/// 5. 無號 seed 超過 Int32.MaxValue 時安全解析。
/// </summary>
public sealed class FactoryInferenceAndModelMetaAuditTests
{
    private const int W = 100;
    private const int H = 80;

    private static RgbImageBuffer CreateTwoRegionImage()
    {
        var rgb = new byte[W * H * 3];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int p = (y * W + x) * 3;
                if (x < 50) { rgb[p] = 220; rgb[p + 1] = 30; rgb[p + 2] = 30; }
                else { rgb[p] = 30; rgb[p + 1] = 60; rgb[p + 2] = 230; }
            }
        }
        return new RgbImageBuffer(W, H, rgb);
    }

    private static byte[] EncodePng(RgbImageBuffer image)
    {
        using var raw = new MemoryStream();
        for (int y = 0; y < image.Height; y++)
        {
            raw.WriteByte(0);
            raw.Write(image.Rgb, y * image.Width * 3, image.Width * 3);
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
        WriteBe(ihdr, 0, image.Width);
        WriteBe(ihdr, 4, image.Height);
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

    private sealed record Env(TempWorkspace Temp, OpenProjectState Project, string VcId, Dictionary<string, FlowNodeRecord> Nodes, ProjectImageRecord Image);

    private static Env CreateEnv(byte[] png, bool applyViews)
    {
        var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("工廠模式推理");
        tmp.Session.ImportImages([tmp.WriteDummyImage("screw.png", png)]);
        var image = project.Catalog.Images[0];

        var flow = new FlowEditorState(project.Flow);
        var input = flow.Document.Nodes[0].Id;
        Assert.True(flow.AddNode(ToolRegistry.ViewConverterTypeId, input).Success);
        var vc = flow.Document.Nodes.Last(n => n.TypeId == ToolRegistry.ViewConverterTypeId).Id;
        var nodes = new Dictionary<string, FlowNodeRecord>();
        foreach (var type in new[] { "segment", "detection", "classify", "location", "ocr", "unsuper-segment", "unsuper-classify", "vlm-detection" })
        {
            Assert.True(flow.AddNode(type, vc).Success, type);
            nodes[type] = flow.Document.Nodes.Last(n => n.TypeId == type);
        }
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();

        var doc = tmp.Session.ViewConverters.LoadOrCreate(project, vc);
        doc.Images[image.Id].Views =
        [
            new ViewItem { ViewId = "view-left", Cx = 24, Cy = 40, Width = 30, Height = 24, AngleDeg = 0 },
            new ViewItem { ViewId = "view-right", Cx = 74, Cy = 40, Width = 40, Height = 32, AngleDeg = 0 }
        ];
        if (applyViews)
        {
            doc.Applied = true;
            doc.LastApplied = doc.Images.Select(kv => new AppliedViewSnapshot
            {
                ImageId = kv.Key,
                Views = kv.Value.Views.Select(v => v.Clone()).ToList()
            }).ToList();
        }
        tmp.Session.ViewConverters.Save(project.RootPath, doc);
        return new Env(tmp, project, vc, nodes, image);
    }

    [Fact]
    public void FactoryImageFromRegularInput_UsesSourceImageAppliedViews()
    {
        var source = CreateTwoRegionImage();
        var env = CreateEnv(EncodePng(source), applyViews: true);
        using var _ = env.Temp;
        var imported = env.Temp.Session.Factory.ImportFromRegularInput(env.Project, [env.Image.Id]);
        var factoryImage = Assert.Single(imported);
        Assert.NotEqual(env.Image.Id, factoryImage.Id);
        Assert.Equal(env.Image.Id, factoryImage.SourceProjectImageId);

        var path = Path.Combine(env.Project.RootPath, factoryImage.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        var decoded = OneClickInferenceService.DecodeImageFile(path);
        Assert.Equal(source.Rgb, decoded.Rgb);

        var core = new OneClickInferenceService(env.Temp.Session);
        foreach (var node in env.Nodes.Values)
        {
            // 舊做法以工廠影像識別碼查視圖，查不到已套用快照而退回整張圖。
            var legacy = core.Prepare(env.Project, node.Id, factoryImage.Id, decoded);
            Assert.False(legacy.UsedUpstreamViews);

            var prepared = core.Prepare(env.Project, node.Id, factoryImage.Id, factoryImage.SourceProjectImageId!, decoded);
            Assert.True(prepared.UsedUpstreamViews, node.TypeId);
            Assert.Equal(2, prepared.Views.Count);
            var left = prepared.Views.Single(v => v.ViewId == "view-left");
            Assert.Equal(30, left.Image.Width);
            Assert.Equal(24, left.Image.Height);
            Assert.Equal(220, left.Image.Rgb[0]);
            Assert.Equal(UpstreamViewResolver.MakeSampleId(factoryImage.Id, "view-left"), left.CacheId);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FactoryImageFromLocal_OrViewsNotApplied_FallsBackToFullImage(bool applyViews)
    {
        var source = CreateTwoRegionImage();
        var env = CreateEnv(EncodePng(source), applyViews);
        using var _ = env.Temp;
        var local = Path.Combine(env.Temp.Root, "local.bmp");
        VisionBmpCodec.Write(local, source);
        var imported = env.Temp.Session.Factory.ImportLocalFiles(env.Project, [local]);
        var factoryImage = Assert.Single(imported);
        Assert.True(string.IsNullOrWhiteSpace(factoryImage.SourceProjectImageId));

        var decoded = OneClickInferenceService.DecodeImageFile(Path.Combine(env.Project.RootPath, factoryImage.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        Assert.Equal(source.Rgb, decoded.Rgb);
        var core = new OneClickInferenceService(env.Temp.Session);
        var prepared = core.Prepare(env.Project, env.Nodes["detection"].Id, factoryImage.Id, factoryImage.Id, decoded);
        Assert.False(prepared.UsedUpstreamViews);
        var only = Assert.Single(prepared.Views);
        Assert.Equal(ViewClipBuilder.FullViewId, only.ViewId);
        Assert.Equal(W, only.Image.Width);
        Assert.Equal(H, only.Image.Height);

        if (!applyViews)
        {
            var regular = Assert.Single(env.Temp.Session.Factory.ImportFromRegularInput(env.Project, [env.Image.Id]));
            var p2 = core.Prepare(env.Project, env.Nodes["location"].Id, regular.Id, regular.SourceProjectImageId!, decoded);
            Assert.False(p2.UsedUpstreamViews);
        }
    }

    [Fact]
    public void FactoryCorruptOrMissingImage_FailsHonestly()
    {
        var env = CreateEnv([1, 2, 3, 4, 5], applyViews: false);
        using var _ = env.Temp;
        var broken = Path.Combine(env.Temp.Root, "broken.png");
        File.WriteAllBytes(broken, [9, 9, 9, 9]);
        var imported = env.Temp.Session.Factory.ImportLocalFiles(env.Project, [broken]);
        var svc = new FactoryInferenceService(env.Temp.Session);
        Assert.Single(imported);
        if (imported.Count == 1)
        {
            var result = svc.InferOne(env.Project, imported[0], env.Nodes["detection"]);
            Assert.False(result.Success);
            Assert.Contains("解碼失敗", result.Message);
            Assert.Empty(result.Items);
        }

        var missing = new FactoryImageRecord { Id = "missing01", FileName = "none.png", RelativePath = "factory/images/none.png" };
        var miss = svc.InferOne(env.Project, missing, env.Nodes["location"]);
        Assert.False(miss.Success);
        Assert.Contains("缺檔", miss.Message);
    }

    [Fact]
    public void FactoryWithoutModel_FailsHonestly_AndWritesNoLocationCache()
    {
        var env = CreateEnv(EncodePng(CreateTwoRegionImage()), applyViews: true);
        using var _ = env.Temp;
        var factoryImage = Assert.Single(env.Temp.Session.Factory.ImportFromRegularInput(env.Project, [env.Image.Id]));
        var svc = new FactoryInferenceService(env.Temp.Session);
        foreach (var type in new[] { "location", "detection", "classify", "ocr", "segment", "vlm-detection" })
        {
            var result = svc.InferOne(env.Project, factoryImage, env.Nodes[type]);
            Assert.False(result.Success, type);
            Assert.False(string.IsNullOrWhiteSpace(result.Message), type);
            Assert.Empty(result.Items);
        }

        var loc = env.Nodes["location"].Id;
        Assert.Null(env.Temp.Session.LocationTraining.TryLoadPrediction(env.Project.RootPath, loc, factoryImage.Id));
    }

    [Fact]
    public void FactoryLocationResult_PrefersInferenceCacheOverLabels()
    {
        var env = CreateEnv(EncodePng(CreateTwoRegionImage()), applyViews: false);
        using var _ = env.Temp;
        var node = env.Nodes["location"];
        var training = env.Temp.Session.LocationTraining;
        training.SavePrediction(env.Project.RootPath, node.Id, LocationTrainingService.ParseLocationCache(
            "fac01", "{\"points\":[{\"classId\":1,\"score\":0.8,\"x\":20,\"y\":30,\"angleDeg\":10,\"w\":12,\"h\":6}],\"elapsedMs\":4}"));

        var mapped = FactoryResultMapper.FromInference(env.Temp.Session, env.Project, node, "fac01",
            new NativeCallResult { Success = true, Message = "ok", Json = "" });
        Assert.True(mapped.Success);
        var item = Assert.Single(mapped.Items);
        Assert.Equal(20, item.X, 3);
        Assert.Equal(30, item.Y, 3);
        Assert.Equal(10, item.AngleDeg, 3);
        Assert.Equal(4, mapped.ElapsedMs, 3);
        Assert.True(mapped.PredictedOk);
    }

    [Fact]
    public void SegmentationInferJson_WritesResolvedDevice_NotProjectSetting()
    {
        // 工程設定 CUDA、但本次強制（或回退）CPU 時，原生端必須收到 cpu，否則會自行改跑顯示卡。
        var device = new ComputeDeviceDecision { Success = true, Resolved = ComputeDeviceMode.Cpu, CpuThreads = 1 };
        var infer = new SegmentationInferConfig { DeviceMode = ComputeDeviceMode.Cuda };
        using var doc = JsonDocument.Parse(SegmentationTrainingService.BuildInferJson(new ModelMetaDocument(), "", infer, device));
        Assert.Equal("cpu", doc.RootElement.GetProperty("deviceMode").GetString());
        Assert.False(doc.RootElement.GetProperty("preferCuda").GetBoolean());
    }

    [Fact]
    public void OcrInferConfig_ReadsModelMeta_AndFallsBackToTrainingDefaultSide()
    {
        var tmp = new TempWorkspace();
        using var _ = tmp;
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("OCR meta");
        var device = new ComputeDeviceDecision { Success = true, Resolved = ComputeDeviceMode.Cpu, CpuThreads = 2 };

        var noMeta = OcrTrainingService.BuildInferConfigJson(project.RootPath, "ocrnode", new OcrTrainConfig(), new OcrInferConfig(), device);
        using (var doc = JsonDocument.Parse(noMeta))
        {
            Assert.Equal(new OcrTrainConfig().MaxSide, doc.RootElement.GetProperty("inputWidth").GetInt32());
            Assert.Equal("cpu", doc.RootElement.GetProperty("deviceMode").GetString());
        }

        var dir = OcrTrainingService.NodeDir(project.RootPath, "ocrnode");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, StudioFormat.ModelMetaFileName),
            "{\"module\":\"ocr\",\"numClasses\":11,\"inputWidth\":256,\"inputHeight\":256,\"channelMode\":\"Gray\"}");
        var withMeta = OcrTrainingService.BuildInferConfigJson(project.RootPath, "ocrnode", new OcrTrainConfig(), new OcrInferConfig(), device);
        using (var doc = JsonDocument.Parse(withMeta))
        {
            Assert.Equal(11, doc.RootElement.GetProperty("numClasses").GetInt32());
            Assert.Equal(256, doc.RootElement.GetProperty("inputWidth").GetInt32());
            Assert.Equal(256, doc.RootElement.GetProperty("inputHeight").GetInt32());
            Assert.Equal("Gray", doc.RootElement.GetProperty("channelMode").GetString());
        }
    }

    [Fact]
    public void LocationInferConfig_ReadsModelMetaIncludingChannelMode()
    {
        var tmp = new TempWorkspace();
        using var _ = tmp;
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("定位 meta");
        var dir = LocationTrainingService.NodeDir(project.RootPath, "locnode");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, StudioFormat.ModelMetaFileName),
            "{\"architecture\":\"HighPrecision\",\"predictAngle\":true,\"predictSize\":false,\"numClasses\":3,\"inputWidth\":256,\"inputHeight\":256,\"channelMode\":\"Gray\"}");
        var device = new ComputeDeviceDecision { Success = true, Resolved = ComputeDeviceMode.Cpu };
        var json = LocationTrainingService.BuildInferConfigJson(project.RootPath, "locnode", new LocationTrainConfig(), new LocationInferConfig(), device);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("HighPrecision", doc.RootElement.GetProperty("architecture").GetString());
        Assert.True(doc.RootElement.GetProperty("predictAngle").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("predictSize").GetBoolean());
        Assert.Equal(3, doc.RootElement.GetProperty("numClasses").GetInt32());
        Assert.Equal(256, doc.RootElement.GetProperty("inputWidth").GetInt32());
        Assert.Equal("Gray", doc.RootElement.GetProperty("channelMode").GetString());
    }

    [Theory]
    [InlineData("{\"seed\":3735928559}", unchecked((int)3735928559u))]
    [InlineData("{\"seed\":4294967295}", -1)]
    [InlineData("{\"seed\":12345}", 12345)]
    [InlineData("{}", 7)]
    public void UnsignedSeedAboveInt32Max_IsParsedSafely(string json, int expected)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(expected, DetectionTrainingService.ReadSeedOrDefault(doc.RootElement, 7));
    }
}
