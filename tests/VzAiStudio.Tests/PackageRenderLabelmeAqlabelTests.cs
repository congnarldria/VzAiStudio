using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Tooling;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>模組資料包真實渲染圖、Labelme 匯出往返、舊版 aqlabel 目錄匯入的測試。</summary>
public sealed class PackageRenderLabelmeAqlabelTests
{
    private static string WritePng(string path, int w, int h, byte r, byte g, byte b)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var img = RgbImageBuffer.CreateSolid(w, h, r, g, b);
        File.WriteAllBytes(path, VzAiStudio.Core.VlmDetection.VlmPngEncoder.EncodeRgb(img));
        return path;
    }

    private static FlowNodeRecord AddNode(OpenProjectStateHolder holder, string typeId, string fromId)
    {
        var flow = new FlowEditorState(holder.Project.Flow);
        var result = flow.AddNode(typeId, fromId);
        Assert.True(result.Success, result.Message);
        holder.Project.Flow = flow.Document;
        holder.Session.SaveActiveProjectFlow();
        return holder.Project.Flow.Nodes.Last(n => n.TypeId == typeId);
    }

    private sealed class OpenProjectStateHolder
    {
        public required StudioSession Session { get; init; }
        public required VzAiStudio.Core.Models.OpenProjectState Project { get; init; }
    }

    private static int CountDifferentPixels(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        int n = 0;
        for (int i = 0; i < a.Length; i += 3)
            if (a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2]) n++;
        return n;
    }

    [Fact]
    public void Package_Rendered_Segmentation_LabelAndPrediction_OverlayChangesPixels()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("渲染分割");
        var src = WritePng(Path.Combine(tmp.Root, "_sources", "seg.png"), 64, 48, 30, 30, 30);
        tmp.Session.ImportImages([src]);
        var image = project.Catalog.Images.Single();
        var h = new OpenProjectStateHolder { Session = tmp.Session, Project = project };
        var node = AddNode(h, "segment", project.Flow.Nodes[0].Id);

        var doc = tmp.Session.Segmentations.LoadOrCreate(project, node.Id);
        var canvas = new MaskCanvas(64, 48);
        for (int y = 10; y < 30; y++)
            for (int x = 8; x < 28; x++)
                canvas.Defect[canvas.Index(x, y)] = 1;
        tmp.Session.Segmentations.SaveCanvas(project.RootPath, doc, image.Id, "full", canvas);

        // 推理機率圖：另一塊區域為類別 1。
        var map = new ProbabilityMap { Width = 64, Height = 48, NumClasses = 2, Scores = new float[64 * 48 * 2] };
        for (int y = 32; y < 44; y++)
            for (int x = 40; x < 60; x++)
                map.Scores[(1 * 48 + y) * 64 + x] = 0.95f;
        tmp.Session.Training.SavePrediction(project.RootPath, node.Id, image.Id, map);

        var exportDir = Path.Combine(tmp.Root, "pack-seg");
        tmp.Session.Packages.Export(project, node.Id, node.TypeId, node.DisplayName, exportDir, new ModulePackageExportOptions { IncludeRendered = true });
        var manifest = JsonFileStoreRead(Path.Combine(exportDir, "manifest.json"));
        Assert.Equal("png", manifest.GetProperty("renderedFormat").GetString());
        var rendered = Directory.GetFiles(Path.Combine(exportDir, "rendered"));
        Assert.Single(rendered);
        Assert.EndsWith(".png", rendered[0]);
        var decoded = StudioImageCodec.DecodeFile(rendered[0]);
        Assert.Equal(64, decoded.Width);
        Assert.Equal(48, decoded.Height);
        var original = StudioImageCodec.DecodeFile(src);
        Assert.True(CountDifferentPixels(decoded.Rgb, original.Rgb) > 200, "渲染圖應與原圖有疊加差異");
        // 標注區域內部像素應被改變。
        int p = (20 * 64 + 18) * 3;
        Assert.False(decoded.Rgb[p] == 30 && decoded.Rgb[p + 1] == 30 && decoded.Rgb[p + 2] == 30);
        // 推理區域內部像素應被改變。
        int q = (38 * 64 + 50) * 3;
        Assert.False(decoded.Rgb[q] == 30 && decoded.Rgb[q + 1] == 30 && decoded.Rgb[q + 2] == 30);
        var entry = manifest.GetProperty("rendered")[0];
        Assert.True(entry.GetProperty("hasLabelOverlay").GetBoolean());
        Assert.True(entry.GetProperty("hasPredictionOverlay").GetBoolean());
        // 不再輸出推理快取二進位檔。
        Assert.DoesNotContain(rendered, f => f.EndsWith(".vzprd", StringComparison.OrdinalIgnoreCase));
    }

    private static JsonElement JsonFileStoreRead(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.Clone();
    }

    [Fact]
    public void Package_Rendered_Detection_DrawsBoxes_AndNoAnnotationOutputsOriginalCopy()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("渲染檢測");
        tmp.Session.ImportImages([
            WritePng(Path.Combine(tmp.Root, "_sources", "det.png"), 80, 60, 50, 60, 70),
            WritePng(Path.Combine(tmp.Root, "_sources", "plain.png"), 80, 60, 90, 90, 90)]);
        var det = project.Catalog.Images.Single(i => i.FileName == "det.png");
        var h = new OpenProjectStateHolder { Session = tmp.Session, Project = project };
        var node = AddNode(h, "detection", project.Flow.Nodes[0].Id);
        var doc = tmp.Session.Detections.LoadOrCreate(project, node.Id);
        tmp.Session.Detections.SaveView(project.RootPath, doc, det.Id, "full", 80, 60,
            [new DetectionBox { ClassId = 1, X = 10, Y = 12, Width = 30, Height = 20 }], new byte[80 * 60]);
        tmp.Session.DetectionTraining.SavePrediction(project.RootPath, node.Id, new DetectionPredictionCache
        {
            ImageId = det.Id, Width = 80, Height = 60,
            RawBoxes = [new DetectionBox { ClassId = 1, X = 45, Y = 30, Width = 20, Height = 18, Score = 0.9 }]
        });

        var exportDir = Path.Combine(tmp.Root, "pack-det");
        tmp.Session.Packages.Export(project, node.Id, node.TypeId, node.DisplayName, exportDir, new ModulePackageExportOptions { IncludeRendered = true });
        var detRender = StudioImageCodec.DecodeFile(Path.Combine(exportDir, "rendered", "det.png"));
        // 標注框左上角應被畫上框線。
        int p = (12 * 80 + 10) * 3;
        Assert.False(detRender.Rgb[p] == 50 && detRender.Rgb[p + 1] == 60 && detRender.Rgb[p + 2] == 70);
        // 推理框（青色）左上角。
        int q = (30 * 80 + 45) * 3;
        Assert.True(detRender.Rgb[q + 2] > 150 && detRender.Rgb[q + 1] > 150, "推理框應為青色");

        var plain = StudioImageCodec.DecodeFile(Path.Combine(exportDir, "rendered", "plain.png"));
        var plainSrc = StudioImageCodec.DecodeFile(Path.Combine(tmp.Root, "_sources", "plain.png"));
        Assert.Equal(0, CountDifferentPixels(plain.Rgb, plainSrc.Rgb));

        var manifest = JsonFileStoreRead(Path.Combine(exportDir, "manifest.json"));
        var plainEntry = manifest.GetProperty("rendered").EnumerateArray().Single(e => e.GetProperty("sourceFileName").GetString() == "plain.png");
        Assert.Contains("原圖副本", plainEntry.GetProperty("note").GetString());
    }

    [Fact]
    public void Package_Rendered_Location_DrawsCross_AndZipContainsPng()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("渲染定位");
        tmp.Session.ImportImages([WritePng(Path.Combine(tmp.Root, "_sources", "loc.png"), 50, 50, 10, 10, 10)]);
        var image = project.Catalog.Images.Single();
        var h = new OpenProjectStateHolder { Session = tmp.Session, Project = project };
        var node = AddNode(h, "location", project.Flow.Nodes[0].Id);
        var doc = tmp.Session.Locations.LoadOrCreate(project, node.Id);
        tmp.Session.Locations.SaveView(project.RootPath, doc, image.Id, "full", 50, 50, [new LocationPoint { ClassId = 1, X = 25, Y = 25 }], new byte[50 * 50]);
        tmp.Session.LocationTraining.SavePrediction(project.RootPath, node.Id, new LocationPredictionCache
        {
            ImageId = image.Id, RawPoints = [new LocationPoint { ClassId = 1, X = 10, Y = 40 }]
        });

        var zip = Path.Combine(tmp.Root, "loc.zip");
        tmp.Session.Packages.Export(project, node.Id, node.TypeId, node.DisplayName, zip, new ModulePackageExportOptions { IncludeRendered = true, AsZip = true });
        var unpack = Path.Combine(tmp.Root, "unz");
        System.IO.Compression.ZipFile.ExtractToDirectory(zip, unpack);
        var render = StudioImageCodec.DecodeFile(Path.Combine(unpack, "rendered", "loc.png"));
        int c = (25 * 50 + 25) * 3;
        Assert.True(render.Rgb[c] > 150 && render.Rgb[c + 1] < 120, "標注定位點應為紅色十字");
        int r = (40 * 50 + 10) * 3;
        Assert.True(render.Rgb[r + 2] > 150 && render.Rgb[r + 1] > 150, "推理定位點應為青色十字");
    }

    [Fact]
    public void Labelme_Export_Segmentation_RoundTripsThroughImport()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("Labelme 分割");
        tmp.Session.ImportImages([WritePng(Path.Combine(tmp.Root, "_sources", "seg.png"), 40, 30, 20, 20, 20)]);
        var image = project.Catalog.Images.Single();
        var h = new OpenProjectStateHolder { Session = tmp.Session, Project = project };
        var node = AddNode(h, "segment", project.Flow.Nodes[0].Id);
        var doc = tmp.Session.Segmentations.LoadOrCreate(project, node.Id);
        var canvas = new MaskCanvas(40, 30);
        for (int y = 5; y < 15; y++)
            for (int x = 4; x < 14; x++)
                canvas.Defect[canvas.Index(x, y)] = 1;
        // L 形元件，確認輪廓不是只輸出外接矩形。
        for (int y = 18; y < 26; y++)
            for (int x = 20; x < 24; x++)
                canvas.Defect[canvas.Index(x, y)] = 1;
        for (int y = 23; y < 26; y++)
            for (int x = 24; x < 34; x++)
                canvas.Defect[canvas.Index(x, y)] = 1;
        tmp.Session.Segmentations.SaveCanvas(project.RootPath, doc, image.Id, "full", canvas);

        var outDir = Path.Combine(tmp.Root, "labelme");
        var result = LabelmeExportService.ExportModule(tmp.Session, project, node, outDir);
        Assert.Equal(1, result.FileCount);
        Assert.Equal(2, result.ShapeCount);
        var json = Path.Combine(outDir, "seg.json");
        var root = JsonFileStoreRead(json);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("imageData").ValueKind);
        Assert.Equal("seg.png", root.GetProperty("imagePath").GetString());
        Assert.Equal(40, root.GetProperty("imageWidth").GetInt32());
        Assert.Equal(30, root.GetProperty("imageHeight").GetInt32());
        Assert.All(root.GetProperty("shapes").EnumerateArray(), s => Assert.Equal("polygon", s.GetProperty("shape_type").GetString()));

        var imported = ThirdPartyAnnotationImportService.ImportLabelme(json);
        Assert.Equal(2, imported.Polygons.Count);
        var restored = ThirdPartyAnnotationImportService.PolygonsToMask(imported, doc.Palette);
        int mismatch = 0;
        for (int i = 0; i < canvas.Defect.Length; i++)
            if ((canvas.Defect[i] != 0) != (restored.Defect[i] != 0)) mismatch++;
        Assert.True(mismatch == 0, mismatch + "\n" + File.ReadAllText(json));
    }

    [Fact]
    public void Labelme_Export_Detection_RoundTripsThroughImport()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("Labelme 檢測");
        tmp.Session.ImportImages([WritePng(Path.Combine(tmp.Root, "_sources", "det.png"), 64, 48, 20, 20, 20)]);
        var image = project.Catalog.Images.Single();
        var h = new OpenProjectStateHolder { Session = tmp.Session, Project = project };
        var node = AddNode(h, "detection", project.Flow.Nodes[0].Id);
        var doc = tmp.Session.Detections.LoadOrCreate(project, node.Id);
        tmp.Session.Detections.SaveView(project.RootPath, doc, image.Id, "full", 64, 48,
        [
            new DetectionBox { ClassId = 1, X = 3, Y = 4, Width = 10, Height = 8 },
            new DetectionBox { ClassId = 1, X = 30.5, Y = 20, Width = 12, Height = 9 }
        ], new byte[64 * 48]);

        var outDir = Path.Combine(tmp.Root, "labelme-det");
        var result = LabelmeExportService.ExportModule(tmp.Session, project, node, outDir);
        Assert.Equal(2, result.ShapeCount);
        var json = Path.Combine(outDir, "det.json");
        var root = JsonFileStoreRead(json);
        Assert.All(root.GetProperty("shapes").EnumerateArray(), s =>
        {
            Assert.Equal("rectangle", s.GetProperty("shape_type").GetString());
            Assert.Equal(2, s.GetProperty("points").GetArrayLength());
        });
        var imported = ThirdPartyAnnotationImportService.ImportLabelme(json);
        Assert.Equal(2, imported.Boxes.Count);
        var ordered = imported.Boxes.OrderBy(b => b.X).ToList();
        Assert.Equal(3, ordered[0].X, 3);
        Assert.Equal(4, ordered[0].Y, 3);
        Assert.Equal(10, ordered[0].Width, 3);
        Assert.Equal(8, ordered[0].Height, 3);
        Assert.Equal(30.5, ordered[1].X, 3);
        Assert.Equal(12, ordered[1].Width, 3);
        Assert.Equal(9, ordered[1].Height, 3);
    }

    private static string MakeAqlabelRoot(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "source"));
        Directory.CreateDirectory(Path.Combine(root, "label"));
        return root;
    }

    [Fact]
    public void Aqlabel_Import_SourceAndLabel_IntoFirstModule_AndSkipsProprietaryBinary()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("aqlabel 匯入");
        var h = new OpenProjectStateHolder { Session = tmp.Session, Project = project };
        var input = project.Flow.Nodes[0];
        var vc = AddNode(h, ToolRegistry.ViewConverterTypeId, input.Id);
        var seg = AddNode(h, "segment", vc.Id);
        Assert.Equal(seg.Id, AqlabelImportService.FindDefaultTarget(project.Flow)!.Id);

        var root = MakeAqlabelRoot(Path.Combine(tmp.Root, "aq"));
        WritePng(Path.Combine(root, "source", "a.png"), 32, 24, 90, 90, 90);
        WritePng(Path.Combine(root, "source", "b.png"), 32, 24, 95, 95, 95);
        WritePng(Path.Combine(root, "source", "c.bmp").Replace(".bmp", ".png"), 32, 24, 80, 80, 80);
        File.Move(Path.Combine(root, "source", "c.png"), Path.Combine(root, "source", "c.bmp"));
        WritePng(Path.Combine(root, "source", "d.png"), 32, 24, 70, 70, 70);

        // a：Labelme 多邊形 JSON
        File.WriteAllText(Path.Combine(root, "label", "a.json"),
            "{\"imagePath\":\"a.png\",\"imageWidth\":32,\"imageHeight\":24,\"shapes\":[{\"label\":\"刮痕\",\"shape_type\":\"polygon\",\"points\":[[4,4],[14,4],[14,12],[4,12]]}]}");
        // b：遮罩 PNG（白底缺陷）
        var mask = RgbImageBuffer.CreateSolid(32, 24, 0, 0, 0);
        mask.FillRect(6, 6, 8, 8, 255, 255, 255);
        File.WriteAllBytes(Path.Combine(root, "label", "b.png"), VzAiStudio.Core.VlmDetection.VlmPngEncoder.EncodeRgb(mask));
        // c：專有二進位 .aqlabel
        File.WriteAllBytes(Path.Combine(root, "label", "c.aqlabel"), [0x41, 0x51, 0x00, 0x01, 0xFF, 0x00, 0x10, 0x00]);
        // d：沒有標注

        var result = new AqlabelImportService(tmp.Session).Import(project, new AqlabelImportOptions { RootDirectory = root, ApplyViewConverter = true }, factoryMode: false);
        Assert.Equal(seg.Id, result.TargetNodeId);
        Assert.Equal(4, result.ImagesImported);
        Assert.True(result.LabelsWritten == 2, result.Summary + "\n" + string.Join("\n", result.Items.Select(i => i.SourceFile + "|" + i.LabelFile + "|" + i.Status + "|" + i.Reason)));
        Assert.Equal(1, result.ImagesWithoutLabel);
        var skipped = result.Items.Where(i => i.Status == "略過").ToList();
        Assert.Contains(skipped, s => s.Reason.Contains("專有格式"));
        Assert.Contains("略過", result.Summary);

        var doc = tmp.Session.Segmentations.LoadOrCreate(project, seg.Id);
        var imgA = project.Catalog.Images.Single(i => i.FileName == "a.png");
        var imgB = project.Catalog.Images.Single(i => i.FileName == "b.png");
        var imgC = project.Catalog.Images.Single(i => i.FileName == "c.bmp");

        // 視圖轉換器已套用，且匯入影像有預設視圖。
        var vcDoc = tmp.Session.ViewConverters.PeekOrDefault(project.RootPath, vc.Id);
        Assert.True(vcDoc.Applied);
        var snapA = vcDoc.LastApplied.Single(s => s.ImageId == imgA.Id);
        Assert.Single(snapA.Views);
        string viewId = snapA.Views[0].ViewId;

        var canvasA = tmp.Session.Segmentations.LoadCanvas(project.RootPath, seg.Id, imgA.Id, viewId, 32, 24);
        Assert.True(canvasA.HasAnyDefect());
        Assert.NotEqual(0, canvasA.Defect[canvasA.Index(8, 8)]);
        Assert.Equal(0, canvasA.Defect[canvasA.Index(20, 20)]);
        Assert.Contains(doc.Palette.Classes, c => c.Name == "刮痕");

        var canvasB = tmp.Session.Segmentations.LoadCanvas(project.RootPath, seg.Id, imgB.Id, vcDoc.LastApplied.Single(s => s.ImageId == imgB.Id).Views[0].ViewId, 32, 24);
        Assert.NotEqual(0, canvasB.Defect[canvasB.Index(8, 8)]);
        Assert.Equal(0, canvasB.Defect[canvasB.Index(1, 1)]);

        var canvasC = tmp.Session.Segmentations.LoadMergedCanvas(project.RootPath, doc, imgC.Id, 32, 24);
        Assert.False(canvasC.Canvas.HasAnyDefect());
    }

    [Fact]
    public void Aqlabel_Import_Detection_XmlAndText_AndCroppedViewMapping()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("aqlabel 檢測");
        var h = new OpenProjectStateHolder { Session = tmp.Session, Project = project };
        var det = AddNode(h, "detection", project.Flow.Nodes[0].Id);
        Assert.Equal(det.Id, AqlabelImportService.FindDefaultTarget(project.Flow)!.Id);

        var root = MakeAqlabelRoot(Path.Combine(tmp.Root, "aqdet"));
        WritePng(Path.Combine(root, "source", "x.png"), 40, 30, 100, 100, 100);
        WritePng(Path.Combine(root, "source", "y.jpg").Replace(".jpg", ".png"), 40, 30, 120, 100, 100);
        File.Move(Path.Combine(root, "source", "y.png"), Path.Combine(root, "source", "y.jpg"));
        File.WriteAllText(Path.Combine(root, "label", "x.xml"),
            "<annotation><filename>x.png</filename><size><width>40</width><height>30</height></size><object><name>缺角</name><bndbox><xmin>5</xmin><ymin>6</ymin><xmax>15</xmax><ymax>16</ymax></bndbox></object></annotation>");
        File.WriteAllText(Path.Combine(root, "label", "y.txt"), "污點 2 3 6 7");

        // 直接選 source 資料夾也能找到同層 label。
        var result = new AqlabelImportService(tmp.Session).Import(project, new AqlabelImportOptions
        {
            RootDirectory = Path.Combine(root, "source"),
            ApplyViewConverter = false
        }, factoryMode: false);
        Assert.Equal(2, result.ImagesImported);
        Assert.True(result.LabelsWritten == 2, result.Summary + "\n" + string.Join("\n", result.Items.Select(i => i.SourceFile + "|" + i.LabelFile + "|" + i.Status + "|" + i.Reason)));
        var imgX = project.Catalog.Images.Single(i => i.FileName == "x.png");
        var boxes = tmp.Session.Detections.LoadBoxes(project.RootPath, det.Id, imgX.Id, "full");
        Assert.Single(boxes);
        Assert.True(Math.Abs(boxes[0].X - 5) < 0.001, result.Summary + "\n" + string.Join("\n", result.Items.Select(i => i.SourceFile + "|" + i.LabelFile + "|" + i.Status + "|" + i.Reason)) + "\n" + string.Join(";", boxes.Select(b => b.X + "," + b.Y + "," + b.Width + "," + b.Height + "," + b.ClassId)));
        Assert.Equal(10, boxes[0].Width, 3);
        var doc = tmp.Session.Detections.LoadOrCreate(project, det.Id);
        Assert.Contains(doc.Palette.Classes, c => c.Name == "缺角");
        var imgY = project.Catalog.Images.Single(i => i.FileName == "y.jpg");
        Assert.Single(tmp.Session.Detections.LoadBoxes(project.RootPath, det.Id, imgY.Id, "full"));
    }

    [Fact]
    public void Aqlabel_Import_FactoryMode_IsRejected_AndMissingFoldersReported()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("aqlabel 工廠");
        var h = new OpenProjectStateHolder { Session = tmp.Session, Project = project };
        AddNode(h, "segment", project.Flow.Nodes[0].Id);
        var root = MakeAqlabelRoot(Path.Combine(tmp.Root, "aqf"));
        Assert.Throws<VzAiStudio.Core.Exceptions.StudioException>(() =>
            new AqlabelImportService(tmp.Session).Import(project, new AqlabelImportOptions { RootDirectory = root }, factoryMode: true));
        var empty = Path.Combine(tmp.Root, "empty");
        Directory.CreateDirectory(empty);
        var ex = Assert.Throws<VzAiStudio.Core.Exceptions.StudioException>(() =>
            new AqlabelImportService(tmp.Session).Import(project, new AqlabelImportOptions { RootDirectory = empty }, factoryMode: false));
        Assert.Contains("source", ex.Message);
    }
}
