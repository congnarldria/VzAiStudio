using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Services.Export;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// DETR 多格式標註匯出與一鍵訓練包匯出單元測試（純邏輯＋專案端到端，可在 Linux net10.0 直接執行）。
/// </summary>
public sealed class DetrExportTests
{
    [Fact]
    public void MaskContourTracer_Tiny1x1AndThinScratch_ExactIoU1()
    {
        const int w = 16, h = 16;
        var mask = new byte[w * h];
        // 1x1 極小缺陷點（類別 1）
        mask[2 * w + 3] = 1;
        // 1px 細線刮傷（類別 2）
        for (int x = 6; x <= 12; x++)
            mask[5 * w + x] = 2;
        // 對角 1px 細微缺陷（類別 1）
        mask[10 * w + 10] = 1;
        mask[11 * w + 11] = 1;
        mask[12 * w + 12] = 1;

        var comps = MaskContourTracer.TraceLabelMask(mask, w, h);
        Assert.Equal(3, comps.Count);

        foreach (var comp in comps)
        {
            Assert.False(comp.UseRleFallback);
            Assert.NotEmpty(comp.OuterPolygons);
            Assert.All(comp.OuterPolygons, p => Assert.True(p.Length >= 8));
            Assert.Equal(1.0, comp.VerifiedIoU, 6);

            // 獨立以整張圖尺度反柵格化驗證精確像素重建
            var expected = new bool[w * h];
            for (int y = (int)comp.BboxY; y < (int)(comp.BboxY + comp.BboxHeight); y++)
                for (int x = (int)comp.BboxX; x < (int)(comp.BboxX + comp.BboxWidth); x++)
                    if (mask[y * w + x] == comp.ClassId)
                        expected[y * w + x] = true;

            var rasterized = MaskContourTracer.RasterizePolygonsUnion(comp.OuterPolygons, w, h);
            double fullIoU = MaskContourTracer.ComputeBinaryIoU(expected, rasterized);
            Assert.Equal(1.0, fullIoU, 6);
        }
    }

    [Fact]
    public void MaskContourTracer_RingWithHole_FallsBackToExactRle()
    {
        const int w = 12, h = 12;
        var mask = new byte[w * h];
        // 6x6 方框內挖 2x2 孔洞
        for (int y = 2; y <= 7; y++)
            for (int x = 2; x <= 7; x++)
                mask[y * w + x] = 1;
        for (int y = 4; y <= 5; y++)
            for (int x = 4; x <= 5; x++)
                mask[y * w + x] = 0;

        var comps = MaskContourTracer.TraceLabelMask(mask, w, h);
        var comp = Assert.Single(comps);
        Assert.True(comp.UseRleFallback);
        Assert.NotNull(comp.Rle);
        Assert.NotEmpty(comp.HolePolygons);
        Assert.Equal(32, comp.PixelArea);

        // 解碼 COCO 未壓縮 RLE 驗證 100% 像素一致
        var decoded = MaskContourTracer.DecodeUncompressedRle(comp.Rle!);
        var expected = mask.Select(v => v == 1).ToArray();
        Assert.Equal(1.0, MaskContourTracer.ComputeBinaryIoU(expected, decoded), 6);
    }

    [Fact]
    public void DatasetSplitter_IsDeterministicAcrossInputOrders()
    {
        var items = Enumerable.Range(1, 20).Select(i => $"img_{i:D2}").ToList();
        var reversed = items.AsEnumerable().Reverse().ToList();

        var splitA = DatasetSplitter.Split(items, x => x, trainRatio: 0.75, testRatio: 0.1, seed: 2026);
        var splitB = DatasetSplitter.Split(reversed, x => x, trainRatio: 0.75, testRatio: 0.1, seed: 2026);
        var splitC = DatasetSplitter.Split(items, x => x, trainRatio: 0.75, testRatio: 0.1, seed: 999);

        Assert.Equal(splitA.Train, splitB.Train);
        Assert.Equal(splitA.Val, splitB.Val);
        Assert.Equal(splitA.Test, splitB.Test);
        Assert.Equal(20, splitA.Train.Count + splitA.Val.Count + splitA.Test.Count);
        Assert.Equal(15, splitA.Train.Count);
        Assert.Equal(2, splitA.Test.Count);
        Assert.Equal(3, splitA.Val.Count);

        // 不同種子應產生不同切分
        Assert.NotEqual(splitA.Train, splitC.Train);
    }

    [Fact]
    public void MultiFormatAndTrainingPackageExport_EndToEnd()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("DETR匯出測試");

        const int w = 32, h = 24;
        var pngPaths = new List<string>();
        for (int i = 0; i < 6; i++)
        {
            string p = Path.Combine(tmp.Root, "_src", $"screw_{i:D2}.png");
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            var gray = new byte[w * h];
            Array.Fill(gray, (byte)(40 + i * 10));
            GrayPngCodec.Write(p, w, h, gray);
            pngPaths.Add(p);
        }

        tmp.Session.ImportImages(pngPaths);
        foreach (var img in project.Catalog.Images)
        {
            img.Width = w;
            img.Height = h;
        }
        tmp.Session.SaveActiveProjectCatalog();

        var flow = new FlowEditorState(project.Flow);
        var inputId = flow.Document.Nodes[0].Id;
        Assert.True(flow.AddNode("segment", inputId).Success);
        Assert.True(flow.AddNode("detection", inputId).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();

        var segId = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        var detId = project.Flow.Nodes.First(n => n.TypeId == "detection").Id;

        var segDoc = tmp.Session.Segmentations.LoadOrCreate(project, segId);
        var detDoc = tmp.Session.Detections.LoadOrCreate(project, detId);

        for (int i = 0; i < project.Catalog.Images.Count; i++)
        {
            var img = project.Catalog.Images[i];
            var canvas = new MaskCanvas(w, h);
            // 小缺陷 2x2
            canvas.Defect[3 * w + 4] = 1;
            canvas.Defect[3 * w + 5] = 1;
            canvas.Defect[4 * w + 4] = 1;
            canvas.Defect[4 * w + 5] = 1;
            if (i == 0)
            {
                // 第 1 張另外加上帶孔環狀缺陷以驗證 RLE 保底
                for (int y = 10; y <= 15; y++)
                    for (int x = 10; x <= 15; x++)
                        canvas.Defect[y * w + x] = 1;
                canvas.Defect[12 * w + 12] = 0;
                canvas.Defect[12 * w + 13] = 0;
                canvas.Defect[13 * w + 12] = 0;
                canvas.Defect[13 * w + 13] = 0;
            }
            tmp.Session.Segmentations.SaveCanvas(project.RootPath, segDoc, img.Id, ViewClipBuilder.FullViewId, canvas);

            tmp.Session.Detections.SaveView(
                project.RootPath,
                detDoc,
                img.Id,
                ViewClipBuilder.FullViewId,
                w,
                h,
                [new DetectionBox { ClassId = 1, X = 4, Y = 5, Width = 8, Height = 6 }],
                new byte[w * h]);
        }

        // 1. 多格式匯出：COCO 檢測（沿用 ExportCoco）
        string cocoDetDir = Path.Combine(tmp.Root, "out_coco_det");
        var resCocoDet = MultiFormatAnnotationExportService.Export(tmp.Session, project, detId, AnnotationExportFormat.CocoDetection, cocoDetDir);
        Assert.Equal(6, resCocoDet.AnnotationCount);
        Assert.True(File.Exists(Path.Combine(cocoDetDir, "instances.json")));

        // 2. 多格式匯出：COCO 分割（多邊形＋孔洞 RLE 保底）
        string cocoSegDir = Path.Combine(tmp.Root, "out_coco_seg");
        var resCocoSeg = MultiFormatAnnotationExportService.Export(tmp.Session, project, segId, AnnotationExportFormat.CocoSegmentation, cocoSegDir);
        Assert.Equal(7, resCocoSeg.AnnotationCount);
        Assert.Equal(6, resCocoSeg.PolygonAnnotationCount);
        Assert.Equal(1, resCocoSeg.RleFallbackCount);
        Assert.Equal(1.0, resCocoSeg.MinVerifiedIoU, 6);
        Assert.True(File.Exists(Path.Combine(cocoSegDir, "instances_segmentation.json")));

        // 3. 多格式匯出：YOLO 檢測 / YOLO 分割 / Mask PNG
        string yoloDetDir = Path.Combine(tmp.Root, "out_yolo_det");
        var resYoloDet = MultiFormatAnnotationExportService.Export(tmp.Session, project, detId, AnnotationExportFormat.YoloDetection, yoloDetDir);
        Assert.Equal(6, resYoloDet.AnnotationCount);
        Assert.True(File.Exists(Path.Combine(yoloDetDir, "classes.txt")));

        string yoloSegDir = Path.Combine(tmp.Root, "out_yolo_seg");
        var resYoloSeg = MultiFormatAnnotationExportService.Export(tmp.Session, project, segId, AnnotationExportFormat.YoloSegmentation, yoloSegDir);
        Assert.Equal(7, resYoloSeg.AnnotationCount);
        Assert.True(File.Exists(Path.Combine(yoloSegDir, "screw_00.txt")));

        string maskDir = Path.Combine(tmp.Root, "out_mask");
        var resMask = MultiFormatAnnotationExportService.Export(tmp.Session, project, segId, AnnotationExportFormat.MaskPng, maskDir);
        Assert.Equal(6, resMask.FileCount);

        // 4. 一鍵訓練包：RF-DETR（分割模組）
        string rfDir = Path.Combine(tmp.Root, "pkg_rfdetr");
        var rfRes = DetrTrainingPackageExportService.Export(tmp.Session, project, segId, rfDir, new DetrTrainingPackageOptions
        {
            Target = DetrTrainingTarget.RfDetr,
            TrainRatio = 0.7,
            TestRatio = 0.0,
            Seed = 42
        });
        Assert.Equal(4, rfRes.TrainImageCount);
        Assert.Equal(2, rfRes.ValImageCount);
        Assert.Equal(2, rfRes.TestImageCount); // 鏡像 valid
        Assert.True(File.Exists(Path.Combine(rfDir, "train", "_annotations.coco.json")));
        Assert.True(File.Exists(Path.Combine(rfDir, "valid", "_annotations.coco.json")));
        Assert.True(File.Exists(Path.Combine(rfDir, "test", "_annotations.coco.json")));
        using (var rfJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(rfDir, "train", "_annotations.coco.json"))))
        {
            var cats = rfJson.RootElement.GetProperty("categories");
            Assert.Equal(1, cats[0].GetProperty("id").GetInt32()); // RF-DETR 1 起算
        }

        // 5. 一鍵訓練包：D-FINE / DEIM / RT-DETR（檢測模組）
        string dfDir = Path.Combine(tmp.Root, "pkg_dfine");
        var dfRes = DetrTrainingPackageExportService.Export(tmp.Session, project, detId, dfDir, new DetrTrainingPackageOptions
        {
            Target = DetrTrainingTarget.DFineDeimRtDetr,
            TrainRatio = 0.8,
            Seed = 42
        });
        Assert.Equal(5, dfRes.TrainImageCount);
        Assert.Equal(1, dfRes.ValImageCount);
        Assert.NotNull(dfRes.GeneratedConfigPath);
        Assert.True(File.Exists(dfRes.GeneratedConfigPath!));
        Assert.True(File.Exists(Path.Combine(dfDir, "annotations", "instances_train.json")));
        Assert.True(File.Exists(Path.Combine(dfDir, "annotations", "instances_val.json")));

        string yaml = File.ReadAllText(dfRes.GeneratedConfigPath!);
        Assert.Contains("remap_mscoco_category: False", yaml);
        Assert.Contains($"num_classes: {dfRes.NumClasses}", yaml);
        Assert.Contains("/images/train", yaml);
        Assert.Contains("/annotations/instances_train.json", yaml);

        using (var dfJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(dfDir, "annotations", "instances_train.json"))))
        {
            var cats = dfJson.RootElement.GetProperty("categories");
            Assert.Equal(0, cats[0].GetProperty("id").GetInt32()); // D-FINE/DEIM/RT-DETR 0 起算
            var anns = dfJson.RootElement.GetProperty("annotations");
            Assert.Equal(0, anns[0].GetProperty("category_id").GetInt32());
        }
    }
}
