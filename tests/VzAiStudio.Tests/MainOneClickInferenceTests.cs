using System.IO.Compression;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Inference;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Tooling;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 驗證主畫面「一鍵推理」核心流程（OneClickInferenceService）：
/// 1. PNG／BMP 會先解碼成 RGB 緩衝區，不再把壓縮檔位元組直接交給原生引擎。
/// 2. 接在已套用上游「視圖轉換」之後的模組，會依已套用視圖裁切輸入。
/// 3. 沒有上游視圖或尚未套用時，安全回退整張原圖 full。
/// 4. 定位推理快取識別碼與標注視窗「保存測試結果為標注」讀取方式一致，可讀回寫成標注；推理失敗不寫假快取。
/// </summary>
public sealed class MainOneClickInferenceTests
{
    private const int W = 100;
    private const int H = 80;

    /// <summary>建立 100×80 雙色測試原圖：左半紅 (220,30,30)、右半藍 (30,60,230)。</summary>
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

    /// <summary>寫出 8 位元 RGB、無過濾器的 PNG（測試用，確保是真正可解碼的 PNG）。</summary>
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
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);
        uint crc = Crc32([.. typeBytes, .. data]);
        var crcBytes = new byte[4];
        WriteBe(crcBytes, 0, unchecked((int)crc));
        s.Write(crcBytes);
    }

    private static uint Crc32(byte[] data)
    {
        uint c = 0xFFFFFFFF;
        foreach (var v in data)
        {
            c ^= v;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        }
        return c ^ 0xFFFFFFFF;
    }

    private sealed record Env(TempWorkspace Temp, OpenProjectState Project, string VcId, string LocationNode, string DetectionNode, ProjectImageRecord Image);

    private static Env CreateEnv(string imageFileName, byte[] imageBytes, bool withUpstream, bool applyViews)
    {
        var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("主畫面一鍵推理");
        tmp.Session.ImportImages([tmp.WriteDummyImage(imageFileName, imageBytes)]);
        var image = project.Catalog.Images[0];

        var flow = new FlowEditorState(project.Flow);
        var input = flow.Document.Nodes[0].Id;
        string parent = input;
        string vc = "";
        if (withUpstream)
        {
            Assert.True(flow.AddNode(ToolRegistry.ViewConverterTypeId, input).Success);
            vc = flow.Document.Nodes.Last(n => n.TypeId == ToolRegistry.ViewConverterTypeId).Id;
            parent = vc;
        }

        Assert.True(flow.AddNode("location", parent).Success);
        var loc = flow.Document.Nodes.Last(n => n.TypeId == "location").Id;
        Assert.True(flow.AddNode("detection", parent).Success);
        var det = flow.Document.Nodes.Last(n => n.TypeId == "detection").Id;
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();

        if (withUpstream)
        {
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
        }

        return new Env(tmp, project, vc, loc, det, image);
    }

    [Fact]
    public void PngAndBmp_AreDecodedToRgb_NotRawFileBytes()
    {
        var source = CreateTwoRegionImage();
        var png = EncodePng(source);
        using var tmp = new TempWorkspace();
        var pngPath = tmp.WriteDummyImage("decoded.png", png);
        var decodedPng = OneClickInferenceService.DecodeImageFile(pngPath);
        Assert.Equal(W, decodedPng.Width);
        Assert.Equal(H, decodedPng.Height);
        Assert.Equal(W * H * 3, decodedPng.Rgb.Length);
        Assert.NotEqual(png.Length, decodedPng.Rgb.Length);
        Assert.Equal(source.Rgb, decodedPng.Rgb);

        var bmpPath = Path.Combine(tmp.Root, "decoded.bmp");
        VisionBmpCodec.Write(bmpPath, source);
        var bmpBytes = File.ReadAllBytes(bmpPath);
        var decodedBmp = OneClickInferenceService.DecodeImageFile(bmpPath);
        Assert.Equal(W * H * 3, decodedBmp.Rgb.Length);
        Assert.NotEqual(bmpBytes.Length, decodedBmp.Rgb.Length);
        Assert.Equal(source.Rgb, decodedBmp.Rgb);
    }

    [Fact]
    public void AppliedUpstreamViews_AreCroppedPerView_FromDecodedImage()
    {
        var source = CreateTwoRegionImage();
        var env = CreateEnv("views.png", EncodePng(source), withUpstream: true, applyViews: true);
        using var _ = env.Temp;
        var svc = new OneClickInferenceService(env.Temp.Session);
        var prepared = svc.PrepareFromFile(env.Project, env.LocationNode, env.Image);

        Assert.True(prepared.UsedUpstreamViews);
        Assert.Equal(source.Rgb, prepared.Original.Rgb);
        Assert.Equal(2, prepared.Views.Count);

        var left = prepared.Views.Single(v => v.ViewId == "view-left");
        var right = prepared.Views.Single(v => v.ViewId == "view-right");
        Assert.Equal(30, left.Image.Width);
        Assert.Equal(24, left.Image.Height);
        Assert.Equal(30 * 24 * 3, left.Image.Rgb.Length);
        Assert.Equal(40, right.Image.Width);
        Assert.Equal(32, right.Image.Height);
        // 左視圖落在紅色區、右視圖落在藍色區，確認裁切來源是解碼後的像素。
        Assert.Equal(220, left.Image.Rgb[0]);
        Assert.Equal(30, left.Image.Rgb[2]);
        Assert.Equal(30, right.Image.Rgb[0]);
        Assert.Equal(230, right.Image.Rgb[2]);

        // 多視圖時快取識別碼帶 viewId，與訓練／測試視窗一致。
        Assert.Equal(UpstreamViewResolver.MakeSampleId(env.Image.Id, "view-left"), left.CacheId);
        Assert.Equal(UpstreamViewResolver.MakeSampleId(env.Image.Id, "view-right"), right.CacheId);

        var expectedLeft = ViewImageCropper.Crop(source, left.View);
        Assert.Equal(expectedLeft.Rgb, left.Image.Rgb);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void NoUpstreamOrNotApplied_FallsBackToFullImage(bool withUpstream, bool applyViews)
    {
        var source = CreateTwoRegionImage();
        var env = CreateEnv("full.bmp", [], withUpstream, applyViews);
        using var _ = env.Temp;
        // 以 BMP 覆寫專案內影像，確認 BMP 也會被解碼。
        var bmpTmp = Path.Combine(env.Temp.Root, "src.bmp");
        VisionBmpCodec.Write(bmpTmp, source);
        File.Copy(bmpTmp, ProjectService.ResolveImagePath(env.Project.RootPath, env.Image), overwrite: true);

        var svc = new OneClickInferenceService(env.Temp.Session);
        foreach (var node in new[] { env.LocationNode, env.DetectionNode })
        {
            var prepared = svc.PrepareFromFile(env.Project, node, env.Image);
            Assert.False(prepared.UsedUpstreamViews);
            var only = Assert.Single(prepared.Views);
            Assert.Equal(ViewClipBuilder.FullViewId, only.ViewId);
            Assert.Equal(env.Image.Id, only.CacheId);
            Assert.Equal(W, only.Image.Width);
            Assert.Equal(H, only.Image.Height);
            Assert.Equal(source.Rgb, only.Image.Rgb);
        }
    }

    [Fact]
    public void LocationOneClickCache_CanBeReadBackBySaveTestResultAsLabel()
    {
        var source = CreateTwoRegionImage();
        var env = CreateEnv("loc.png", EncodePng(source), withUpstream: true, applyViews: true);
        using var _ = env.Temp;
        var svc = new OneClickInferenceService(env.Temp.Session);
        var prepared = svc.PrepareFromFile(env.Project, env.LocationNode, env.Image);
        var training = env.Temp.Session.LocationTraining;

        // 模擬原生定位推理成功回傳的 JSON，走與 InferImage 相同的解析與寫入快取路徑。
        foreach (var view in prepared.Views)
        {
            string json = "{\"points\":[{\"classId\":1,\"score\":0.9,\"x\":6,\"y\":7,\"angleDeg\":15,\"w\":12,\"h\":5}],\"elapsedMs\":3}";
            training.SavePrediction(env.Project.RootPath, env.LocationNode, LocationTrainingService.ParseLocationCache(view.CacheId, json));
        }

        foreach (var view in prepared.Views)
        {
            var cacheId = OneClickInferenceService.ResolveCacheId(env.Image.Id, view.ViewId, prepared.Views.Count);
            Assert.Equal(view.CacheId, cacheId);
            Assert.True(File.Exists(LocationTrainingService.PredictionPath(env.Project.RootPath, env.LocationNode, cacheId)));
            var back = SaveLocationTestResultAsLabel.ConvertFromDisk(
                training, env.Project.RootPath, env.LocationNode, cacheId, view.Image.Width, view.Image.Height);
            Assert.True(back.Success, back.Message);
            var p = Assert.Single(back.Points);
            Assert.Equal(6, p.X, 3);
            Assert.Equal(7, p.Y, 3);
            Assert.Equal(15, p.AngleDeg, 3);
            Assert.Equal(12, p.Width, 3);
            Assert.Equal(5, p.Height, 3);
        }

        // 舊的讀法只看 imageId，多視圖時讀不到；確認修正後的識別碼才是關鍵。
        var legacy = SaveLocationTestResultAsLabel.ConvertFromDisk(
            training, env.Project.RootPath, env.LocationNode, env.Image.Id, W, H);
        Assert.False(legacy.Success);
    }

    [Fact]
    public void LocationWithoutModel_FailsHonestly_AndWritesNoCache_CpuOnly()
    {
        var source = CreateTwoRegionImage();
        var env = CreateEnv("nomodel.png", EncodePng(source), withUpstream: true, applyViews: true);
        using var _ = env.Temp;
        var node = env.Project.Flow.Nodes.First(n => n.Id == env.LocationNode);
        var svc = new OneClickInferenceService(env.Temp.Session);
        var result = svc.InferImage(env.Project, node, env.Image);
        Assert.False(result.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
        var prepared = svc.PrepareFromFile(env.Project, env.LocationNode, env.Image);
        foreach (var view in prepared.Views)
            Assert.Null(env.Temp.Session.LocationTraining.TryLoadPrediction(env.Project.RootPath, env.LocationNode, view.CacheId));
    }

    [Fact]
    public void CorruptImage_FailsDecodeHonestly_WithoutCallingEngine()
    {
        var env = CreateEnv("broken.png", [1, 2, 3, 4, 5], withUpstream: false, applyViews: false);
        using var _ = env.Temp;
        var node = env.Project.Flow.Nodes.First(n => n.Id == env.DetectionNode);
        var result = new OneClickInferenceService(env.Temp.Session).InferImage(env.Project, node, env.Image);
        Assert.False(result.Success);
        Assert.Contains("解碼失敗", result.Message);
    }

    [Fact]
    public void SegmentationViewProbabilityMap_IsMappedBackToOriginalCoordinates()
    {
        var view = new ViewItem { ViewId = "v", Cx = 50, Cy = 40, Width = 20, Height = 10, AngleDeg = 0 };
        var map = new ProbabilityMap { Width = 20, Height = 10, NumClasses = 2, Scores = new float[2 * 20 * 10] };
        for (int i = 0; i < 20 * 10; i++)
        {
            map.Scores[i] = 0.1f;
            map.Scores[20 * 10 + i] = 0.9f;
        }

        var merged = ViewPredictionMapper.MapProbabilityMapsToOriginal([(view, map)], W, H);
        Assert.Equal(W, merged.Width);
        Assert.Equal(H, merged.Height);
        // 視圖中心附近應為前景，遠離視圖處維持背景。
        Assert.Equal(0.9f, merged.At(1, 50, 40), 3);
        Assert.Equal(1f, merged.At(0, 5, 5), 3);
        Assert.Equal(0f, merged.At(1, 5, 5), 3);
        // 視圖範圍 x 約 [40,60)、y 約 [35,45)。
        Assert.Equal(0.9f, merged.At(1, 41, 36), 3);
        Assert.Equal(0f, merged.At(1, 38, 40), 3);
    }
}
