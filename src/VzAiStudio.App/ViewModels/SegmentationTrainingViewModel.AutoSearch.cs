using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.ViewModels;

/// <summary>P2-3：監督分割訓練視窗的「自動參數搜尋」區塊。</summary>
public sealed partial class SegmentationTrainingViewModel
{
    private double _searchMaxSeconds = 180;
    private int _searchMaxTrials = 6;
    private string _searchLearningRatesText = "";
    private string _searchEpochsText = "";
    private string _searchProgressText = "尚未執行自動參數搜尋。留空候選清單時，會依目前學習率與輪數自動展開小範圍候選。";
    private bool _searchRunning;
    private CancellationTokenSource? _searchCts;
    private AutoHyperparameterTrialResult? _searchBest;

    /// <summary>各組試驗結果列表。</summary>
    public ObservableCollection<AutoHyperparameterTrialResult> SearchTrials { get; } = new();

    public ICommand StartSearchCommand { get; private set; } = null!;
    public ICommand StopSearchCommand { get; private set; } = null!;
    public ICommand ApplyBestSearchCommand { get; private set; } = null!;

    /// <summary>總時間上限（秒）。</summary>
    public double SearchMaxSeconds { get => _searchMaxSeconds; set => SetProperty(ref _searchMaxSeconds, value); }

    /// <summary>最大嘗試組數。</summary>
    public int SearchMaxTrials { get => _searchMaxTrials; set => SetProperty(ref _searchMaxTrials, value); }

    /// <summary>候選學習率（逗號分隔；留空＝依目前學習率自動展開 ×0.5、×1、×2）。</summary>
    public string SearchLearningRatesText { get => _searchLearningRatesText; set => SetProperty(ref _searchLearningRatesText, value); }

    /// <summary>候選輪數（逗號分隔；留空＝依目前輪數自動展開 max(2, 輪數/2)、輪數）。</summary>
    public string SearchEpochsText { get => _searchEpochsText; set => SetProperty(ref _searchEpochsText, value); }

    public string SearchProgressText { get => _searchProgressText; private set => SetProperty(ref _searchProgressText, value); }

    /// <summary>目前訓練參數的基礎學習率（套用最佳參數後會更新）。</summary>
    public double LearningRate
    {
        get => _train.LearningRate;
        set { _train.LearningRate = value; OnPropertyChanged(); }
    }

    private void BindAutoSearchCommands()
    {
        StartSearchCommand = new RelayCommand(() => _ = StartSearchAsync(), () => !_busy && !_searchRunning);
        StopSearchCommand = new RelayCommand(StopSearch, () => _searchRunning);
        ApplyBestSearchCommand = new RelayCommand(ApplyBestSearch, () => !_searchRunning && _searchBest is not null);
    }

    private void StopSearch()
    {
        if (_searchCts is null)
            return;
        LongOperationHub.Shared.RequestStop();
        _searchCts?.Cancel();
        _stopRequested = true;
        SearchProgressText = "正在停止自動參數搜尋，等待目前這一組安全結束…";
    }

    private async Task StartSearchAsync()
    {
        if (_busy || _searchRunning)
            return;
        var project = RequireProject();
        if (_train.Architecture == SegmentationArchitecture.Contrast)
        {
            SearchProgressText = "對比模型需要雙圖參考，目前不支援自動參數搜尋。";
            StatusText = SearchProgressText;
            return;
        }

        var hub = LongOperationHub.Shared;
        if (!hub.TryBegin("自動參數搜尋", "正在準備訓練集與驗證集樣本…", out var hubToken))
        {
            RequestNotice?.Invoke("自動參數搜尋", "已有長時間作業執行中，請等待完成或先按「停止」。");
            return;
        }
        string outcome = "完成";
        _busy = true;
        _searchRunning = true;
        _stopRequested = false;
        _searchBest = null;
        _searchCts = CancellationTokenSource.CreateLinkedTokenSource(hubToken);
        using var stopReg = hubToken.Register(() => _stopRequested = true);
        var token = _searchCts.Token;
        SearchTrials.Clear();
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        SearchProgressText = "正在準備訓練集與驗證集樣本…";
        StatusText = "正在執行自動參數搜尋…";
        try
        {
            var samples = await Task.Run(() => BuildTrainSamples(project));
            token.ThrowIfCancellationRequested();
            var valSamples = await Task.Run(() => BuildValidationSamples(project));
            token.ThrowIfCancellationRequested();
            if (!GrayColorTrainUi.ConfirmIfNeeded(
                    System.Windows.Application.Current?.MainWindow,
                    _train.ChannelMode == ChannelMode.Grayscale,
                    samples.Concat(valSamples).Select(s => s.Channels),
                    _session.Logs))
            {
                outcome = "已取消";
                SearchProgressText = "已取消自動參數搜尋。";
                StatusText = SearchProgressText;
                return;
            }

            var lrList = AutoHyperparameterSearchService.ParseNumberList(SearchLearningRatesText);
            var epochNumbers = AutoHyperparameterSearchService.ParseNumberList(SearchEpochsText);
            var request = new AutoHyperparameterSearchRequest
            {
                Project = project,
                NodeId = _nodeId,
                BaseTrainConfig = _train,
                BaseInferConfig = _infer,
                TrainSamples = samples,
                ValidationSamples = valSamples,
                LearningRates = lrList,
                Epochs = epochNumbers?.Select(v => (int)Math.Round(v)).ToList(),
                MaxTotalSeconds = SearchMaxSeconds,
                MaxTrials = SearchMaxTrials
            };

            var reporter = new Progress<AutoHyperparameterSearchProgress>(p =>
            {
                // Progress 是非同步回報，晚到的訊息不可蓋掉最終結果。
                if (!_searchRunning) return;
                SearchProgressText = p.Message;
                StatusText = p.Message;
                hub.Report(p.Message, Math.Max(0, p.CurrentTrial - 1), p.TotalTrials, $"第 {p.CurrentTrial}/{p.TotalTrials} 組");
            });

            var service = new AutoHyperparameterSearchService(_session.Training);
            var result = await Task.Run(() => service.Search(request, token, reporter));

            foreach (var t in result.Trials)
                SearchTrials.Add(t);
            _searchBest = result.BestTrial;
            SearchProgressText = result.SummaryText;
            StatusText = result.SummaryText;
            outcome = result.Cancelled || token.IsCancellationRequested ? "已停止" : result.Success ? "完成" : "失敗";
        }
        catch (OperationCanceledException)
        {
            outcome = "已停止";
            SearchProgressText = "自動參數搜尋已停止。";
            StatusText = SearchProgressText;
        }
        catch (Exception ex)
        {
            outcome = "失敗";
            _session.Logs.Error("自動參數搜尋", "自動參數搜尋發生例外：" + ex.Message, ex);
            SearchProgressText = "自動參數搜尋失敗：" + ex.Message;
            StatusText = SearchProgressText;
        }
        finally
        {
            _searchCts?.Dispose();
            _searchCts = null;
            _searchRunning = false;
            _busy = false;
            hub.Finish(outcome, SearchProgressText);
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>將最佳組的學習率、輪數與最佳像素閾值寫回目前訓練參數與推論閾值。</summary>
    private void ApplyBestSearch()
    {
        if (_searchBest is not { Status: AutoHyperparameterTrialStatus.Success } best)
        {
            SearchProgressText = "目前沒有可套用的最佳組合，請先完成自動參數搜尋。";
            return;
        }

        _train.LearningRate = best.LearningRate;
        _train.Epochs = best.Epochs;
        _infer.PixelThreshold = best.BestPixelThreshold;
        OnPropertyChanged(nameof(LearningRate));
        OnPropertyChanged(nameof(Epochs));
        OnPropertyChanged(nameof(PixelThreshold));
        try
        {
            var project = RequireProject();
            _session.Training.SaveThresholds(project.RootPath, _nodeId, _infer);
        }
        catch (Exception ex)
        {
            SearchProgressText = "已套用最佳參數，但儲存推論閾值失敗：" + ex.Message;
            return;
        }

        string msg = string.Create(CultureInfo.InvariantCulture,
            $"已套用最佳參數：學習率 {best.LearningRate:0.######}、輪數 {best.Epochs}、像素閾值 {best.BestPixelThreshold:0.00}（第 {best.TrialIndex} 組，驗證集像素 F1 {best.ValidationPixelF1 * 100:0.00}%）。");
        SearchProgressText = msg;
        StatusText = msg;
    }
}
