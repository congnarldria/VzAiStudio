using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Core.VlmDetection;
using VzAiStudio.Sdk;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 驗證五個非分割模組（檢測、分類、定位、字元識別、VLM 檢測）全面串接上游「視圖轉換」已套用視圖：
/// 1. 視圖影像裁切與座標映回（含旋轉角）。
/// 2. 上游視圖解析、多視圖清單與預設選中第一個已套用視圖，以及未套用／無視圖轉換時向後相容回退為 full。
/// 3. 五個模組依 viewId 分開存讀標注與不學習區，不同視圖互不覆蓋、重開完整還原。
/// 4. 訓練樣本建構器（ModuleViewSampleBuilder）與 SDK 管線在 CPU-only 模式下真實裁切並對應正確 viewId 標注。
/// </summary>
public sealed class FiveModulesViewConverterLinkTests
{
    private sealed record PairedEnv(
        TempWorkspace Temp,
        OpenProjectState Project,
        Dictionary<string, string> Nodes,
        Dictionary<string, string> ViewConverters,
        string ImageId,
        ViewItem View1,
        ViewItem View2);

    private static readonly string[] ModuleTypes = ["detection", "classify", "location", "ocr", "vlm-detection"];

    /// <summary>建立 100×80 雙色測試原圖：左半紅 (220,30,30)、右半藍 (30,60,230)。</summary>
    private static RgbImageBuffer CreateTwoRegionImage()
    {
        int w = 100, h = 80;
        var rgb = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int p = (y * w + x) * 3;
                if (x < 50)
                {
                    rgb[p] = 220; rgb[p + 1] = 30; rgb[p + 2] = 30;
                }
                else
                {
                    rgb[p] = 30; rgb[p + 1] = 60; rgb[p + 2] = 230;
                }
            }
        }
        return new RgbImageBuffer(w, h, rgb);
    }

    private static PairedEnv CreateEnv(bool applyViews)
    {
        var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("五模組視圖連動");
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU8AAA==");
        tmp.Session.ImportImages([tmp.WriteDummyImage("screw.png", png)]);
        var image = project.Catalog.Images[0];
        image.Width = 100;
        image.Height = 80;
        tmp.Session.SaveActiveProjectCatalog();

        var flow = new FlowEditorState(project.Flow);
        var input = flow.Document.Nodes[0].Id;
        var nodes = new Dictionary<string, string>();
        var vcs = new Dictionary<string, string>();
        foreach (var type in ModuleTypes)
        {
            Assert.True(flow.AddNode(ToolRegistry.ViewConverterTypeId, input).Success);
            var vc = flow.Document.Nodes.Last(n => n.TypeId == ToolRegistry.ViewConverterTypeId).Id;
            Assert.True(flow.AddNode(type, vc).Success);
            var module = flow.Document.Nodes.Last(n => n.TypeId == type).Id;
            nodes[type] = module;
            vcs[type] = vc;
        }

        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();

        // 兩個不同尺寸、落於左紅區與右藍區的視圖
        var v1 = new ViewItem { ViewId = "view-left", Cx = 24, Cy = 40, Width = 30, Height = 24, AngleDeg = 0 };
        var v2 = new ViewItem { ViewId = "view-right", Cx = 74, Cy = 40, Width = 40, Height = 32, AngleDeg = 0 };

        foreach (var type in ModuleTypes)
        {
            var vcId = vcs[type];
            var doc = tmp.Session.ViewConverters.LoadOrCreate(project, vcId);
            doc.Images[image.Id].Views = [v1.Clone(), v2.Clone()];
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

        return new PairedEnv(tmp, project, nodes, vcs, image.Id, v1, v2);
    }

    [Fact]
    public void ViewImageCropper_CropsSubRegionsAndMapsCoordinatesBack()
    {
        var source = CreateTwoRegionImage();
        var left = new ViewItem { ViewId = "v1", Cx = 24, Cy = 40, Width = 30, Height = 24, AngleDeg = 0 };
        var right = new ViewItem { ViewId = "v2", Cx = 74, Cy = 40, Width = 40, Height = 32, AngleDeg = 0 };

        var c1 = ViewImageCropper.Crop(source, left);
        var c2 = ViewImageCropper.Crop(source, right);

        Assert.Equal(30, c1.Width);
        Assert.Equal(24, c1.Height);
        // 左視圖中心像素為紅色
        int mid1 = ((12 * c1.Width) + 15) * 3;
        Assert.Equal(220, c1.Rgb[mid1]);
        Assert.Equal(30, c1.Rgb[mid1 + 2]);

        Assert.Equal(40, c2.Width);
        Assert.Equal(32, c2.Height);
        // 右視圖中心像素為藍色
        int mid2 = ((16 * c2.Width) + 20) * 3;
        Assert.Equal(30, c2.Rgb[mid2]);
        Assert.Equal(230, c2.Rgb[mid2 + 2]);

        // 座標映回原圖：視圖中心 (15, 12) 應對應原圖 (24, 40)
        var pt = ViewImageCropper.MapPointToOriginal(left, 15, 12);
        Assert.Equal(24, pt.X, 3);
        Assert.Equal(40, pt.Y, 3);

        // 旋轉 90° 視圖的座標映回
        var rot = new ViewItem { ViewId = "vr", Cx = 50, Cy = 40, Width = 20, Height = 10, AngleDeg = 90 };
        var pRot = ViewImageCropper.MapPointToOriginal(rot, 15, 5); // lx=+5, ly=0 => rot90 => (0, +5)
        Assert.Equal(50, pRot.X, 3);
        Assert.Equal(45, pRot.Y, 3);

        // full 模式（view == null）直接回傳原圖
        Assert.Same(source, ViewImageCropper.Crop(source, null));
    }

    [Fact]
    public void AllFiveModules_ResolveUpstreamAppliedViewsAndSelectFirstAsDefault()
    {
        var env = CreateEnv(applyViews: true);
        using var _ = env.Temp;

        foreach (var type in ModuleTypes)
        {
            var (choices, preferred, resolution) = UpstreamViewResolver.BuildViewChoices(
                env.Project.Flow, env.Nodes[type], env.ImageId,
                vcId => env.Temp.Session.ViewConverters.PeekOrDefault(env.Project.RootPath, vcId));

            Assert.True(resolution.HasUpstream);
            Assert.True(resolution.Applied);
            Assert.Equal(2, resolution.AppliedViews.Count);
            // 清單含「整張圖」+ 2 個已套用視圖
            Assert.Equal(3, choices.Count);
            Assert.Equal(ViewClipBuilder.FullViewId, choices[0].ViewId);
            Assert.Equal("view-left", preferred.ViewId);
            Assert.Contains("30×24", preferred.DisplayText);
            Assert.Equal("view-right", choices[2].ViewId);
            Assert.Contains("40×32", choices[2].DisplayText);
        }
    }

    [Fact]
    public void AllFiveModules_WhenNotAppliedOrNoUpstream_FallbackToFullBackwardCompatible()
    {
        // (1) 有上游視圖轉換但尚未按「應用」
        var unapplied = CreateEnv(applyViews: false);
        using (unapplied.Temp)
        {
            foreach (var type in ModuleTypes)
            {
                var (choices, preferred, res) = UpstreamViewResolver.BuildViewChoices(
                    unapplied.Project.Flow, unapplied.Nodes[type], unapplied.ImageId,
                    vcId => unapplied.Temp.Session.ViewConverters.PeekOrDefault(unapplied.Project.RootPath, vcId));
                Assert.True(res.HasUpstream);
                Assert.False(res.Applied);
                Assert.Single(choices);
                Assert.Equal(ViewClipBuilder.FullViewId, preferred.ViewId);
                Assert.True(preferred.IsFallbackFull);
            }
        }

        // (2) 沒有上游視圖轉換（舊專案相容）
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("無視圖舊專案");
        var flow = new FlowEditorState(project.Flow);
        var inputId = flow.Document.Nodes.First(n => n.TypeId == ToolRegistry.InputTypeId).Id;
        foreach (var vc in flow.Document.Nodes.Where(n => n.TypeId == ToolRegistry.ViewConverterTypeId).ToList())
            flow.Document.Edges.RemoveAll(e => e.FromNodeId == vc.Id || e.ToNodeId == vc.Id);
        flow.Document.Nodes.RemoveAll(n => n.TypeId == ToolRegistry.ViewConverterTypeId);
        var detNode = new FlowNodeRecord { Id = "det-direct", TypeId = "detection", DisplayName = "檢測" };
        flow.Document.Nodes.Add(detNode);
        flow.Document.Edges.Add(new FlowEdgeRecord { FromNodeId = inputId, ToNodeId = detNode.Id });
        project.Flow = flow.Document;

        var targets = UpstreamViewResolver.ResolveExecutionTargets(project.Flow, detNode.Id, "img-1", _ => new ViewConverterDocument());
        Assert.Single(targets);
        Assert.Equal(ViewClipBuilder.FullViewId, targets[0].ViewId);
        Assert.Null(targets[0].View);
        Assert.True(targets[0].IsFallbackFull);
    }

    [Fact]
    public void AllFiveModules_SaveAndReloadAnnotationsIndependentlyPerViewId()
    {
        var env = CreateEnv(applyViews: true);
        using var _ = env.Temp;
        var root = env.Project.RootPath;
        var img = env.ImageId;

        // 1. 檢測：view-left 與 view-right 各自不同框與不學習區
        var detNode = env.Nodes["detection"];
        var detDoc = env.Temp.Session.Detections.LoadOrCreate(env.Project, detNode);
        var detIgn1 = new byte[30 * 24]; detIgn1[5] = 1;
        var detIgn2 = new byte[40 * 32]; detIgn2[10] = 1;
        env.Temp.Session.Detections.SaveView(root, detDoc, img, "view-left", 30, 24,
            [new DetectionBox { ClassId = 1, X = 2, Y = 3, Width = 10, Height = 8 }], detIgn1);
        env.Temp.Session.Detections.SaveView(root, detDoc, img, "view-right", 40, 32,
            [new DetectionBox { ClassId = 1, X = 12, Y = 14, Width = 16, Height = 12 }], detIgn2);

        // 2. 分類：view-left 標類別 1、view-right 標類別 2，並各存獨立不學習區
        var clsNode = env.Nodes["classify"];
        var clsDoc = env.Temp.Session.Classifications.LoadOrCreate(env.Project, clsNode);
        ClassificationPaletteService.Add(clsDoc.Palette, "牙傷", "#E05A47");
        env.Temp.Session.Classifications.SaveDocument(root, clsDoc);
        var clsId1 = clsDoc.Palette.Classes[0].Id;
        var clsId2 = clsDoc.Palette.Classes[1].Id;
        env.Temp.Session.Classifications.AssignLabel(root, clsDoc, img, "view-left", clsId1);
        env.Temp.Session.Classifications.AssignLabel(root, clsDoc, img, "view-right", clsId2);
        var clsIgn1 = new byte[30 * 24]; clsIgn1[7] = 1;
        var clsIgn2 = new byte[40 * 32]; clsIgn2[20] = 1;
        env.Temp.Session.Classifications.SaveIgnore(root, clsDoc, img, "view-left", 30, 24, clsIgn1);
        env.Temp.Session.Classifications.SaveIgnore(root, clsDoc, img, "view-right", 40, 32, clsIgn2);

        // 3. 定位：view-left 存旋轉框、view-right 存精確點，各自獨立不學習區
        var locNode = env.Nodes["location"];
        var locDoc = env.Temp.Session.Locations.LoadOrCreate(env.Project, locNode);
        var locIgn1 = new byte[30 * 24]; locIgn1[9] = 1;
        var locIgn2 = new byte[40 * 32]; locIgn2[25] = 1;
        env.Temp.Session.Locations.SaveView(root, locDoc, img, "view-left", 30, 24,
            [new LocationPoint { ClassId = 1, X = 11, Y = 12, Width = 14, Height = 6, AngleDeg = 30 }], locIgn1);
        env.Temp.Session.Locations.SaveView(root, locDoc, img, "view-right", 40, 32,
            [new LocationPoint { ClassId = 1, X = 22, Y = 18, AngleDeg = -15 }], locIgn2);

        // 4. OCR：view-left 存字元 A、view-right 存字元 9，各自獨立不學習區
        var ocrNode = env.Nodes["ocr"];
        var ocrDoc = env.Temp.Session.Ocrs.LoadOrCreate(env.Project, ocrNode);
        var ocrIgn1 = new byte[30 * 24]; ocrIgn1[11] = 1;
        var ocrIgn2 = new byte[40 * 32]; ocrIgn2[31] = 1;
        env.Temp.Session.Ocrs.SaveView(root, ocrDoc, img, "view-left", 30, 24,
            [new OcrCharBox { Text = "A", X = 4, Y = 5, Width = 8, Height = 10 }], ocrIgn1);
        env.Temp.Session.Ocrs.SaveView(root, ocrDoc, img, "view-right", 40, 32,
            [new OcrCharBox { Text = "9", X = 10, Y = 6, Width = 9, Height = 12 }], ocrIgn2);

        // 5. VLM 檢測：view-left 與 view-right 各自獨立框與不學習區
        var vlmNode = env.Nodes["vlm-detection"];
        var vlmDoc = env.Temp.Session.VlmDetections.LoadOrCreate(env.Project, vlmNode);
        var vlmIgn1 = new byte[30 * 24]; vlmIgn1[3] = 1;
        var vlmIgn2 = new byte[40 * 32]; vlmIgn2[15] = 1;
        env.Temp.Session.VlmDetections.SaveView(root, vlmDoc, img, "view-left", 30, 24,
            [new VlmBox { ClassId = 1, ClassName = "生鏽", X = 1, Y = 2, Width = 9, Height = 7 }], vlmIgn1);
        env.Temp.Session.VlmDetections.SaveView(root, vlmDoc, img, "view-right", 40, 32,
            [new VlmBox { ClassId = 1, ClassName = "牙傷", X = 8, Y = 9, Width = 15, Height = 11 }], vlmIgn2);

        // 用全新 StudioSession 重開專案，逐一驗證每個視圖互不覆蓋且完整還原
        var fresh = new StudioSession(env.Temp.SettingsDir);
        var reopened = fresh.OpenProject(root);

        // 檢測驗證
        var detB1 = fresh.Detections.LoadBoxes(root, detNode, img, "view-left");
        var detB2 = fresh.Detections.LoadBoxes(root, detNode, img, "view-right");
        Assert.Single(detB1); Assert.Equal(2, detB1[0].X);
        Assert.Single(detB2); Assert.Equal(12, detB2[0].X);
        Assert.Equal(1, fresh.Detections.LoadIgnore(root, detNode, img, "view-left", 30, 24)[5]);
        Assert.Equal(0, fresh.Detections.LoadIgnore(root, detNode, img, "view-left", 30, 24)[10]);
        Assert.Equal(1, fresh.Detections.LoadIgnore(root, detNode, img, "view-right", 40, 32)[10]);

        // 分類驗證
        var clsReopen = fresh.Classifications.LoadOrCreate(reopened, clsNode);
        Assert.Equal(clsId1, ClassificationService.GetViewClassId(clsReopen, img, "view-left"));
        Assert.Equal(clsId2, ClassificationService.GetViewClassId(clsReopen, img, "view-right"));
        Assert.Equal(1, fresh.Classifications.LoadIgnore(root, clsNode, img, "view-left", 30, 24)[7]);
        Assert.Equal(1, fresh.Classifications.LoadIgnore(root, clsNode, img, "view-right", 40, 32)[20]);

        // 定位驗證
        var locP1 = fresh.Locations.LoadPoints(root, locNode, img, "view-left");
        var locP2 = fresh.Locations.LoadPoints(root, locNode, img, "view-right");
        Assert.Single(locP1); Assert.Equal(14, locP1[0].Width); Assert.Equal(6, locP1[0].Height); Assert.Equal(30, locP1[0].AngleDeg);
        Assert.Single(locP2); Assert.Equal(22, locP2[0].X); Assert.Equal(-15, locP2[0].AngleDeg);
        Assert.Equal(1, fresh.Locations.LoadIgnore(root, locNode, img, "view-left", 30, 24)[9]);
        Assert.Equal(1, fresh.Locations.LoadIgnore(root, locNode, img, "view-right", 40, 32)[25]);

        // OCR 驗證
        var ocrReopen = fresh.Ocrs.LoadOrCreate(reopened, ocrNode);
        Assert.True(ocrReopen.Images[img].Views.ContainsKey("view-left"));
        Assert.True(ocrReopen.Images[img].Views.ContainsKey("view-right"));
        Assert.Equal("A", fresh.Ocrs.LoadBoxes(root, ocrNode, img, "view-left")[0].Text);
        Assert.Equal("9", fresh.Ocrs.LoadBoxes(root, ocrNode, img, "view-right")[0].Text);
        Assert.Equal(1, fresh.Ocrs.LoadIgnore(root, ocrNode, img, "view-left", 30, 24)[11]);
        Assert.Equal(1, fresh.Ocrs.LoadIgnore(root, ocrNode, img, "view-right", 40, 32)[31]);

        // VLM 驗證
        var vlmB1 = fresh.VlmDetections.LoadBoxes(root, vlmNode, img, "view-left");
        var vlmB2 = fresh.VlmDetections.LoadBoxes(root, vlmNode, img, "view-right");
        Assert.Equal("生鏽", vlmB1[0].ClassName);
        Assert.Equal("牙傷", vlmB2[0].ClassName);
        Assert.Equal(1, fresh.VlmDetections.LoadIgnore(root, vlmNode, img, "view-left", 30, 24)[3]);
        Assert.Equal(1, fresh.VlmDetections.LoadIgnore(root, vlmNode, img, "view-right", 40, 32)[15]);
    }

    [Fact]
    public void ModuleViewSampleBuilder_CropsPerAppliedViewAndMatchesViewAnnotations()
    {
        var env = CreateEnv(applyViews: true);
        using var _ = env.Temp;
        var root = env.Project.RootPath;
        var img = env.ImageId;
        var source = CreateTwoRegionImage();

        // 為五個模組在兩個視圖都寫入對應標注
        var detDoc = env.Temp.Session.Detections.LoadOrCreate(env.Project, env.Nodes["detection"]);
        env.Temp.Session.Detections.SaveView(root, detDoc, img, "view-left", 30, 24, [new DetectionBox { ClassId = 1, X = 1, Y = 1, Width = 5, Height = 5 }], new byte[30 * 24]);
        env.Temp.Session.Detections.SaveView(root, detDoc, img, "view-right", 40, 32, [new DetectionBox { ClassId = 1, X = 2, Y = 2, Width = 6, Height = 6 }, new DetectionBox { ClassId = 1, X = 10, Y = 10, Width = 4, Height = 4 }], new byte[40 * 32]);

        var clsDoc = env.Temp.Session.Classifications.LoadOrCreate(env.Project, env.Nodes["classify"]);
        ClassificationPaletteService.Add(clsDoc.Palette, "牙傷", "#E05A47");
        env.Temp.Session.Classifications.SaveDocument(root, clsDoc);
        env.Temp.Session.Classifications.AssignLabel(root, clsDoc, img, "view-left", clsDoc.Palette.Classes[0].Id);
        env.Temp.Session.Classifications.AssignLabel(root, clsDoc, img, "view-right", clsDoc.Palette.Classes[1].Id);

        var locDoc = env.Temp.Session.Locations.LoadOrCreate(env.Project, env.Nodes["location"]);
        env.Temp.Session.Locations.SaveView(root, locDoc, img, "view-left", 30, 24, [new LocationPoint { ClassId = 1, X = 5, Y = 5 }], new byte[30 * 24]);
        env.Temp.Session.Locations.SaveView(root, locDoc, img, "view-right", 40, 32, [new LocationPoint { ClassId = 1, X = 15, Y = 15 }], new byte[40 * 32]);

        var ocrDoc = env.Temp.Session.Ocrs.LoadOrCreate(env.Project, env.Nodes["ocr"]);
        env.Temp.Session.Ocrs.SaveView(root, ocrDoc, img, "view-left", 30, 24, [new OcrCharBox { Text = "L", X = 2, Y = 2, Width = 6, Height = 8 }], new byte[30 * 24]);
        env.Temp.Session.Ocrs.SaveView(root, ocrDoc, img, "view-right", 40, 32, [new OcrCharBox { Text = "R", X = 3, Y = 3, Width = 7, Height = 9 }], new byte[40 * 32]);

        var vlmDoc = env.Temp.Session.VlmDetections.LoadOrCreate(env.Project, env.Nodes["vlm-detection"]);
        env.Temp.Session.VlmDetections.SaveView(root, vlmDoc, img, "view-left", 30, 24, [new VlmBox { ClassId = 1, ClassName = "生鏽", X = 1, Y = 1, Width = 8, Height = 8 }], new byte[30 * 24]);
        env.Temp.Session.VlmDetections.SaveView(root, vlmDoc, img, "view-right", 40, 32, [new VlmBox { ClassId = 1, ClassName = "牙傷", X = 4, Y = 4, Width = 9, Height = 9 }], new byte[40 * 32]);

        // 檢測樣本：應有 2 筆，尺寸分別為 30×24（紅）與 40×32（藍），框數 1 與 2
        var detSamples = ModuleViewSampleBuilder.BuildDetectionSamples(env.Project, env.Nodes["detection"], [img], _ => source, env.Temp.Session.Detections, env.Temp.Session.ViewConverters);
        Assert.Equal(2, detSamples.Count);
        Assert.Equal((30, 24, 1), (detSamples[0].Width, detSamples[0].Height, detSamples[0].Boxes.Count));
        Assert.Equal((40, 32, 2), (detSamples[1].Width, detSamples[1].Height, detSamples[1].Boxes.Count));
        Assert.Equal(220, detSamples[0].Image[0]); // 左視圖紅
        Assert.Equal(230, detSamples[1].Image[2]); // 右視圖藍

        // 分類樣本：應有 2 筆，分別對應類別 1 與類別 2
        var clsSamples = ModuleViewSampleBuilder.BuildClassificationSamples(env.Project, env.Nodes["classify"], clsDoc, [img], _ => source, env.Temp.Session.Classifications, env.Temp.Session.ViewConverters);
        Assert.Equal(2, clsSamples.Count);
        Assert.Equal((30, 24, clsDoc.Palette.Classes[0].Id), (clsSamples[0].Width, clsSamples[0].Height, clsSamples[0].ClassId));
        Assert.Equal((40, 32, clsDoc.Palette.Classes[1].Id), (clsSamples[1].Width, clsSamples[1].Height, clsSamples[1].ClassId));

        // 定位樣本
        var locSamples = ModuleViewSampleBuilder.BuildLocationSamples(env.Project, env.Nodes["location"], false, [img], _ => source, env.Temp.Session.Locations, env.Temp.Session.Assemblies, env.Temp.Session.ViewConverters);
        Assert.Equal(2, locSamples.Count);
        Assert.Equal((30, 24, 5.0), (locSamples[0].Width, locSamples[0].Height, locSamples[0].Points[0].X));
        Assert.Equal((40, 32, 15.0), (locSamples[1].Width, locSamples[1].Height, locSamples[1].Points[0].X));

        // OCR 樣本
        var ocrSamples = ModuleViewSampleBuilder.BuildOcrSamples(env.Project, env.Nodes["ocr"], [img], _ => source, env.Temp.Session.Ocrs, env.Temp.Session.ViewConverters);
        Assert.Equal(2, ocrSamples.Count);
        Assert.Equal((30, 24, "L"), (ocrSamples[0].Width, ocrSamples[0].Height, ocrSamples[0].Boxes[0].Text));
        Assert.Equal((40, 32, "R"), (ocrSamples[1].Width, ocrSamples[1].Height, ocrSamples[1].Boxes[0].Text));

        // VLM 樣本
        var vlmSamples = ModuleViewSampleBuilder.BuildVlmSamples(env.Project, env.Nodes["vlm-detection"], vlmDoc, [img], _ => source, env.Temp.Session.VlmDetections, env.Temp.Session.ViewConverters);
        Assert.Equal(2, vlmSamples.Count);
        Assert.Equal((30, 24, "生鏽"), (vlmSamples[0].Width, vlmSamples[0].Height, vlmSamples[0].Boxes[0].ClassName));
        Assert.Equal((40, 32, "牙傷"), (vlmSamples[1].Width, vlmSamples[1].Height, vlmSamples[1].Boxes[0].ClassName));
    }

    [Fact]
    public void LegacyClassificationDocument_WithoutViewsDictionary_ReadsFullClassIdBackwardCompatible()
    {
        var doc = ClassificationService.CreateEmpty("cls-legacy");
        doc.Images["img-legacy"] = new ClassificationImageRecord
        {
            ImageId = "img-legacy",
            ClassId = 1,
            Status = ClassificationImageStatus.Labeled
            // Views 故意留空，模擬舊專案
        };
        ClassificationService.Normalize(doc);

        Assert.Equal((byte)1, ClassificationService.GetViewClassId(doc, "img-legacy", ViewClipBuilder.FullViewId));
        Assert.Equal(ClassificationImageStatus.Labeled, ClassificationService.GetViewStatus(doc, "img-legacy", ViewClipBuilder.FullViewId));
        Assert.Equal((byte)0, ClassificationService.GetViewClassId(doc, "img-legacy", "other-view"));
    }

    [Fact]
    public void SdkPipeline_CpuOnly_WithAppliedViews_RunsCleanlyWithoutCrashing()
    {
        var env = CreateEnv(applyViews: true);
        using var _ = env.Temp;
        var source = CreateTwoRegionImage();

        using var runner = new VzInferenceRunner(new VzInferenceOptions { DeviceMode = VzDeviceMode.Cpu, CpuThreads = 2 });
        runner.LoadProject(env.Project.RootPath);
        var result = runner.Infer(VzImageInput.FromRawPixels(source.Rgb, source.Width, source.Height, 3));

        Assert.NotNull(result);
        var vcResults = result.Nodes.Where(n => n.ToolType == ToolRegistry.ViewConverterTypeId).ToList();
        Assert.NotEmpty(vcResults);
        Assert.All(vcResults, r => Assert.Equal(VzNodeStatus.Completed, r.Status));
        // 五個尚未訓練的下游模組在 CPU-only 下皆應誠實略過，不崩潰、不產假結果
        foreach (var type in ModuleTypes)
        {
            var nodeRes = result.Nodes.First(n => n.ToolType == type);
            Assert.NotEqual(VzNodeStatus.Failed, nodeRes.Status);
        }
    }
}
