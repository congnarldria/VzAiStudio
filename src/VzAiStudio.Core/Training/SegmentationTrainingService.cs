using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Core.Training;

/// <summary>
/// 分割模型檔案持久化與訓練／推理流程。路徑一律走 PathGuard，寫入走 AtomicFileWriter。
/// </summary>
public sealed class SegmentationTrainingService
{
    public const string SegmentTypeId = "segment";
    private readonly NativeSegmentationBridge _native;

    // 免寫磁碟模式下的記憶體機率圖（有限容量 LRU），讓工廠／SDK 後續讀取結果時不必依賴硬碟快取。
    private const int MemoryPredictionCapacity = 64;
    private static readonly object MemoryPredictionLock = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, ProbabilityMap Map)>> MemoryPredictions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<(string Key, ProbabilityMap Map)> MemoryPredictionOrder = new();

    public SegmentationTrainingService(NativeSegmentationBridge? native = null, SegmentationService? labels = null)
    {
        _native = native ?? new NativeSegmentationBridge();
        _ = labels;
    }

    public NativeSegmentationBridge Native => _native;

    public static string NodeDir(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "分割節點識別碼");
        return PathGuard.ResolveInside(ProjectLayout.ModelsDir(projectRoot), safeId, "分割節點識別碼");
    }

    public static string DeletedArchiveDir(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "分割節點識別碼");
        var dir = Path.Combine(ProjectLayout.TempDir(projectRoot), StudioFormat.DeletedModelsFolderName);
        return PathGuard.ResolveInside(dir, safeId, "已刪除分割模型識別碼");
    }

    public static string WeightsPath(string projectRoot, string nodeId)
    {
        var modern = ExternalData.TrainingProvenanceStore.SegmentWeightsIn(NodeDir(projectRoot, nodeId));
        if (File.Exists(modern))
            return modern;
        var legacy = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.LegacyModelWeightsFileName);
        if (File.Exists(legacy))
            return legacy;
        return modern;
    }

    public static string WeightsWritePath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ModelWeightsFileName);

    public static string MetaPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ModelMetaFileName);

    public static string SplitPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.SplitFileName);

    public static string ThresholdsPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ThresholdsFileName);

    public static string CurvesPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.CurvesFileName);

    public static string EvalPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.EvalReportFileName);

    public static string PredictionPath(string projectRoot, string nodeId, string imageId)
    {
        var image = SegmentationService.ValidateId(imageId, "影像識別碼");
        var dir = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.PredictionsFolderName);
        return PathGuard.ResolveInside(dir, image + StudioFormat.PredictionCacheSuffix, "推理快取檔名");
    }

    public void EnsureNodeDir(string projectRoot, string nodeId) =>
        Directory.CreateDirectory(NodeDir(projectRoot, nodeId));

    public DatasetSplitDocument LoadSplitOrDefault(string projectRoot, string nodeId)
    {
        var path = SplitPath(projectRoot, nodeId);
        if (!File.Exists(path))
            return new DatasetSplitDocument { NodeId = nodeId };
        var doc = JsonFileStore.Read<DatasetSplitDocument>(path, "資料劃分檔");
        doc.TrainImageIds ??= new List<string>();
        doc.TestImageIds ??= new List<string>();
        doc.RecommendedImageIds ??= new List<string>();
        return doc;
    }

    public void SaveSplit(string projectRoot, DatasetSplitDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        document.NodeId = SegmentationService.ValidateId(document.NodeId, "分割節點識別碼");
        document.Format = StudioFormat.SplitFormatId;
        document.FormatVersion = StudioFormat.CurrentFormatVersion;
        EnsureNodeDir(projectRoot, document.NodeId);
        JsonFileStore.Write(SplitPath(projectRoot, document.NodeId), document);
    }

    public SegmentationInferConfig LoadThresholdsOrDefault(string projectRoot, string nodeId)
    {
        var path = ThresholdsPath(projectRoot, nodeId);
        SegmentationInferConfig cfg;
        if (!File.Exists(path))
            cfg = new SegmentationInferConfig();
        else
        {
            cfg = JsonFileStore.Read<SegmentationInferConfig>(path, "閾值檔");
            cfg.Clamp();
        }
        ApplyFlowLabelDecision(projectRoot, nodeId, cfg);
        return cfg;
    }

    /// <summary>流程節點若指定了分割判定方式，覆寫推理參數，讓工作站各入口與匯出一致。</summary>
    private static void ApplyFlowLabelDecision(string projectRoot, string nodeId, SegmentationInferConfig cfg)
    {
        try
        {
            var flowPath = ProjectLayout.FlowPath(projectRoot);
            if (!File.Exists(flowPath))
                return;
            var flow = JsonFileStore.Read<FlowDocument>(flowPath, "流程圖檔");
            var node = FlowGraph.FindNode(flow, nodeId);
            if (node?.LabelDecisionMode is { } mode)
                cfg.LabelDecisionMode = mode;
        }
        catch
        {
            // 流程檔讀不到時沿用閾值檔，不讓推理中斷。
        }
    }

    public void SaveThresholds(string projectRoot, string nodeId, SegmentationInferConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Clamp();
        EnsureNodeDir(projectRoot, nodeId);
        JsonFileStore.Write(ThresholdsPath(projectRoot, nodeId), config);
    }

    public TrainingCurveDocument LoadCurvesOrDefault(string projectRoot, string nodeId)
    {
        var path = CurvesPath(projectRoot, nodeId);
        if (!File.Exists(path))
            return new TrainingCurveDocument { NodeId = nodeId };
        var doc = JsonFileStore.Read<TrainingCurveDocument>(path, "訓練曲線檔");
        doc.Points ??= new List<TrainingCurvePoint>();
        return doc;
    }

    public void SaveCurves(string projectRoot, TrainingCurveDocument document)
    {
        EnsureNodeDir(projectRoot, document.NodeId);
        JsonFileStore.Write(CurvesPath(projectRoot, document.NodeId), document);
    }

    public EvaluationReport? TryLoadEval(string projectRoot, string nodeId)
    {
        var path = EvalPath(projectRoot, nodeId);
        if (!File.Exists(path))
            return null;
        return JsonFileStore.Read<EvaluationReport>(path, "評估報告");
    }

    public void SaveEval(string projectRoot, EvaluationReport report)
    {
        EnsureNodeDir(projectRoot, report.NodeId);
        JsonFileStore.Write(EvalPath(projectRoot, report.NodeId), report);
    }

    public ModelMetaDocument? TryLoadMeta(string projectRoot, string nodeId)
    {
        var path = MetaPath(projectRoot, nodeId);
        if (!File.Exists(path))
            return null;
        return JsonFileStore.Read<ModelMetaDocument>(path, "模型中繼資料");
    }

    public void SaveMeta(string projectRoot, ModelMetaDocument meta)
    {
        EnsureNodeDir(projectRoot, meta.NodeId);
        JsonFileStore.Write(MetaPath(projectRoot, meta.NodeId), meta);
    }

    public bool HasPrediction(string projectRoot, string nodeId, string imageId) =>
        TryGetMemoryPrediction(projectRoot, nodeId, imageId) is not null ||
        File.Exists(PredictionPath(projectRoot, nodeId, imageId));

    public ProbabilityMap? TryLoadPrediction(string projectRoot, string nodeId, string imageId)
    {
        // 免寫磁碟模式的最新結果優先從記憶體讀回；之後若以 UI 模式重新寫入磁碟，記憶體條目會被清除。
        var memory = TryGetMemoryPrediction(projectRoot, nodeId, imageId);
        if (memory is not null)
            return memory;
        var path = PredictionPath(projectRoot, nodeId, imageId);
        if (!File.Exists(path))
            return null;
        return PredictionCacheCodec.Decode(File.ReadAllBytes(path));
    }

    public void SavePrediction(string projectRoot, string nodeId, string imageId, ProbabilityMap map)
    {
        var path = PredictionPath(projectRoot, nodeId, imageId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFileWriter.WriteAllBytes(path, PredictionCacheCodec.Encode(map));
        // 磁碟已寫入較新的結果，移除同識別碼的記憶體條目，避免讀到舊的免寫磁碟結果。
        RemoveMemoryPrediction(projectRoot, nodeId, imageId);
    }

    private static string MemoryPredictionKey(string projectRoot, string nodeId, string imageId) =>
        Path.GetFullPath(PredictionPath(projectRoot, nodeId, imageId));

    /// <summary>把免寫磁碟模式的機率圖放入記憶體（超過容量時淘汰最久未使用的條目）。</summary>
    public void StoreMemoryPrediction(string projectRoot, string nodeId, string imageId, ProbabilityMap map)
    {
        ArgumentNullException.ThrowIfNull(map);
        var key = MemoryPredictionKey(projectRoot, nodeId, imageId);
        lock (MemoryPredictionLock)
        {
            if (MemoryPredictions.TryGetValue(key, out var existing))
            {
                MemoryPredictionOrder.Remove(existing);
                MemoryPredictions.Remove(key);
            }

            var node = MemoryPredictionOrder.AddFirst((key, map));
            MemoryPredictions[key] = node;
            while (MemoryPredictionOrder.Count > MemoryPredictionCapacity)
            {
                var last = MemoryPredictionOrder.Last!;
                MemoryPredictions.Remove(last.Value.Key);
                MemoryPredictionOrder.RemoveLast();
            }
        }
    }

    private static ProbabilityMap? TryGetMemoryPrediction(string projectRoot, string nodeId, string imageId)
    {
        var key = MemoryPredictionKey(projectRoot, nodeId, imageId);
        lock (MemoryPredictionLock)
        {
            if (!MemoryPredictions.TryGetValue(key, out var node))
                return null;
            MemoryPredictionOrder.Remove(node);
            MemoryPredictionOrder.AddFirst(node);
            return node.Value.Map;
        }
    }

    /// <summary>移除指定影像的記憶體機率圖（例如清理多視圖暫存）。</summary>
    /// <summary>P1-7：清除指定節點的記憶體與磁碟推理機率圖快取（還原歷史模型快照或切換版本時使用）。</summary>
    public void ClearNodePredictionCache(string projectRoot, string nodeId)
    {
        Viewing.InstancePredictionStore.ClearNode(projectRoot, nodeId);
        var prefix = Path.GetFullPath(projectRoot) + "|" + nodeId + "|";
        lock (MemoryPredictionLock)
        {
            var keysToRemove = MemoryPredictions.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var k in keysToRemove)
            {
                if (MemoryPredictions.TryGetValue(k, out var node))
                {
                    MemoryPredictionOrder.Remove(node);
                    MemoryPredictions.Remove(k);
                }
            }
        }

        var predDir = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.PredictionsFolderName);
        if (Directory.Exists(predDir))
        {
            foreach (var file in Directory.EnumerateFiles(predDir, "*" + StudioFormat.PredictionCacheSuffix))
            {
                try { File.Delete(file); }
                catch { }
            }
        }
    }

    public void RemoveMemoryPrediction(string projectRoot, string nodeId, string imageId)
    {
        var key = MemoryPredictionKey(projectRoot, nodeId, imageId);
        lock (MemoryPredictionLock)
        {
            if (MemoryPredictions.TryGetValue(key, out var node))
            {
                MemoryPredictionOrder.Remove(node);
                MemoryPredictions.Remove(key);
            }
        }
    }

    public NativeCallResult Train(
        OpenProjectState project,
        string nodeId,
        SegmentationTrainConfig config,
        IReadOnlyList<SegmentationTrainSample> samples,
        Func<bool>? shouldStop = null,
        Action<int, int, double, double, double>? progress = null,
        Action<NativeTrainProgress>? detailedProgress = null,
        IReadOnlyList<SegmentationTrainSample>? validationSamples = null,
        IReadOnlyList<SegmentationTrainSample>? replaySamplePool = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(config);
        config.Clamp();
        RequireSegmentNode(project, nodeId);

        // 先檢查授權：受限資料或受限預訓練權重只能在評估／實驗模式下訓練。
        var dir = NodeDir(project.RootPath, nodeId);
        ExternalData.ExternalSourceLookup lookup;
        ExternalData.ExternalMixSettings mix;
        try
        {
            lookup = new ExternalData.ExternalSourceLookup(project);
            mix = config.ExternalMix ?? lookup.Registry.MixFor(nodeId);
            var mixed = ExternalData.ExternalSampleMixer.Apply(lookup, mix, samples, validationSamples);
            var pre = ExternalData.TrainingProvenanceStore.Collect(project, lookup, dir, config.TrainMode, config.PretrainedModelPath,
                mixed.Train.Concat(mixed.Validation ?? []).Select(s => s.ImageId));
            ExternalData.DataLicense.RequireEvaluationMode(pre.Sources, lookup.Registry.EvaluationMode, "訓練");
        }
        catch (StudioException ex) { return new NativeCallResult { Success = false, Message = ex.Message }; }

        // 訓練期間權重以原生端認得的名稱存放，結束後依來源紀錄決定檔名。
        ExternalData.TrainingProvenanceStore.RenameSegmentWeights(dir, evaluationOnly: false);
        var restored = config.PretrainedModelPath;
        if (config.TrainMode != TrainMode.Resume && restored is not null && restored.Contains(ExternalData.TrainingProvenanceStore.EvaluationWeightsFileName) &&
            string.Equals(Path.GetFullPath(restored.Trim()), Path.GetFullPath(Path.Combine(dir, ExternalData.TrainingProvenanceStore.EvaluationWeightsFileName)), StringComparison.OrdinalIgnoreCase))
            config.PretrainedModelPath = Path.Combine(dir, StudioFormat.ModelWeightsFileName);
        try
        {
            return TrainCore(project, nodeId, config, samples, shouldStop, progress, detailedProgress, validationSamples, replaySamplePool, lookup, mix);
        }
        finally
        {
            config.PretrainedModelPath = restored;
            bool restricted;
            try { restricted = ExternalData.TrainingProvenanceStore.TryLoad(dir)?.EvaluationOnly == true; }
            catch (StudioException) { restricted = true; }
            ExternalData.TrainingProvenanceStore.RenameSegmentWeights(dir, restricted);
        }
    }

    private NativeCallResult TrainCore(
        OpenProjectState project,
        string nodeId,
        SegmentationTrainConfig config,
        IReadOnlyList<SegmentationTrainSample> samples,
        Func<bool>? shouldStop,
        Action<int, int, double, double, double>? progress,
        Action<NativeTrainProgress>? detailedProgress,
        IReadOnlyList<SegmentationTrainSample>? validationSamples,
        IReadOnlyList<SegmentationTrainSample>? replaySamplePool,
        ExternalData.ExternalSourceLookup lookup,
        ExternalData.ExternalMixSettings mixSettings)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(config);
        config.Clamp();
        RequireSegmentNode(project, nodeId);

        if (config.Architecture == SegmentationArchitecture.Contrast &&
            (samples.Any(s => s.ReferenceImage is null || s.ReferenceImage.Length == 0) ||
             (validationSamples is not null && validationSamples.Any(s => s.ReferenceImage is null || s.ReferenceImage.Length == 0))))
        {
            return new NativeCallResult
            {
                Success = false,
                Message = "對比模型需要雙圖參考。目前是單圖，已拒絕訓練。"
            };
        }

        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveTrain(config.DeviceMode, probe.CudaAvailable, requestedFp16: false, config.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };
        if (samples.Count == 0)
            return new NativeCallResult { Success = false, Message = "沒有訓練樣本。" };
        if (YoloArchitectureHelper.IsYoloSeg(config.Architecture) && config.TrainMode != TrainMode.Resume)
        {
            var yolo = YoloWeightCatalog.Probe(config.Architecture);
            if (!yolo.Ready)
                return new NativeCallResult { Success = false, Message = yolo.Message };
        }
        if (RfDetrSegArchitectureHelper.IsRfDetrSeg(config.Architecture) && config.TrainMode != TrainMode.Resume)
        {
            var detr = DetrWeightCatalog.ProbeSeg(config.Architecture.ToString());
            if (!detr.Ready)
                return new NativeCallResult { Success = false, Message = detr.Message };
        }

        EnsureNodeDir(project.RootPath, nodeId);
        var nodeDir = NodeDir(project.RootPath, nodeId);
        if (config.TrainMode == TrainMode.Resume &&
            !ResumeCheckpointStore.CanResume(nodeDir, StudioFormat.ModelWeightsFileName, StudioFormat.ModelOptimizerFileName))
        {
            return new NativeCallResult
            {
                Success = false,
                Message = "找不到完整續訓檢查點（model.vzseg.pt、optim.vzseg.pt、resume-meta.json），無法繼續訓練。"
            };
        }

        // P1-7：在覆寫前先記錄父版本識別碼（續訓時用來建立版本血緣並尋找舊樣本清單）。
        var previousMeta = TryLoadMeta(project.RootPath, nodeId);
        ModelVersionSnapshot? parentSnapshot = null;
        if (!string.IsNullOrWhiteSpace(previousMeta?.ActiveVersionId))
            parentSnapshot = ModelVersionComparisonEngine.TryLoadVersion(project.RootPath, nodeId, previousMeta.ActiveVersionId);
        parentSnapshot ??= ModelVersionComparisonEngine.ListVersions(project.RootPath, nodeId).FirstOrDefault();

        // P1-7：儲存回放設定；若為續訓且啟用舊樣本回放，則從父版本樣本 ID 清單中做分層抽樣並合併去重。
        var replaySettings = config.GetReplaySettings();
        TrainingReplaySettings.SaveProjectSettings(nodeDir, replaySettings);
        TrainingReplayResult? replayResult = null;
        IReadOnlyList<SegmentationTrainSample> effectiveSamples = samples;
        if (config.TrainMode == TrainMode.Resume && replaySettings.EnableReplayOnResume && parentSnapshot is not null && parentSnapshot.SampleIds.Count > 0)
        {
            replayResult = TrainingReplaySampler.Select(
                parentSnapshot.SampleIds,
                samples,
                replaySamplePool,
                replaySettings,
                config.Seed);
            if (replayResult.MergedSamples.Count > 0)
                effectiveSamples = replayResult.MergedSamples;
        }

        // P1-7：以實際參與訓練的樣本（合併回放後、CopyPaste 前）計算確定性資料指紋。
        // 記錄並套用公開樣本混入設定；沒有公開資料時樣本不變。
        int mixedMaxCls = lookup.Any && !mixSettings.IsDefault
            ? effectiveSamples.Concat(validationSamples ?? []).Select(s => s.Label.Length == 0 ? 0 : (int)s.Label.Max()).DefaultIfEmpty(0).Max() : 0;
        var mixedSamples = ExternalData.ExternalSampleMixer.Apply(lookup, mixSettings, effectiveSamples, validationSamples);
        effectiveSamples = mixedSamples.Train;
        validationSamples = mixedSamples.Validation;
        var provenance = ExternalData.TrainingProvenanceStore.Collect(project, lookup, nodeDir, config.TrainMode, config.PretrainedModelPath,
            effectiveSamples.Concat(validationSamples ?? []).Select(s => s.ImageId), mixedSamples.Summary, nodeId);
        try { ExternalData.DataLicense.RequireEvaluationMode(provenance.Sources, lookup.Registry.EvaluationMode, "訓練"); }
        catch (StudioException ex) { return new NativeCallResult { Success = false, Message = ex.Message }; }

        var datasetFingerprint = DatasetFingerprintEngine.Compute(effectiveSamples, validationSamples);

        var work = Path.Combine(ProjectLayout.TempDir(project.RootPath), "train-" + nodeId);
        Directory.CreateDirectory(work);

        // P0-3：類別數必須依切片前的完整標注計算，避免前景只落在被節流掉的切片時類別數錯誤。
        int maxTrainCls = effectiveSamples.SelectMany(s => s.Label).DefaultIfEmpty((ushort)0).Max();
        int maxValCls = validationSamples is { Count: > 0 } ? validationSamples.SelectMany(s => s.Label).DefaultIfEmpty((ushort)0).Max() : 0;
        int numClasses = Math.Max(2, Math.Max(Math.Max(maxTrainCls, maxValCls), mixedMaxCls) + 1);
        var first = effectiveSamples[0];
        var size = YoloArchitectureHelper.IsYoloSeg(config.Architecture)
            ? (Width: 640, Height: 640)
            : RfDetrSegArchitectureHelper.IsRfDetrSeg(config.Architecture)
                ? (Width: RfDetrSegArchitectureHelper.DefaultInputSize(config.Architecture), Height: RfDetrSegArchitectureHelper.DefaultInputSize(config.Architecture))
                : PrecisionLevelRecommender.ResolveInputSize(config, first.Width, first.Height);

        // P0-3：切片設定寫入專案設定檔，重新開啟專案時可還原訓練參數頁的切片選項。
        var tiling = config.GetTileSettings();
        SegmentationTileEngine.SaveProjectSettings(nodeDir, tiling);

        // P0-6／P0-4：色彩前處理與瑕疵貼紙設定寫入專案設定檔，重新開啟專案時可還原。
        var colorMode = SegmentationColorPreprocess.Normalize(config.ColorPreprocessMode);
        SegmentationColorPreprocess.SaveProjectSettings(nodeDir, colorMode);
        var copyPaste = config.GetCopyPasteSettings();
        DefectCopyPasteAugmentor.SaveProjectSettings(nodeDir, copyPaste);

        // P1-1：損失設定寫入節點專案設定檔，重新開啟專案時可還原訓練參數頁的損失選項。
        var lossSettings = config.GetLossSettings();
        SegmentationLossSettings.SaveProjectSettings(nodeDir, lossSettings);
        LogLossAndClassWeights(config, lossSettings, effectiveSamples, validationSamples);
        NativeProgressLog.PrepareClassNames(lossSettings.ClassNames);

        // P0-4：先在原圖上做瑕疵貼紙增強（只用訓練集，絕不碰驗證集）。
        IReadOnlyList<SegmentationTrainSample> trainOriginal = effectiveSamples;
        int copyPasteGenerated = 0;
        if (copyPaste.EnableDefectCopyPaste)
        {
            var augmented = DefectCopyPasteAugmentor.Augment(effectiveSamples, copyPaste, config.Seed);
            trainOriginal = augmented.Samples;
            copyPasteGenerated = augmented.GeneratedCount;
        }

        // P0-6：再依設定做色彩前處理；驗證集套用相同前處理，確保驗證最佳檢查點的指標與訓練輸入一致。
        IReadOnlyList<SegmentationTrainSample> trainForNative = SegmentationColorPreprocess.ApplyToSamples(trainOriginal, colorMode);
        IReadOnlyList<SegmentationTrainSample>? valForNative = validationSamples is null
            ? null
            : SegmentationColorPreprocess.ApplyToSamples(validationSamples, colorMode);
        if (tiling.EnableTiling)
        {
            // 訓練集做前景過採樣；驗證集保留全部切片，讓驗證最佳檢查點的指標涵蓋整張影像。
            // P1-4 修正：切片必須取自已完成瑕疵貼紙增強與色彩前處理的樣本，否則開啟切片時前處理與合成樣本會被原始樣本覆蓋。
            trainForNative = SegmentationTileEngine.TileSamples(trainForNative, tiling, applyForegroundSampling: true);
            if (validationSamples is { Count: > 0 })
                valForNative = SegmentationTileEngine.TileSamples(valForNative ?? validationSamples, tiling, applyForegroundSampling: false);
            if (trainForNative.Count == 0)
                return new NativeCallResult { Success = false, Message = "切片後沒有可用的訓練切片。" };
            bool hasCustomInput = config.CustomInputWidth is > 0 && config.CustomInputHeight is > 0;
            if (!hasCustomInput)
            {
                // 未指定自訂輸入尺寸時，以切片尺寸決定網路輸入，保留原始解析度的局部細節。
                size = PrecisionLevelRecommender.ResolveInputSize(config, tiling.TileWidth, tiling.TileHeight);
            }
        }

        if (YoloArchitectureHelper.IsYoloSeg(config.Architecture))
            size = (Width: 640, Height: 640);
        if (RfDetrSegArchitectureHelper.IsRfDetrSeg(config.Architecture))
        {
            int edge = RfDetrSegArchitectureHelper.DefaultInputSize(config.Architecture);
            size = (Width: edge, Height: edge);
        }

        PretrainedWeightsResolution? pretrainedRes = null;
        if (config.TrainMode != TrainMode.Resume && !string.IsNullOrWhiteSpace(config.PretrainedModelPath))
        {
            var diff = ExternalData.PretrainedModelPublisher.CheckCompatibility(config.PretrainedModelPath, new ModelMetaDocument
            {
                Architecture = config.Architecture.ToString(),
                Backbone = SegmentationBackboneHelper.ToWireName(config.Backbone),
                WidthMultiplier = config.Backbone == SegmentationBackbone.RepVggNarrow && Math.Abs(config.WidthMultiplier - 1.0) < 1e-6 ? 0.5 : config.WidthMultiplier,
                ChannelMode = config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color",
                NumClasses = numClasses
            });
            if (diff.Count > 0)
                return new NativeCallResult { Success = false, Message = "預訓練模型與目前設定的網路結構不同，無法微調：\n" + string.Join("\n", diff) };
            var partialHint = ExternalData.PretrainedModelPublisher.DescribePartialLoad(config.PretrainedModelPath, new ModelMetaDocument
            {
                Architecture = config.Architecture.ToString(),
                ChannelMode = config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color",
                NumClasses = numClasses
            });
            if (!string.IsNullOrWhiteSpace(partialHint))
            {
                provenance.PartialLoadNote = partialHint;
                Services.StudioLogService.Default.Info("分割微調：" + partialHint);
            }
            pretrainedRes = PretrainedWeightsLoader.Resolve(config.PretrainedModelPath, tempDirectory: work);
            if (!pretrainedRes.Success)
                return new NativeCallResult { Success = false, Message = pretrainedRes.Message };
        }

        int targetChannels = config.ChannelMode == ChannelMode.Grayscale ? 1 : 3;
        var grayReject = TrainRuntimeOptions.RejectIfGrayNeedsConfirm(
            config.ChannelMode == ChannelMode.Grayscale,
            trainForNative.Concat(valForNative ?? []).Select(s => s.Channels));
        if (grayReject is not null)
            return grayReject;
        trainForNative = ConvertSegmentationChannels(trainForNative, targetChannels);
        if (valForNative is { Count: > 0 })
            valForNative = ConvertSegmentationChannels(valForNative, targetChannels);

        TrainBufferPack pack;
        try
        {
            pack = TrainBufferPack.PinSegmentation(trainForNative, valForNative);
        }
        catch (OutOfMemoryException ex)
        {
            TrainRuntimeOptions.LogSequentialFallback(ex.Message);
            pack = TrainBufferPack.PinSegmentation(trainForNative, valForNative);
        }

        var sampleJson = pack.Json;
        var weightsOut = WeightsWritePath(project.RootPath, nodeId);
        var optimOut = Path.Combine(nodeDir, StudioFormat.ModelOptimizerFileName);
        var sourceStruct = PartialWeightLoad.TryRead(config.PretrainedModelPath) ?? PartialWeightLoad.TryRead(pretrainedRes?.ExtractedWeightsPath);
        var configJson = BuildTrainJson(config, nodeId, numClasses, size.Width, size.Height, weightsOut, optimOut, device, pretrainedRes?.ExtractedWeightsPath, sourceStruct);

        NativeCallResult result;
        try
        {
            var scope = new ExternalData.TrainingProvenanceStore.Scope(nodeDir, provenance, ExternalData.TrainingProvenanceStore.PreviousRestricted(project, nodeDir));
            bool savedCkpt = false;
            try
            {
                result = NativeProgressLog.RunTrain(project, nodeId, "分割訓練", device, shouldStop,
                    () => _native.Train(configJson, sampleJson, nodeDir, shouldStop, progress, detailedProgress));
                savedCkpt = result.Success && NativeSegmentationBridge.DidSaveCheckpoint(result.Json);
            }
            finally { scope.Complete(savedCkpt); }
        }
        finally
        {
            pack.Dispose();
            PretrainedWeightsLoader.CleanupIfTemporary(pretrainedRes);
        }
        if (!result.Success)
            return result;
        if (!NativeSegmentationBridge.DidSaveCheckpoint(result.Json))
            return result;
        result = PartialWeightLoad.AttachToResult(result, "分割");
        var nativePartial = PartialWeightLoad.DescribeFromNativeJson(result.Json);
        if (!string.IsNullOrWhiteSpace(nativePartial))
        {
            provenance.PartialLoadNote = nativePartial;
            ExternalData.TrainingProvenanceStore.Save(nodeDir, provenance);
        }

        var curves = new TrainingCurveDocument { NodeId = nodeId };
        double totalMs = 0, epochAvg = 0, epochMax = 0;
        int epochsFinished = 0;
        int targetEpochs = config.Epochs;
        int seedUsed = config.Seed;
        int emaSteps = 0;
        int bestEpoch = 0;
        double? bestValLoss = null;
        double? bestValDice = null;
        string bestWeightSource = config.UseEma ? "ema" : "raw";
        int valSampleCount = validationSamples?.Count ?? 0;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Json) ? "{}" : result.Json);
            var root = doc.RootElement;
            if (root.TryGetProperty("curves", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in arr.EnumerateArray())
                    curves.Points.Add(ReadCurvePoint(p));
            }

            totalMs = root.TryGetProperty("totalMs", out var tm) ? tm.GetDouble() : 0;
            epochAvg = root.TryGetProperty("epochAvgMs", out var ea) ? ea.GetDouble() : 0;
            epochMax = root.TryGetProperty("epochMaxMs", out var ex) ? ex.GetDouble() : 0;
            epochsFinished = root.TryGetProperty("epochsFinished", out var ef) ? ef.GetInt32() : curves.Points.Count;
            targetEpochs = root.TryGetProperty("targetEpochs", out var te) ? te.GetInt32() : Math.Max(epochsFinished, config.Epochs);
            seedUsed = DetectionTrainingService.ReadSeedOrDefault(root, config.Seed);
            emaSteps = root.TryGetProperty("emaSteps", out var es) && es.ValueKind == JsonValueKind.Number ? es.GetInt32() : 0;
            bestEpoch = root.TryGetProperty("bestEpoch", out var be) && be.ValueKind == JsonValueKind.Number ? be.GetInt32() : epochsFinished;
            bestValLoss = root.TryGetProperty("bestValLoss", out var bvl) && bvl.ValueKind == JsonValueKind.Number ? bvl.GetDouble() : null;
            bestValDice = root.TryGetProperty("bestValDice", out var bvd) && bvd.ValueKind == JsonValueKind.Number ? bvd.GetDouble() : null;
            if (root.TryGetProperty("bestWeightSource", out var bws) && bws.ValueKind == JsonValueKind.String)
                bestWeightSource = bws.GetString() ?? bestWeightSource;
            if (root.TryGetProperty("validationSampleCount", out var vsc) && vsc.ValueKind == JsonValueKind.Number)
                valSampleCount = vsc.GetInt32();
        }
        catch (JsonException)
        {
            return new NativeCallResult { Success = false, Message = "訓練完成但回傳 JSON 無法解析，已拒絕寫入假曲線。" };
        }

        bool pretrainedInferOnly = false;
        try
        {
            using var flagDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Json) ? "{}" : result.Json);
            pretrainedInferOnly = flagDoc.RootElement.TryGetProperty("pretrainedInferOnly", out var pio) && pio.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            pretrainedInferOnly = false;
        }

        if (curves.Points.Count == 0 && !pretrainedInferOnly)
            return new NativeCallResult { Success = false, Message = "訓練沒有產生真實曲線，已拒絕寫入假結果。" };

        SaveCurves(project.RootPath, curves);
        var savedWeightsName = provenance.EvaluationOnly ? ExternalData.TrainingProvenanceStore.EvaluationWeightsFileName : StudioFormat.ModelWeightsFileName;
        var meta = new ModelMetaDocument
        {
            TrainingData = provenance,
            WeightsFile = savedWeightsName,
            NodeId = nodeId,
            Architecture = config.Architecture.ToString(),
            Backbone = SegmentationBackboneHelper.ToWireName(config.Backbone),
            WidthMultiplier = config.Backbone == SegmentationBackbone.RepVggNarrow && Math.Abs(config.WidthMultiplier - 1.0) < 1e-6 ? 0.5 : config.WidthMultiplier,
            ChannelMode = config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color",
            NumClasses = numClasses,
            InputWidth = size.Width,
            InputHeight = size.Height,
            Device = device.Resolved == ComputeDeviceMode.Cuda ? "CUDA" : "CPU",
            TrainedUtc = DateTimeOffset.UtcNow,
            EpochsFinished = epochsFinished,
            UseEma = config.UseEma,
            EmaDecay = config.EmaDecay,
            KeepBestValidationCheckpoint = config.KeepBestValidationCheckpoint,
            BestEpoch = bestEpoch,
            BestValLoss = bestValLoss,
            BestValDice = bestValDice,
            BestWeightSource = bestWeightSource,
            ValidationSampleCount = valSampleCount,
            EnableTiling = tiling.EnableTiling,
            TileWidth = tiling.TileWidth,
            TileHeight = tiling.TileHeight,
            TileOverlap = tiling.TileOverlap,
            ForegroundTileRatio = tiling.ForegroundTileRatio,
            ColorPreprocessMode = colorMode,
            EnableDefectCopyPaste = copyPaste.EnableDefectCopyPaste,
            CopyPasteAugmentedCopies = copyPaste.CopyPasteAugmentedCopies,
            CopyPasteGeneratedCount = copyPasteGenerated,
            LossMode = lossSettings.LossMode,
            TverskyAlpha = lossSettings.TverskyAlpha,
            TverskyBeta = lossSettings.TverskyBeta,
            UsePixelOhem = lossSettings.UsePixelOhem,
            OhemTopKRatio = lossSettings.OhemTopKRatio,
            ClassWeightMode = lossSettings.ClassWeightMode,
            ClassWeights = ResolveLoggedClassWeights(lossSettings, trainForNative, numClasses),
            FocalAlphas = lossSettings.FocalAlphas,
            FocalGamma = lossSettings.FocalGamma,
            ClassWeightCap = lossSettings.ClassWeightCap,
            DiceMix = lossSettings.DiceMix,
            LearningRate = config.LearningRate,
            LrScheduleMode = LrScheduleHelper.ToWireName(config.LrScheduleMode),
            WarmupEpochs = config.WarmupEpochs,
            MinLrRatio = config.MinLrRatio,
            PretrainedModelPath = config.PretrainedModelPath,
            FineTuneLrScale = config.FineTuneLrScale,
            PartialLoadNote = provenance.PartialLoadNote
        };
        var snapshotCreatedAt = DateTimeOffset.Now;
        var versionId = ModelVersionComparisonEngine.AllocateVersionId(project.RootPath, nodeId, snapshotCreatedAt);
        meta.ActiveVersionId = versionId;
        meta.Fingerprint = DatasetSplitService.BuildFingerprint(meta);
        SaveMeta(project.RootPath, meta);
        ResumeCheckpointStore.Save(nodeDir, new ResumeMetaDocument
        {
            NodeId = nodeId,
            Module = "segment",
            CompletedEpochs = epochsFinished,
            TargetEpochs = targetEpochs,
            Seed = seedUsed,
            Device = meta.Device,
            DeviceMode = DeviceModeName(config.DeviceMode),
            Architecture = config.Architecture.ToString(),
            Backbone = SegmentationBackboneHelper.ToWireName(config.Backbone),
            WeightsFile = savedWeightsName,
            OptimizerFile = StudioFormat.ModelOptimizerFileName,
            EmaWeightsFile = StudioFormat.ModelEmaWeightsFileName,
            BestWeightsFile = StudioFormat.ModelBestWeightsFileName,
            EmaSteps = emaSteps,
            BestEpoch = bestEpoch,
            BestValLoss = bestValLoss,
            BestValDice = bestValDice,
            BestWeightSource = bestWeightSource,
            LossMode = lossSettings.LossMode,
            TverskyAlpha = lossSettings.TverskyAlpha,
            TverskyBeta = lossSettings.TverskyBeta,
            UsePixelOhem = lossSettings.UsePixelOhem,
            OhemTopKRatio = lossSettings.OhemTopKRatio,
            ClassWeightMode = lossSettings.ClassWeightMode,
            ClassWeights = ResolveLoggedClassWeights(lossSettings, trainForNative, numClasses),
            FocalGamma = lossSettings.FocalGamma,
            DiceMix = lossSettings.DiceMix,
            LearningRate = config.LearningRate,
            LrScheduleMode = LrScheduleHelper.ToWireName(config.LrScheduleMode),
            WarmupEpochs = config.WarmupEpochs,
            MinLrRatio = config.MinLrRatio,
            Curves = curves.Points
        });

        var split = LoadSplitOrDefault(project.RootPath, nodeId);
        if (split.TrainImageIds.Count == 0 && split.TestImageIds.Count == 0)
        {
            split = DatasetSplitService.FromSampleIds(
                samples.Select(s => s.ImageId).ToList(),
                validationSamples?.Select(s => s.ImageId).ToList() ?? [],
                nodeId,
                split);
        }
        DatasetSplitService.ClearRecommendationsIfModelChanged(split, meta.Fingerprint);
        SaveSplit(project.RootPath, split);

        var eval = EvaluateAfterTrain(
            project,
            nodeId,
            config,
            effectiveSamples,
            validationSamples,
            split,
            totalMs,
            epochAvg,
            epochMax);
        SaveEval(project.RootPath, eval);

        // P1-7：自動記錄不可變模型版本快照（含資料指紋、樣本清單、真實指標／耗時與回放摘要）。
        double finalLoss = curves.Points[^1].Loss;
        double bestLoss = curves.Points.Min(p => p.Loss);
        ModelVersionComparisonEngine.RecordSnapshot(project.RootPath, nodeId, new ModelVersionSnapshot
        {
            VersionId = versionId,
            NodeId = nodeId,
            CreatedAt = snapshotCreatedAt,
            IsResume = config.TrainMode == TrainMode.Resume,
            ParentVersionId = config.TrainMode == TrainMode.Resume ? parentSnapshot?.VersionId : null,
            DatasetFingerprint = datasetFingerprint.Sha256,
            TrainSampleCount = datasetFingerprint.TrainSampleCount,
            ValidationSampleCount = datasetFingerprint.ValidationSampleCount,
            ForegroundSampleCount = datasetFingerprint.ForegroundSampleCount,
            OkSampleCount = datasetFingerprint.OkSampleCount,
            SampleIds = datasetFingerprint.SampleIds,
            ForegroundSampleIds = datasetFingerprint.ForegroundSampleIds,
            OkSampleIds = datasetFingerprint.OkSampleIds,
            ReplayEnabled = config.TrainMode == TrainMode.Resume && replaySettings.EnableReplayOnResume,
            ReplayOldSampleRatio = replaySettings.ReplayOldSampleRatio,
            ReplaySeed = replayResult?.EffectiveSeed ?? (replaySettings.ReplaySeed != 0 ? replaySettings.ReplaySeed : seedUsed),
            ReplayNewSampleCount = replayResult?.NewSampleCount ?? samples.Count,
            ReplayedOldSampleCount = replayResult?.ReplayedOldSampleCount ?? 0,
            ReplayedOldOkCount = replayResult?.ReplayedOldOkCount ?? 0,
            ReplayedOldNgCount = replayResult?.ReplayedOldNgCount ?? 0,
            ReplayedSampleIds = replayResult?.ReplayedSampleIds ?? new List<string>(),
            TrainingElapsedMs = totalMs,
            FinalLoss = finalLoss,
            BestLoss = bestLoss,
            BestEpoch = bestEpoch,
            EpochsFinished = epochsFinished,
            UsedEma = config.UseEma,
            BestWeightSource = bestWeightSource,
            BestValLoss = bestValLoss,
            BestValDice = bestValDice,
            ModelFingerprint = meta.Fingerprint,
            WeightsFile = meta.WeightsFile,
            Parameters = new ModelVersionParamSummary
            {
                InputWidth = size.Width,
                InputHeight = size.Height,
                Architecture = config.Architecture.ToString(),
                ChannelMode = meta.ChannelMode,
                ColorPreprocessMode = colorMode.ToString(),
                LossMode = lossSettings.LossMode,
                TverskyAlpha = lossSettings.TverskyAlpha,
                TverskyBeta = lossSettings.TverskyBeta,
                UsePixelOhem = lossSettings.UsePixelOhem,
                OhemTopKRatio = lossSettings.OhemTopKRatio,
                UseEma = config.UseEma,
                EmaDecay = config.EmaDecay,
                KeepBestValidationCheckpoint = config.KeepBestValidationCheckpoint,
                EnableTiling = tiling.EnableTiling,
                TileWidth = tiling.TileWidth,
                TileHeight = tiling.TileHeight,
                TileOverlap = tiling.TileOverlap,
                EnableDefectCopyPaste = copyPaste.EnableDefectCopyPaste,
                EnableReplayOnResume = replaySettings.EnableReplayOnResume,
                ReplayOldSampleRatio = replaySettings.ReplayOldSampleRatio,
                ReplayMinSamples = replaySettings.ReplayMinSamples,
                ReplaySeed = replayResult?.EffectiveSeed ?? replaySettings.ReplaySeed,
                Device = meta.Device,
                BatchSize = config.BatchSize,
                Epochs = config.Epochs,
                Seed = seedUsed
            }
        });
        return ExternalData.TrainingProvenanceStore.Annotate(result, provenance);
    }

    /// <summary>載入並暖機 RF-DETR-Seg。非此架構或尚未安裝權重時直接略過。</summary>
    public NativeCallResult PreloadRfDetrSeg(OpenProjectState project, string nodeId, SegmentationInferConfig infer)
    {
        RequireSegmentNode(project, nodeId);
        infer.Clamp();
        var meta = TryLoadMeta(project.RootPath, nodeId);
        var weights = WeightsPath(project.RootPath, nodeId);
        if (meta is null || !File.Exists(weights) || !RfDetrSegArchitectureHelper.IsRfDetrSeg(meta.Architecture))
            return new NativeCallResult { Success = true, Message = "此節點不是 RF-DETR-Seg，略過預載。" };

        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveInfer(infer.DeviceMode, probe.CudaAvailable, infer.UseFp16, infer.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };
        var json = BuildInferJson(meta, weights, infer, device);
        return _native.PreloadRfDetrSeg(json);
    }

    /// <summary>載入流程時預載其中所有 RF-DETR-Seg 分割節點。失敗不阻斷載入。</summary>
    public void PreloadProjectRfDetrSeg(OpenProjectState project)
    {
        foreach (var node in project.Flow.Nodes)
        {
            if (!string.Equals(node.TypeId, SegmentTypeId, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var infer = LoadThresholdsOrDefault(project.RootPath, node.Id);
                PreloadRfDetrSeg(project, node.Id, infer);
            }
            catch
            {
                // 預載失敗時，正式推論仍走原本路徑。
            }
        }
    }

    public NativeCallResult InferImage(
        OpenProjectState project,
        string nodeId,
        string imageId,
        byte[] image,
        int width,
        int height,
        int channels,
        SegmentationInferConfig infer,
        SegmentationTrainConfig? trainHint = null,
        bool writeProbCache = true)
    {
        var call = InferImageCore(project, nodeId, imageId, image, width, height, channels, infer, trainHint, writeProbCache);
        // 整張圖重新推理後，先前的個體推理紀錄就過期了。
        if (call.Success)
            Viewing.InstancePredictionStore.Clear(project.RootPath, nodeId, imageId);
        return call;
    }

    private NativeCallResult InferImageCore(
        OpenProjectState project, string nodeId, string imageId, byte[] image, int width, int height, int channels,
        SegmentationInferConfig infer, SegmentationTrainConfig? trainHint, bool writeProbCache)
    {
        // writeProbCache 預設 true：維持 UI 互動式拉閾值條所需的 predictions 磁碟快取。
        // 產線／工廠／SDK 可傳 false：不寫入磁碟機率圖，結果改放記憶體，可由 TryLoadPrediction／RecalcFromCache 讀回。
        RequireSegmentNode(project, nodeId);
        infer.Clamp();
        var meta = TryLoadMeta(project.RootPath, nodeId);
        var weights = WeightsPath(project.RootPath, nodeId);
        if (meta is null || !File.Exists(weights))
            return new NativeCallResult { Success = false, Message = "尚未訓練模型，無法推理。" };

        if (string.Equals(meta.Architecture, "Contrast", StringComparison.OrdinalIgnoreCase))
            return new NativeCallResult { Success = false, Message = "對比模型需要雙圖參考。目前是單圖，已拒絕推理。" };

        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveInfer(infer.DeviceMode, probe.CudaAvailable, infer.UseFp16, infer.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };

        // P0-6：推論端依 model-meta.json 記錄的模式套用與訓練完全相同的色彩前處理，
        // 因此單張、批次、一鍵、工廠與 SDK 推論都會自動一致；標準 RGB 時直接沿用原陣列。
        image = SegmentationColorPreprocess.Apply(image, width, height, channels, meta.ColorPreprocessMode);
        if (meta.ColorPreprocessMode != SegmentationColorPreprocessMode.StandardRgb && image.Length == checked(width * height * 3))
            channels = 3;

        ProbabilityMap map;
        if (meta.EnableTiling)
        {
            // P0-3：模型以切片訓練時，推論自動切成重疊切片逐塊送入原生推論（原生模型快取會重用已載入權重），
            // 再以 2D 餘弦羽化權重融合拼回原圖尺寸；後續閾值與連通域後處理沿用既有流程。
            var tiled = InferTiled(meta, weights, infer, image, width, height, channels, device);
            if (!tiled.Success)
                return tiled.Result;
            map = tiled.Map!;
        }
        else if (infer.AutoSplit.Enabled && (width > infer.AutoSplit.TileWidth || height > infer.AutoSplit.TileHeight))
        {
            var tiles = AutoTilingEngine.Generate(width, height, infer.AutoSplit);
            var cropped = new List<(AutoSplitTile Tile, byte[] Data, int W, int H)>(tiles.Count);
            foreach (var tile in tiles)
            {
                var crop = CropRgb(image, width, height, channels, tile);
                cropped.Add((tile, crop.Data, crop.Width, crop.Height));
            }

            var preds = new List<TileProbabilityStitcher.TilePrediction>(tiles.Count);
            if (infer.UseBatchedTileInference && cropped.Count > 1)
            {
                foreach (var group in cropped.GroupBy(c => (c.W, c.H)))
                {
                    var items = group.ToList();
                    var batchRes = InferSameSizeBatch(meta, weights, infer, items.Select(x => x.Data).ToList(), group.Key.W, group.Key.H, channels, device);
                    if (!batchRes.Success)
                        return batchRes.Result;
                    for (int i = 0; i < items.Count; i++)
                        preds.Add(new TileProbabilityStitcher.TilePrediction { Tile = items[i].Tile, Map = batchRes.Maps![i] });
                }
            }
            else
            {
                foreach (var item in cropped)
                {
                    var one = InferOnce(meta, weights, infer, item.Data, item.W, item.H, channels, device);
                    if (!one.Success)
                        return one.Result;
                    preds.Add(new TileProbabilityStitcher.TilePrediction { Tile = item.Tile, Map = one.Map! });
                }
            }

            map = TileProbabilityStitcher.Stitch(width, height, meta.NumClasses, preds);
        }
        else
        {
            var one = InferOnce(meta, weights, infer, image, width, height, channels, device);
            if (!one.Success)
                return one.Result;
            map = one.Map!;
        }

        if (!writeProbCache)
        {
            StoreMemoryPrediction(project.RootPath, nodeId, imageId, map);
            return new NativeCallResult { Success = true, Message = "推理完成（產線模式，未寫入 predictions 磁碟快取）。", Json = "" };
        }

        SavePrediction(project.RootPath, nodeId, imageId, map);
        return new NativeCallResult { Success = true, Message = "推理完成，已寫入 predictions 快取。", Json = "" };
    }

    public ThresholdApplyResult RecalcFromCache(string projectRoot, string nodeId, string imageId, SegmentationInferConfig infer)
    {
        var map = TryLoadPrediction(projectRoot, nodeId, imageId)
                  ?? throw new StudioException("沒有推理快取，無法只改閾值重算。請先執行推理。");
        // 下游分割在每個個體的裁切圖內各自後處理。
        if (Viewing.InstancePredictionStore.TryApply(this, projectRoot, nodeId, imageId, infer) is { } perInstance)
            return perInstance;
        // P0-1：啟用背景灰階差時才讀原圖灰階；讀不到就略過該條件，不崩潰。
        byte[]? gray = infer.MinBackgroundGrayDiff > 0
            ? SegmentationPostProcessor.TryLoadGray(projectRoot, imageId, map.Width, map.Height)
            : null;
        return SegmentationThresholdEngine.Apply(map, infer, gray);
    }

    public void ArchiveDeletedNode(string projectRoot, string nodeId)
    {
        var source = NodeDir(projectRoot, nodeId);
        if (!Directory.Exists(source))
            return;
        var dest = DeletedArchiveDir(projectRoot, nodeId);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (Directory.Exists(dest))
            Directory.Delete(dest, recursive: true);
        Directory.Move(source, dest);
    }

    public void RestoreDeletedNode(string projectRoot, string nodeId)
    {
        var archive = DeletedArchiveDir(projectRoot, nodeId);
        if (!Directory.Exists(archive))
            return;
        Directory.CreateDirectory(ProjectLayout.ModelsDir(projectRoot));
        var dest = NodeDir(projectRoot, nodeId);
        if (Directory.Exists(dest))
            Directory.Delete(dest, recursive: true);
        Directory.Move(archive, dest);
    }

    public bool CanResume(string projectRoot, string nodeId) =>
        ResumeCheckpointStore.CanResume(NodeDir(projectRoot, nodeId), Path.GetFileName(ExternalData.TrainingProvenanceStore.SegmentWeightsIn(NodeDir(projectRoot, nodeId))), StudioFormat.ModelOptimizerFileName);

    public ResumeMetaDocument? TryLoadResumeMeta(string projectRoot, string nodeId)
    {
        var dir = NodeDir(projectRoot, nodeId);
        return File.Exists(Path.Combine(dir, StudioFormat.ResumeMetaFileName)) ? ResumeCheckpointStore.Load(dir) : null;
    }

    public void SyncWithFlow(OpenProjectState project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var live = project.Flow.Nodes
            .Where(n => string.Equals(n.TypeId, SegmentTypeId, StringComparison.OrdinalIgnoreCase))
            .Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var liveOther = project.Flow.Nodes
            .Where(n => string.Equals(n.TypeId, "detection", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(n.TypeId, "classify", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(n.TypeId, "vlm-detection", StringComparison.OrdinalIgnoreCase))
            .Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var modelsDir = ProjectLayout.ModelsDir(project.RootPath);
        if (Directory.Exists(modelsDir))
        {
            foreach (var dir in Directory.GetDirectories(modelsDir))
            {
                var nodeId = Path.GetFileName(dir);
                if (live.Contains(nodeId) || liveOther.Contains(nodeId))
                    continue;
                // 只封存分割模型目錄，避免誤刪檢測／分類權重與續訓檢查點。
                if (LooksLikeSegmentModels(dir))
                    ArchiveDeletedNode(project.RootPath, nodeId);
            }
        }

        foreach (var nodeId in live)
            RestoreDeletedNode(project.RootPath, nodeId);
    }

    public void NotifyModelChanged(string projectRoot, string nodeId)
    {
        var split = LoadSplitOrDefault(projectRoot, nodeId);
        var meta = TryLoadMeta(projectRoot, nodeId);
        DatasetSplitService.ClearRecommendationsIfModelChanged(split, DatasetSplitService.BuildFingerprint(meta) + "|changed|" + Guid.NewGuid().ToString("N"));
        SaveSplit(projectRoot, split);
    }

    private static bool LooksLikeSegmentModels(string dir)
    {
        if (File.Exists(Path.Combine(dir, StudioFormat.DetectionWeightsFileName)) ||
            File.Exists(Path.Combine(dir, StudioFormat.ClassificationWeightsFileName)) ||
            File.Exists(Path.Combine(dir, StudioFormat.DetectionOptimizerFileName)) ||
            File.Exists(Path.Combine(dir, StudioFormat.ClassificationOptimizerFileName)) ||
            File.Exists(Path.Combine(dir, StudioFormat.UnsuperSegWeightsFileName)) ||
            File.Exists(Path.Combine(dir, StudioFormat.UnsuperClsWeightsFileName)) ||
            File.Exists(Path.Combine(dir, "el-unsuper-seg-model.json")) ||
            File.Exists(Path.Combine(dir, "el-classify-model.json")) ||
            File.Exists(Path.Combine(dir, "el-unsuper-cls-model.json")) ||
            File.Exists(Path.Combine(dir, "el-anomaly-cls-model.json")) ||
            File.Exists(Path.Combine(dir, StudioFormat.VlmWeightsFileName)) ||
            File.Exists(Path.Combine(dir, StudioFormat.VlmOptimizerFileName)) ||
            File.Exists(Path.Combine(dir, "inherit-meta.json")))
            return false;
        var vlmPred = Path.Combine(dir, StudioFormat.PredictionsFolderName);
        if (Directory.Exists(vlmPred) && Directory.GetFiles(vlmPred, "*" + StudioFormat.VlmPredictionSuffix).Length > 0)
            return false;
        return File.Exists(ExternalData.TrainingProvenanceStore.SegmentWeightsIn(dir)) ||
               File.Exists(Path.Combine(dir, StudioFormat.LegacyModelWeightsFileName)) ||
               File.Exists(Path.Combine(dir, StudioFormat.ModelMetaFileName)) ||
               File.Exists(Path.Combine(dir, StudioFormat.SplitFileName)) ||
               File.Exists(Path.Combine(dir, StudioFormat.ThresholdsFileName)) ||
               File.Exists(Path.Combine(dir, StudioFormat.CurvesFileName));
    }

    private (bool Success, NativeCallResult Result, ProbabilityMap? Map) InferOnce(
        ModelMetaDocument meta,
        string weights,
        SegmentationInferConfig infer,
        byte[] image,
        int width,
        int height,
        int channels,
        ComputeDeviceDecision device)
    {
        var scores = new float[meta.NumClasses * width * height];
        var json = BuildInferJson(meta, weights, infer, device);
        var call = _native.Infer(json, image, width, height, channels, scores);
        if (!call.Success)
            return (false, call, null);
        double ms = 0;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Json) ? "{}" : call.Json);
            if (doc.RootElement.TryGetProperty("elapsedMs", out var e))
                ms = e.GetDouble();
        }
        catch (JsonException)
        {
            // 耗時解析失敗不影響機率圖。
        }

        return (true, call, new ProbabilityMap
        {
            Width = width,
            Height = height,
            NumClasses = meta.NumClasses,
            Scores = scores,
            ElapsedMs = ms,
            Instances = RfDetrSegMaskCodec.ParseInstances(call.Json)
        });
    }

    /// <summary>
    /// 極速判定推論：在 GPU（或 CPU）端直接計算 OK/NG、各類別缺陷面積與外接框，不拷貝整張 float32 機率熱圖。
    /// </summary>
    public FastDecisionResult InferImageFast(
        OpenProjectState project,
        string nodeId,
        byte[] image,
        int width,
        int height,
        int channels,
        SegmentationInferConfig infer)
    {
        RequireSegmentNode(project, nodeId);
        infer.Clamp();
        var meta = TryLoadMeta(project.RootPath, nodeId);
        var weights = WeightsPath(project.RootPath, nodeId);
        if (meta is null || !File.Exists(weights))
            return new FastDecisionResult { Success = false, Message = "尚未訓練模型，無法執行極速判定推理。" };

        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success)
            return new FastDecisionResult { Success = false, Message = ready.Message };
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveInfer(infer.DeviceMode, probe.CudaAvailable, infer.UseFp16, infer.CpuThreads);
        if (!device.Success)
            return new FastDecisionResult { Success = false, Message = device.Message };

        image = SegmentationColorPreprocess.Apply(image, width, height, channels, meta.ColorPreprocessMode);
        if (meta.ColorPreprocessMode != SegmentationColorPreprocessMode.StandardRgb && image.Length == checked(width * height * 3))
            channels = 3;
        var json = BuildInferJson(meta, weights, infer, device, forceFastDecision: true);
        var call = _native.InferFast(json, image, width, height, channels);
        if (!call.Success)
            return new FastDecisionResult { Success = false, Message = call.Message };
        return ParseFastDecisionResult(call.Json);
    }

    public static FastDecisionResult ParseFastDecisionResult(string json)
    {
        var res = new FastDecisionResult { Success = true, Message = "極速判定完成。" };
        if (string.IsNullOrWhiteSpace(json))
            return res;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("elapsedMs", out var e)) res.ElapsedMs = e.GetDouble();
        if (root.TryGetProperty("fp16", out var fp)) res.Fp16 = fp.GetBoolean();
        if (root.TryGetProperty("precision", out var pr)) res.Precision = pr.GetString() ?? "fp32";
        if (root.TryGetProperty("precisionMessage", out var pm)) res.PrecisionMessage = pm.GetString() ?? "";
        if (root.TryGetProperty("device", out var dv)) res.Device = dv.GetString() ?? "";
        if (root.TryGetProperty("resolvedDevice", out var rd)) res.ResolvedDevice = rd.GetString() ?? "";
        if (root.TryGetProperty("modelCacheHit", out var mh)) res.ModelCacheHit = mh.GetBoolean();
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var it in items.EnumerateArray())
            {
                var item = new FastDecisionItem
                {
                    Index = it.TryGetProperty("index", out var idx) ? idx.GetInt32() : 0,
                    IsNg = it.TryGetProperty("isNg", out var ng) && ng.GetBoolean(),
                    TotalDefectPixels = it.TryGetProperty("totalDefectPixels", out var tp) ? tp.GetInt64() : 0,
                    MaxScore = it.TryGetProperty("maxScore", out var ms) ? ms.GetDouble() : 0
                };
                if (it.TryGetProperty("classes", out var clsArr) && clsArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ce in clsArr.EnumerateArray())
                    {
                        var st = new FastDecisionClassStat
                        {
                            ClassId = ce.TryGetProperty("classId", out var cid) ? cid.GetInt32() : 0,
                            Area = ce.TryGetProperty("area", out var ar) ? ar.GetInt64() : 0,
                            MaxScore = ce.TryGetProperty("maxScore", out var cms) ? cms.GetDouble() : 0
                        };
                        if (ce.TryGetProperty("bbox", out var bb) && bb.ValueKind == JsonValueKind.Array && bb.GetArrayLength() >= 4)
                        {
                            st.BboxX = bb[0].GetInt32();
                            st.BboxY = bb[1].GetInt32();
                            st.BboxWidth = bb[2].GetInt32();
                            st.BboxHeight = bb[3].GetInt32();
                        }
                        item.Classes.Add(st);
                    }
                }
                res.Items.Add(item);
            }
        }
        return res;
    }

    /// <summary>將多張同尺寸切片組合成連續緩衝區，一次送進原生批次推論（每批最多 maxChunk 塊以控管顯存）。</summary>
    private (bool Success, NativeCallResult Result, List<ProbabilityMap>? Maps) InferSameSizeBatch(
        ModelMetaDocument meta,
        string weights,
        SegmentationInferConfig infer,
        IReadOnlyList<byte[]> crops,
        int width,
        int height,
        int channels,
        ComputeDeviceDecision device)
    {
        int maxChunk = Math.Clamp(infer.BatchSize > 1 ? infer.BatchSize : 16, 1, 32);
        var maps = new List<ProbabilityMap>(crops.Count);
        int oneImgBytes = width * height * channels;
        int oneProbFloats = meta.NumClasses * width * height;
        var json = BuildInferJson(meta, weights, infer, device);

        for (int offset = 0; offset < crops.Count; offset += maxChunk)
        {
            int count = Math.Min(maxChunk, crops.Count - offset);
            var packed = new byte[count * oneImgBytes];
            for (int i = 0; i < count; i++)
                Buffer.BlockCopy(crops[offset + i], 0, packed, i * oneImgBytes, oneImgBytes);

            var outProbs = new float[count * oneProbFloats];
            var call = _native.InferBatch(json, packed, count, width, height, channels, outProbs);
            if (!call.Success)
                return (false, call, null);

            double ms = 0;
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Json) ? "{}" : call.Json);
                if (doc.RootElement.TryGetProperty("elapsedMs", out var e))
                    ms = e.GetDouble();
            }
            catch (JsonException) { }

            double perTileMs = count > 0 ? ms / count : ms;
            for (int i = 0; i < count; i++)
            {
                var oneScores = new float[oneProbFloats];
                Buffer.BlockCopy(outProbs, i * oneProbFloats * sizeof(float), oneScores, 0, oneProbFloats * sizeof(float));
                maps.Add(new ProbabilityMap
                {
                    Width = width,
                    Height = height,
                    NumClasses = meta.NumClasses,
                    Scores = oneScores,
                    ElapsedMs = perTileMs,
                    Instances = RfDetrSegMaskCodec.ParseInstances(call.Json, i)
                });
            }
        }

        return (true, new NativeCallResult { Success = true, Message = $"批次切片推論完成（{crops.Count} 塊）。" }, maps);
    }

    /// <summary>P0-3：切片推論＋羽化融合。啟用 UseBatchedTileInference 時將同尺寸切片打包為批次一次送入 GPU 前向。</summary>
    private (bool Success, NativeCallResult Result, ProbabilityMap? Map) InferTiled(
        ModelMetaDocument meta,
        string weights,
        SegmentationInferConfig infer,
        byte[] image,
        int width,
        int height,
        int channels,
        ComputeDeviceDecision device)
    {
        var tiling = meta.GetTileSettings();
        var tiles = SegmentationTileEngine.GenerateGrid(width, height, tiling);
        if (tiles.Count == 1 && tiles[0].Width == width && tiles[0].Height == height)
            return InferOnce(meta, weights, infer, image, width, height, channels, device);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var preds = new List<(SegmentationTileRect Tile, ProbabilityMap Map)>(tiles.Count);

        if (infer.UseBatchedTileInference && tiles.Count > 1)
        {
            var crops = new List<(SegmentationTileRect Tile, byte[] Data)>(tiles.Count);
            foreach (var tile in tiles)
                crops.Add((tile, SegmentationTileEngine.CropImage(image, width, height, channels, tile)));

            foreach (var group in crops.GroupBy(c => (c.Tile.Width, c.Tile.Height)))
            {
                var items = group.ToList();
                var batchRes = InferSameSizeBatch(meta, weights, infer, items.Select(x => x.Data).ToList(), group.Key.Width, group.Key.Height, channels, device);
                if (!batchRes.Success)
                    return (false, batchRes.Result, null);
                for (int i = 0; i < items.Count; i++)
                    preds.Add((items[i].Tile, batchRes.Maps![i]));
            }
        }
        else
        {
            foreach (var tile in tiles)
            {
                var crop = SegmentationTileEngine.CropImage(image, width, height, channels, tile);
                var one = InferOnce(meta, weights, infer, crop, tile.Width, tile.Height, channels, device);
                if (!one.Success)
                    return one;
                preds.Add((tile, one.Map!));
            }
        }

        var stitched = SegmentationTileEngine.Stitch(width, height, meta.NumClasses, preds, tiling.TileOverlap);
        sw.Stop();
        stitched.ElapsedMs = sw.Elapsed.TotalMilliseconds;
        return (true, new NativeCallResult { Success = true, Message = $"切片推論完成（{tiles.Count} 塊）。" }, stitched);
    }

    private static List<SegmentationTrainSample> ConvertSegmentationChannels(
        IReadOnlyList<SegmentationTrainSample> samples,
        int targetChannels)
    {
        var list = new List<SegmentationTrainSample>(samples.Count);
        foreach (var s in samples)
        {
            var copy = new SegmentationTrainSample
            {
                ImageId = s.ImageId,
                Width = s.Width,
                Height = s.Height,
                Channels = s.Channels,
                Image = s.Image,
                Label = s.Label,
                Focus = s.Focus,
                Ignore = s.Ignore,
                ReferenceImage = s.ReferenceImage
            };
            TrainChannelPrepare.Apply(copy, targetChannels);
            list.Add(copy);
        }

        return list;
    }

    private static string DeviceModeName(ComputeDeviceMode mode) => mode switch
    {
        ComputeDeviceMode.Cuda => "cuda",
        ComputeDeviceMode.Cpu => "cpu",
        _ => "auto"
    };

    private static string BuildTrainJson(SegmentationTrainConfig config, string nodeId, int numClasses, int w, int h, string weightsOut, string optimOut, ComputeDeviceDecision device, string? pretrainedWeightsPath = null, PartialWeightLoad.SourceStructure? source = null)
    {
        var g = config.Geometry;
        var p = config.Preprocess;
        int epochs = config.TrainMode == TrainMode.Resume && config.ExtraEpochs > 0 ? config.ExtraEpochs : config.Epochs;
        bool usePretrained = config.TrainMode != TrainMode.Resume && !string.IsNullOrWhiteSpace(pretrainedWeightsPath);
        string effectiveTrainMode = usePretrained ? nameof(TrainMode.Incremental) : config.TrainMode.ToString();
        double effectiveLr = usePretrained ? config.GetEffectiveLearningRate() : config.LearningRate;
        string weightsInPath = usePretrained ? pretrainedWeightsPath! : weightsOut;
        var lossJson = config.GetLossSettings();
        string pretrainedChannel = source?.ChannelMode ?? "";
        int pretrainedClasses = source?.NumClasses ?? 0;
        string pretrainedArch = source?.Architecture ?? "";
        return $$"""
            {
              "architecture": "{{config.Architecture}}",
              "backbone": "{{SegmentationBackboneHelper.ToWireName(config.Backbone)}}",
              "widthMultiplier": {{(config.Backbone == SegmentationBackbone.RepVggNarrow && Math.Abs(config.WidthMultiplier - 1.0) < 1e-6 ? 0.5 : config.WidthMultiplier).ToString("R", System.Globalization.CultureInfo.InvariantCulture)}},
              "trainMode": "{{effectiveTrainMode}}",
              "resume": {{(config.TrainMode == TrainMode.Resume ? "true" : "false")}},
              "channelMode": "{{(config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color")}}",
              "epochs": {{epochs}},
              "batchSize": {{config.BatchSize}},
              "seed": {{config.Seed}},
              "learningRate": {{effectiveLr.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}},
              "lrScheduleMode": "{{LrScheduleHelper.ToWireName(config.LrScheduleMode)}}",
              "warmupEpochs": {{config.WarmupEpochs}},
              "minLrRatio": {{config.MinLrRatio.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}},
              "inputWidth": {{w}},
              "inputHeight": {{h}},
              "numClasses": {{numClasses}},
              "precisionLevel": {{config.PrecisionLevel}},
              "hardExampleRate": {{config.HardExampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
              "stableTransform": {{(config.StableTransform ? "true" : "false")}},
              "useEma": {{(config.UseEma ? "true" : "false")}},
              "emaDecay": {{config.EmaDecay.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
              "keepBestValidationCheckpoint": {{(config.KeepBestValidationCheckpoint ? "true" : "false")}},
              "lossMode": "{{lossJson.LossMode}}",
              "tverskyAlpha": {{lossJson.TverskyAlpha.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
              "tverskyBeta": {{lossJson.TverskyBeta.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
              "usePixelOhem": {{(lossJson.UsePixelOhem ? "true" : "false")}},
              "ohemTopKRatio": {{lossJson.OhemTopKRatio.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
              "classWeightMode": "{{lossJson.ClassWeightMode}}",
              "classWeights": {{FormatJsonNumberArray(ResolveManualOrDefaultWeights(lossJson, numClasses))}},
              "focalAlphas": {{FormatJsonNumberArray(ResolveFocalAlphasForNative(lossJson, numClasses))}},
              "focalGamma": {{lossJson.FocalGamma.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}},
              "classWeightCap": {{lossJson.ClassWeightCap.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}},
              "diceMix": {{lossJson.DiceMix.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}},
              "preferCuda": {{(device.UseCuda ? "true" : "false")}},
              "deviceMode": "{{DeviceModeName(device.Resolved)}}",
              "cpuThreads": {{device.CpuThreads}},
              "keepUint8DatasetOnGpu": {{TrainRuntimeOptions.GpuFlagJson()}},
              "weightsIn": "{{Escape(weightsInPath)}}",
              "weightsOut": "{{Escape(weightsOut)}}",
              "optimizerOut": "{{Escape(optimOut)}}",
              "yoloWeights": "{{Escape(YoloArchitectureHelper.IsYoloSeg(config.Architecture) ? (YoloWeightCatalog.Probe(config.Architecture).TorchScriptPath ?? "") : "")}}",
              "detrWeights": "{{Escape(RfDetrSegArchitectureHelper.IsRfDetrSeg(config.Architecture) ? (DetrWeightCatalog.ProbeSeg(config.Architecture.ToString()).InferTorchScriptPath ?? "") : "")}}",
              "mosaic": true,
              "partialLoad": {{(usePretrained ? "true" : "false")}},
              "pretrainedChannelMode": "{{Escape(pretrainedChannel)}}",
              "pretrainedNumClasses": {{pretrainedClasses}},
              "pretrainedArchitecture": "{{Escape(pretrainedArch)}}",
              "geometry": {
                "flipVertical": {{(g.FlipVertical ? "true" : "false")}},
                "flipHorizontal": {{(g.FlipHorizontal ? "true" : "false")}},
                "rotate90": {{(g.Rotate90 ? "true" : "false")}},
                "rotate180": {{(g.Rotate180 ? "true" : "false")}},
                "cropOverflow": {{(g.CropOverflow ? "true" : "false")}},
                "slightRotate": {{(g.SlightRotate ? "true" : "false")}},
                "shiftVertical": {{(g.ShiftVertical ? "true" : "false")}},
                "shiftHorizontal": {{(g.ShiftHorizontal ? "true" : "false")}},
                "scale": {{(g.Scale ? "true" : "false")}},
                "distort": {{(g.Distort ? "true" : "false")}}
              },
              "preprocess": {
                "lighting": {{p.Lighting.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                "contrast": {{p.Contrast.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                "noise": {{p.Noise.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                "sharpen": {{p.Sharpen.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                "colorFilter": {{p.ColorFilter.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                "lightingGradient": {{p.LightingGradient.ToString(System.Globalization.CultureInfo.InvariantCulture)}}
              }
            }
            """;
    }

    private static string PrecisionModeName(InferencePrecisionMode mode) => mode switch
    {
        InferencePrecisionMode.Auto => "auto",
        InferencePrecisionMode.Fp16 => "fp16",
        InferencePrecisionMode.Fp32 => "fp32",
        _ => ""
    };

    internal static string BuildInferJson(
        ModelMetaDocument meta,
        string weights,
        SegmentationInferConfig infer,
        ComputeDeviceDecision device,
        bool forceFastDecision = false)
    {
        int batch = infer.InferMode == InferMode.FastStart ? 1 : Math.Max(infer.BatchSize, 4);
        bool fp16 = ComputeDeviceSelector.ShouldUseFp16(device.Resolved, infer.UseFp16);
        string backbone = YoloArchitectureHelper.IsYoloFamily(meta.Architecture) || RfDetrSegArchitectureHelper.IsRfDetrSeg(meta.Architecture)
            ? meta.Architecture
            : SegmentationBackboneHelper.NormalizeWireName(meta.Backbone);
        double wm = meta.WidthMultiplier > 0
            ? meta.WidthMultiplier
            : (backbone == "repvgg_narrow" ? 0.5 : 1.0);
        if (backbone == "repvgg_narrow" && Math.Abs(wm - 1.0) < 1e-6)
            wm = 0.5;
        string precMode = PrecisionModeName(infer.PrecisionMode);
        bool fastDecision = forceFastDecision || infer.FastDecisionMode;
        return $$"""
            {
              "weights": "{{Escape(weights)}}",
              "architecture": "{{Escape(meta.Architecture)}}",
              "backbone": "{{Escape(backbone)}}",
              "widthMultiplier": {{wm.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}},
              "channelMode": "{{Escape(meta.ChannelMode)}}",
              "inferMode": "{{infer.InferMode}}",
              "numClasses": {{meta.NumClasses}},
              "inputWidth": {{meta.InputWidth}},
              "inputHeight": {{meta.InputHeight}},
              "batchSize": {{batch}},
              "useFp16": {{(fp16 ? "true" : "false")}},
              "precisionMode": "{{precMode}}",
              "fastDecision": {{(fastDecision ? "true" : "false")}},
              "pixelThreshold": {{infer.PixelThreshold.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}},
              "minDefectArea": {{Math.Max(1, infer.MinDefectArea)}},
              "stableTransform": {{(infer.StableTransform || infer.InferMode == InferMode.UltraFastHighPrecision ? "true" : "false")}},
              "preferCuda": {{(device.UseCuda ? "true" : "false")}},
              "deviceMode": "{{DeviceModeName(device.Resolved)}}",
              "cpuThreads": {{device.CpuThreads}}
            }
            """;
    }

    private static (byte[] Data, int Width, int Height) CropRgb(byte[] image, int width, int height, int channels, AutoSplitTile tile)
    {
        int x0 = Math.Clamp((int)Math.Round(tile.X), 0, width - 1);
        int y0 = Math.Clamp((int)Math.Round(tile.Y), 0, height - 1);
        int tw = Math.Clamp((int)Math.Round(tile.Width), 1, width - x0);
        int th = Math.Clamp((int)Math.Round(tile.Height), 1, height - y0);
        var data = new byte[tw * th * channels];
        for (int y = 0; y < th; y++)
        {
            for (int x = 0; x < tw; x++)
            {
                int src = ((y0 + y) * width + (x0 + x)) * channels;
                int dst = (y * tw + x) * channels;
                Buffer.BlockCopy(image, src, data, dst, channels);
            }
        }

        return (data, tw, th);
    }

    /// <summary>從原生曲線 JSON 讀取單輪真實數據；指標為 null 時標示無法計算。</summary>
    public static TrainingCurvePoint ReadCurvePoint(JsonElement p)
    {
        var point = new TrainingCurvePoint
        {
            Epoch = p.GetProperty("epoch").GetInt32(),
            Loss = p.GetProperty("loss").GetDouble(),
            ElapsedMs = ReadOptionalDouble(p, "elapsedMs") ?? 0,
            ValLoss = ReadOptionalDouble(p, "valLoss"),
            ValDice = ReadOptionalDouble(p, "valDice"),
            LearningRate = ReadOptionalDouble(p, "learningRate"),
            ValPixelRecall = ReadOptionalDouble(p, "valPixelRecall"),
            ValPixelPrecision = ReadOptionalDouble(p, "valPixelPrecision")
        };
        ReadMetric(p, "pixelRecall", "pixelRecallAvailable", "pixelRecallUnavailableReason",
            out var recall, out var recallOk, out var recallReason);
        ReadMetric(p, "pixelPrecision", "pixelPrecisionAvailable", "pixelPrecisionUnavailableReason",
            out var precision, out var precisionOk, out var precisionReason);
        point.PixelRecall = recall;
        point.PixelPrecision = precision;
        point.PixelRecallAvailable = recallOk;
        point.PixelPrecisionAvailable = precisionOk;
        point.PixelRecallUnavailableReason = recallReason;
        point.PixelPrecisionUnavailableReason = precisionReason;
        if (p.TryGetProperty("valPixelRecallAvailable", out var vra) && vra.ValueKind is JsonValueKind.True or JsonValueKind.False)
            point.ValPixelRecallAvailable = vra.GetBoolean();
        if (p.TryGetProperty("valPixelPrecisionAvailable", out var vpa) && vpa.ValueKind is JsonValueKind.True or JsonValueKind.False)
            point.ValPixelPrecisionAvailable = vpa.GetBoolean();
        return point;
    }

    /// <summary>訓練完成後用真實推理結果寫入評估報告，不再留下全 0 的空白報告。</summary>
    private EvaluationReport EvaluateAfterTrain(
        OpenProjectState project,
        string nodeId,
        SegmentationTrainConfig config,
        IReadOnlyList<SegmentationTrainSample> samples,
        IReadOnlyList<SegmentationTrainSample>? validationSamples,
        DatasetSplitDocument split,
        double totalMs,
        double epochAvg,
        double epochMax)
    {
        var infer = LoadThresholdsOrDefault(project.RootPath, nodeId);
        infer.DeviceMode = config.DeviceMode;
        infer.CpuThreads = config.CpuThreads;
        infer.PreferCuda = config.DeviceMode == ComputeDeviceMode.Cuda;
        var times = new List<double>();
        var evalSamples = new List<EvaluationImageSample>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddSamples(IReadOnlyList<SegmentationTrainSample>? list, bool train, bool test)
        {
            if (list is null)
                return;
            foreach (var sample in list)
            {
                if (string.IsNullOrWhiteSpace(sample.ImageId) || !seen.Add(sample.ImageId))
                    continue;
                var inferResult = InferImage(
                    project, nodeId, sample.ImageId, sample.Image, sample.Width, sample.Height, sample.Channels, infer, config, writeProbCache: false);
                ushort[] pred = new ushort[Math.Max(0, sample.Width * sample.Height)];
                if (inferResult.Success && HasPrediction(project.RootPath, nodeId, sample.ImageId))
                {
                    var applied = RecalcFromCache(project.RootPath, nodeId, sample.ImageId, infer);
                    pred = applied.Mask;
                    var cached = TryLoadPrediction(project.RootPath, nodeId, sample.ImageId);
                    if (cached is not null)
                        times.Add(cached.ElapsedMs);
                }

                bool inTrain = train || split.TrainImageIds.Contains(sample.ImageId, StringComparer.OrdinalIgnoreCase);
                bool inTest = test || split.TestImageIds.Contains(sample.ImageId, StringComparer.OrdinalIgnoreCase);
                evalSamples.Add(new EvaluationImageSample
                {
                    ImageId = sample.ImageId,
                    FileName = sample.ImageId,
                    InTrainSet = inTrain,
                    InTestSet = inTest,
                    Width = sample.Width,
                    Height = sample.Height,
                    GroundTruth = sample.Label,
                    Prediction = pred,
                    Ignore = sample.Ignore
                });
            }
        }

        AddSamples(samples, train: true, test: false);
        AddSamples(validationSamples, train: false, test: true);

        var classIds = samples.SelectMany(s => s.Label).Concat(validationSamples?.SelectMany(s => s.Label) ?? [])
            .Where(v => v != 0)
            .Distinct()
            .OrderBy(v => v);
        var names = classIds.ToDictionary(v => (byte)Math.Min(v, (ushort)255), v => "類別" + v);
        if (names.Count == 0)
            names[1] = "缺陷";

        var report = SegmentationEvaluationEngine.Evaluate(nodeId, evalSamples, names, new ModelTimingStats
        {
            TotalMs = totalMs,
            EpochAvgMs = epochAvg,
            EpochMaxMs = epochMax,
            ImageAvgMs = times.Count == 0 ? 0 : times.Average(),
            ImageMaxMs = times.Count == 0 ? 0 : times.Max()
        });
        return report;
    }

    private static double? ReadOptionalDouble(JsonElement p, string name)
    {
        if (!p.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number)
            return null;
        return v.GetDouble();
    }

    private static void ReadMetric(
        JsonElement p,
        string valueName,
        string availableName,
        string reasonName,
        out double value,
        out bool available,
        out string reason)
    {
        value = 0;
        available = true;
        reason = "";
        if (p.TryGetProperty(availableName, out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
            available = flag.GetBoolean();
        if (p.TryGetProperty(reasonName, out var r) && r.ValueKind == JsonValueKind.String)
            reason = r.GetString() ?? "";
        if (!p.TryGetProperty(valueName, out var raw) || raw.ValueKind == JsonValueKind.Null)
        {
            available = false;
            if (string.IsNullOrWhiteSpace(reason))
                reason = valueName.Contains("Recall", StringComparison.OrdinalIgnoreCase)
                    ? PixelMetricCalculator.NoGroundTruthForegroundReason
                    : PixelMetricCalculator.NoPredictedForegroundReason;
            return;
        }

        if (raw.ValueKind == JsonValueKind.Number)
            value = raw.GetDouble();
        if (!available && string.IsNullOrWhiteSpace(reason))
            reason = "分母為 0，無法計算";
    }

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    /// <summary>把訓練實際會用的損失與類別權重寫進 studio.log，方便對照重鏽是否被加重。</summary>
    private static void LogLossAndClassWeights(
        SegmentationTrainConfig config,
        SegmentationLossSettings loss,
        IReadOnlyList<SegmentationTrainSample> samples,
        IReadOnlyList<SegmentationTrainSample>? validationSamples)
    {
        int maxCls = samples.SelectMany(s => s.Label).DefaultIfEmpty((ushort)0).Max();
        if (validationSamples is { Count: > 0 })
            maxCls = Math.Max(maxCls, validationSamples.SelectMany(s => s.Label).DefaultIfEmpty((ushort)0).Max());
        int numClasses = Math.Max(2, maxCls + 1);
        var counts = SegmentationClassWeightCalculator.CountPixels(samples, numClasses);
        var ratios = SegmentationClassWeightCalculator.PixelRatios(counts);
        var weights = SegmentationClassWeightCalculator.Compute(loss.WeightMode, counts, loss.ClassWeights, loss.ClassWeightCap);
        var names = loss.ClassNames;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        StudioLogService.Default.Info(
            "分割訓練損失設定：模式=" + SegmentationLossSettings.DisplayName(loss.Mode) +
            "（" + loss.LossMode + "），類別權重模式=" + SegmentationClassWeightModeHelper.DisplayName(loss.WeightMode) +
            "，Focal gamma=" + loss.FocalGamma.ToString("0.###", inv) +
            "，Dice 比例=" + loss.DiceMix.ToString("0.###", inv) +
            "，權重上限=" + loss.ClassWeightCap.ToString("0.###", inv) + "。");
        StudioLogService.Default.Info("分割訓練實際類別權重：" + SegmentationClassWeightCalculator.FormatWeights(weights, names) + "。");
        var ratioParts = new List<string>();
        for (int i = 0; i < ratios.Length; i++)
        {
            string name = names is { Count: > 0 } && i < names.Count && !string.IsNullOrWhiteSpace(names[i])
                ? names[i]
                : (i == 0 ? "背景" : "類別" + i.ToString(inv));
            ratioParts.Add(name + "=" + (ratios[i] * 100.0).ToString("0.##", inv) + "%");
        }
        StudioLogService.Default.Info("分割訓練像素佔比：" + string.Join("，", ratioParts) + "。");
        if (loss.WeightMode == SegmentationClassWeightMode.MedianFrequency)
            StudioLogService.Default.Info(SegmentationClassWeightModeHelper.MedianFrequencyFormula);
        else if (loss.WeightMode == SegmentationClassWeightMode.InverseSqrt)
            StudioLogService.Default.Info(SegmentationClassWeightModeHelper.InverseSqrtFormula);
        else if (loss.WeightMode == SegmentationClassWeightMode.Legacy)
            StudioLogService.Default.Info(SegmentationClassWeightModeHelper.LegacyFormula);
        _ = config;
    }

    private static List<double> ResolveLoggedClassWeights(SegmentationLossSettings loss, IReadOnlyList<SegmentationTrainSample> samples, int numClasses)
    {
        var counts = SegmentationClassWeightCalculator.CountPixels(samples, numClasses);
        return SegmentationClassWeightCalculator.Compute(loss.WeightMode, counts, loss.ClassWeights, loss.ClassWeightCap).ToList();
    }

    private static double[] ResolveManualOrDefaultWeights(SegmentationLossSettings loss, int numClasses) =>
        SegmentationClassWeightCalculator.NormalizeManual(loss.ClassWeights, numClasses);

    /// <summary>
    /// 空的 Focal alpha 必須寫成 []，讓原生沿用該次訓練解析出的類別權重。
    /// 若改寫成全 1，舊工程的 Focal 加權會被蓋掉，行為就不再與舊版相同。
    /// </summary>
    private static double[] ResolveFocalAlphasForNative(SegmentationLossSettings loss, int numClasses)
    {
        if (loss.FocalAlphas is { Count: > 0 })
            return SegmentationClassWeightCalculator.NormalizeManual(loss.FocalAlphas, numClasses);
        return [];
    }

    internal static string FormatJsonNumberArray(IReadOnlyList<double> values)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append('[');
        for (int i = 0; i < values.Count; i++)
        {
            if (i > 0)
                sb.Append(',');
            sb.Append(values[i].ToString("R", inv));
        }
        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>測試用：組出與正式訓練相同的原生組態 JSON。</summary>
    internal static string BuildTrainJsonForTests(SegmentationTrainConfig config, int numClasses, int w, int h)
    {
        config.Clamp();
        var device = new ComputeDeviceDecision
        {
            Success = true,
            Requested = ComputeDeviceMode.Cpu,
            Resolved = ComputeDeviceMode.Cpu,
            CpuThreads = 1
        };
        return BuildTrainJson(config, "test", numClasses, w, h, "w.pt", "o.pt", device);
    }

    private static void RequireSegmentNode(OpenProjectState project, string nodeId)
    {
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        if (node is null)
            throw new StudioException("找不到指定的分割節點。");
        if (!string.Equals(node.TypeId, SegmentTypeId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException("只有分割節點可以訓練或推理。");
    }
}
