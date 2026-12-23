using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Tooling;
using VzAiStudio.Tests.TestSupport;
using ZXing;

namespace VzAiStudio.Tests;

/// <summary>第 12 階段：區域計算、預處理、斑點、測量、讀碼、標定、自訂區域。</summary>
public sealed class VisionToolsPhase12Tests
{
    [Fact]
    public void RegionCalc_BooleanOps_AndFeatureFilter()
    {
        var a = VisionGeometry.RectRegion(10, 10, 20, 20, "A");
        var b = VisionGeometry.RectRegion(20, 20, 20, 20, "B");
        var union = RegionCalcEngine.Combine([a], [b], RegionBooleanOp.Union, 64, 64);
        var intersection = RegionCalcEngine.Combine([a], [b], RegionBooleanOp.Intersection, 64, 64);
        var difference = RegionCalcEngine.Combine([a], [b], RegionBooleanOp.Difference, 64, 64);
        var xor = RegionCalcEngine.Combine([a], [b], RegionBooleanOp.Xor, 64, 64);

        Assert.True(union.Sum(r => r.Area) > intersection.Sum(r => r.Area));
        Assert.InRange(intersection.Sum(r => r.Area), 80, 140);
        Assert.InRange(difference.Sum(r => r.Area), 250, 360);
        Assert.True(xor.Sum(r => r.Area) > difference.Sum(r => r.Area));
        Assert.All(union, r => Assert.True(r.Contour.Count >= 3));

        var doc = VisionToolDocument.CreateDefault("n1", ToolRegistry.RegionCalcTypeId);
        doc.FilterArea.Enabled = true;
        doc.FilterArea.Min = 1000;
        var filtered = RegionCalcEngine.Filter(union, doc);
        Assert.Empty(filtered);
    }

    [Fact]
    public void Preprocess_Chain_OtsuInvertContrast_ChangesPixels()
    {
        var image = RgbImageBuffer.CreateSolid(48, 48, 40, 40, 40);
        image.FillRect(8, 8, 20, 20, 200, 200, 200);
        var steps = new List<PreprocessStep>
        {
            new() { Kind = PreprocessStepKind.Grayscale, Enabled = true },
            new() { Kind = PreprocessStepKind.Brightness, Enabled = true, Param1 = 10 },
            new() { Kind = PreprocessStepKind.ContrastLinear, Enabled = true, Param1 = 1.2 },
            new() { Kind = PreprocessStepKind.ContrastStretch, Enabled = true },
            new() { Kind = PreprocessStepKind.GaussianBlur, Enabled = true, KernelSize = 3 },
            new() { Kind = PreprocessStepKind.MedianBlur, Enabled = true, KernelSize = 3 },
            new() { Kind = PreprocessStepKind.Sharpen, Enabled = true, Param1 = 0.8, KernelSize = 3 },
            new() { Kind = PreprocessStepKind.Denoise, Enabled = true },
            new() { Kind = PreprocessStepKind.Invert, Enabled = true },
            new() { Kind = PreprocessStepKind.ThresholdOtsu, Enabled = true }
        };
        var output = ImagePreprocessEngine.Apply(image, steps);
        Assert.Equal(image.Width, output.Width);
        Assert.True(VisionGeometry.CountImageDiff(image, output) > 0);
        int otsu = ImagePreprocessEngine.OtsuThreshold(VisionGeometry.ToGray(image));
        Assert.InRange(otsu, 1, 254);
    }

    [Fact]
    public void BlobAnalysis_ConnectivityMorphFeatures_AndScriptMode()
    {
        var image = RgbImageBuffer.CreateSolid(64, 64, 10, 10, 10);
        image.FillRect(8, 8, 12, 12, 240, 240, 240);
        image.FillRect(40, 36, 10, 10, 240, 240, 240);
        var doc = VisionToolDocument.CreateDefault("blob", ToolRegistry.BlobAnalysisTypeId);
        doc.BlobThresholdMode = BlobThresholdMode.Manual;
        doc.BlobThreshold = 128;
        doc.BlobConnectivity = ConnectivityKind.Eight;
        doc.MorphSteps.Add(new MorphStep { Op = MorphOp.Close, KernelSize = 3, Iterations = 1 });
        doc.BlobFilter.Area.Enabled = true;
        doc.BlobFilter.Area.Min = 20;
        var regions = BlobAnalysisEngine.Analyze(image, doc);
        Assert.True(regions.Count >= 2);
        Assert.All(regions, r => Assert.True(r.Area >= 20 && r.Perimeter > 0 && r.Roundness > 0));

        var four = BlobAnalysisEngine.Analyze(image, new VisionToolDocument
        {
            BlobThresholdMode = BlobThresholdMode.BrightTarget,
            BlobConnectivity = ConnectivityKind.Four
        });
        Assert.NotEmpty(four);

        var scripts = new VisionToolScriptEngine();
        doc.BlobUseScript = true;
        doc.BlobScriptSource =
            """
            public static List<VisionRegion> Infer(VisionScriptImage image, VisionScriptView view)
            {
                return new List<VisionRegion>
                {
                    new VisionRegion { ClassName = "腳本斑點", Area = 25, MinX = 1, MinY = 1, MaxX = 5, MaxY = 5, LongSide = 5, ShortSide = 5 }
                };
            }
            """;
        var scripted = BlobAnalysisEngine.Run(doc, image, "img", new VisionScriptView(), scripts);
        Assert.True(scripted.Success, scripted.Message);
        Assert.Contains(scripted.Regions, r => r.ClassName == "腳本斑點");
    }

    [Fact]
    public void Measurement_LineCircleCaliperConvexity_MaskSuppress_AndScript()
    {
        var image = RgbImageBuffer.CreateSolid(80, 80, 20, 20, 20);
        for (int y = 10; y < 70; y++)
        {
            for (int x = 40; x < 80; x++)
                image.FillRect(x, y, 1, 1, 230, 230, 230);
        }

        var circleImage = RgbImageBuffer.CreateSolid(80, 80, 20, 20, 20);
        DrawCircle(circleImage, 40, 40, 16, 240);
        var blobImage = RgbImageBuffer.CreateSolid(80, 80, 20, 20, 20);
        blobImage.FillRect(8, 8, 18, 18, 240, 240, 240);
        blobImage.FillRect(14, 8, 6, 6, 20, 20, 20);

        var gray = VisionGeometry.ToGray(image);
        var circleGray = VisionGeometry.ToGray(circleImage);
        var blobGray = VisionGeometry.ToGray(blobImage);
        var line = MeasurementEngine.MeasureOne(new MeasurementItem
        {
            Name = "找線",
            Kind = MeasurementKind.FindLine,
            Roi = new VisionRect { X = 20, Y = 12, Width = 40, Height = 50 },
            Polarity = EdgePolarity.Both,
            EdgeThreshold = 12,
            ScanCount = 20,
            ToleranceMax = 200
        }, gray, 80, 80);
        Assert.True(line.Success, line.Message);

        var circle = MeasurementEngine.MeasureOne(new MeasurementItem
        {
            Name = "找圓",
            Kind = MeasurementKind.FindCircle,
            Roi = new VisionRect { X = 16, Y = 16, Width = 48, Height = 48 },
            EdgeThreshold = 10,
            ScanCount = 36,
            ToleranceMax = 80
        }, circleGray, 80, 80);
        Assert.True(circle.Success, circle.Message);
        Assert.InRange(circle.Radius, 8, 28);

        var caliper = MeasurementEngine.MeasureOne(new MeasurementItem
        {
            Name = "卡尺",
            Kind = MeasurementKind.Caliper,
            Roi = new VisionRect { X = 30, Y = 20, Width = 30, Height = 30 },
            EdgeThreshold = 12,
            ScanCount = 12,
            ToleranceMax = 80
        }, gray, 80, 80);
        Assert.True(caliper.Success, caliper.Message);

        var convex = MeasurementEngine.MeasureOne(new MeasurementItem
        {
            Name = "凹凸",
            Kind = MeasurementKind.Convexity,
            Roi = new VisionRect { X = 6, Y = 6, Width = 24, Height = 24 },
            BinaryThreshold = 100,
            ToleranceMax = 40
        }, blobGray, 80, 80);
        Assert.True(convex.Success, convex.Message);

        var masked = MeasurementEngine.MeasureOne(new MeasurementItem
        {
            Name = "遮罩找線",
            Kind = MeasurementKind.FindLine,
            Roi = new VisionRect { X = 20, Y = 12, Width = 40, Height = 50 },
            MaskPolygon =
            [
                new VisionPoint(20, 12),
                new VisionPoint(60, 12),
                new VisionPoint(60, 62),
                new VisionPoint(20, 62)
            ],
            EdgeThreshold = 12
        }, gray, 80, 80);
        Assert.False(masked.Success);

        var doc = VisionToolDocument.CreateDefault("m1", ToolRegistry.MeasurementTypeId);
        doc.SuppressMeasurementFailures = true;
        doc.MeasurementItems =
        [
            new MeasurementItem
            {
                Name = "失敗項",
                Kind = MeasurementKind.FindLine,
                Roi = new VisionRect { X = 0, Y = 0, Width = 6, Height = 6 },
                EdgeThreshold = 80
            },
            new MeasurementItem
            {
                Name = "成功項",
                Kind = MeasurementKind.FindLine,
                Roi = new VisionRect { X = 20, Y = 12, Width = 40, Height = 50 },
                EdgeThreshold = 12,
                ToleranceMax = 200
            }
        ];
        var scripts = new VisionToolScriptEngine();
        var suppressed = MeasurementEngine.Run(doc, image, "img", scripts);
        Assert.Equal(2, suppressed.Measurements.Count);
        Assert.Contains(suppressed.Measurements, m => m.Name == "失敗項" && !m.Success);
        Assert.Contains(suppressed.Measurements, m => m.Name == "成功項" && m.Success);
        Assert.False(string.IsNullOrWhiteSpace(suppressed.Judgment));
    }

    [Fact]
    public void Barcode_Roundtrip_Filter_AndMultiple()
    {
        var doc = VisionToolDocument.CreateDefault("b1", ToolRegistry.BarcodeTypeId);
        var code128 = BarcodeEngine.Render("VZ128TEST", BarcodeFormat.CODE_128, 320, 80);
        var qr = BarcodeEngine.Render("VZ-QR-測試", BarcodeFormat.QR_CODE, 180, 180);
        var dm = BarcodeEngine.Render("VZDM01", BarcodeFormat.DATA_MATRIX, 160, 160);

        var r128 = BarcodeEngine.Run(doc, code128, "c128");
        Assert.True(r128.Success, r128.Message);
        Assert.Contains(r128.Barcodes, h => h.Text.Contains("VZ128TEST", StringComparison.Ordinal) && h.Format == "CODE_128");
        Assert.True(r128.Barcodes[0].Points.Count >= 1);
        Assert.True(r128.ElapsedMs >= 0);

        var rQr = BarcodeEngine.Run(doc, qr, "qr");
        Assert.True(rQr.Success, rQr.Message);
        Assert.Contains(rQr.Barcodes, h => h.Text.Contains("VZ-QR", StringComparison.Ordinal));

        var rDm = BarcodeEngine.Run(doc, dm, "dm");
        Assert.True(rDm.Success, rDm.Message);
        Assert.Contains(rDm.Barcodes, h => h.Format == "DATA_MATRIX");

        doc.EnableQr = false;
        doc.EnableCode128 = false;
        doc.EnableCode39 = false;
        doc.EnableEan13 = false;
        doc.EnableDataMatrix = true;
        var filtered = BarcodeEngine.Run(doc, qr, "qr2");
        Assert.DoesNotContain(filtered.Barcodes, h => h.Format == "QR_CODE");

        var canvas = RgbImageBuffer.CreateSolid(360, 200, 255, 255, 255);
        Blit(canvas, code128, 10, 10);
        Blit(canvas, BarcodeEngine.Render("SECOND128", BarcodeFormat.CODE_128, 300, 70), 10, 110);
        doc.EnableCode128 = true;
        doc.BarcodeDetectMultiple = true;
        var multi = BarcodeEngine.Run(doc, canvas, "multi");
        Assert.True(multi.Barcodes.Count >= 1, multi.Message);
    }

    [Fact]
    public void Calibration_HomographyDistortion_Reprojection_AndPixelWorldRoundtrip()
    {
        var pairs = new List<CalibrationCorrespondence>();
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 5; c++)
            {
                pairs.Add(new CalibrationCorrespondence
                {
                    PixelX = 20 + c * 18 + r * 0.4,
                    PixelY = 16 + r * 18 + c * 0.2,
                    WorldX = c * 10,
                    WorldY = r * 10
                });
            }
        }

        var calib = CameraCalibrationEngine.Calibrate(pairs, 160, 120);
        Assert.True(calib.ReprojectionErrorPx < 2.5, "重投影誤差過大：" + calib.ReprojectionErrorPx);
        Assert.True(calib.ScaleMmPerPx > 0);

        var world = CameraCalibrationEngine.PixelToWorld(calib, pairs[6].PixelX, pairs[6].PixelY);
        var pixel = CameraCalibrationEngine.WorldToPixel(calib, world.X, world.Y);
        Assert.InRange(pixel.X, pairs[6].PixelX - 2.5, pairs[6].PixelX + 2.5);
        Assert.InRange(pixel.Y, pairs[6].PixelY - 2.5, pairs[6].PixelY + 2.5);

        var board = CameraCalibrationEngine.RenderChessboard(8, 6, 16);
        var detected = CameraCalibrationEngine.DetectChessboard(board, 7, 5, 10);
        Assert.True(detected.Count >= 4);

        var warped = CameraCalibrationEngine.UndistortAndWarp(board, calib);
        Assert.Equal(board.Width, warped.Width);
        Assert.Equal(board.Height, warped.Height);

        var json = Path.Combine(Path.GetTempPath(), "vz-calib-" + Guid.NewGuid().ToString("N") + ".json");
        CameraCalibrationEngine.SaveJson(json, calib);
        var loaded = CameraCalibrationEngine.LoadJson(json);
        Assert.Equal(calib.Homography.Length, loaded.Homography.Length);
        File.Delete(json);
    }

    [Fact]
    public void CustomRegion_TrainInfer_AndSandboxBlocksDangerousApi()
    {
        var scripts = new VisionToolScriptEngine();
        var image = RgbImageBuffer.CreateSolid(16, 16, 80, 80, 80);
        var state = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var train = scripts.RunCustomTrain(VisionToolDocument.DefaultCustomTrainScript, image, state);
        Assert.True(train.Success, train.Message);
        Assert.Equal("1", train.State["trained"]);

        var infer = scripts.RunCustomInfer(
            """
            public static List<VisionRegion> Infer(CustomRegionInferContext context)
            {
                var trained = context.State.ContainsKey("trained");
                return new List<VisionRegion>
                {
                    new VisionRegion { ClassName = trained ? "已建模" : "未建模", Area = 9, MinX = 0, MinY = 0, MaxX = 2, MaxY = 2 }
                };
            }
            """,
            image,
            new VisionScriptView(),
            train.State);
        Assert.True(infer.Success, infer.Message);
        Assert.Contains(infer.Regions, r => r.ClassName == "已建模");

        var blocked = scripts.RunCustomInfer(
            """
            public static List<VisionRegion> Infer(CustomRegionInferContext context)
            {
                File.ReadAllText("x");
                return new List<VisionRegion>();
            }
            """,
            image,
            new VisionScriptView(),
            state);
        Assert.False(blocked.Success);
        Assert.True(blocked.SandboxBlocked);
    }

    [Fact]
    public void VersionRollback_AndJudgmentSampleBuilder_ReadVisionResults()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("視覺專案");
        var flowEditor = new FlowEditorState(project.Flow);
        var inputId = flowEditor.Document.Nodes[0].Id;
        var view = flowEditor.AddNode(ToolRegistry.ViewConverterTypeId, inputId);
        Assert.True(view.Success, view.Message);
        var viewId = flowEditor.Document.Nodes.Last(n => n.TypeId == ToolRegistry.ViewConverterTypeId).Id;
        var added = flowEditor.AddNode(ToolRegistry.BlobAnalysisTypeId, viewId);
        Assert.True(added.Success, added.Message);
        project.Flow = flowEditor.Document;
        tmp.Session.SaveActiveProjectFlow();

        var nodeId = project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.BlobAnalysisTypeId).Id;
        var doc = tmp.Session.VisionTools.LoadOrCreate(project, nodeId);
        doc.BlobThreshold = 100;
        tmp.Session.VisionTools.Save(project.RootPath, doc);

        var image = RgbImageBuffer.CreateSolid(32, 32, 0, 0, 0);
        image.FillRect(4, 4, 10, 10, 255, 255, 255);
        var imageId = "img-phase12";
        var executed = tmp.Session.VisionTools.Execute(project, doc, imageId, image);
        Assert.True(executed.Success, executed.Message);

        var version = tmp.Session.SaveActiveProjectVersion("視覺初版");
        doc.BlobThreshold = 200;
        tmp.Session.VisionTools.Save(project.RootPath, doc);
        tmp.Session.RollbackActiveProject(version.Id);
        var reopened = tmp.Session.ReopenActiveProject();
        var restored = tmp.Session.VisionTools.LoadOrCreate(reopened, nodeId);
        Assert.Equal(100, restored.BlobThreshold);

        var sample = JudgmentSampleBuilder.Build(reopened, reopened.Flow, imageId, JudgmentImage.Empty(32, 32));
        var node = sample.Resolve(nodeId);
        Assert.NotNull(node);
        Assert.True(node!.Regions.Count >= 1, node.SourceNote);
        Assert.Contains("傳統視覺", node.SourceNote);
        Assert.True(File.Exists(Path.Combine(reopened.RootPath, StudioFormat.ToolsFolderName, nodeId + StudioFormat.VisionToolFileSuffix)));
    }

    private static void DrawCircle(RgbImageBuffer image, int cx, int cy, int radius, byte value)
    {
        for (int y = cy - radius - 1; y <= cy + radius + 1; y++)
        {
            for (int x = cx - radius - 1; x <= cx + radius + 1; x++)
            {
                if ((uint)x >= (uint)image.Width || (uint)y >= (uint)image.Height)
                    continue;
                double d = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                if (Math.Abs(d - radius) <= 1.2)
                    image.FillRect(x, y, 1, 1, value, value, value);
            }
        }
    }

    private static void Blit(RgbImageBuffer dest, RgbImageBuffer src, int ox, int oy)
    {
        for (int y = 0; y < src.Height; y++)
        {
            for (int x = 0; x < src.Width; x++)
            {
                int dx = ox + x, dy = oy + y;
                if ((uint)dx >= (uint)dest.Width || (uint)dy >= (uint)dest.Height)
                    continue;
                src.GetPixel(x, y, out var r, out var g, out var b);
                dest.FillRect(dx, dy, 1, 1, r, g, b);
            }
        }
    }
}
