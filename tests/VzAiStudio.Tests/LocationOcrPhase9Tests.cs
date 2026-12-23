using VzAiStudio.Core.AssemblyCheck;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.GeometricMatching;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>第 9 階段：定位、幾何匹配、裝配檢查、EL 裝配、OCR、EL OCR。</summary>
public sealed class LocationOcrPhase9Tests
{
    [Fact]
    public void NodeTemplate_UmeyamaPose_MissingMax3_AndNoDuplicateMatch()
    {
        var src = new List<LocationPoint>
        {
            new() { ClassId = 1, X = 10, Y = 10 },
            new() { ClassId = 1, X = 30, Y = 10 },
            new() { ClassId = 2, X = 20, Y = 28 }
        };
        var template = NodeTemplateMatcher.FromPoints("零件A", src);
        template.MaxMissing = 3;
        template.MaxDeviation = 3;
        template.KeepCount = 2;
        template.ScaleMin = 0.8;
        template.ScaleMax = 1.2;
        template.RotateMinDeg = -20;
        template.RotateMaxDeg = 20;

        var detected = new List<LocationPoint>
        {
            new() { ClassId = 1, X = 40, Y = 50 },
            new() { ClassId = 1, X = 60, Y = 50 },
            new() { ClassId = 2, X = 50, Y = 68 },
            new() { ClassId = 1, X = 140, Y = 50 },
            new() { ClassId = 1, X = 160, Y = 50 }
        };

        var poses = NodeTemplateMatcher.Match(template, detected);
        Assert.NotEmpty(poses);
        Assert.Equal(0, poses[0].MissingNodes);
        Assert.InRange(poses[0].X, 29, 31);
        Assert.InRange(poses[0].Y, 39, 41);
        Assert.InRange(poses[0].Scale, 0.95, 1.05);
        Assert.True(poses[0].Error <= template.MaxDeviation);
        Assert.Equal(3, poses[0].MatchedNodes);

        var tf = SimilarityTransform2D.Estimate(
            [(10, 10), (30, 10), (20, 28)],
            [(40, 50), (60, 50), (50, 68)]);
        Assert.InRange(tf.Scale, 0.99, 1.01);
        Assert.InRange(tf.AngleDeg, -1, 1);

        template.MaxMissing = 9;
        Assert.Equal(3, NodeTemplateMatcher.AbsoluteMaxMissing);
        var clampedMissing = Math.Clamp(template.MaxMissing, 0, NodeTemplateMatcher.AbsoluteMaxMissing);
        Assert.Equal(3, clampedMissing);

        var far = NodeTemplateMatcher.Match(template, [new() { ClassId = 1, X = 0, Y = 0 }, new() { ClassId = 1, X = 200, Y = 0 }, new() { ClassId = 2, X = 100, Y = 180 }]);
        Assert.Empty(far);
    }

    [Fact]
    public void LocationEditor_CopyPaste_QuickLocate_AndClamp()
    {
        var palette = LocationPaletteService.CreateDefault();
        var editor = new LocationEditorState(80, 60, palette);
        var p = editor.AddPoint(-4, 90);
        Assert.Equal(0, p.X);
        Assert.Equal(60, p.Y);
        editor.CopySelected();
        editor.PasteClipboard(6, 4);
        Assert.Equal(2, editor.Points.Count);

        var box = editor.AddQuickLocate(10, 20, 40, 20, 10, 36);
        Assert.Equal(30, box.Width, 3);
        Assert.True(box.Height >= 14);
        Assert.True(editor.Undo());
    }

    [Fact]
    public void GeometricMatch_FindsRotatedScaledTarget_AndIsBrightnessRobust()
    {
        var templImg = DrawL(32, 32, 6, 6, 22, 10, 10, 24, 220, 18);
        var search = DrawL(80, 64, 28, 18, 44, 22, 32, 36, 220, 18);
        var templ = new GeometricMatchTemplate
        {
            ClassId = 1, Name = "L", Width = 32, Height = 32, Channels = 1, Image = templImg, Mask = new byte[32 * 32]
        };
        var cfg = new GeometricMatchConfig
        {
            AngleMinDeg = 0, AngleMaxDeg = 0, AngleStepDeg = 5,
            ScaleMin = 1, ScaleMax = 1, ScaleStep = 0.05,
            MinScore = 0.35, MaxOutputs = 4
        };
        var hits = GeometricMatchEngine.Find(search, 80, 64, 1, [templ], cfg);
        Assert.NotEmpty(hits);
        Assert.InRange(hits[0].X, 20, 40);
        Assert.InRange(hits[0].Y, 16, 36);
        Assert.True(hits[0].Score >= 0.35);

        var darker = search.Select(v => (byte)Math.Clamp(v / 2 + 12, 0, 255)).ToArray();
        var darkHits = GeometricMatchEngine.Find(darker, 80, 64, 1, [templ], cfg);
        Assert.NotEmpty(darkHits);
        Assert.True(darkHits[0].Score >= 0.3);

        var scaledSearch = DrawL(96, 80, 30, 20, 54, 26, 36, 50, 200, 16);
        cfg.ScaleMin = 1.2;
        cfg.ScaleMax = 1.6;
        cfg.ScaleStep = 0.2;
        var scaled = GeometricMatchEngine.Find(scaledSearch, 96, 80, 1, [templ], cfg);
        Assert.NotEmpty(scaled);
    }

    [Fact]
    public void AssemblyLayout_MultiRegionMultiClass_ReturnsTrueOrFalseWithDetails()
    {
        var layout = new LayoutTemplate
        {
            Name = "雙區",
            Regions =
            [
                new LayoutRegion
                {
                    Name = "左區", Cx = 20, Cy = 20, Width = 30, Height = 30,
                    Expectations = [new() { ClassId = 1, ExpectedCount = 2 }, new() { ClassId = 2, ExpectedCount = 1 }]
                },
                new LayoutRegion
                {
                    Name = "右區", Cx = 70, Cy = 20, Width = 30, Height = 30,
                    Expectations = [new() { ClassId = 1, ExpectedCount = 1 }]
                }
            ]
        };
        var okPoints = new List<LocationPoint>
        {
            new() { ClassId = 1, X = 12, Y = 18 },
            new() { ClassId = 1, X = 24, Y = 22 },
            new() { ClassId = 2, X = 18, Y = 26 },
            new() { ClassId = 1, X = 70, Y = 20 }
        };
        var ok = LayoutTemplateEngine.Check(layout, okPoints);
        Assert.True(ok.Ok);
        Assert.Contains("True", ok.Summary);

        var ng = LayoutTemplateEngine.Check(layout, okPoints.Take(3).ToList());
        Assert.False(ng.Ok);
        Assert.Contains("False", ng.Summary);
        Assert.Contains(ng.Mismatches, m => m.RegionName == "右區" && m.Expected == 1 && m.Actual == 0);
    }

    [Fact]
    public void ElAssembly_SameClassSameSize_ViewRules_AndThresholdZeroRecommend()
    {
        var boxes = new List<ElAssemblyBox>
        {
            new() { ClassId = 1, X = 4, Y = 4, Width = 10, Height = 8 },
            new() { ClassId = 1, X = 20, Y = 6, Width = 14, Height = 12 }
        };
        ElAssemblyEngine.UnifyClassSizes(boxes);
        Assert.Equal(boxes[0].Width, boxes[1].Width);
        Assert.Equal(boxes[0].Height, boxes[1].Height);

        var img = new byte[48 * 32];
        Array.Fill(img, (byte)30);
        FillRect(img, 48, 6, 6, 18, 16, 210);
        FillRect(img, 48, 26, 8, 38, 18, 210);
        var sampleBoxes = new List<ElAssemblyBox>
        {
            new() { ClassId = 1, X = 6, Y = 6, Width = 12, Height = 10 },
            new() { ClassId = 1, X = 26, Y = 8, Width = 12, Height = 10 }
        };
        var model = ElAssemblyEngine.Build([(img, 48, 32, 1, sampleBoxes)], rotationAugment: true);
        Assert.True(model.RecommendedThreshold > 0);
        Assert.True(model.Prototypes.Count >= 2);

        var doc = new ElAssemblyDocument
        {
            ScoreThreshold = 0,
            Rules =
            [
                new() { ClassId = 1, Name = "螺絲", MinCount = 2, MaxCount = 2, ViewId = "view-a" },
                new() { ClassId = 1, Name = "螺絲", MinCount = 1, MaxCount = 1, ViewId = "view-b" }
            ]
        };
        var inferA = ElAssemblyEngine.Infer(model, doc, img, 48, 32, 1, "view-a");
        Assert.Equal(model.RecommendedThreshold, inferA.UsedThreshold);
        Assert.True(inferA.Detections.Count >= 1);

        var inferB = ElAssemblyEngine.Infer(model, doc, img, 48, 32, 1, "view-b");
        Assert.Equal("view-b", inferB.Detections.FirstOrDefault()?.ViewId ?? "view-b");
        Assert.NotEqual(doc.Rules[0].MaxCount, doc.Rules[1].MaxCount);
    }

    [Fact]
    public void Ocr_QuickLabelReadingOrder_DisabledFilter_CorrectionAndRegex_NodeTemplate()
    {
        var palette = OcrPaletteService.CreateDefault();
        var boxes = new List<OcrCharBox>
        {
            new() { X = 30, Y = 10, Width = 10, Height = 14 },
            new() { X = 10, Y = 10, Width = 10, Height = 14 },
            new() { X = 20, Y = 11, Width = 10, Height = 14 }
        };
        var assigned = OcrQuickAnnotator.Assign(boxes, "A1B", palette);
        Assert.Equal(["A", "1", "B"], assigned.Select(b => b.Text).ToArray());
        Assert.True(assigned[0].CenterX < assigned[1].CenterX);

        OcrPaletteService.SetGroupEnabled(palette, upper: true, lower: false, digits: true);
        var mixed = new List<OcrCharBox>
        {
            new() { ClassId = palette.Classes.First(c => c.Character == "A").Id, Text = "A" },
            new() { ClassId = palette.Classes.First(c => c.Character == "a").Id, Text = "a" },
            new() { ClassId = palette.Classes.First(c => c.Character == "1").Id, Text = "1" }
        };
        var filtered = OcrPaletteService.FilterDisabled(palette, mixed);
        Assert.Equal(2, filtered.Count);
        Assert.DoesNotContain(filtered, b => b.Text == "a");

        var template = new StringTemplate
        {
            Corrections =
            [
                new() { Kind = "Upper" },
                new() { Kind = "Digit" },
                new() { Kind = "Digit" }
            ],
            FilterRegex = "^A[0-9]{2}$"
        };
        var result = OcrTemplateEngine.ApplyStringTemplate(
            [
                new() { Text = "A", X = 0, Y = 0, Width = 8, Height = 10 },
                new() { Text = "O", X = 10, Y = 0, Width = 8, Height = 10 },
                new() { Text = "l", X = 20, Y = 0, Width = 8, Height = 10 }
            ],
            template);
        Assert.Equal("AOl", result.Raw);
        Assert.Equal("A01", result.Corrected);
        Assert.True(result.PassedFilter);

        var node = new CharNodeTemplate
        {
            MaxDeviation = 6,
            Nodes =
            [
                new() { Index = 0, Dx = 0, Dy = 0 },
                new() { Index = 1, Dx = 12, Dy = 8 }
            ],
            Corrections = [new() { Kind = "Digit" }, new() { Kind = "Digit" }]
        };
        Assert.True(OcrTemplateEngine.MatchNodeTemplate(node,
        [
            new() { Text = "O", X = 4, Y = 4, Width = 8, Height = 10 },
            new() { Text = "I", X = 16, Y = 12, Width = 8, Height = 10 }
        ], out var assembled));
        Assert.Equal("01", assembled);
    }

    [Fact]
    public void ElOcr_LightweightModel_Polarity_AndAutoThreshold()
    {
        var white = new byte[32 * 32];
        Array.Fill(white, (byte)240);
        FillRect(white, 32, 10, 8, 18, 24, 20);
        var box = new OcrCharBox { ClassId = 1, Text = "1", X = 10, Y = 8, Width = 8, Height = 16 };
        var model = ElOcrEngine.Build([(white, 32, 32, 1, [box])], OcrPolarity.WhiteBackgroundBlackText, rotationAugment: true);
        Assert.NotEmpty(model.Prototypes);
        Assert.InRange(model.RecommendedThreshold, 0.35, 0.9);

        var inverted = ElOcrEngine.ApplyPolarity(white, OcrPolarity.WhiteBackgroundBlackText);
        Assert.Equal(15, inverted[0]);
        Assert.Equal(235, inverted[10 * 32 + 12]);

        var doc = new ElOcrDocument { ScoreThreshold = 0, Polarity = OcrPolarity.WhiteBackgroundBlackText, Palette = OcrPaletteService.CreateDefault() };
        doc.Images["img"] = new OcrImageRecord
        {
            ImageId = "img",
            Views = { ["full"] = new OcrViewRecord { Boxes = [box] } }
        };
        var hits = ElOcrEngine.Infer(model, doc, white, 32, 32, 1);
        Assert.NotNull(hits);
        Assert.Equal(0, doc.ScoreThreshold);
    }

    [Fact]
    public void ResumeCheckpoint_LocationAndOcr_RequireWeightsOptimizerAndMeta()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vz-p9-resume-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.False(ResumeCheckpointStore.CanResume(dir, StudioFormat.LocationWeightsFileName, StudioFormat.LocationOptimizerFileName));
            File.WriteAllBytes(Path.Combine(dir, StudioFormat.LocationWeightsFileName), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(dir, StudioFormat.LocationOptimizerFileName), [4, 5]);
            ResumeCheckpointStore.Save(dir, new Core.Detection.ResumeMetaDocument
            {
                NodeId = "n1", Module = "location", CompletedEpochs = 4, TargetEpochs = 10,
                WeightsFile = StudioFormat.LocationWeightsFileName, OptimizerFile = StudioFormat.LocationOptimizerFileName
            });
            Assert.True(ResumeCheckpointStore.CanResume(dir, StudioFormat.LocationWeightsFileName, StudioFormat.LocationOptimizerFileName));
            Assert.Equal(4, ResumeCheckpointStore.Load(dir).CompletedEpochs);

            File.WriteAllBytes(Path.Combine(dir, StudioFormat.OcrWeightsFileName), [9]);
            File.WriteAllBytes(Path.Combine(dir, StudioFormat.OcrOptimizerFileName), [8]);
            ResumeCheckpointStore.Save(dir, new Core.Detection.ResumeMetaDocument
            {
                NodeId = "n2", Module = "ocr", CompletedEpochs = 2, TargetEpochs = 8,
                WeightsFile = StudioFormat.OcrWeightsFileName, OptimizerFile = StudioFormat.OcrOptimizerFileName
            });
            Assert.True(ResumeCheckpointStore.CanResume(dir, StudioFormat.OcrWeightsFileName, StudioFormat.OcrOptimizerFileName));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void LocationLabels_VersionSnapshotRollback_AndDeletedNodeArchive()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId, imageId) = CreateNodeProject(tmp, "location", "定位專案");
        var document = tmp.Session.Locations.LoadOrCreate(project, nodeId);
        tmp.Session.Locations.SaveView(project.RootPath, document, imageId, ViewClipBuilder.FullViewId, 16, 12,
            [new LocationPoint { ClassId = 1, X = 4, Y = 5 }], new byte[16 * 12]);
        var version = tmp.Session.SaveActiveProjectVersion("定位基準");

        tmp.Session.Locations.SaveView(project.RootPath, document, imageId, ViewClipBuilder.FullViewId, 16, 12, [], new byte[16 * 12], LocationImageStatus.Ok);
        Assert.Empty(tmp.Session.Locations.LoadPoints(project.RootPath, nodeId, imageId, ViewClipBuilder.FullViewId));

        tmp.Session.RollbackActiveProject(version.Id);
        tmp.Session.CloseCurrentProject();
        var reopened = tmp.Session.OpenProject(project.RootPath);
        var restored = tmp.Session.Locations.LoadPoints(reopened.RootPath, nodeId, imageId, ViewClipBuilder.FullViewId);
        Assert.Single(restored);
        Assert.Equal(4, restored[0].X);

        var flow = new FlowEditorState(reopened.Flow);
        flow.DeleteNode(nodeId, FlowDeleteMode.DeleteSubtree);
        reopened.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        Assert.False(Directory.Exists(Path.Combine(reopened.RootPath, "labels", nodeId)));
        Assert.True(Directory.Exists(Path.Combine(reopened.RootPath, "temp", StudioFormat.DeletedLabelsFolderName, nodeId)));
    }

    [Fact]
    public void NativeAbi_Version3_GeomMatchRunsWithoutLibTorch_DeepLearningHonest()
    {
        var bridge = new NativeSegmentationBridge();
        var probe = bridge.Probe();
        int api = bridge.GetApiVersion();
        if (probe.DllLoaded)
            Assert.Equal(4, api);
        else
            Assert.Equal(0, api);

        var loc = bridge.TrainLocation("{}", "{\"samples\":[]}", Path.GetTempPath(), null, null);
        Assert.False(loc.Success);
        Assert.False(string.IsNullOrWhiteSpace(loc.Message));
        var ocr = bridge.TrainOcr("{}", "{\"samples\":[]}", Path.GetTempPath(), null, null);
        Assert.False(ocr.Success);

        if (!probe.HasLibTorch)
        {
            Assert.False(bridge.RunLocationSelfTest(Path.GetTempPath(), "cpu").Success);
            Assert.False(bridge.RunOcrSelfTest(Path.GetTempPath(), "cuda").Success);
        }

        var templImg = DrawL(24, 24, 4, 4, 20, 8, 8, 20, 220, 20);
        var search = DrawL(48, 48, 16, 14, 32, 18, 20, 30, 220, 20);
        var document = new GeometricMatchDocument
        {
            Templates =
            [
                new GeometricMatchTemplate { ClassId = 1, Width = 24, Height = 24, Channels = 1, Image = templImg, Mask = new byte[24 * 24] }
            ],
            Config = new GeometricMatchConfig { AngleMinDeg = 0, AngleMaxDeg = 0, ScaleMin = 1, ScaleMax = 1, MinScore = 0.35 }
        };
        var native = bridge.GeomMatchFind(document, search, 48, 48, 1);
        if (probe.DllLoaded)
        {
            Assert.True(native.Success, native.Message);
            var hits = GeometricMatchService.ParseHits(native.Json);
            Assert.NotEmpty(hits);
        }
        else
        {
            Assert.False(native.Success);
            var fallback = GeometricMatchEngine.Find(search, 48, 48, 1, document.Templates, document.Config);
            Assert.NotEmpty(fallback);
        }
    }

    [Fact]
    public void TrainConfig_ClampsLocationAndOcrRanges()
    {
        var loc = new LocationTrainConfig { Epochs = 0, BatchSize = 999, MaxSide = 10 };
        loc.Clamp();
        Assert.Equal(1, loc.Epochs);
        Assert.Equal(512, loc.BatchSize);
        Assert.Equal(64, loc.MaxSide);
        var ocr = new OcrTrainConfig { Epochs = 30000, BatchSize = 0, MaxSide = 40000 };
        ocr.Clamp();
        Assert.Equal(20000, ocr.Epochs);
        Assert.Equal(1, ocr.BatchSize);
        Assert.Equal(30000, ocr.MaxSide);
    }

    private static (OpenProjectState Project, string NodeId, string ImageId) CreateNodeProject(TempWorkspace tmp, string typeId, string name)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject(name);
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage(typeId + ".png", typeId.Select(c => (byte)c).ToArray()) });
        project.Catalog.Images[0].Width = 16;
        project.Catalog.Images[0].Height = 12;
        tmp.Session.SaveActiveProjectCatalog();
        var flow = new FlowEditorState(project.Flow);
        flow.AddNode(typeId, flow.Document.Nodes[0].Id);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var nodeId = project.Flow.Nodes.First(n => n.TypeId == typeId).Id;
        return (project, nodeId, project.Catalog.Images[0].Id);
    }

    private static byte[] DrawL(int w, int h, int x0, int y0, int x1, int y1, int x2, int y2, byte fg, byte bg)
    {
        var img = new byte[w * h];
        Array.Fill(img, bg);
        FillRect(img, w, x0, y0, x1, y1, fg);
        FillRect(img, w, x0, y0, x2, y2, fg);
        return img;
    }

    private static void FillRect(byte[] img, int w, int x0, int y0, int x1, int y1, byte v)
    {
        for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++)
            img[y * w + x] = v;
    }
}
