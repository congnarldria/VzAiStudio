using System.Collections.ObjectModel;
using System.Windows.Input;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.ViewModels;

/// <summary>P1-7：模型版本清單顯示列（包裝真實快照中繼資料）。</summary>
public sealed class ModelVersionRowItem
{
    public ModelVersionRowItem(ModelVersionSnapshot snapshot, bool isActive)
    {
        Snapshot = snapshot;
        IsActive = isActive;
    }

    public ModelVersionSnapshot Snapshot { get; }
    public bool IsActive { get; }

    public string VersionId => Snapshot.VersionId;
    public string ActiveText => IsActive ? "● 活躍" : "";
    public string CreatedAtText => Snapshot.CreatedAt.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss");

    public string SourceText
    {
        get
        {
            if (!Snapshot.IsResume)
                return "從頭訓練";
            return Snapshot.ReplayEnabled
                ? $"續訓＋回放({Snapshot.ReplayedOldSampleCount})"
                : "續訓";
        }
    }

    public string DatasetFingerprintShort => Snapshot.DatasetFingerprintShort;
    public string SamplesText => $"訓{Snapshot.TrainSampleCount}/驗{Snapshot.ValidationSampleCount} (NG {Snapshot.ForegroundSampleCount}/OK {Snapshot.OkSampleCount})";
    public string ElapsedText => $"{Snapshot.TrainingElapsedMs:0} ms";
    public string BestLossText => $"{Snapshot.BestLoss:0.####}";
    public string BestEpochText => $"Ep {Snapshot.BestEpoch}/{Snapshot.EpochsFinished}" + (Snapshot.UsedEma ? " (EMA)" : "");

    public string KeyMetricText
    {
        get
        {
            if (Snapshot.PixelIoU.HasValue || Snapshot.ImageF1.HasValue)
            {
                var parts = new List<string>();
                if (Snapshot.PixelIoU.HasValue) parts.Add($"IoU {Snapshot.PixelIoU.Value:P1}");
                if (Snapshot.PixelDice.HasValue) parts.Add($"Dice {Snapshot.PixelDice.Value:P1}");
                if (Snapshot.ImageF1.HasValue) parts.Add($"F1 {Snapshot.ImageF1.Value:P1}");
                if (Snapshot.ImageMissRate.HasValue) parts.Add($"漏殺 {Snapshot.ImageMissRate.Value:P1}");
                return string.Join(" / ", parts);
            }
            if (Snapshot.BestValDice.HasValue)
                return $"驗Dice {Snapshot.BestValDice.Value:P1}";
            return "—";
        }
    }

    public string DisplayLabel => $"{VersionId} ({DatasetFingerprintShort})" + (IsActive ? " [活躍]" : "");
}

/// <summary>P1-7：監督分割模型版本比較、快照還原與續訓舊樣本回放控制。</summary>
public sealed partial class SegmentationTrainingViewModel
{
    private ModelVersionRowItem? _selectedBaselineVersion;
    private ModelVersionRowItem? _selectedCandidateVersion;
    private string _activeModelVersionText = "尚未有模型版本快照";
    private string _versionComparisonSummary = "請選擇兩個模型版本後點擊「並排比較」。";

    public ObservableCollection<ModelVersionRowItem> ModelVersions { get; } = new();
    public ObservableCollection<ModelParameterChange> VersionParameterChanges { get; } = new();

    public ICommand RefreshModelVersionsCommand { get; private set; } = null!;
    public ICommand CompareModelVersionsCommand { get; private set; } = null!;
    public ICommand RestoreBaselineVersionCommand { get; private set; } = null!;

    // ===== 續訓舊樣本回放綁定 =====

    public bool EnableReplayOnResume
    {
        get => _train.EnableReplayOnResume;
        set
        {
            if (_train.EnableReplayOnResume == value)
                return;
            _train.EnableReplayOnResume = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ReplayOptionsEnabled));
        }
    }

    public bool ReplayOptionsEnabled => _train.EnableReplayOnResume;

    public double ReplayOldSampleRatio
    {
        get => _train.ReplayOldSampleRatio;
        set
        {
            var clamped = double.IsNaN(value) || double.IsInfinity(value) ? 0.5 : Math.Clamp(value, 0.0, 1.0);
            _train.ReplayOldSampleRatio = clamped;
            OnPropertyChanged();
        }
    }

    public int ReplayMinSamples
    {
        get => _train.ReplayMinSamples;
        set
        {
            _train.ReplayMinSamples = Math.Clamp(value, 0, 10000);
            OnPropertyChanged();
        }
    }

    public int ReplaySeed
    {
        get => _train.ReplaySeed;
        set
        {
            _train.ReplaySeed = value;
            OnPropertyChanged();
        }
    }

    // ===== 模型版本比較綁定 =====

    public ModelVersionRowItem? SelectedBaselineVersion
    {
        get => _selectedBaselineVersion;
        set => SetProperty(ref _selectedBaselineVersion, value);
    }

    public ModelVersionRowItem? SelectedCandidateVersion
    {
        get => _selectedCandidateVersion;
        set => SetProperty(ref _selectedCandidateVersion, value);
    }

    public string ActiveModelVersionText
    {
        get => _activeModelVersionText;
        private set => SetProperty(ref _activeModelVersionText, value);
    }

    public string VersionComparisonSummary
    {
        get => _versionComparisonSummary;
        private set => SetProperty(ref _versionComparisonSummary, value);
    }

    /// <summary>由建構子呼叫：載入已保存的續訓回放設定、綁定版本管理指令並載入版本清單。</summary>
    private void InitializeModelVersionAndReplayState(OpenProjectState project)
    {
        var nodeDir = SegmentationTrainingService.NodeDir(project.RootPath, _nodeId);
        var savedReplay = TrainingReplaySettings.TryLoadProjectSettings(nodeDir);
        if (savedReplay is not null)
        {
            _train.EnableReplayOnResume = savedReplay.EnableReplayOnResume;
            _train.ReplayOldSampleRatio = savedReplay.ReplayOldSampleRatio;
            _train.ReplayMinSamples = savedReplay.ReplayMinSamples;
            _train.ReplaySeed = savedReplay.ReplaySeed;
        }

        RefreshModelVersionsCommand = new RelayCommand(RefreshModelVersions);
        CompareModelVersionsCommand = new RelayCommand(CompareSelectedModelVersions);
        RestoreBaselineVersionCommand = new RelayCommand(RestoreSelectedBaselineVersion);
        RefreshModelVersions();
    }

    /// <summary>當續訓且啟用舊樣本回放時，依前版記錄的樣本 ID 載入未包含在本次訓練集中的舊樣本池。</summary>
    private List<SegmentationTrainSample>? BuildReplayPoolIfNeeded(
        OpenProjectState project,
        IReadOnlyList<SegmentationTrainSample> currentSamples)
    {
        if (_train.TrainMode != TrainMode.Resume || !_train.EnableReplayOnResume)
            return null;

        var meta = _session.Training.TryLoadMeta(project.RootPath, _nodeId);
        ModelVersionSnapshot? parent = null;
        if (!string.IsNullOrWhiteSpace(meta?.ActiveVersionId))
            parent = ModelVersionComparisonEngine.TryLoadVersion(project.RootPath, _nodeId, meta.ActiveVersionId);
        parent ??= ModelVersionComparisonEngine.ListVersions(project.RootPath, _nodeId).FirstOrDefault();

        if (parent is null || parent.SampleIds.Count == 0)
            return null;

        var currentIds = new HashSet<string>(currentSamples.Select(s => s.ImageId), StringComparer.Ordinal);
        var neededOldIds = parent.SampleIds.Where(id => !currentIds.Contains(id)).ToList();
        if (neededOldIds.Count == 0)
            return null;

        return BuildSamplesForIds(project, neededOldIds);
    }

    /// <summary>刷新該節點的歷史模型版本清單，並保留或預設選取最近兩個版本供並排比較。</summary>
    private void RefreshModelVersions()
    {
        var project = _session.ActiveProject;
        if (project is null)
            return;

        var prevBaseId = SelectedBaselineVersion?.VersionId;
        var prevCandId = SelectedCandidateVersion?.VersionId;

        var activeId = _session.Training.TryLoadMeta(project.RootPath, _nodeId)?.ActiveVersionId ?? "";
        var versions = ModelVersionComparisonEngine.ListVersions(project.RootPath, _nodeId);

        ModelVersions.Clear();
        foreach (var v in versions)
            ModelVersions.Add(new ModelVersionRowItem(v, string.Equals(v.VersionId, activeId, StringComparison.Ordinal)));

        ActiveModelVersionText = string.IsNullOrWhiteSpace(activeId)
            ? (ModelVersions.Count == 0 ? "尚未有模型版本快照（訓練完成後會自動建立）。" : $"共 {ModelVersions.Count} 個歷史版本")
            : $"目前活躍版本：{activeId}（共 {ModelVersions.Count} 個版本）";

        SelectedBaselineVersion = ModelVersions.FirstOrDefault(r => r.VersionId == prevBaseId)
            ?? (ModelVersions.Count >= 2 ? ModelVersions[1] : ModelVersions.FirstOrDefault());
        SelectedCandidateVersion = ModelVersions.FirstOrDefault(r => r.VersionId == prevCandId)
            ?? ModelVersions.FirstOrDefault();

        if (SelectedBaselineVersion is not null && SelectedCandidateVersion is not null &&
            SelectedBaselineVersion.VersionId != SelectedCandidateVersion.VersionId)
        {
            CompareSelectedModelVersions();
        }
        else if (ModelVersions.Count < 2)
        {
            VersionParameterChanges.Clear();
            VersionComparisonSummary = ModelVersions.Count == 0
                ? "尚無模型版本快照。請先完成訓練，系統會自動保存版本快照與資料指紋。"
                : "目前僅有 1 個模型版本，完成第二次訓練或續訓後即可進行並排比較。";
        }
    }

    /// <summary>比較使用者所選的基準版本 A 與對照版本 B，更新真實差異摘要與參數變更清單。</summary>
    private void CompareSelectedModelVersions()
    {
        if (SelectedBaselineVersion is null || SelectedCandidateVersion is null)
        {
            VersionComparisonSummary = "請先選擇基準版本 A 與對照版本 B。";
            VersionParameterChanges.Clear();
            return;
        }

        var diff = ModelVersionComparisonEngine.Compare(
            SelectedBaselineVersion.Snapshot,
            SelectedCandidateVersion.Snapshot);

        VersionComparisonSummary = diff.SummaryText;
        VersionParameterChanges.Clear();
        foreach (var ch in diff.ParameterChanges)
            VersionParameterChanges.Add(ch);
    }

    /// <summary>安全還原活躍模型至所選的基準版本 A，清除過期推理快取並更新曲線與版本列表。</summary>
    private void RestoreSelectedBaselineVersion()
    {
        if (_busy)
        {
            RequestNotice?.Invoke("模型版本還原", "目前正在執行訓練或推理，請稍候再還原版本。");
            return;
        }

        var project = _session.ActiveProject;
        if (project is null || SelectedBaselineVersion is null)
        {
            RequestNotice?.Invoke("模型版本還原", "請先選擇要還原的基準版本。");
            return;
        }

        var result = ModelVersionComparisonEngine.RestoreVersion(
            project.RootPath,
            _nodeId,
            SelectedBaselineVersion.VersionId,
            _session.Training);

        if (!result.Success)
        {
            RequestNotice?.Invoke("模型版本還原失敗", result.Message);
            StatusText = result.Message;
            return;
        }

        LoadCurves();
        RecommendHint = BuildRecommendHint();
        RefreshModelVersions();
        StatusText = result.Message;
        RequestNotice?.Invoke("模型版本還原完成", result.Message);
    }

    /// <summary>評估完成後，將真實三層級評估指標同步寫回目前活躍模型版本的快照。</summary>
    private void SyncDetailedEvaluationToActiveVersion(SegmentationDetailedEvaluation detailed)
    {
        var project = _session.ActiveProject;
        if (project is null || !detailed.HasData)
            return;

        var activeId = _session.Training.TryLoadMeta(project.RootPath, _nodeId)?.ActiveVersionId;
        if (string.IsNullOrWhiteSpace(activeId))
            return;

        var updated = ModelVersionComparisonEngine.UpdateEvaluationMetrics(project.RootPath, _nodeId, activeId, detailed);
        if (updated is not null)
            RefreshModelVersions();
    }
}
