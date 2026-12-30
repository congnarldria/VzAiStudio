using System.Collections.ObjectModel;
using System.Windows.Input;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.ViewModels;

/// <summary>P1-3：監督分割評估升級（三層級指標、PR 曲線、誤判／低信心清單與加入訓練集）。</summary>
public sealed partial class SegmentationTrainingViewModel
{
    private SegmentationDetailedEvaluation? _detailed;
    private string _detailedSummary = "尚無評估資料";
    private string _prSummary = "尚無評估資料";
    private string _suggestedThresholdText = "尚無建議閾值";
    private string _addToTrainResult = "";
    private int _caseFilterIndex;
    private bool _hasPrCurve;

    public event Action? RequestRefreshPrCurve;

    public ObservableCollection<SegmentationEvalCaseItem> EvalCases { get; } = new();
    public IReadOnlyList<string> CaseFilterNames { get; } = ["全部", "全部誤判", "漏檢", "誤報", "低信心"];

    public ICommand ApplySuggestedThresholdCommand { get; private set; } = null!;
    public ICommand AddSelectedToTrainCommand { get; private set; } = null!;

    /// <summary>PR 曲線的真實掃描點（沒有資料時為空）。</summary>
    public IReadOnlyList<SegmentationThresholdScanPoint> PrPoints => _detailed?.PrCurve.Points ?? [];
    public double? PrBestF1Threshold => _detailed?.PrCurve.BestF1Threshold;
    public double? PrZeroMissThreshold => _detailed?.PrCurve.ZeroMissThreshold;
    public double CurrentPixelThreshold => _infer.PixelThreshold;

    public bool HasPrCurve { get => _hasPrCurve; private set => SetProperty(ref _hasPrCurve, value); }
    public string DetailedSummary { get => _detailedSummary; private set => SetProperty(ref _detailedSummary, value); }
    public string PrSummary { get => _prSummary; private set => SetProperty(ref _prSummary, value); }
    public string SuggestedThresholdText { get => _suggestedThresholdText; private set => SetProperty(ref _suggestedThresholdText, value); }
    public string AddToTrainResult { get => _addToTrainResult; private set => SetProperty(ref _addToTrainResult, value); }

    public int CaseFilterIndex
    {
        get => _caseFilterIndex;
        set
        {
            if (SetProperty(ref _caseFilterIndex, value))
                RebuildCaseList();
        }
    }

    /// <summary>由建構流程呼叫，建立 P1-3 指令。</summary>
    private void BindEvaluationUpgradeCommands()
    {
        ApplySuggestedThresholdCommand = new RelayCommand(ApplySuggestedThreshold);
        AddSelectedToTrainCommand = new RelayCommand(AddSelectedCasesToTrainSet);
    }

    private List<EvaluationImageSample> BuildDetailedSamples(
        Core.Models.OpenProjectState project,
        CancellationToken token = default,
        VzAiStudio.App.Services.LongOperationHub? hub = null)
    {
        var samples = new List<EvaluationImageSample>();
        var evalCrop = VzAiStudio.Core.Viewing.DynamicCropResolver.FindActive(project, _nodeId);
        var images = VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId);
        int done = 0;
        foreach (var image in images)
        {
            token.ThrowIfCancellationRequested();
            done++;
            hub?.Report($"正在讀取詳細評估資料 影像 {done}/{images.Count}：{image.FileName}", done, Math.Max(1, images.Count), $"影像 {done}/{images.Count}");
            if (evalCrop is { } ec)
            {
                samples.AddRange(VzAiStudio.Core.Viewing.InstanceSampleBuilder.BuildEval(project, _session.Training, _nodeId, ec, image,
                    (w, h) => LoadTrainingCanvas(project, image.Id, w, h), _split, _infer, true));
                continue;
            }
            if (image.Width <= 0 || image.Height <= 0)
                continue;
            var canvas = LoadTrainingCanvas(project, image.Id, image.Width, image.Height);
            ProbabilityMap? map = null;
            if (_session.Training.HasPrediction(project.RootPath, _nodeId, image.Id))
                map = _session.Training.TryLoadPrediction(project.RootPath, _nodeId, image.Id);
            byte[]? gray = null;
            if (map is not null && _infer.MinBackgroundGrayDiff > 0)
                gray = SegmentationPostProcessor.TryLoadGray(project.RootPath, image.Id, map.Width, map.Height);
            samples.Add(new EvaluationImageSample
            {
                ImageId = image.Id,
                FileName = image.FileName,
                InTrainSet = _split.TrainImageIds.Contains(image.Id),
                InTestSet = _split.TestImageIds.Contains(image.Id),
                Width = image.Width,
                Height = image.Height,
                GroundTruth = canvas.Defect,
                Ignore = canvas.Ignore,
                Probability = map,
                Gray = gray
            });
        }

        return samples;
    }

    /// <summary>重新計算三層級指標、PR 曲線與誤判清單（全部來自真實標注與真實推理快取）。</summary>
    private void RefreshDetailedEvaluation()
    {
        var project = _session.ActiveProject;
        if (project is null)
            return;
        _infer.FeatureThresholds = FeatureRows.ToList();
        var samples = BuildDetailedSamples(project);
        ApplyDetailedEvaluation(SegmentationEvaluationEngine.EvaluateDetailed(samples, _infer));
    }

    /// <summary>把已在背景算好的詳細評估結果套用到畫面（必須在 UI 執行緒呼叫）。</summary>
    private void ApplyDetailedEvaluation(SegmentationDetailedEvaluation detailed)
    {
        _detailed = detailed;

        if (!_detailed.HasData)
        {
            DetailedSummary = "尚無評估資料";
            PrSummary = "尚無評估資料";
            SuggestedThresholdText = "尚無建議閾值";
            HasPrCurve = false;
            EvalCases.Clear();
            RequestRefreshPrCurve?.Invoke();
            return;
        }

        var im = _detailed.ImageLevel;
        var px = _detailed.PixelLevel;
        var ob = _detailed.ObjectLevel;
        DetailedSummary =
            $"評估影像 {_detailed.EvaluatedImages} 張（目前像素閾值 {_detailed.PixelThreshold:0.00}）" +
            (_detailed.ImagesWithoutPrediction > 0 ? $"；{_detailed.ImagesWithoutPrediction} 張沒有推理快取，未列入" : "") + "\n" +
            $"圖級混淆矩陣：TP {im.TruePositive}／FP {im.FalsePositive}／TN {im.TrueNegative}／FN {im.FalseNegative}\n" +
            $"圖級：精確率 {PixelMetricCalculator.FormatPercent(im.PrecisionAvailable, im.Precision, im.PrecisionUnavailableReason)}／召回率 {PixelMetricCalculator.FormatPercent(im.RecallAvailable, im.Recall, im.RecallUnavailableReason)}／F1 {im.F1:P1}／漏檢率 {im.MissRate:P1}／過殺率 {im.OverkillRate:P1}\n" +
            $"像素級：IoU {PixelMetricCalculator.FormatPercent(px.IoUAvailable, px.IoU, px.IoUUnavailableReason)}／Dice {PixelMetricCalculator.FormatPercent(px.DiceAvailable, px.Dice, px.DiceUnavailableReason)}／精確率 {PixelMetricCalculator.FormatPercent(px.PrecisionAvailable, px.Precision, px.PrecisionUnavailableReason)}／召回率 {PixelMetricCalculator.FormatPercent(px.RecallAvailable, px.Recall, px.RecallUnavailableReason)}（TP {px.TruePositive}、FP {px.FalsePositive}、FN {px.FalseNegative}，忽略 {px.IgnoredPixels} 像素）\n" +
            $"目標級：真實目標 {ob.GroundTruthObjects}／檢出 {ob.DetectedObjects}／漏檢 {ob.MissedObjects}／誤報 {ob.FalseAlarmObjects}；檢出率（召回） {PixelMetricCalculator.FormatPercent(ob.RecallAvailable, ob.Recall, ob.RecallUnavailableReason)}／精確率 {PixelMetricCalculator.FormatPercent(ob.PrecisionAvailable, ob.Precision, ob.PrecisionUnavailableReason)}（配對 IoU ≥ {ob.MatchIou:0.0#} 或實質重疊）" +
            (im.RecallAvailable ? "" : "\n圖級正確張數只代表 OK／NG 判定一致；沒有 NG 標註時召回率無法計算，不能把全對當成缺陷都檢出。");

        var pr = _detailed.PrCurve;
        HasPrCurve = pr.HasData && pr.Points.Count > 0;
        PrSummary = HasPrCurve
            ? $"PR 曲線：{pr.Points.Count} 個真實掃描點（閾值 0.05～0.95），AP（梯形積分）＝{pr.AveragePrecision:0.###}"
            : "尚無評估資料";
        string best = pr.BestF1Threshold is { } b ? $"最佳 F1 建議閾值 {b:0.00}（F1 {pr.BestF1:P1}）" : "無最佳 F1 建議閾值（評估資料中沒有 NG 樣本）";
        string zero = pr.ZeroMissThreshold is { } z ? $"零漏檢下最低過殺閾值 {z:0.00}（過殺率 {pr.ZeroMissOverkillRate:P1}）" : "掃描範圍內沒有零漏檢的閾值";
        SuggestedThresholdText = HasPrCurve ? best + "；" + zero : "尚無建議閾值";
        RebuildCaseList();
        RequestRefreshPrCurve?.Invoke();
        if (_detailed is not null && _detailed.HasData) SyncDetailedEvaluationToActiveVersion(_detailed);
    }

    private void RebuildCaseList()
    {
        var selected = EvalCases.Where(c => c.IsSelected).Select(c => c.ImageId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        EvalCases.Clear();
        if (_detailed is null || !_detailed.HasData)
            return;
        foreach (var row in _detailed.Cases)
        {
            bool keep = _caseFilterIndex switch
            {
                1 => row.Kind is SegmentationEvalCaseKind.Miss or SegmentationEvalCaseKind.FalseAlarm,
                2 => row.Kind == SegmentationEvalCaseKind.Miss,
                3 => row.Kind == SegmentationEvalCaseKind.FalseAlarm,
                4 => row.Kind == SegmentationEvalCaseKind.LowConfidence || row.NearThreshold,
                _ => true
            };
            if (!keep)
                continue;
            EvalCases.Add(new SegmentationEvalCaseItem
            {
                ImageId = row.ImageId,
                IsSelected = selected.Contains(row.ImageId),
                FileName = row.FileName,
                KindName = row.KindName + (row.NearThreshold && row.Kind != SegmentationEvalCaseKind.LowConfidence ? "（低信心）" : ""),
                GroundTruthState = row.GroundTruthState,
                PredictedState = row.PredictedState,
                MaxScoreText = row.MaxForegroundScore < 0 ? "—" : row.MaxForegroundScore.ToString("0.###"),
                PixelIoUText = row.PixelIoU.ToString("0.###"),
                ObjectsText = $"{row.DetectedObjects}／{row.GroundTruthObjects}",
                TrainSetText = row.InTrainSet ? "是" : "否"
            });
        }
    }

    private void ApplySuggestedThreshold()
    {
        var pr = _detailed?.PrCurve;
        if (pr is null || !pr.HasData || pr.BestF1Threshold is not { } best)
        {
            StatusText = "尚無建議閾值可套用。請先執行推理並重新評估。";
            return;
        }

        var project = RequireProject();
        PixelThreshold = best;
        _infer.Clamp();
        _session.Training.SaveThresholds(project.RootPath, _nodeId, _infer);
        int ok = 0;
        foreach (var image in VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId))
        {
            if (!_session.Training.HasPrediction(project.RootPath, _nodeId, image.Id))
                continue;
            _session.Training.RecalcFromCache(project.RootPath, _nodeId, image.Id, _infer);
            ok++;
        }

        Evaluate();
        StatusText = $"已套用最佳 F1 建議像素閾值 {best:0.00}，並依新閾值重算 {ok} 張（未重跑推理）。";
    }

    private void AddSelectedCasesToTrainSet()
    {
        var project = RequireProject();
        var ids = EvalCases.Where(c => c.IsSelected).Select(c => VzAiStudio.Core.Viewing.InstancePredictionStore.OriginId(c.ImageId)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Count == 0)
        {
            AddToTrainResult = "尚未勾選任何樣本。";
            StatusText = AddToTrainResult;
            return;
        }

        // 以磁碟上最新的劃分為準，避免覆蓋其他地方剛做的修改。
        _split = _session.Training.LoadSplitOrDefault(project.RootPath, _nodeId);
        int added = SegmentationEvaluationEngine.AddImagesToTrainSet(_split, ids);
        if (added > 0)
            _session.Training.SaveSplit(project.RootPath, _split);
        RefreshSplitSummary();
        foreach (var c in EvalCases)
            c.IsSelected = false;
        int skipped = ids.Count - added;
        AddToTrainResult = $"已將 {added} 張加入訓練集（勾選 {ids.Count} 張，其中 {skipped} 張原本已在訓練集，未重複加入）。目前{SplitSummary}。";
        StatusText = AddToTrainResult;
        RefreshDetailedEvaluation();
    }
}

/// <summary>P1-3：誤判與低信心清單的一列（可勾選）。</summary>
public sealed class SegmentationEvalCaseItem : ViewModelBase
{
    private bool _isSelected;
    public string ImageId { get; set; } = "";
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }
    public string FileName { get; set; } = "";
    public string KindName { get; set; } = "";
    public string GroundTruthState { get; set; } = "";
    public string PredictedState { get; set; } = "";
    public string MaxScoreText { get; set; } = "";
    public string PixelIoUText { get; set; } = "";
    public string ObjectsText { get; set; } = "";
    public string TrainSetText { get; set; } = "";
}
