using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.ExternalLabeling;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>外部標註工具（X-AnyLabeling／ISAT）檔案交換的來回測試。</summary>
public sealed class ExternalLabelingRoundTripTests
{
    [Fact]
    public void Labelme_AllShapeTypesAndFields_ArePreserved()
    {
        var original = new LabelmeDocument
        {
            Version = "3.0.0",
            ImagePath = "零件.png",
            ImageWidth = 64,
            ImageHeight = 48,
            Description = "影像說明",
            Checked = true
        };
        original.Flags["ok"] = true;
        original.Shapes.Add(MakeShape("刮痕", "polygon", [(2, 2), (10, 2), (10, 8), (2, 8)], 1, true));
        original.Shapes.Add(MakeShape("刮痕", "rectangle", [(12, 4), (20, 14)], 2, false));
        original.Shapes.Add(MakeShape("刮痕", "rectangle", [(22, 4), (30, 4), (30, 12), (22, 12)], 3, false));
        original.Shapes.Add(new LabelmeShapeRecord
        {
            Label = "旋轉",
            ShapeType = "rotation",
            Points = [(32, 6), (40, 6), (40, 16), (32, 16)],
            GroupId = 4,
            Direction = 0.35,
            Description = "旋轉框",
            Difficult = true
        });
        original.Shapes.Add(MakeShape("點", "point", [(8, 20)], 5, false));
        original.Shapes.Add(MakeShape("折線", "linestrip", [(4, 24), (12, 28), (18, 24)], 6, false));
        original.Shapes.Add(MakeShape("圓", "circle", [(40, 30), (46, 30)], 7, false));
        original.Shapes[0].Attributes["嚴重度"] = JsonSerializer.SerializeToElement("高");
        original.Shapes[0].Score = 0.91;

        var json = LabelmeJsonCodec.Write(original);
        var restored = LabelmeJsonCodec.Read(json);
        Assert.Equal(original.ImagePath, restored.ImagePath);
        Assert.Equal(original.ImageWidth, restored.ImageWidth);
        Assert.Equal(original.ImageHeight, restored.ImageHeight);
        Assert.Equal(original.Description, restored.Description);
        Assert.Equal(original.Checked, restored.Checked);
        Assert.True(restored.Flags["ok"]);
        Assert.Equal(original.Shapes.Count, restored.Shapes.Count);
        for (int i = 0; i < original.Shapes.Count; i++)
        {
            Assert.Equal(original.Shapes[i].Label, restored.Shapes[i].Label);
            Assert.Equal(original.Shapes[i].ShapeType, restored.Shapes[i].ShapeType);
            Assert.Equal(original.Shapes[i].GroupId, restored.Shapes[i].GroupId);
            Assert.Equal(original.Shapes[i].Difficult, restored.Shapes[i].Difficult);
            Assert.Equal(original.Shapes[i].Points.Count, restored.Shapes[i].Points.Count);
        }

        Assert.Equal("高", restored.Shapes[0].Attributes["嚴重度"].GetString());
        Assert.Equal(0.91, restored.Shapes[0].Score);
        Assert.Equal(0.35, restored.Shapes[3].Direction);
        Assert.Contains("difficult", json);
        Assert.Contains("attributes", json);
        Assert.Contains("linestrip", json);
        Assert.Contains("circle", json);
        Assert.Contains("rotation", json);
    }

    [Fact]
    public void Isat_OfficialFields_RoundTrip()
    {
        var isat = new IsatDocument
        {
            Info = new IsatInfo
            {
                Description = "ISAT",
                Folder = @"D:\資料\images",
                Name = "樣品.bmp",
                Width = 40,
                Height = 30,
                Depth = 1,
                Note = "灰階"
            }
        };
        isat.Objects.Add(new IsatObjectRecord
        {
            Category = "缺陷",
            Group = 2,
            Segmentation = [(1, 1), (8, 1), (8, 6), (1, 6)],
            Area = 35,
            Layer = 2,
            Bbox = [1, 1, 8, 6],
            IsCrowd = false,
            Note = "note",
            ShapeType = "polygon"
        });

        var restored = IsatJsonCodec.Read(IsatJsonCodec.Write(isat));
        Assert.Equal("ISAT", restored.Info.Description);
        Assert.Equal("樣品.bmp", restored.Info.Name);
        Assert.Equal(1, restored.Info.Depth);
        Assert.Equal("缺陷", restored.Objects[0].Category);
        Assert.Equal(2, restored.Objects[0].Group);
        Assert.Equal(4, restored.Objects[0].Segmentation.Count);
        Assert.Equal("note", restored.Objects[0].Note);
        Assert.Equal("polygon", restored.Objects[0].ShapeType);
    }

    [Fact]
    public void Segmentation_Mask_Json_Mask_IoU_AtLeast_099_IncludingHole()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("孔洞分割");
        tmp.Session.ImportImages([WritePng(Path.Combine(tmp.Root, "_sources", "hole.png"), 32, 24, 30, 30, 30)]);
        var image = project.Catalog.Images.Single();
        var node = AddNode(tmp, project, "segment");
        var doc = tmp.Session.Segmentations.LoadOrCreate(project, node.Id);
        var canvas = new MaskCanvas(32, 24);
        for (int y = 4; y < 20; y++)
            for (int x = 4; x < 28; x++)
                canvas.Defect[canvas.Index(x, y)] = 1;
        for (int y = 9; y < 15; y++)
            for (int x = 12; x < 20; x++)
                canvas.Defect[canvas.Index(x, y)] = 0;
        tmp.Session.Segmentations.SaveCanvas(project.RootPath, doc, image.Id, "full", canvas);

        var shapes = LabelmeExportService.MaskToPolygons(canvas, doc.Palette);
        Assert.Contains(shapes, s => s.IsHole);
        var json = LabelmeExportService.BuildJson(image.FileName, 32, 24, shapes);
        var imported = ThirdPartyAnnotationImportService.ImportLabelme(WriteTemp(tmp, "hole.json", json));
        var restored = ThirdPartyAnnotationImportService.PolygonsToMask(imported, doc.Palette);
        double iou = ShapeRasterizer.MaskIoU(canvas, restored);
        Assert.True(iou >= 0.99, $"IoU={iou}\n{json}");
        Assert.Equal(0, restored.Defect[restored.Index(15, 12)]);
        Assert.Equal(1, restored.Defect[restored.Index(6, 6)]);
    }

    [Fact]
    public void Detection_BoxesAndClasses_AreExactAfterRoundTrip()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("檢測來回");
        tmp.Session.ImportImages([WritePng(Path.Combine(tmp.Root, "_sources", "det.png"), 64, 48, 10, 10, 10)]);
        var image = project.Catalog.Images.Single();
        var node = AddNode(tmp, project, "detection");
        var doc = tmp.Session.Detections.LoadOrCreate(project, node.Id);
        doc.Palette.Classes[0].Name = "刮痕";
        tmp.Session.Detections.SaveDocument(project.RootPath, doc);
        tmp.Session.Detections.SaveView(project.RootPath, doc, image.Id, "full", 64, 48,
        [
            new DetectionBox { ClassId = 1, X = 3, Y = 4, Width = 10, Height = 8 },
            new DetectionBox { ClassId = 1, X = 30.5, Y = 20, Width = 12, Height = 9 }
        ], new byte[64 * 48]);

        var dest = Path.Combine(tmp.Root, "交換-檢測");
        var exported = ExternalLabelingExchangeService.Export(tmp.Session, project, node, new ExternalLabelingExportOptions
        {
            Tool = ExternalLabelingTool.XAnyLabeling,
            OutputDirectory = dest
        });
        Assert.Equal(1, exported.JsonCount);
        Assert.True(File.Exists(Path.Combine(dest, "classes.txt")));
        Assert.Contains("刮痕", File.ReadAllText(Path.Combine(dest, "classes.txt")));

        tmp.Session.Detections.SaveView(project.RootPath, doc, image.Id, "full", 64, 48, [], new byte[64 * 48]);
        var preview = ExternalLabelingExchangeService.PreviewImport(tmp.Session, project, node, dest);
        var applied = ExternalLabelingExchangeService.ApplyImport(tmp.Session, project, node, preview, confirmConflicts: true, factoryMode: false);
        Assert.True(applied.Applied);
        Assert.True(Directory.Exists(applied.BackupDirectory));

        var boxes = tmp.Session.Detections.LoadBoxes(project.RootPath, node.Id, image.Id, "full").OrderBy(b => b.X).ToList();
        Assert.Equal(2, boxes.Count);
        Assert.Equal(1, boxes[0].ClassId);
        Assert.Equal(3, boxes[0].X, 3);
        Assert.Equal(4, boxes[0].Y, 3);
        Assert.Equal(10, boxes[0].Width, 3);
        Assert.Equal(8, boxes[0].Height, 3);
        Assert.Equal(30.5, boxes[1].X, 3);
        Assert.Equal(12, boxes[1].Width, 3);
        Assert.Equal(9, boxes[1].Height, 3);
        Assert.Equal("刮痕", tmp.Session.Detections.LoadOrCreate(project, node.Id).Palette.Classes.First(c => c.Id == 1).Name);
    }

    [Fact]
    public void Exchange_ChinesePath_GrayBmpStride_And_Isat_RoundTrip()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder("中文工作區");
        var project = tmp.Session.CreateProject("中文工程");
        string bmp = Path.Combine(tmp.Root, "_sources", "灰階樣品.bmp");
        Directory.CreateDirectory(Path.GetDirectoryName(bmp)!);
        // 寬度 13 不是 4 的倍數，用來確認複製時不重編 BMP stride。
        var gray = GrayBmpCodec.CreatePattern(13, 10, 3);
        GrayBmpCodec.Write(bmp, 13, 10, gray);
        tmp.Session.ImportImages([bmp]);
        var image = project.Catalog.Images.Single();
        Assert.Equal(13, image.Width);
        Assert.Equal(10, image.Height);
        var node = AddNode(tmp, project, "segment");
        var doc = tmp.Session.Segmentations.LoadOrCreate(project, node.Id);
        var canvas = new MaskCanvas(13, 10);
        for (int y = 2; y < 8; y++)
            for (int x = 2; x < 10; x++)
                canvas.Defect[canvas.Index(x, y)] = 1;
        tmp.Session.Segmentations.SaveCanvas(project.RootPath, doc, image.Id, "full", canvas);

        var dest = Path.Combine(tmp.Root, "中文交換 ISAT");
        var exported = ExternalLabelingExchangeService.Export(tmp.Session, project, node, new ExternalLabelingExportOptions
        {
            Tool = ExternalLabelingTool.Isat,
            OutputDirectory = dest
        });
        Assert.Equal(1, exported.ImageCount);
        var copied = Path.Combine(dest, "images", "灰階樣品.bmp");
        Assert.True(File.Exists(copied));
        Assert.Equal(File.ReadAllBytes(bmp), File.ReadAllBytes(copied));
        var decoded = GrayBmpCodec.Read(copied);
        Assert.Equal(13, decoded.Width);
        Assert.Equal(gray, decoded.Pixels);

        var jsonPath = Path.Combine(dest, "labels", "灰階樣品.json");
        Assert.True(IsatJsonCodec.LooksLikeIsat(File.ReadAllText(jsonPath)));

        tmp.Session.Segmentations.SaveCanvas(project.RootPath, doc, image.Id, "full", new MaskCanvas(13, 10));
        var preview = ExternalLabelingExchangeService.PreviewImport(tmp.Session, project, node, dest);
        Assert.Equal(1, preview.Added);
        var applied = ExternalLabelingExchangeService.ApplyImport(tmp.Session, project, node, preview, true, false);
        Assert.True(applied.Applied);
        var restored = tmp.Session.Segmentations.LoadCanvas(project.RootPath, node.Id, image.Id, "full", 13, 10);
        double iou = ShapeRasterizer.MaskIoU(canvas, restored);
        Assert.True(iou >= 0.99, $"IoU={iou}");
    }

    [Fact]
    public void Import_Conflict_RequiresConfirmation_AndDoesNotWrite()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("衝突");
        tmp.Session.ImportImages([WritePng(Path.Combine(tmp.Root, "_sources", "c.png"), 16, 12, 8, 8, 8)]);
        var image = project.Catalog.Images.Single();
        var node = AddNode(tmp, project, "segment");
        var doc = tmp.Session.Segmentations.LoadOrCreate(project, node.Id);
        var canvas = new MaskCanvas(16, 12);
        canvas.Defect[canvas.Index(2, 2)] = 1;
        tmp.Session.Segmentations.SaveCanvas(project.RootPath, doc, image.Id, "full", canvas);

        var dest = Path.Combine(tmp.Root, "conflict");
        ExternalLabelingExchangeService.Export(tmp.Session, project, node, new ExternalLabelingExportOptions
        {
            OutputDirectory = dest,
            Tool = ExternalLabelingTool.XAnyLabeling
        });

        var changed = new MaskCanvas(16, 12);
        for (int y = 1; y < 6; y++)
            for (int x = 1; x < 6; x++)
                changed.Defect[changed.Index(x, y)] = 1;
        tmp.Session.Segmentations.SaveCanvas(project.RootPath, doc, image.Id, "full", changed);

        var preview = ExternalLabelingExchangeService.PreviewImport(tmp.Session, project, node, dest);
        Assert.True(preview.HasConflict);
        var denied = ExternalLabelingExchangeService.ApplyImport(tmp.Session, project, node, preview, confirmConflicts: false, factoryMode: false);
        Assert.False(denied.Applied);
        var still = tmp.Session.Segmentations.LoadCanvas(project.RootPath, node.Id, image.Id, "full", 16, 12);
        Assert.Equal(1, still.Defect[still.Index(3, 3)]);
        Assert.Equal(1, still.Defect[still.Index(5, 5)]);
        Assert.Equal(0, still.Defect[still.Index(10, 10)]);
    }

    [Fact]
    public void WindowsStyleImagePath_IsMatchedByFileName()
    {
        Assert.Equal("樣品.png", ExternalLabelingPaths.FileNameOf(@"D:\資料\樣品.png"));
        Assert.Equal("樣品.png", ExternalLabelingPaths.FileNameOf("folder/樣品.png"));
        Assert.Equal("樣品", ExternalLabelingPaths.StemOf(@"..\images\樣品.png"));
    }

    private static LabelmeShapeRecord MakeShape(string label, string type, (double X, double Y)[] points, int group, bool difficult) => new()
    {
        Label = label,
        ShapeType = type,
        Points = [.. points],
        GroupId = group,
        Difficult = difficult,
        Description = type
    };

    private static string WritePng(string path, int w, int h, byte r, byte g, byte b)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var img = VzAiStudio.Core.Segmentation.RgbImageBuffer.CreateSolid(w, h, r, g, b);
        File.WriteAllBytes(path, VzAiStudio.Core.VlmDetection.VlmPngEncoder.EncodeRgb(img));
        return path;
    }

    private static string WriteTemp(TempWorkspace tmp, string name, string text)
    {
        var path = Path.Combine(tmp.Root, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static FlowNodeRecord AddNode(TempWorkspace tmp, VzAiStudio.Core.Models.OpenProjectState project, string typeId)
    {
        var flow = new FlowEditorState(project.Flow);
        var result = flow.AddNode(typeId, project.Flow.Nodes[0].Id);
        Assert.True(result.Success, result.Message);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        return project.Flow.Nodes.Last(n => n.TypeId == typeId);
    }
}
