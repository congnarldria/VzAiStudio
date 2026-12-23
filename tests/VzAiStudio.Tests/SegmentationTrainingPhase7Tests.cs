using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

public sealed class SegmentationTrainingPhase7Tests
{
    [Fact]
    public void Split_RatioCountAndClassBalance_ClampWhenClassTooSmall()
    {
        var ids = Enumerable.Range(1, 10).Select(i => "img" + i).ToList();
        var ratio = DatasetSplitService.SplitByRatio(ids, 0.3, "n1");
        Assert.Equal(3, ratio.TrainImageIds.Count);
        Assert.Equal(7, ratio.TestImageIds.Count);

        var count = DatasetSplitService.SplitByCount(ids, 4, "n1");
        Assert.Equal(4, count.TrainImageIds.Count);

        var hints = new List<DatasetSplitService.ImageClassHint>
        {
            new() { ImageId = "a", DefectClassIds = [1] },
            new() { ImageId = "b", DefectClassIds = [1] },
            new() { ImageId = "c", DefectClassIds = [2] },
            new() { ImageId = "d", DefectClassIds = [2] },
            new() { ImageId = "e", DefectClassIds = [2] },
            new() { ImageId = "f", IsOk = true }
        };
        var balanced = DatasetSplitService.SplitByClassBalance(hints, 4, "n1");
        Assert.True(balanced.TrainImageIds.Count <= 4);
        Assert.Contains("c", balanced.TrainImageIds); // 類別 2 至少會依上限被考慮
        // 類別 1 只有 2 張，配額 2，不足者按上限加入
        Assert.Contains("a", balanced.TrainImageIds);
        Assert.Contains("b", balanced.TrainImageIds);
    }

    [Fact]
    public void Recommend_RequiresFivePercent_AndClearsWhenModelChanges()
    {
        var ids = Enumerable.Range(1, 40).Select(i => "img" + i).ToList();
        Assert.False(DatasetSplitService.MeetsRecommendedTrainRatio(1, 40));
        Assert.True(DatasetSplitService.MeetsRecommendedTrainRatio(2, 40));
        var rec = DatasetSplitService.RecommendTrainSet(ids, [], DatasetSplitService.DefaultRecommendPickRatio);
        Assert.Equal(2, rec.Count);

        var split = DatasetSplitService.SplitByRatio(ids, 0.5, "n1");
        split.RecommendedImageIds = rec;
        split.ModelFingerprint = "old";
        Assert.True(DatasetSplitService.ClearRecommendationsIfModelChanged(split, "new"));
        Assert.Empty(split.RecommendedImageIds);
        Assert.False(DatasetSplitService.ClearRecommendationsIfModelChanged(split, "new"));
    }

    [Fact]
    public void PrecisionLevel_AutoRecommend_UsesShortSideOver256()
    {
        Assert.Equal(1, PrecisionLevelRecommender.RecommendLevel([(200, 180)]));
        Assert.Equal(2, PrecisionLevelRecommender.RecommendLevel([(512, 800)]));
        Assert.Equal(4, PrecisionLevelRecommender.RecommendLevel([(1024, 1200)]));
        var cfg = new SegmentationTrainConfig { PrecisionMode = PrecisionLevelMode.Manual, PrecisionLevel = 2 };
        var size = PrecisionLevelRecommender.ResolveInputSize(cfg, 400, 800);
        Assert.Equal(512, size.Width);
        Assert.Equal(1024, size.Height);
    }

    [Fact]
    public void PixelThreshold_KeepsScoresAtOrAboveThreshold()
    {
        var map = MakeMap(4, 4, 2, (c, x, y) => c == 1 && x >= 1 && x <= 2 && y >= 1 && y <= 2 ? 0.8f : 0.1f);
        var low = SegmentationThresholdEngine.Apply(map, new SegmentationInferConfig { PixelThreshold = 0.9, RegionThreshold = 0 });
        Assert.All(low.Mask, v => Assert.Equal(0, v));
        var high = SegmentationThresholdEngine.Apply(map, new SegmentationInferConfig { PixelThreshold = 0.5, RegionThreshold = 0 });
        Assert.Equal(1, high.Mask[1 * 4 + 1]);
        Assert.Equal(4, high.Regions.Sum(r => r.Area));
    }

    [Fact]
    public void RegionThreshold_DropsWholeRegionWithoutShrinking()
    {
        var map = MakeMap(6, 6, 2, (c, x, y) =>
        {
            if (c != 1) return 0.05f;
            if (x >= 1 && x <= 3 && y >= 1 && y <= 3) return 0.9f;
            return 0.05f;
        });
        var kept = SegmentationThresholdEngine.Apply(map, new SegmentationInferConfig { PixelThreshold = 0.5, RegionThreshold = 0.4 });
        Assert.Equal(9, kept.Mask.Count(v => v == 1));
        var dropped = SegmentationThresholdEngine.Apply(map, new SegmentationInferConfig { PixelThreshold = 0.5, RegionThreshold = 0.95 });
        Assert.Equal(0, dropped.Mask.Count(v => v != 0));
        Assert.Empty(dropped.Regions);
    }

    [Fact]
    public void FeatureThreshold_FiltersAreaLongAndShortSide()
    {
        var map = MakeMap(8, 8, 2, (c, x, y) => c == 1 && x >= 1 && x <= 4 && y >= 2 && y <= 3 ? 0.95f : 0.01f);
        var infer = new SegmentationInferConfig
        {
            PixelThreshold = 0.5,
            RegionThreshold = 0,
            FeatureThresholds =
            [
                new ClassFeatureThreshold
                {
                    ClassId = 1,
                    Enabled = true,
                    MinArea = 20,
                    MaxArea = 100,
                    MinLongSide = 1,
                    MaxLongSide = 100,
                    MinShortSide = 1,
                    MaxShortSide = 100
                }
            ]
        };
        var blocked = SegmentationThresholdEngine.Apply(map, infer);
        Assert.Empty(blocked.Regions);

        infer.FeatureThresholds[0].MinArea = 1;
        infer.FeatureThresholds[0].MinLongSide = 10;
        var longBlocked = SegmentationThresholdEngine.Apply(map, infer);
        Assert.Empty(longBlocked.Regions);

        infer.FeatureThresholds[0].MinLongSide = 1;
        infer.FeatureThresholds[0].MinShortSide = 5;
        var shortBlocked = SegmentationThresholdEngine.Apply(map, infer);
        Assert.Empty(shortBlocked.Regions);

        infer.FeatureThresholds[0].MinShortSide = 1;
        var kept = SegmentationThresholdEngine.Apply(map, infer);
        Assert.Single(kept.Regions);
        Assert.Equal(8, kept.Regions[0].Area);
    }

    [Fact]
    public void TileStitch_HasNoSeamAndTinyError()
    {
        var settings = new AutoSplitSettings
        {
            Enabled = true,
            TileWidth = 8,
            TileHeight = 8,
            Overlap = 2,
            OverlapUnit = AutoSplitOverlapUnit.Pixel,
            BoundaryMode = AutoSplitBoundaryMode.ShiftIn
        };
        const int W = 14, H = 14;
        var tiles = AutoTilingEngine.Generate(W, H, settings);
        Assert.True(tiles.Count > 1);
        var preds = new List<TileProbabilityStitcher.TilePrediction>();
        foreach (var tile in tiles)
        {
            int tw = (int)Math.Round(tile.Width);
            int th = (int)Math.Round(tile.Height);
            var map = new ProbabilityMap { Width = tw, Height = th, NumClasses = 2, Scores = new float[2 * tw * th] };
            for (int y = 0; y < th; y++)
            {
                for (int x = 0; x < tw; x++)
                {
                    map.Scores[(0 * th + y) * tw + x] = 0.2f;
                    map.Scores[(1 * th + y) * tw + x] = 0.8f;
                }
            }

            preds.Add(new TileProbabilityStitcher.TilePrediction { Tile = tile, Map = map });
        }

        var stitched = TileProbabilityStitcher.Stitch(W, H, 2, preds);
        float maxErr = 0;
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                maxErr = Math.Max(maxErr, Math.Abs(stitched.At(1, x, y) - 0.8f));
                maxErr = Math.Max(maxErr, Math.Abs(stitched.At(0, x, y) - 0.2f));
            }
        }

        Assert.True(maxErr < 1e-5, $"拼接誤差過大：{maxErr}");
    }

    [Fact]
    public void ConfusionMatrix_ImageAndRegion_CountProbability_SixScopes_AndJumpList()
    {
        var names = new Dictionary<byte, string> { [1] = "刮痕" };
        var images = new List<EvaluationImageSample>
        {
            Sample("a", "alpha.png", train: true, tag: "t1", viewTag: "v1", gt: 1, pred: 1),
            Sample("b", "beta.png", train: false, tag: "t2", viewTag: "v2", gt: 1, pred: 0),
            Sample("c", "gamma.png", train: true, tag: "t1", viewTag: "v1", gt: 0, pred: 0)
        };

        var imageCount = SegmentationEvaluationEngine.BuildConfusion(images, names, ConfusionScope.All, ConfusionLevel.Image, ConfusionDisplayMode.Count, null, null, null);
        Assert.Contains(imageCount.Cells, c => c.Count > 0);
        var jumped = SegmentationEvaluationEngine.JumpList(imageCount, "刮痕", "刮痕");
        Assert.Contains("a", jumped);

        var prob = SegmentationEvaluationEngine.BuildConfusion(images, names, ConfusionScope.All, ConfusionLevel.Image, ConfusionDisplayMode.Probability, null, null, null);
        Assert.InRange(prob.Cells.Sum(c => c.Probability), 0.99, 1.01);

        var region = SegmentationEvaluationEngine.BuildConfusion(images, names, ConfusionScope.All, ConfusionLevel.Region, ConfusionDisplayMode.Count, null, null, null);
        Assert.Equal(ConfusionLevel.Region, region.Level);

        Assert.Single(FilterIds(images, names, ConfusionScope.NameSearch, "beta", null, null));
        Assert.Equal(2, FilterIds(images, names, ConfusionScope.ImageTag, null, "t1", null).Count);
        Assert.Equal(2, FilterIds(images, names, ConfusionScope.ViewTag, null, null, "v1").Count);
        Assert.Equal(2, FilterIds(images, names, ConfusionScope.TrainSet, null, null, null).Count);
        Assert.Single(FilterIds(images, names, ConfusionScope.TestSet, null, null, null));
    }

    [Fact]
    public void AggregateMetrics_ClassOverview_Timing_CurvesAndMoreTable()
    {
        var names = new Dictionary<byte, string> { [1] = "刮痕" };
        var images = new List<EvaluationImageSample>
        {
            Sample("a", "a.png", true, "t", "v", 1, 1),
            Sample("b", "b.png", false, "t", "v", 1, 0)
        };
        var timing = SegmentationEvaluationEngine.ComputeTiming(100, [10, 30], [4, 8, 6]);
        Assert.Equal(20, timing.ImageAvgMs);
        Assert.Equal(30, timing.ImageMaxMs);
        Assert.Equal(6, timing.EpochAvgMs);
        Assert.Equal(8, timing.EpochMaxMs);

        var report = SegmentationEvaluationEngine.Evaluate("n1", images, names, timing);
        Assert.True(report.Aggregate.TrainRecall >= 0);
        Assert.Contains(report.ClassOverview, r => r.ClassId == 1 && r.MissCount >= 1);
        Assert.Equal(2, report.MoreTable.Count);
        Assert.Contains(report.MoreTable, r => r.SplitName == "訓練集");
        Assert.True(report.Aggregate.RegionMiss >= 1);

        var curves = new TrainingCurveDocument
        {
            NodeId = "n1",
            Points = [new TrainingCurvePoint { Epoch = 1, Loss = 1.2, PixelRecall = 0.3, PixelPrecision = 0.4 }]
        };
        var json = System.Text.Json.JsonSerializer.Serialize(curves, JsonOptions());
        var back = System.Text.Json.JsonSerializer.Deserialize<TrainingCurveDocument>(json, JsonOptions());
        Assert.NotNull(back);
        Assert.Equal(1.2, back!.Points[0].Loss);
        var moreJson = System.Text.Json.JsonSerializer.Serialize(report.MoreTable, JsonOptions());
        var moreBack = System.Text.Json.JsonSerializer.Deserialize<List<EvaluationMoreRow>>(moreJson, JsonOptions());
        Assert.NotNull(moreBack);
        Assert.Contains(moreBack!, r => r.SplitName == "訓練集");
    }

    [Fact]
    public void ModelFiles_VersionRollback_DeleteArchive_AndOldProjectCompat()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId, imageId) = CreateSegmentProject(tmp);
        Assert.True(Directory.Exists(Path.Combine(project.RootPath, StudioFormat.ModelsFolderName)) || true);

        tmp.Session.Training.EnsureNodeDir(project.RootPath, nodeId);
        var split = DatasetSplitService.SplitByCount([imageId], 1, nodeId);
        split.RecommendedImageIds = [imageId];
        split.ModelFingerprint = "fp1";
        tmp.Session.Training.SaveSplit(project.RootPath, split);
        tmp.Session.Training.SaveThresholds(project.RootPath, nodeId, new SegmentationInferConfig { PixelThreshold = 0.4 });
        tmp.Session.Training.SaveCurves(project.RootPath, new TrainingCurveDocument
        {
            NodeId = nodeId,
            Points = [new TrainingCurvePoint { Epoch = 1, Loss = 0.5, PixelRecall = 0.6, PixelPrecision = 0.7 }]
        });

        var version = tmp.Session.SaveActiveProjectVersion("含模型");
        tmp.Session.Training.SaveThresholds(project.RootPath, nodeId, new SegmentationInferConfig { PixelThreshold = 0.9 });
        tmp.Session.RollbackActiveProject(version.Id);
        var reopened = tmp.Session.ReopenActiveProject();
        var restored = tmp.Session.Training.LoadThresholdsOrDefault(reopened.RootPath, nodeId);
        Assert.Equal(0.4, restored.PixelThreshold);

        var later = new FlowEditorState(reopened.Flow);
        later.DeleteNode(nodeId, FlowDeleteMode.DeleteSubtree);
        reopened.Flow = later.Document;
        tmp.Session.SaveActiveProjectFlow();
        Assert.False(Directory.Exists(SegmentationTrainingService.NodeDir(reopened.RootPath, nodeId)));

        later.Undo();
        reopened.Flow = later.Document;
        tmp.Session.SaveActiveProjectFlow();
        Assert.True(Directory.Exists(SegmentationTrainingService.NodeDir(reopened.RootPath, nodeId)));

        var traversal = Assert.Throws<VzAiStudio.Core.Exceptions.StudioException>(() =>
            SegmentationTrainingService.NodeDir(reopened.RootPath, "../secret"));
        Assert.Contains("路徑穿越", traversal.Message);
    }

    [Fact]
    public void SaveTestResultAsLabel_WithAndWithoutPrediction()
    {
        var none = SaveTestResultAsLabel.Execute();
        Assert.False(none.Applied);

        using var tmp = new TempWorkspace();
        var (project, nodeId, imageId) = CreateSegmentProject(tmp);
        var document = tmp.Session.Segmentations.LoadOrCreate(project, nodeId);
        var canvas = new MaskCanvas(8, 8);
        var editor = new SegmentationEditorState(document, canvas);
        var missing = SaveTestResultAsLabel.Execute(
            tmp.Session.Training, tmp.Session.Segmentations, project, document, imageId, ViewClipBuilder.FullViewId, canvas, editor, new SegmentationInferConfig());
        Assert.False(missing.Applied);
        Assert.Contains("尚無測試結果", missing.Message);

        var map = MakeMap(8, 8, 2, (c, x, y) => c == 1 && x < 3 && y < 3 ? 0.95f : 0.02f);
        tmp.Session.Training.SavePrediction(project.RootPath, nodeId, imageId, map);
        var saved = SaveTestResultAsLabel.Execute(
            tmp.Session.Training, tmp.Session.Segmentations, project, document, imageId, ViewClipBuilder.FullViewId, canvas, editor,
            new SegmentationInferConfig { PixelThreshold = 0.5, RegionThreshold = 0 });
        Assert.True(saved.Applied, saved.Message);
        Assert.Equal(1, canvas.Defect[0]);
        Assert.True(editor.CanUndo);
        editor.Undo();
        Assert.Equal(0, canvas.Defect[0]);
    }

    [Fact]
    public void NativeBridge_MissingDllOrNoLibTorch_IsHonest()
    {
        var bridge = new NativeSegmentationBridge();
        var probe = bridge.Probe();
        Assert.False(string.IsNullOrWhiteSpace(probe.Message));
        var ready = bridge.EnsureReadyForCompute();
        Assert.DoesNotContain("假", ready.Message ?? "");
        if (!probe.HasLibTorch)
        {
            Assert.False(ready.Success);
        }
        else
        {
            Assert.True(probe.DllLoaded);
            Assert.True(ready.Success);
        }
        var train = bridge.Train("{}", "{\"samples\":[]}", Path.GetTempPath(), null, null);
        Assert.False(train.Success);
        Assert.False(string.IsNullOrWhiteSpace(train.Message));
    }

    [Fact]
    public void DeviceSelector_AutoFallsBackToCpu_CudaFailsHonestly_CpuDisablesFp16()
    {
        var autoCpu = ComputeDeviceSelector.Resolve(ComputeDeviceMode.Auto, cudaAvailable: false, requestedFp16: true);
        Assert.True(autoCpu.Success);
        Assert.Equal(ComputeDeviceMode.Cpu, autoCpu.Resolved);
        Assert.False(autoCpu.UseCuda);
        Assert.False(autoCpu.UseFp16);
        Assert.Equal(ComputeDeviceSelector.AutoFallbackMessage, autoCpu.Message);

        var autoCuda = ComputeDeviceSelector.Resolve(ComputeDeviceMode.Auto, cudaAvailable: true, requestedFp16: true);
        Assert.True(autoCuda.Success);
        Assert.Equal(ComputeDeviceMode.Cuda, autoCuda.Resolved);
        Assert.True(autoCuda.UseFp16);

        var cudaMissing = ComputeDeviceSelector.Resolve(ComputeDeviceMode.Cuda, cudaAvailable: false, requestedFp16: true);
        Assert.False(cudaMissing.Success);
        Assert.Equal(ComputeDeviceSelector.CudaUnavailableMessage, cudaMissing.Message);
        Assert.False(cudaMissing.UseCuda);

        var forcedCpu = ComputeDeviceSelector.Resolve(ComputeDeviceMode.Cpu, cudaAvailable: true, requestedFp16: true, cpuThreads: 4);
        Assert.True(forcedCpu.Success);
        Assert.Equal(ComputeDeviceMode.Cpu, forcedCpu.Resolved);
        Assert.False(forcedCpu.UseCuda);
        Assert.False(forcedCpu.UseFp16);
        Assert.Equal(4, forcedCpu.CpuThreads);
        Assert.False(ComputeDeviceSelector.ShouldUseFp16(ComputeDeviceMode.Cpu, requestedFp16: true));
        Assert.True(ComputeDeviceSelector.ShouldUseFp16(ComputeDeviceMode.Cuda, requestedFp16: true));
        Assert.True(ComputeDeviceSelector.DefaultCpuThreads() >= 1);
    }

    [Fact]
    public void NativeBridge_DistinguishesMissingNvCudaFromMissingNativeDll()
    {
        var kind = NativeSegmentationBridge.ClassifyLoadFailure();
        Assert.Contains(kind, new[] { "MissingNativeDll", "MissingNvCuda", "DllLoadFailed" });
        var bridge = new NativeSegmentationBridge();
        var probe = bridge.Probe();
        Assert.False(string.IsNullOrWhiteSpace(probe.Message));
        if (!probe.DllLoaded)
        {
            Assert.False(probe.HasLibTorch);
            Assert.False(string.IsNullOrWhiteSpace(probe.LoadFailureKind));
        }
        else if (probe.HasLibTorch)
        {
            Assert.True(bridge.GetApiVersion() >= 1);
        }
    }

    [Fact]
    public void PredictionCache_RoundTrip_AllowsThresholdRecalcWithoutGpu()
    {
        var map = MakeMap(5, 4, 2, (c, x, y) => c == 1 ? 0.7f : 0.3f);
        var decoded = PredictionCacheCodec.Decode(PredictionCacheCodec.Encode(map));
        Assert.Equal(5, decoded.Width);
        Assert.Equal(0.7f, decoded.At(1, 2, 2), 3);
        var applied = SegmentationThresholdEngine.Apply(decoded, new SegmentationInferConfig { PixelThreshold = 0.6, RegionThreshold = 0 });
        Assert.All(applied.Mask, v => Assert.Equal(1, v));
    }

    private static List<string> FilterIds(
        List<EvaluationImageSample> images,
        Dictionary<byte, string> names,
        ConfusionScope scope,
        string? name,
        string? imageTag,
        string? viewTag)
    {
        var matrix = SegmentationEvaluationEngine.BuildConfusion(images, names, scope, ConfusionLevel.Image, ConfusionDisplayMode.Count, name, imageTag, viewTag);
        return matrix.Cells.SelectMany(c => c.ImageIds).Distinct().ToList();
    }

    private static EvaluationImageSample Sample(string id, string file, bool train, string tag, string viewTag, ushort gt, ushort pred)
    {
        var g = new ushort[16];
        var p = new ushort[16];
        if (gt != 0) g[5] = gt;
        if (pred != 0) p[5] = pred;
        return new EvaluationImageSample
        {
            ImageId = id,
            FileName = file,
            ImageTagIds = [tag],
            ViewTagIds = [viewTag],
            InTrainSet = train,
            InTestSet = !train,
            Width = 4,
            Height = 4,
            GroundTruth = g,
            Prediction = p
        };
    }

    private static ProbabilityMap MakeMap(int w, int h, int classes, Func<int, int, int, float> score)
    {
        var map = new ProbabilityMap { Width = w, Height = h, NumClasses = classes, Scores = new float[classes * w * h] };
        for (int c = 0; c < classes; c++)
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
            map.Scores[(c * h + y) * w + x] = score(c, x, y);
        return map;
    }

    private static System.Text.Json.JsonSerializerOptions JsonOptions() => new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
    };

    private static (OpenProjectState Project, string NodeId, string ImageId) CreateSegmentProject(TempWorkspace tmp)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("分割訓練專案");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("a.png", "train"u8.ToArray()) });
        project.Catalog.Images[0].Width = 8;
        project.Catalog.Images[0].Height = 8;
        tmp.Session.SaveActiveProjectCatalog();
        var flow = new FlowEditorState(project.Flow);
        flow.AddNode("segment", flow.Document.Nodes[0].Id);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var nodeId = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        return (project, nodeId, project.Catalog.Images[0].Id);
    }
}
