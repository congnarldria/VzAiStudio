using System.Windows;
using System.Windows.Input;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.ViewModels;

/// <summary>非監督工作台的 PatchCore 參數與建模流程。</summary>
public sealed partial class AnomalyWorkbenchViewModel
{
    private PatchCoreConfig _patch = new();
    private bool _trainedWithPatchCore;
    private string _inferDeviceMessage = "";

    private int PatchCoreIndex => _typeId == "unsuper-segment" ? 2 : 1;
    private int EfficientAdIndex => _typeId == "unsuper-segment" ? 3 : 2;
    private bool IsPatchCoreSelected => TrainPanelVisibility == Visibility.Visible && ModelModeIndex == PatchCoreIndex;
    private bool IsEfficientAdSelected => TrainPanelVisibility == Visibility.Visible && ModelModeIndex == EfficientAdIndex;
    private bool UsesNativeChannelModel => _trainedWithPatchCore || _trainedWithEfficientAd;

    public Visibility PatchCorePanelVisibility => IsPatchCoreSelected ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EfficientAdPanelVisibility => IsEfficientAdSelected ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IterativePanelVisibility => IsPatchCoreSelected ? Visibility.Collapsed : TrainPanelVisibility;
    public Visibility LegacyArchitectureVisibility => IsPatchCoreSelected || IsEfficientAdSelected ? Visibility.Collapsed : IterativePanelVisibility;
    public Visibility LegacySegPanelVisibility => IsPatchCoreSelected || IsEfficientAdSelected ? Visibility.Collapsed : LogicPanelVisibility;
    public Visibility EfficientAdTrainButtonHintVisibility => IsEfficientAdSelected && EfficientAdSupport.FindTeacher(_ead) is null && _ead.ModelSize != EfficientAdConfig.TestSize ? Visibility.Visible : Visibility.Collapsed;

    public string[] PatchBackboneNames { get; } = ["ResNet18（快速，預設）", "WideResNet50（較重，建議用 GPU）"];
    public int PatchBackboneIndex
    {
        get => _patch.Backbone == PatchCoreConfig.WideResNet50 ? 1 : 0;
        set
        {
            _patch.Backbone = value == 1 ? PatchCoreConfig.WideResNet50 : PatchCoreConfig.ResNet18;
            _patch.BackboneWeightsPath = null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PatchWeightsStatus));
        }
    }
    public double PatchCoresetRatio { get => _patch.CoresetRatio; set { _patch.CoresetRatio = value; OnPropertyChanged(); } }
    public int PatchMaxMemoryBank { get => _patch.MaxMemoryBank; set { _patch.MaxMemoryBank = value; OnPropertyChanged(); } }
    public int PatchInputWidth { get => _patch.InputWidth; set { _patch.InputWidth = value; OnPropertyChanged(); } }
    public int PatchInputHeight { get => _patch.InputHeight; set { _patch.InputHeight = value; OnPropertyChanged(); } }

    public string PatchWeightsStatus
    {
        get
        {
            var found = PatchCoreSupport.FindBackbone(_patch);
            return found is null ? PatchCoreSupport.MissingBackboneMessage(_patch) : "骨幹權重：" + found;
        }
    }

    public ICommand MarkAllOkCommand => _markAllOk ??= new RelayCommand(MarkAllOk);
    public ICommand BrowsePatchWeightsCommand => _browsePatch ??= new RelayCommand(BrowsePatchWeights);
    public ICommand ClearPatchWeightsCommand => _clearPatch ??= new RelayCommand(() => SetPatchWeights(null));
    private ICommand? _markAllOk, _browsePatch, _clearPatch;

    private void NotifyModelModeChanged()
    {
        foreach (var n in new[] { nameof(PatchCorePanelVisibility), nameof(EfficientAdPanelVisibility), nameof(IterativePanelVisibility), nameof(LegacyArchitectureVisibility), nameof(LegacySegPanelVisibility), nameof(PatchWeightsStatus), nameof(EfficientAdWeightsStatus), nameof(EfficientAdTrainButtonHintVisibility), nameof(ScoreMax) })
            OnPropertyChanged(n);
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private void LoadPatchCoreState(PatchCoreConfig? saved)
    {
        bool seg = _typeId == "unsuper-segment";
        ModelModeNames = seg ? ["快速重建模式（預設）", "高精度 DRAEM 雙子網路（Perlin 合成異常）", "PatchCore 良品記憶庫", "EfficientAD"] : ["重建自編碼器（預設）", "PatchCore 良品記憶庫", "EfficientAD"];
        OnPropertyChanged(nameof(ModelModeNames));
        var info = ReadPatchInfo();
        if (saved is not null) _patch = saved;
        else if (info is not null)
            _patch = new PatchCoreConfig { Backbone = info.Backbone == PatchCoreConfig.WideResNet50 ? info.Backbone : PatchCoreConfig.ResNet18, CoresetRatio = info.CoresetRatio > 0 ? info.CoresetRatio : 0.1 };
        if (!seg && info is not null) ModelModeIndex = PatchCoreIndex;
        _trainedWithPatchCore = info is not null;
        if (info is not null) ResultText = "目前模型：PatchCore。" + info.Describe();
        LoadEfficientAdState(null);
        NotifyModelModeChanged();
    }

    private PatchCoreModelInfo? ReadPatchInfo()
    {
        var root = _session.ActiveProject!.RootPath;
        return _typeId == "unsuper-segment"
            ? PatchCoreSupport.ReadModelInfo(UnsupervisedSegTrainingService.NodeDir(root, _nodeId), StudioFormat.UnsuperSegWeightsFileName)
            : PatchCoreSupport.ReadModelInfo(UnsupervisedClsTrainingService.NodeDir(root, _nodeId), StudioFormat.UnsuperClsWeightsFileName);
    }

    private void SetPatchWeights(string? path)
    {
        _patch.BackboneWeightsPath = path;
        OnPropertyChanged(nameof(PatchWeightsStatus));
    }

    private void BrowsePatchWeights()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "選擇 PatchCore 骨幹權重", Filter = "PatchCore 骨幹權重 (*.vzbb)|*.vzbb", CheckFileExists = true };
        if (dlg.ShowDialog() == true) SetPatchWeights(dlg.FileName);
    }

    private Dictionary<string, UnsupervisedImageRecord> PatchLabels(out Action save)
    {
        var project = _session.ActiveProject!;
        if (_typeId == "unsuper-segment")
        {
            var doc = _session.UnsuperSegs.LoadOrCreate(project, _nodeId);
            save = () => _session.UnsuperSegs.Save(project.RootPath, doc);
            return doc.Images;
        }
        var cls = _session.UnsuperClses.LoadOrCreate(project, _nodeId);
        save = () => _session.UnsuperClses.Save(project.RootPath, cls);
        return cls.Images;
    }

    private void MarkAllOk()
    {
        if (_busy) { StatusText = "作業執行中，請稍後再標記。"; return; }
        var labels = PatchLabels(out var save);
        int count = 0;
        foreach (var img in _session.ActiveProject!.Catalog.Images)
        {
            if (labels.TryGetValue(img.Id, out var rec) && (rec.Status != UnsupervisedImageStatus.Unlabeled || rec.HasDefectMask)) continue;
            labels[img.Id] = new UnsupervisedImageRecord { ImageId = img.Id, Status = UnsupervisedImageStatus.Ok };
            count++;
        }
        if (count > 0) save();
        StatusText = $"已將 {count} 張未標注影像標為 OK。";
    }

    private void TrainPatchCore(CancellationToken token, LongOperationHub hub)
    {
        var project = _session.ActiveProject!;
        var patch = new PatchCoreConfig
        {
            Backbone = _patch.Backbone, BackboneWeightsPath = _patch.BackboneWeightsPath, CoresetRatio = _patch.CoresetRatio,
            MaxMemoryBank = _patch.MaxMemoryBank, FeatureDim = _patch.FeatureDim, InputWidth = _patch.InputWidth, InputHeight = _patch.InputHeight,
            ThresholdMargin = _patch.ThresholdMargin
        };
        patch.Clamp();
        void Fail(string message) { _session.Logs.Info("PatchCore：" + message); StatusText = message; RequestNotice?.Invoke("PatchCore", message); }
        if (PatchCoreSupport.FindBackbone(patch) is null) { Fail(PatchCoreSupport.MissingBackboneMessage(patch)); return; }

        var labels = PatchLabels(out _);
        var okImages = project.Catalog.Images.Where(i => labels.TryGetValue(i.Id, out var r) && r.Status == UnsupervisedImageStatus.Ok && !r.HasDefectMask).ToList();
        if (okImages.Count == 0) { Fail("PatchCore 只使用已標為 OK 的影像。請先把良品影像標為 OK。"); return; }

        var samples = new List<UnsupervisedTrainSample>();
        foreach (var img in okImages)
        {
            token.ThrowIfCancellationRequested();
            hub.Report($"正在載入 OK 圖 {samples.Count + 1}/{okImages.Count}", samples.Count, okImages.Count, $"{samples.Count + 1}/{okImages.Count}");
            var rgb = LoadRgb(img.Id);
            samples.Add(new UnsupervisedTrainSample { ImageId = img.Id, Width = rgb.Width, Height = rgb.Height, Channels = rgb.ModelChannels, Image = rgb.ModelBytes, Status = UnsupervisedImageStatus.Ok });
        }
        if (!ConfirmMixedFormatOnUi(samples.Select(s => s.Channels), modelIsGrayscale: false))
            return;
        hub.Report("正在載入 PatchCore 骨幹權重…", 0, 0, "", force: true);
        var device = (ComputeDeviceMode)Math.Clamp(DeviceModeIndex, 0, 2);
        Func<bool> stop = () => token.IsCancellationRequested;
        Action<int, int, double, double, double> progress = (step, total, _, _, _) => hub.Report(PatchCoreSupport.DescribeProgress(step, total), step, Math.Max(1, total), $"{step}%");
        var result = _typeId == "unsuper-segment"
            ? _session.UnsuperSegTraining.Train(project, _nodeId, new UnsupervisedSegTrainConfig
            { ModelMode = UnsupervisedSegModelMode.PatchCore, PatchCore = patch, BatchSize = BatchSize, DeviceMode = device, Geometry = BuildGeometry() }, samples, null, stop, progress)
            : _session.UnsuperClsTraining.Train(project, _nodeId, new UnsupervisedClsTrainConfig
            { PatchCore = patch, BatchSize = BatchSize, DeviceMode = device, Geometry = BuildGeometry() }, samples, null, stop, progress);
        if (!result.Success) { Fail(result.Message); return; }
        if (!NativeSegmentationBridge.DidSaveCheckpoint(result.Json)) { StatusText = "PatchCore 建模已停止，既有模型未被覆寫。"; return; }

        _trainedWithPatchCore = true;
        var text = PatchCoreSupport.DescribeTrainResult(result.Json);
        var dispatcher = Application.Current?.Dispatcher;
        void ResetScale()
        {
            // 分數尺度已更換，舊的分布與邏輯類缺陷上限不再適用。
            _samples.Clear();
            Chart = null;
            MetricsText = "";
            LogicDefect = false;
            PixelThreshold = 0.5;
            RegionThreshold = 0.5;
            Threshold = 0.5;
            if (_typeId == "unsuper-segment")
                _session.UnsuperSegTraining.SaveInfer(project.RootPath, _nodeId, new UnsupervisedSegInferConfig { MinDefectDiameter = MinDefectDiameter, DeviceMode = device });
            else
                _session.UnsuperClsTraining.SaveInfer(project.RootPath, _nodeId, new UnsupervisedClsInferConfig { AutoDefectRadius = AutoDefectRadius, DefectRadius = DefectRadius, DeviceMode = device });
        }
        if (dispatcher is null || dispatcher.CheckAccess()) ResetScale(); else dispatcher.Invoke(ResetScale);
        _session.Logs.Info(text);
        StatusText = text + " 預設門檻已設為 0.5。";
        ResultText = text;
    }

    /// <summary>PatchCore／EfficientAD 送入影像原本的通道數；其他架構維持原本固定 3 通道。</summary>
    private byte[] InferPixels(RgbImageBuffer rgb) => UsesNativeChannelModel ? rgb.ModelBytes : rgb.Rgb;
    private int InferChannels(RgbImageBuffer rgb) => UsesNativeChannelModel ? rgb.ModelChannels : 3;

    private void ShowRegions(UnsupervisedSegPostResult post)
    {
        if (!UsesNativeChannelModel || SelectedImage is null) return;
        var rgb = LoadRgb(SelectedImage.Id);
        if (post.Mask.Length != rgb.Width * rgb.Height) return;
        CurrentBitmap = RgbImageBufferConverter.ToBitmap(new RgbImageBuffer(rgb.Width, rgb.Height, PatchCoreSupport.OverlayRegions(rgb.Rgb, rgb.Width, rgb.Height, post.Mask)));
        var lines = post.Regions.OrderByDescending(r => r.Area).Take(5).Select(r => $"({r.MinX},{r.MinY})-({r.MaxX},{r.MaxY}) 面積 {r.Area} 得分 {r.Score:0.000}");
        if (post.Regions.Count > 0) ResultText += "\n" + string.Join("\n", lines) + (post.Regions.Count > 5 ? "\n…" : "");
    }
}
