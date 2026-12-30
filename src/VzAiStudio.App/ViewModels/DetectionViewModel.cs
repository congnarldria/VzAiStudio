using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Controls;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.ViewModels;

/// <summary>檢測標注工作區。檔案讀寫交給 StudioSession。</summary>
public sealed partial class DetectionViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly ImageLoaderService _loader = new();
    private readonly DetectionAnnotationDocument _document;
    private DetectionEditorState _editor;
    private BitmapSource? _sourceBitmap;
    private RgbImageBuffer? _sourceRgb;
    private BitmapSource? _currentBitmap;
    private DetectionImageItem? _selectedImage;
    private ModuleViewTarget? _selectedView;
    private bool _suppressViewSwitch;
    private string _upstreamNote = "";
    private DetectionLabelItem? _selectedLabel;
    private string _statusText = "就緒";
    private string _nodeTitle = "檢測標注";
    private string _newLabelName = "新類別";
    private string _newLabelColor = "#3B9EFF";
    private string _drawingColor = "#FFFFFF";
    private double _strokeWidth = 2;
    private double _standardWidth = 32;
    private double _standardHeight = 32;
    private bool _useDefaultLabel = true;
    private string _smartHint = DetectionSmartAnnotator.AlgorithmDescription;

    public DetectionViewModel(StudioSession session, string nodeId)
    {
        _session = session;
        _nodeId = nodeId;
        var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        _document = session.Detections.LoadOrCreate(project, nodeId);
        _editor = new DetectionEditorState(1, 1, _document.Palette);
        _useDefaultLabel = _document.Palette.UseDefaultLabel;
        _drawingColor = _document.Palette.DrawingColor;
        _strokeWidth = _document.Palette.StrokeWidth;
        _standardWidth = _document.Palette.StandardBoxWidth;
        _standardHeight = _document.Palette.StandardBoxHeight;
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        NodeTitle = (node?.DisplayName ?? "檢測") + " — 檢測標注工作區";
        InitAutoSave();
        BindCommands();
        ReloadLabels();
        ReloadImages();
        if (Images.Count > 0)
            SelectedImage = Images[0];
    }

    public event Action? RequestRefresh;
    public event Action? RequestFit;
    public event Action? RequestClose;
    public event Action<string, string>? RequestNotice;
    public event Action? RequestOpenTraining;
    public event Action? RequestCollectSmart;

    public DetectionEditorState Editor => _editor;
    public BitmapSource? CurrentBitmap => _currentBitmap;
    public string NodeTitle { get => _nodeTitle; set => SetProperty(ref _nodeTitle, value); }
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string SmartHint { get => _smartHint; set => SetProperty(ref _smartHint, value); }
    public string NewLabelName { get => _newLabelName; set => SetProperty(ref _newLabelName, value); }
    public string NewLabelColor { get => _newLabelColor; set => SetProperty(ref _newLabelColor, value); }
    public string DrawingColor { get => _drawingColor; set => SetProperty(ref _drawingColor, value); }
    public double StrokeWidth { get => _strokeWidth; set { if (SetProperty(ref _strokeWidth, value)) { _document.Palette.StrokeWidth = value; RequestRefresh?.Invoke(); } } }
    public double StandardWidth { get => _standardWidth; set { if (SetProperty(ref _standardWidth, value)) _document.Palette.StandardBoxWidth = value; } }
    public double StandardHeight { get => _standardHeight; set { if (SetProperty(ref _standardHeight, value)) _document.Palette.StandardBoxHeight = value; } }
    public bool UseDefaultLabel { get => _useDefaultLabel; set { if (SetProperty(ref _useDefaultLabel, value)) _document.Palette.UseDefaultLabel = value; } }

    public ObservableCollection<DetectionImageItem> Images { get; } = new();
    public ObservableCollection<ModuleViewTarget> Views { get; } = new();
    public ObservableCollection<DetectionLabelItem> Labels { get; } = new();
    public ObservableCollection<string> BoxList { get; } = new();

    public DetectionImageItem? SelectedImage
    {
        get => _selectedImage;
        set
        {
            if (SetProperty(ref _selectedImage, value) && value is not null)
                LoadImage(value);
        }
    }

    public ModuleViewTarget? SelectedView
    {
        get => _selectedView;
        set
        {
            if (SetProperty(ref _selectedView, value) && !_suppressViewSwitch && value is not null)
                SwitchView(value);
        }
    }

    public string CurrentViewId => _selectedView?.ViewId ?? ViewClipBuilder.FullViewId;

    public DetectionLabelItem? SelectedLabel
    {
        get => _selectedLabel;
        set
        {
            if (SetProperty(ref _selectedLabel, value) && value is not null)
                _document.Palette.SelectedLabelId = value.Id;
        }
    }

    public ICommand ToolCommand { get; private set; } = null!;
    public ICommand SaveCommand { get; private set; } = null!;
    public ICommand SaveAndNextCommand { get; private set; } = null!;
    public ICommand SaveOkAndNextCommand { get; private set; } = null!;
    public ICommand SaveTestResultCommand { get; private set; } = null!;
    public ICommand UndoCommand { get; private set; } = null!;
    public ICommand RedoCommand { get; private set; } = null!;
    public ICommand AddLabelCommand { get; private set; } = null!;
    public ICommand RecolorLabelCommand { get; private set; } = null!;
    public ICommand ApplyDrawingColorCommand { get; private set; } = null!;
    public ICommand ToggleVisibleCommand { get; private set; } = null!;
    public ICommand ApplySmartCommand { get; private set; } = null!;
    public ICommand ClearSmartCommand { get; private set; } = null!;
    public ICommand OpenTrainingCommand { get; private set; } = null!;
    // ── 不學習區畫筆透明顏色／透明度（與分割標注共用同一個偏好設定）──
    private double _ignoreOpacity = AnnotationOverlayComposer.DefaultFillOpacity;
    private bool _ignoreOpacityLoaded;

    /// <summary>不學習區疊加填色不透明度（0.0～1.0）；0 代表透明（純外框），仍保留輪廓。</summary>
    public double IgnoreOpacity
    {
        get
        {
            EnsureIgnoreOpacityLoaded();
            return _ignoreOpacity;
        }
        set
        {
            EnsureIgnoreOpacityLoaded();
            if (SetProperty(ref _ignoreOpacity, AnnotationOverlayComposer.ClampOpacity(value)))
            {
                OnPropertyChanged(nameof(IgnoreOpacityPercentText));
                SaveIgnoreOpacity();
                RequestRefresh?.Invoke();
            }
        }
    }

    /// <summary>透明度滑桿旁的即時百分比文字。</summary>
    public string IgnoreOpacityPercentText => $"{AnnotationOverlayComposer.ToPercent(IgnoreOpacity)}%";

    /// <summary>透明度快捷按鈕：參數為百分比字串（0、25、45、75、100）。</summary>
    public ICommand SetIgnoreOpacityCommand { get; private set; } = null!;

    private void EnsureIgnoreOpacityLoaded()
    {
        if (_ignoreOpacityLoaded)
            return;
        _ignoreOpacityLoaded = true;
        try
        {
            _ignoreOpacity = AnnotationOverlayComposer.ClampOpacity(_session.Preferences.LoadPreferences().AnnotationFillOpacity);
        }
        catch
        {
            _ignoreOpacity = AnnotationOverlayComposer.DefaultFillOpacity;
        }
    }

    private void SaveIgnoreOpacity()
    {
        try
        {
            var pref = _session.Preferences.LoadPreferences();
            pref.AnnotationFillOpacity = _ignoreOpacity;
            _session.Preferences.SavePreferences(pref);
        }
        catch
        {
            // 偏好設定寫入失敗不影響標注操作。
        }
    }

    public ICommand FitCommand { get; private set; } = null!;
    public ICommand BackCommand { get; private set; } = null!;

    public DetectionTool CurrentTool { get; private set; } = DetectionTool.FreeBox;
    public IReadOnlyList<Core.Segmentation.SmartAnnotationStroke> SmartStrokes { get; set; } = [];

    private void BindCommands()
    {
        ToolCommand = new RelayCommand(p =>
        {
            if (Enum.TryParse<DetectionTool>(p?.ToString(), out var tool))
            {
                CurrentTool = tool;
                StatusText = "目前工具：" + ToolName(tool);
                RequestRefresh?.Invoke();
            }
        });
        SaveCommand = new RelayCommand(() => SaveCurrent(null));
        SaveAndNextCommand = new RelayCommand(() => { SaveCurrent(null); MoveNext(); });
        SaveOkAndNextCommand = new RelayCommand(() => { SaveCurrent(DetectionImageStatus.Ok); MoveNext(); });
        SaveTestResultCommand = new RelayCommand(SaveTestResult);
        UndoCommand = new RelayCommand(() => { _editor.Undo(); RefreshBoxes(); RequestRefresh?.Invoke(); });
        RedoCommand = new RelayCommand(() => { _editor.Redo(); RefreshBoxes(); RequestRefresh?.Invoke(); });
        AddLabelCommand = new RelayCommand(AddLabel);
        RecolorLabelCommand = new RelayCommand(RecolorLabel);
        ApplyDrawingColorCommand = new RelayCommand(() =>
        {
            _document.Palette.DrawingColor = DetectionPaletteService.NormalizeColor(DrawingColor, "#FFFFFF");
            DrawingColor = _document.Palette.DrawingColor;
            StatusText = "已套用繪製過程顏色。";
            RequestRefresh?.Invoke();
        });
        ToggleVisibleCommand = new RelayCommand(p =>
        {
            if (p is DetectionLabelItem item)
            {
                var cls = _document.Palette.Classes.First(c => c.Id == item.Id);
                cls.Visible = !cls.Visible;
                ReloadLabels();
                RequestRefresh?.Invoke();
            }
        });
        ApplySmartCommand = new RelayCommand(ApplySmart);
        ClearSmartCommand = new RelayCommand(() => RequestRefresh?.Invoke());
        OpenTrainingCommand = new RelayCommand(() => RequestOpenTraining?.Invoke());
        FitCommand = new RelayCommand(() => RequestFit?.Invoke());
        SetIgnoreOpacityCommand = new RelayCommand(parameter =>
        {
            if (parameter is string text && double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double percent))
                IgnoreOpacity = AnnotationOverlayComposer.FromPercent(percent);
        });
        BackCommand = new RelayCommand(() => RequestClose?.Invoke());
    }

    public void NotifyCanvasEdited()
    {
        AutoSave.CaptureIfChanged();
        RefreshBoxes();
        StatusText = $"目前框數：{_editor.Boxes.Count}";
    }

    private void ReloadImages()
    {
        Images.Clear();
        var project = _session.ActiveProject;
        if (project is null)
            return;
        foreach (var img in VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId))
        {
            _document.Images.TryGetValue(img.Id, out var rec);
            Images.Add(new DetectionImageItem
            {
                Id = img.Id,
                FileName = img.FileName,
                Status = rec?.Status ?? DetectionImageStatus.Unlabeled
            });
        }
    }

    private void ReloadLabels()
    {
        Labels.Clear();
        foreach (var cls in _document.Palette.Classes)
        {
            Labels.Add(new DetectionLabelItem
            {
                Id = cls.Id,
                Name = cls.Name,
                Color = cls.Color,
                Visible = cls.Visible
            });
        }

        SelectedLabel = Labels.FirstOrDefault(l => l.Id == _document.Palette.SelectedLabelId) ?? Labels.FirstOrDefault();
    }

    private void LoadImage(DetectionImageItem item)
    {
        AutoSave.TryFlush();
        var project = _session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        var record = project.Catalog.Images.First(i => i.Id == item.Id);
        var path = ProjectService.ResolveImagePath(project.RootPath, record);
        _sourceBitmap = _loader.LoadFullImage(path);
        _sourceRgb = RgbImageBufferConverter.FromBitmap(_sourceBitmap);

        IEnumerable<string>? storedViews = _document.Images.TryGetValue(item.Id, out var imgRec)
            ? imgRec.Views.Values.Where(v => v.Boxes.Count > 0 || v.HasIgnore).Select(v => v.ViewId)
            : null;
        var (choices, preferred, resolution) = UpstreamViewResolver.BuildViewChoices(
            project.Flow, _nodeId, item.Id,
            vcId => _session.ViewConverters.PeekOrDefault(project.RootPath, vcId),
            storedViews);
        _upstreamNote = resolution.HasUpstream ? resolution.StatusNote : "";

        Views.Clear();
        foreach (var c in choices)
            Views.Add(c);
        _suppressViewSwitch = true;
        try { SelectedView = preferred; }
        finally { _suppressViewSwitch = false; }

        SwitchView(preferred);
    }

    private void SwitchView(ModuleViewTarget target)
    {
        AutoSave.TryFlush();
        var project = _session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        if (_sourceBitmap is null || _sourceRgb is null || SelectedImage is null)
            return;

        _currentBitmap = target.View is null
            ? _sourceBitmap
            : RgbImageBufferConverter.ToBitmap(ViewImageCropper.Crop(_sourceRgb, target.View));
        OnPropertyChanged(nameof(CurrentBitmap));

        int w = _currentBitmap.PixelWidth;
        int h = _currentBitmap.PixelHeight;
        _editor = new DetectionEditorState(w, h, _document.Palette);
        var boxes = _session.Detections.LoadBoxes(project.RootPath, _nodeId, SelectedImage.Id, target.ViewId);
        var ignore = _session.Detections.LoadIgnore(project.RootPath, _nodeId, SelectedImage.Id, target.ViewId, w, h);
        _editor.Load(boxes, ignore);
        AttachAutoSave(project.RootPath, SelectedImage.Id, target.ViewId);
        RefreshBoxes();
        StatusText = string.IsNullOrEmpty(_upstreamNote)
            ? $"已載入 {SelectedImage.FileName}｜{target.DisplayText}（{w}×{h}）"
            : $"已載入 {SelectedImage.FileName}｜{target.DisplayText}（{w}×{h}）　{_upstreamNote}";
        RequestRefresh?.Invoke();
        RequestFit?.Invoke();
    }

    private void SaveCurrent(DetectionImageStatus? status)
    {
        AutoSave.Flush();
        var project = _session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        if (SelectedImage is null)
            return;
        _session.Detections.SaveView(
            project.RootPath, _document, SelectedImage.Id, CurrentViewId,
            _editor.Width, _editor.Height, _editor.Boxes, _editor.Ignore, status);
        AutoSave.MarkCurrentAsSaved();
        ReloadImages();
        StatusText = status == DetectionImageStatus.Ok ? "已保存為 OK 圖。" : "已保存檢測標注。";
    }

    private void MoveNext()
    {
        if (SelectedImage is null)
            return;
        int idx = Images.ToList().FindIndex(i => i.Id == SelectedImage.Id);
        if (idx >= 0 && idx + 1 < Images.Count)
            SelectedImage = Images[idx + 1];
    }

    private void SaveTestResult()
    {
        var project = _session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        if (SelectedImage is null)
            return;
        var cacheId = VzAiStudio.Core.Inference.OneClickInferenceService.ResolveCacheId(
            SelectedImage.Id, CurrentViewId, Views.Count(v => v.View is not null));
        var cache = _session.DetectionTraining.TryLoadPrediction(project.RootPath, _nodeId, cacheId)
            ?? _session.DetectionTraining.TryLoadPrediction(project.RootPath, _nodeId, SelectedImage.Id);
        var infer = _session.DetectionTraining.LoadThresholdsOrDefault(project.RootPath, _nodeId);
        var predicted = cache is null ? null : DetectionNmsEngine.Apply(cache.RawBoxes, infer);
        var result = SaveDetectionTestResultAsLabel.Convert(predicted, out var boxes);
        if (!result.Success)
        {
            RequestNotice?.Invoke("保存測試結果為標注", result.Message);
            return;
        }

        _editor.PushUndo();
        _editor.Boxes.Clear();
        _editor.Boxes.AddRange(boxes);
        SaveCurrent(DetectionImageStatus.Ng);
        RefreshBoxes();
        RequestRefresh?.Invoke();
        StatusText = result.Message;
    }

    private void ApplySmart()
    {
        if (_currentBitmap is null)
            return;
        RequestCollectSmart?.Invoke();
        var rgb = RgbImageBufferConverter.FromBitmap(_currentBitmap);
        if (!_editor.ApplySmart(rgb, SmartStrokes))
        {
            RequestNotice?.Invoke("智能標注", "智能標注沒有產生有效外接框。請先點前景點。");
            return;
        }

        RefreshBoxes();
        RequestRefresh?.Invoke();
        StatusText = DetectionSmartAnnotator.AlgorithmDescription;
    }

    private void AddLabel()
    {
        try
        {
            DetectionPaletteService.Add(_document.Palette, NewLabelName, NewLabelColor);
            ReloadLabels();
            StatusText = "已新增檢測標籤。";
        }
        catch (Exception ex)
        {
            RequestNotice?.Invoke("標籤", ex.Message);
        }
    }

    private void RecolorLabel()
    {
        if (SelectedLabel is null)
            return;
        try
        {
            DetectionPaletteService.SetColor(_document.Palette, SelectedLabel.Id, NewLabelColor);
            ReloadLabels();
            RequestRefresh?.Invoke();
        }
        catch (Exception ex)
        {
            RequestNotice?.Invoke("標籤顏色", ex.Message);
        }
    }

    private void RefreshBoxes()
    {
        BoxList.Clear();
        foreach (var box in _editor.Boxes)
            BoxList.Add($"類別 {box.ClassId}  ({box.X:0},{box.Y:0}) {box.Width:0}×{box.Height:0}");
    }

    private static string ToolName(DetectionTool tool) => tool switch
    {
        DetectionTool.StandardBox => "標準框",
        DetectionTool.IgnoreBrush => "不學習區",
        DetectionTool.SmartForeground => "智能標注前景",
        DetectionTool.SmartBackground => "智能標注背景",
        DetectionTool.Select => "選取",
        DetectionTool.Pan => "平移",
        _ => "自由框"
    };
}

public sealed class DetectionImageItem : ViewModelBase
{
    private DetectionImageStatus _status;
    public string Id { get; set; } = "";
    public string FileName { get; set; } = "";
    public DetectionImageStatus Status
    {
        get => _status;
        set { if (SetProperty(ref _status, value)) OnPropertyChanged(nameof(DisplayText)); }
    }
    public string DisplayText => $"{FileName}  [{Status}]";
}

public sealed class DetectionLabelItem
{
    public byte Id { get; set; }
    public string Name { get; set; } = "";
    public string Color { get; set; } = "";
    public bool Visible { get; set; } = true;
    public string DisplayText => $"{(Visible ? "☑" : "☐")} {Id}  {Name}  {Color}";
}
