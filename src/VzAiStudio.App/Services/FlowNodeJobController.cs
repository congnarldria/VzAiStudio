using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Services;

/// <summary>
/// 流程列訓練／推論作業控制器。分割節點直接重用 <see cref="SegmentationTrainingViewModel"/> 的既有指令，
/// 不另寫一套訓練或推論流程。
/// </summary>
public sealed class FlowNodeJobController
{
    private readonly Dictionary<string, SegmentationTrainingViewModel> _segmentVms = new(StringComparer.OrdinalIgnoreCase);
    private StudioSession? _session;
    private string? _projectRoot;

    /// <summary>作業狀態或預估依據變更時通知畫面刷新。</summary>
    public event Action? Changed;

    /// <summary>需要跳出說明對話框時通知主視窗。</summary>
    public event Action<string, string>? RequestNotice;

    /// <summary>切換目前工作階段；專案關閉時清掉快取的訓練狀態。</summary>
    public void Bind(StudioSession session)
    {
        string? root = session.ActiveProject?.RootPath;
        if (!ReferenceEquals(_session, session) ||
            !string.Equals(_projectRoot, root, StringComparison.OrdinalIgnoreCase))
        {
            _segmentVms.Clear();
            _session = session;
            _projectRoot = root;
        }
    }

    /// <summary>若流程列已經為這個節點建立訓練狀態，回傳它。</summary>
    public bool TryGetSegmentationViewModel(string nodeId, out SegmentationTrainingViewModel vm) =>
        _segmentVms.TryGetValue(nodeId, out vm!);

    /// <summary>若內嵌工作區已建立同一節點的狀態，改用同一份，避免兩套路徑。</summary>
    public void AttachSegmentationViewModel(SegmentationTrainingViewModel vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        if (_segmentVms.TryGetValue(vm.NodeId, out var existing) && !ReferenceEquals(existing, vm))
            existing.JobProgressChanged -= OnVmProgress;
        _segmentVms[vm.NodeId] = vm;
        vm.JobProgressChanged -= OnVmProgress;
        vm.JobProgressChanged += OnVmProgress;
        vm.RequestNotice -= OnVmNotice;
        vm.RequestNotice += OnVmNotice;
        Changed?.Invoke();
    }

    /// <summary>取得或建立分割節點的訓練狀態。必須已開啟專案。</summary>
    public SegmentationTrainingViewModel GetOrCreateSegmentationViewModel(string nodeId)
    {
        if (_session?.ActiveProject is null)
            throw new InvalidOperationException("請先開啟專案。");
        if (_segmentVms.TryGetValue(nodeId, out var existing))
            return existing;

        var vm = new SegmentationTrainingViewModel(_session, nodeId);
        AttachSegmentationViewModel(vm);
        return vm;
    }

    /// <summary>查詢單一節點在流程列上的圖示、進度與 tooltip 狀態。</summary>
    public FlowNodeJobVisual Query(FlowNodeRecord node)
    {
        var visual = new FlowNodeJobVisual
        {
            NodeId = node.Id,
            TypeId = node.TypeId,
            ShowIcons = FlowNodeJobReadiness.ShowsJobIcons(node.TypeId)
        };

        if (!visual.ShowIcons)
            return visual;

        if (!node.Enabled)
        {
            visual.TrainEnabled = false;
            visual.InferEnabled = false;
            visual.TrainToolTip = "此節點已停用（Bypass），不能開始訓練。";
            visual.InferToolTip = "此節點已停用（Bypass），不能執行推論。";
            return visual;
        }

        if (_session?.ActiveProject is null)
        {
            visual.TrainToolTip = "請先開啟或建立專案，才能訓練。";
            visual.InferToolTip = "請先開啟或建立專案，才能推論。";
            return visual;
        }

        if (!FlowNodeJobReadiness.SupportsStripJobs(node.TypeId))
        {
            visual.TrainToolTip = "此模組的流程列訓練捷徑尚未接上既有指令。請從訓練視窗操作。";
            visual.InferToolTip = "此模組的流程列推論捷徑尚未接上既有指令。請從訓練視窗操作。";
            return visual;
        }

        return QuerySegmentation(node, visual);
    }

    /// <summary>目前正在跑的分割訓練或推論。進度與剩餘時間直接取自 <see cref="LongOperationHub"/>。</summary>
    public FlowNodeJobVisual? ActiveJob()
    {
        var hub = LongOperationHub.Shared;
        if (!hub.HasActiveOperation)
            return null;

        foreach (var vm in _segmentVms.Values)
        {
            if (!vm.IsBusy)
                continue;
            bool training = IsTrainOperation(hub.OperationName);
            bool inferring = IsInferOperation(hub.OperationName);
            if (!training && !inferring)
                continue;
            return new FlowNodeJobVisual
            {
                NodeId = vm.NodeId,
                TypeId = "segment",
                ShowIcons = true,
                IsTraining = training,
                IsInferring = inferring,
                ProgressPercent = hub.IsIndeterminate ? 0 : hub.Percent,
                RemainingText = hub.RemainingText,
                StepText = hub.StatusText,
                ProgressCaption = BuildProgressCaption(hub)
            };
        }

        return null;
    }

    /// <summary>開始訓練：走既有 StartTrainCommand。</summary>
    public void StartTrain(string nodeId)
    {
        var vm = GetOrCreateSegmentationViewModel(nodeId);
        if (vm.StartTrainCommand.CanExecute(null))
            vm.StartTrainCommand.Execute(null);
        else
            RequestNotice?.Invoke("開始訓練", "目前無法開始訓練。可能已有作業在執行。");
    }

    /// <summary>執行推論：走既有 InferCommand。</summary>
    public void StartInfer(string nodeId)
    {
        var vm = GetOrCreateSegmentationViewModel(nodeId);
        if (vm.InferCommand.CanExecute(null))
            vm.InferCommand.Execute(null);
        else
            RequestNotice?.Invoke("執行推論", "目前無法執行推論。可能已有作業在執行。");
    }

    /// <summary>停止目前作業：走既有 StopTrainCommand（同一停止旗標也會中止推論）。</summary>
    public void Stop(string nodeId)
    {
        if (_segmentVms.TryGetValue(nodeId, out var vm) && vm.StopTrainCommand.CanExecute(null))
            vm.StopTrainCommand.Execute(null);
    }

    private FlowNodeJobVisual QuerySegmentation(FlowNodeRecord node, FlowNodeJobVisual visual)
    {
        var project = _session!.ActiveProject!;
        var vm = _segmentVms.TryGetValue(node.Id, out var existing) ? existing : null;
        var hub = LongOperationHub.Shared;
        bool busy = vm?.IsBusy == true;
        bool training = busy && IsTrainOperation(hub.OperationName);
        bool inferring = busy && IsInferOperation(hub.OperationName);
        bool otherBusy = (hub.HasActiveOperation || IsAnyBusy()) && !busy;

        visual.IsTraining = training;
        visual.IsInferring = inferring;
        if (training || inferring)
        {
            visual.ProgressPercent = hub.IsIndeterminate ? 0 : hub.Percent;
            visual.RemainingText = hub.RemainingText;
            visual.StepText = hub.StatusText;
            visual.ProgressCaption = BuildProgressCaption(hub);
        }

        int imageCount = FlowNodeImageScopes.ImagesFor(project, node.Id).Count();
        var labels = _session.Segmentations.PeekOrDefault(project.RootPath, node.Id);
        int labeled = FlowNodeJobReadiness.CountLabeledSegmentationImages(labels);
        bool hasModel = FlowNodeJobReadiness.HasSegmentationModel(project.RootPath, node.Id);
        var timing = FlowNodeJobReadiness.ReadSegmentationTiming(_session.Training, project.RootPath, node.Id);
        int epochs = vm?.Epochs ?? 20;
        double? trainMs = FlowNodeTimeEstimator.EstimateTrainMs(timing.TotalMs, timing.LastEpochs, timing.EpochAvgMs, epochs);
        double perImage = timing.ImageAvgMs > 0 ? timing.ImageAvgMs : (vm?.LastMeasuredInferMs ?? 0);
        double? inferMs = FlowNodeTimeEstimator.EstimateInferMs(perImage, imageCount);
        visual.TrainEstimateText = FlowNodeTimeEstimator.FormatEstimate(trainMs);
        visual.InferEstimateText = FlowNodeTimeEstimator.FormatEstimate(inferMs);

        if (training)
        {
            visual.TrainEnabled = true;
            visual.TrainIsStop = true;
            visual.TrainToolTip = "停止訓練 — 走既有停止訓練邏輯。";
            visual.InferEnabled = false;
            visual.InferToolTip = "訓練進行中，不能同時執行推論。";
            return visual;
        }

        if (inferring)
        {
            visual.InferEnabled = true;
            visual.InferIsStop = true;
            visual.InferToolTip = "停止推論 — 中止目前這批推論。";
            visual.TrainEnabled = false;
            visual.TrainToolTip = "推論進行中，不能同時開始訓練。";
            return visual;
        }

        if (busy)
        {
            visual.TrainEnabled = false;
            visual.InferEnabled = false;
            visual.TrainToolTip = "此節點正在執行其他作業，完成後才能開始訓練。";
            visual.InferToolTip = "此節點正在執行其他作業，完成後才能執行推論。";
            return visual;
        }

        if (otherBusy)
        {
            visual.TrainEnabled = false;
            visual.InferEnabled = false;
            visual.TrainToolTip = "已有長時間作業執行中，完成或停止後才能開始。";
            visual.InferToolTip = visual.TrainToolTip;
            return visual;
        }

        if (imageCount == 0)
        {
            visual.TrainEnabled = false;
            visual.InferEnabled = false;
            visual.TrainToolTip = "圖庫沒有影像，無法開始訓練。";
            visual.InferToolTip = "圖庫沒有影像，無法執行推論。";
            return visual;
        }

        if (labeled == 0)
        {
            visual.TrainEnabled = false;
            visual.TrainToolTip = "沒有已標注影像（OK 或 NG），無法開始訓練。";
        }
        else
        {
            visual.TrainEnabled = true;
            visual.TrainToolTip = $"開始訓練 — 與訓練面板「開始訓練」相同。預估耗時：{visual.TrainEstimateText}。";
        }

        if (!hasModel)
        {
            visual.InferEnabled = false;
            visual.InferToolTip = "尚未訓練模型，無法執行推論。";
        }
        else
        {
            visual.InferEnabled = true;
            visual.InferToolTip = $"執行推論 — 與訓練面板「全資料夾推論」相同。預估耗時：{visual.InferEstimateText}（單張耗時 × {imageCount} 張）。";
        }

        return visual;
    }

    private bool IsAnyBusy()
    {
        foreach (var vm in _segmentVms.Values)
        {
            if (vm.IsBusy)
                return true;
        }

        return false;
    }

    private static bool IsTrainOperation(string operationName) =>
        operationName.Contains("訓練", StringComparison.Ordinal);

    private static bool IsInferOperation(string operationName) =>
        operationName.Contains("推論", StringComparison.Ordinal) ||
        operationName.Contains("推理", StringComparison.Ordinal);

    private static string BuildProgressCaption(LongOperationHub hub)
    {
        string percent = string.IsNullOrWhiteSpace(hub.PercentText) ? "" : hub.PercentText;
        string remain = string.IsNullOrWhiteSpace(hub.RemainingText) ? "預估剩餘：估算中…" : hub.RemainingText;
        return $"{hub.OperationName} {percent}  {remain}  {hub.StatusText}".Trim();
    }

    private void OnVmProgress() => Changed?.Invoke();

    private void OnVmNotice(string title, string message) => RequestNotice?.Invoke(title, message);
}

/// <summary>流程列單一節點的訓練／推論圖示狀態。</summary>
public sealed class FlowNodeJobVisual
{
    public string NodeId { get; set; } = "";
    public string TypeId { get; set; } = "";
    public bool ShowIcons { get; set; }
    public bool TrainEnabled { get; set; }
    public bool InferEnabled { get; set; }
    public bool TrainIsStop { get; set; }
    public bool InferIsStop { get; set; }
    public bool IsTraining { get; set; }
    public bool IsInferring { get; set; }
    public double ProgressPercent { get; set; }
    public string RemainingText { get; set; } = "";
    public string StepText { get; set; } = "";
    public string ProgressCaption { get; set; } = "";
    public string TrainToolTip { get; set; } = "";
    public string InferToolTip { get; set; } = "";
    public string TrainEstimateText { get; set; } = FlowNodeTimeEstimator.NoEstimateText;
    public string InferEstimateText { get; set; } = FlowNodeTimeEstimator.NoEstimateText;
}
