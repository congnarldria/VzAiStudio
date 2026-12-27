using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.ViewModels;

/// <summary>
/// 分割標注工作區畫面狀態。檔案讀寫交給 StudioSession，演算法交給 Core。
/// </summary>
public sealed class SegmentationViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly ImageLoaderService _loader = new();
    private readonly SegmentationAnnotationDocument _document;
    private SegmentationEditorState _editor;
    private BitmapSource? _currentBitmap;
    private SegmentationImageItem? _selectedImage;
    private SegmentationViewChoice? _selectedView;
    private LabelClassItem? _selectedLabel;
    private AnnotationComponentItem? _selectedComponent;
    private string _searchText = "";
    private string _selectedImageTagId = "";
    private string _statusText = "就緒";
    private string _nodeTitle = "分割標注";
    private int _brushSize = 8;
    private double _overlayOpacity = 0.45;
    private double _magicTolerance = 24;
    private bool _magicFillHoles;
    private bool _useDefaultLabel = true;
    private bool _smartFillHoles = true;
    private bool _smartSmooth = true;
    private AnnotationLayerType _layer = AnnotationLayerType.Defect;
    private AnnotationListScope _listScope = AnnotationListScope.CurrentImage;
    private int _morphRadius = 2;
    private bool _morphSquare;
    private byte? _eraseOnlyClassId;
    private EraserShape _eraserShape = EraserShape.Circle;
    private string _newLabelName = "新類別";
    private string _newLabelColor = "#3B9EFF";
    private string _drawingColor = "#FFFFFF";
    private string _filterClassId = "";
    private int _filterCollectionIndex;
    private string _smartHint = SmartSegmentationEngine.UsageHint;
    private AnnotationComponentInfo? _highlight;

    // ── VZA-9：畫布載入狀態追蹤 ──
    // 只有真正載入過某張影像／視圖的畫布後，才允許把畫布寫回磁碟；
    // 寫回時一律使用「畫布當初載入時的影像與視圖」，避免換圖時把上一張的遮罩寫到新圖。
    private readonly SegmentationCanvasLoadTracker _loadTracker = new();
    private ViewItem? _loadedViewGeometry;
    private bool _suppressViewSwitch;
    private string _upstreamNote = "";

    public SegmentationViewModel(StudioSession session, string nodeId)
    {
        _session = session;
        _nodeId = nodeId;
        var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        _document = session.Segmentations.LoadOrCreate(project, nodeId);
        _editor = new SegmentationEditorState(_document, new MaskCanvas(1, 1));
        _useDefaultLabel = _document.Palette.UseDefaultLabel;
        _drawingColor = _document.Palette.DrawingColor;

        var node = FlowGraph.FindNode(project.Flow, nodeId);
        NodeTitle = (node?.DisplayName ?? "分割") + " — 分割標注工作區";

        BindCommands();
        ReloadLabels();
        ReloadImageList();
        // 不在建構式載入第一張圖：此時視窗還沒接上 RequestMaskChoice，
        // 若第一張圖遇到遮罩尺寸不符或上游視圖幾何改變，三選一對話框不會出現，只會默默變成「僅先檢視」。
        // 改由視窗在接好事件後呼叫 LoadInitialImage()。
    }

    public event Action? RequestRefresh;
    public event Action? RequestFit;
    public event Action<SegmentationCanvasToolKind>? RequestTool;
    public event Action? RequestClose;
    public event Func<string, string, bool>? RequestConfirm;
    /// <summary>遮罩尺寸不符或上游視圖幾何改變時，請使用者三選一。</summary>
    public event Func<string, string, MaskConflictChoice>? RequestMaskChoice;
    public event Action<string, string>? RequestNotice;
    public event Action<AnnotationComponentInfo>? RequestFocusComponent;
    public event Action? RequestRoiSelect;
    public event Action? RequestOpenTraining;

    public ObservableCollection<SegmentationImageItem> Images { get; } = new();
    public ObservableCollection<SegmentationViewChoice> Views { get; } = new();
    public ObservableCollection<LabelClassItem> Labels { get; } = new();
    public ObservableCollection<AnnotationComponentItem> Components { get; } = new();
    public ObservableCollection<HistogramBarItem> ClassBars { get; } = new();
    public ObservableCollection<HistogramBarItem> WidthBars { get; } = new();
    public ObservableCollection<HistogramBarItem> HeightBars { get; } = new();
    public ObservableCollection<HistogramBarItem> AngleBars { get; } = new();
    public ObservableCollection<HistogramBarItem> AreaBars { get; } = new();
    public ObservableCollection<HistogramBarItem> PositionBars { get; } = new();
    public ObservableCollection<TagChoiceLite> ImageTags { get; } = new();
    public IReadOnlyList<string> CollectionNames { get; } = ["全部", "OK", "NG", "未標注", "重點學習", "不學習"];
    public IReadOnlyList<string> ScopeNames { get; } = ["當前圖片", "當前篩選清單", "所有圖片"];
    public IReadOnlyList<string> EraserShapeNames { get; } = ["圓形", "方形", "線性"];
    public IReadOnlyList<string> EraseTargetNames { get; private set; } = ["所有類別"];

    public SegmentationEditorState Editor => _editor;
    public BitmapSource? CurrentBitmap { get => _currentBitmap; private set => SetProperty(ref _currentBitmap, value); }
    public AnnotationComponentInfo? Highlight => _highlight;

    /// <summary>目前編輯中的圖層，供工具列標示選取的圖層按鈕。</summary>
    public AnnotationLayerType CurrentLayer => _layer;
    public string NodeTitle { get => _nodeTitle; private set => SetProperty(ref _nodeTitle, value); }
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string SmartHint { get => _smartHint; private set => SetProperty(ref _smartHint, value); }
    public string ComponentDetail { get; private set; } = "尚未選取標注";
    public string DistributionSummary { get; private set; } = "尚無統計";

    public ICommand BackCommand { get; private set; } = null!;
    public ICommand SaveCommand { get; private set; } = null!;
    public ICommand SaveAndNextCommand { get; private set; } = null!;
    public ICommand SaveOkAndNextCommand { get; private set; } = null!;
    public ICommand SaveTestResultCommand { get; private set; } = null!;
    public ICommand OpenTrainingCommand { get; private set; } = null!;
    public ICommand UndoCommand { get; private set; } = null!;
    public ICommand RedoCommand { get; private set; } = null!;
    public ICommand InvertCommand { get; private set; } = null!;
    public ICommand MorphologyCommand { get; private set; } = null!;
    public ICommand PreviewSmartCommand { get; private set; } = null!;
    public ICommand ApplySmartCommand { get; private set; } = null!;
    public ICommand ClearSmartCommand { get; private set; } = null!;
    public ICommand FitCommand { get; private set; } = null!;
    public ICommand AddLabelCommand { get; private set; } = null!;
    public ICommand RenameLabelCommand { get; private set; } = null!;
    public ICommand RecolorLabelCommand { get; private set; } = null!;
    public ICommand DeleteLabelCommand { get; private set; } = null!;
    public ICommand ApplyDrawingColorCommand { get; private set; } = null!;
    public ICommand RefreshComponentsCommand { get; private set; } = null!;
    public ICommand SelectRoiCommand { get; private set; } = null!;
    public ICommand ClearRoiCommand { get; private set; } = null!;
    public ICommand LayerDefectCommand { get; private set; } = null!;
    public ICommand LayerFocusCommand { get; private set; } = null!;
    public ICommand LayerIgnoreCommand { get; private set; } = null!;
    public ICommand ToolCommand { get; private set; } = null!;
    public ICommand BrushLargerCommand { get; private set; } = null!;
    public ICommand BrushSmallerCommand { get; private set; } = null!;

    public string SearchText
    {
        get => _searchText;
        set { if (SetProperty(ref _searchText, value)) ReloadImageList(keepSelection: true); }
    }

    public string SelectedImageTagId
    {
        get => _selectedImageTagId;
        set { if (SetProperty(ref _selectedImageTagId, value)) ReloadImageList(keepSelection: true); }
    }

    public SegmentationImageItem? SelectedImage
    {
        get => _selectedImage;
        set
        {
            if (!SetProperty(ref _selectedImage, value) || value is null)
                return;
            LoadImage(value);
        }
    }

    public SegmentationViewChoice? SelectedView
    {
        get => _selectedView;
        set
        {
            if (!SetProperty(ref _selectedView, value) || value is null || SelectedImage is null || _suppressViewSwitch)
                return;
            SwitchView(value.ViewId);
        }
    }

    public LabelClassItem? SelectedLabel
    {
        get => _selectedLabel;
        set
        {
            if (!SetProperty(ref _selectedLabel, value) || value is null)
                return;
            _document.Palette.SelectedLabelId = value.Id;
            if (UseDefaultLabel)
                _document.Palette.DefaultLabelId = value.Id;
        }
    }

    public AnnotationComponentItem? SelectedComponent
    {
        get => _selectedComponent;
        set
        {
            if (!SetProperty(ref _selectedComponent, value) || value is null)
                return;
            _highlight = value.Info;
            ComponentDetail =
                $"類別：{value.Info.ClassName}\n圖／視圖：{value.Info.ImageId}／{value.Info.ViewId}\n位置：X={value.Info.X:0}  Y={value.Info.Y:0}\n寬：{value.Info.Width:0}  高：{value.Info.Height:0}\n外接框角度：{value.Info.AngleDeg:0.##}°\n像素面積：{value.Info.Area}";
            OnPropertyChanged(nameof(ComponentDetail));
            if (!string.Equals(SelectedImage?.ImageId, value.Info.ImageId, StringComparison.OrdinalIgnoreCase))
            {
                var match = Images.FirstOrDefault(i => string.Equals(i.ImageId, value.Info.ImageId, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                    SelectedImage = match;
            }

            RequestFocusComponent?.Invoke(value.Info);
            RequestRefresh?.Invoke();
        }
    }

    public int BrushSize
    {
        get => _brushSize;
        set
        {
            var clamped = MaskLimits.ClampBrush(value);
            if (SetProperty(ref _brushSize, clamped))
            {
                _editor.BrushSize = clamped;
                RequestRefresh?.Invoke();
            }
        }
    }

    public double OverlayOpacity
    {
        get => _overlayOpacity;
        set { if (SetProperty(ref _overlayOpacity, Math.Clamp(value, 0.05, 1))) RequestRefresh?.Invoke(); }
    }

    public double MagicTolerance
    {
        get => _magicTolerance;
        set { if (SetProperty(ref _magicTolerance, Math.Clamp(value, 0, 255))) _editor.MagicTolerance = _magicTolerance; }
    }

    public bool MagicFillHoles
    {
        get => _magicFillHoles;
        set { if (SetProperty(ref _magicFillHoles, value)) _editor.MagicFillHoles = value; }
    }

    public bool UseDefaultLabel
    {
        get => _useDefaultLabel;
        set
        {
            if (SetProperty(ref _useDefaultLabel, value))
                _document.Palette.UseDefaultLabel = value;
        }
    }

    public bool SmartFillHoles { get => _smartFillHoles; set { if (SetProperty(ref _smartFillHoles, value)) _editor.SmartFillHoles = value; } }
    public bool SmartSmooth { get => _smartSmooth; set { if (SetProperty(ref _smartSmooth, value)) _editor.SmartSmooth = value; } }
    public int MorphRadius { get => _morphRadius; set => SetProperty(ref _morphRadius, value); }
    public bool MorphSquare { get => _morphSquare; set => SetProperty(ref _morphSquare, value); }
    public string NewLabelName { get => _newLabelName; set => SetProperty(ref _newLabelName, value); }
    public string NewLabelColor { get => _newLabelColor; set => SetProperty(ref _newLabelColor, value); }
    public string DrawingColor { get => _drawingColor; set => SetProperty(ref _drawingColor, value); }
    public string FilterClassId { get => _filterClassId; set => SetProperty(ref _filterClassId, value); }
    public int FilterCollectionIndex { get => _filterCollectionIndex; set => SetProperty(ref _filterCollectionIndex, value); }
    public int ScopeIndex
    {
        get => (int)_listScope;
        set
        {
            _listScope = (AnnotationListScope)Math.Clamp(value, 0, 2);
            OnPropertyChanged();
            ReloadComponents();
        }
    }

    public int EraserShapeIndex
    {
        get => (int)_eraserShape;
        set
        {
            _eraserShape = (EraserShape)Math.Clamp(value, 0, 2);
            _editor.EraserShape = _eraserShape;
            OnPropertyChanged();
        }
    }

    public int EraseTargetIndex
    {
        get
        {
            if (_eraseOnlyClassId is null) return 0;
            int idx = Labels.ToList().FindIndex(l => l.Id == _eraseOnlyClassId.Value);
            return idx < 0 ? 0 : idx + 1;
        }
        set
        {
            _eraseOnlyClassId = value <= 0 ? null : Labels[Math.Clamp(value - 1, 0, Labels.Count - 1)].Id;
            _editor.EraseOnlyClassId = _eraseOnlyClassId;
            OnPropertyChanged();
        }
    }

    /// <summary>載入第一張圖。必須在視窗接上 RequestMaskChoice 之後呼叫，三選一對話框才會真的出現。</summary>
    public void LoadInitialImage()
    {
        if (SelectedImage is null && Images.Count > 0)
            SelectedImage = Images[0];
    }

    public void NotifyCanvasEdited()
    {
        StatusText = "畫布已更新，記得保存。";
        RequestRefresh?.Invoke();
    }

    public void AdjustBrush(int delta) => BrushSize += delta;

    public void ToggleLabelVisible(byte id)
    {
        var label = _document.Palette.Classes.FirstOrDefault(c => c.Id == id);
        if (label is null) return;
        label.Visible = !label.Visible;
        ReloadLabels();
        RequestRefresh?.Invoke();
    }

    private void BindCommands()
    {
        BackCommand = new RelayCommand(() => RequestClose?.Invoke());
        SaveCommand = new RelayCommand(() => SaveCurrent(jumpNext: false, asOk: false));
        SaveAndNextCommand = new RelayCommand(() => SaveCurrent(jumpNext: true, asOk: false));
        SaveOkAndNextCommand = new RelayCommand(() => SaveCurrent(jumpNext: true, asOk: true));
        SaveTestResultCommand = new RelayCommand(SaveTestResult);
        OpenTrainingCommand = new RelayCommand(() => RequestOpenTraining?.Invoke());
        UndoCommand = new RelayCommand(() => { if (_editor.Undo()) { StatusText = "已復原。"; RequestRefresh?.Invoke(); } });
        RedoCommand = new RelayCommand(() => { if (_editor.Redo()) { StatusText = "已重做。"; RequestRefresh?.Invoke(); } });
        InvertCommand = new RelayCommand(() => { _editor.Invert(); StatusText = "已反選目前圖層。"; RequestRefresh?.Invoke(); });
        MorphologyCommand = new RelayCommand(ApplyMorphology);
        PreviewSmartCommand = new RelayCommand(PreviewSmart);
        ApplySmartCommand = new RelayCommand(ApplySmart);
        ClearSmartCommand = new RelayCommand(() => { _editor.ClearSmartStrokes(); StatusText = "已清除智能標注筆劃。"; RequestRefresh?.Invoke(); });
        FitCommand = new RelayCommand(() => RequestFit?.Invoke());
        AddLabelCommand = new RelayCommand(AddLabel);
        RenameLabelCommand = new RelayCommand(RenameLabel);
        RecolorLabelCommand = new RelayCommand(RecolorLabel);
        DeleteLabelCommand = new RelayCommand(DeleteLabel);
        ApplyDrawingColorCommand = new RelayCommand(ApplyDrawingColor);
        RefreshComponentsCommand = new RelayCommand(ReloadComponents);
        SelectRoiCommand = new RelayCommand(() => RequestRoiSelect?.Invoke());
        ClearRoiCommand = new RelayCommand(() => { _editor.MagicRoi = null; StatusText = "已清除 ROI。"; });
        LayerDefectCommand = new RelayCommand(() => SetLayer(AnnotationLayerType.Defect));
        LayerFocusCommand = new RelayCommand(() => SetLayer(AnnotationLayerType.FocusLearning));
        LayerIgnoreCommand = new RelayCommand(() => SetLayer(AnnotationLayerType.Ignore));
        ToolCommand = new RelayCommand(p =>
        {
            if (p is string name && Enum.TryParse<SegmentationCanvasToolKind>(name, out var tool))
            {
                if (tool is SegmentationCanvasToolKind.CircleBrush) _editor.BrushShape = BrushShape.Circle;
                if (tool is SegmentationCanvasToolKind.SquareBrush) _editor.BrushShape = BrushShape.Square;
                RequestTool?.Invoke(tool);
            }
        });
        BrushLargerCommand = new RelayCommand(() => AdjustBrush(1));
        BrushSmallerCommand = new RelayCommand(() => AdjustBrush(-1));
    }

    private void SetLayer(AnnotationLayerType layer)
    {
        _layer = layer;
        _editor.Layer = layer;
        StatusText = layer switch
        {
            AnnotationLayerType.FocusLearning => "重點學習區編輯模式。有缺陷標注時才可保存。",
            AnnotationLayerType.Ignore => "不學習區編輯模式。此圖層獨立保存，訓練時排除這些像素。",
            _ => "缺陷標注模式。"
        };
        RequestRefresh?.Invoke();
    }

    private void ReloadImageList(bool keepSelection = false)
    {
        var project = _session.ActiveProject;
        if (project is null) return;
        var keepId = keepSelection ? SelectedImage?.ImageId : null;
        Images.Clear();
        ImageTags.Clear();
        ImageTags.Add(new TagChoiceLite { Id = "", Name = "（全部 Tag）" });
        foreach (var tag in project.Tags.Tags.Where(t => t.Kind == TagKind.Image))
            ImageTags.Add(new TagChoiceLite { Id = tag.Id, Name = tag.Name });

        foreach (var image in project.Catalog.Images)
        {
            if (!string.IsNullOrWhiteSpace(SearchText) &&
                image.FileName.IndexOf(SearchText, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            if (!string.IsNullOrWhiteSpace(SelectedImageTagId) &&
                (image.TagIds is null || !image.TagIds.Contains(SelectedImageTagId)))
                continue;

            _document.Images.TryGetValue(image.Id, out var record);
            Images.Add(new SegmentationImageItem
            {
                ImageId = image.Id,
                FileName = image.FileName,
                StatusText = FormatStatus(record),
                DisplayText = $"{image.DisplayIndex:000}  {image.FileName}  [{FormatStatus(record)}]"
            });
        }

        if (keepId is not null)
            SelectedImage = Images.FirstOrDefault(i => i.ImageId == keepId) ?? Images.FirstOrDefault();
    }

    private void LoadImage(SegmentationImageItem item)
    {
        // 先把上一張（畫布實際所屬）的遮罩存回原影像／視圖，再切換。
        PersistCurrentCanvas();
        _loadTracker.BeginLoad();
        var project = _session.ActiveProject!;
        var record = project.Catalog.Images.First(i => i.Id == item.ImageId);
        var path = ProjectService.ResolveImagePath(project.RootPath, record);
        try
        {
            CurrentBitmap = _loader.LoadFullImage(path);
        }
        catch (Exception ex)
        {
            CurrentBitmap = null;
            StatusText = "無法載入影像：" + ex.Message;
            return;
        }

        int width = CurrentBitmap.PixelWidth;
        int height = CurrentBitmap.PixelHeight;
        var viewId = ReloadViews(item.ImageId, width, height);
        SwitchView(viewId, force: true);
        RequestFit?.Invoke();
        ReloadComponents();
    }

    /// <summary>
    /// 重建視圖下拉清單。只讀上游視圖轉換「已套用」的快照（LastApplied）；
    /// 回傳預設要選取的視圖：有已套用視圖時選第一個已套用視圖，否則選整張圖。
    /// 這裡不會透過 SelectedView setter 觸發切換，避免在畫布尚未載入時誤存。
    /// </summary>
    private string ReloadViews(string imageId, int width, int height)
    {
        Views.Clear();
        Views.Add(new SegmentationViewChoice { ViewId = ViewClipBuilder.FullViewId, DisplayText = "整張圖" });
        var project = _session.ActiveProject!;
        var resolution = SegmentationUpstreamViews.Resolve(
            project.Flow,
            _nodeId,
            imageId,
            vcId => _session.ViewConverters.PeekOrDefault(project.RootPath, vcId));
        _upstreamNote = resolution.HasUpstream ? resolution.StatusNote : "";

        int i = 1;
        foreach (var view in resolution.AppliedViews)
        {
            Views.Add(new SegmentationViewChoice
            {
                ViewId = view.ViewId,
                DisplayText = $"已套用視圖 {i++}（{view.Width:0}×{view.Height:0}）",
                View = view
            });
        }

        // 先前畫過、但已不在目前已套用清單中的視圖仍列出，確保舊標註不會被藏起來。
        if (_document.Images.TryGetValue(imageId, out var storedImage))
        {
            foreach (var stored in storedImage.Views.Values)
            {
                if (string.Equals(stored.ViewId, ViewClipBuilder.FullViewId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (Views.Any(v => string.Equals(v.ViewId, stored.ViewId, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (!stored.HasDefect && !stored.HasFocusLearning && !stored.HasIgnore)
                    continue;
                Views.Add(new SegmentationViewChoice
                {
                    ViewId = stored.ViewId,
                    DisplayText = $"舊視圖 {stored.ViewId[..Math.Min(8, stored.ViewId.Length)]}（已不在套用清單，含標註）"
                });
            }
        }

        var preferred = resolution.AppliedViews.Count > 0
            ? Views.First(v => string.Equals(v.ViewId, resolution.AppliedViews[0].ViewId, StringComparison.OrdinalIgnoreCase))
            : Views[0];
        _suppressViewSwitch = true;
        try
        {
            SelectedView = preferred;
        }
        finally
        {
            _suppressViewSwitch = false;
        }

        _ = width;
        _ = height;
        return preferred.ViewId;
    }

    private void SwitchView(string viewId, bool force = false)
    {
        if (!force)
            PersistCurrentCanvas();
        if (CurrentBitmap is null || SelectedImage is null)
            return;
        int width = CurrentBitmap.PixelWidth;
        int height = CurrentBitmap.PixelHeight;
        var project = _session.ActiveProject!;
        var imageId = SelectedImage.ImageId;
        _loadTracker.BeginLoad();
        bool writeBlocked = false;
        ViewItem? view = Views.FirstOrDefault(v => v.ViewId == viewId)?.View;
        var notes = new List<string>();

        MaskCanvas canvas;
        try
        {
            canvas = LoadCanvasWithProtection(project.RootPath, imageId, viewId, width, height, view, notes, ref writeBlocked);
        }
        catch (Exception ex)
        {
            // 讀取失敗時不載入畫布，也不允許寫回，避免覆蓋原檔。
            canvas = new MaskCanvas(width, height);
            writeBlocked = true;
            notes.Add("讀取遮罩失敗，本次不會寫回磁碟：" + ex.Message);
        }

        var clip = ViewClipBuilder.FromView(width, height, view);
        _editor.ReplaceCanvas(canvas, clip);
        _editor.CurrentImageId = imageId;
        _editor.CurrentViewId = viewId;
        _editor.CurrentImage = RgbImageBufferConverter.FromBitmap(CurrentBitmap);
        _editor.Layer = _layer;
        _editor.BrushSize = BrushSize;
        _editor.MagicTolerance = MagicTolerance;
        _editor.MagicFillHoles = MagicFillHoles;
        _loadedViewGeometry = view;
        _loadTracker.MarkLoaded(imageId, viewId, writeBlocked);

        string viewText = viewId == ViewClipBuilder.FullViewId
            ? "目前檢視：整張圖"
            : (view is not null ? "目前檢視：已套用視圖 " : "目前檢視：視圖 ") + viewId[..Math.Min(8, viewId.Length)];
        var parts = new List<string> { viewText };
        if (!string.IsNullOrEmpty(_upstreamNote))
            parts.Add(_upstreamNote);
        parts.AddRange(notes);
        StatusText = string.Join("　", parts);
        RequestRefresh?.Invoke();
    }

    /// <summary>
    /// 載入遮罩並處理：尺寸不符（空白自動重建、非空白詢問）與上游視圖幾何改變（詢問，不自動刪除）。
    /// </summary>
    private MaskCanvas LoadCanvasWithProtection(string root, string imageId, string viewId, int width, int height, ViewItem? view, List<string> notes, ref bool writeBlocked)
    {
        var seg = _session.Segmentations;
        var inspection = seg.InspectMaskSize(root, _nodeId, imageId, viewId, width, height);
        if (inspection.SizeMismatch)
        {
            if (inspection.MismatchedFilesBlank && !inspection.AnyContent)
            {
                // 完全空白的錯誤尺寸遮罩（例如舊版寫出的 1×1）可安全重建。
                seg.DeleteMaskFiles(root, _nodeId, imageId, viewId);
                seg.UpdateRecordedSize(root, _document, imageId, viewId, width, height);
                notes.Add($"偵測到空白且尺寸不符的舊遮罩（{inspection.StoredWidth}×{inspection.StoredHeight}），已自動以 {width}×{height} 重建。");
            }
            else
            {
                var choice = AskChoice(
                    "遮罩尺寸不符",
                    $"這張圖的遮罩尺寸為 {inspection.StoredWidth}×{inspection.StoredHeight}，與目前影像 {width}×{height} 不符，且遮罩內含有標註。\n\n" +
                    "舊遮罩不會被自動刪除。請選擇：\n" +
                    "・保留舊遮罩：原檔保持不動，本次僅顯示空白畫布且不會寫回。\n" +
                    "・清空重建：刪除這份尺寸不符的遮罩，依目前尺寸重新開始。\n" +
                    "・僅先檢視：原檔保持不動，本次不寫回。");
                if (choice == MaskConflictChoice.Rebuild)
                {
                    seg.DeleteMaskFiles(root, _nodeId, imageId, viewId);
                    seg.UpdateRecordedSize(root, _document, imageId, viewId, width, height);
                    notes.Add($"已依你的選擇清空尺寸不符的遮罩，並以 {width}×{height} 重建。");
                }
                else
                {
                    writeBlocked = true;
                    notes.Add("遮罩尺寸不符且含標註：已保留原檔不動，本次不會寫回磁碟。");
                    return new MaskCanvas(width, height);
                }
            }
        }

        var canvas = seg.LoadCanvas(root, _nodeId, imageId, viewId, width, height);

        // 幾何改變偵測：只針對有對應上游視圖的分頁。
        if (view is not null &&
            _document.Images.TryGetValue(imageId, out var imageRecord) &&
            imageRecord.Views.TryGetValue(viewId, out var storedRecord) &&
            SegmentationUpstreamViews.GeometryDiffers(storedRecord, view))
        {
            bool blank = !canvas.HasAnyDefect() && !canvas.HasAny(canvas.Focus) && !canvas.HasAny(canvas.Ignore);
            if (blank)
            {
                notes.Add("上游視圖幾何已改變，但此視圖遮罩為空白，將在下次保存時記錄新幾何。");
            }
            else
            {
                var choice = AskChoice(
                    "上游視圖幾何已改變",
                    "上游視圖轉換的已套用視圖幾何與這份遮罩保存時不同。\n\n" +
                    $"保存時：{SegmentationUpstreamViews.Describe(storedRecord)}\n" +
                    $"目前：　{SegmentationUpstreamViews.Describe(view)}\n\n" +
                    "舊遮罩不會被自動刪除。請選擇：\n" +
                    "・保留舊遮罩：照原圖座標顯示舊標註，可繼續編輯；保存時改記錄目前幾何。\n" +
                    "・清空重建：清除此視圖遮罩，依新幾何重新標註。\n" +
                    "・僅先檢視：顯示舊標註，但本次不寫回磁碟。");
                if (choice == MaskConflictChoice.Rebuild)
                {
                    seg.DeleteMaskFiles(root, _nodeId, imageId, viewId);
                    canvas = new MaskCanvas(width, height);
                    notes.Add("已依你的選擇清空此視圖遮罩，請依新幾何重新標註。");
                }
                else if (choice == MaskConflictChoice.ViewOnly)
                {
                    writeBlocked = true;
                    notes.Add("上游視圖幾何已改變：僅先檢視舊遮罩，本次不會寫回磁碟。");
                }
                else
                {
                    notes.Add("上游視圖幾何已改變：已保留舊遮罩（未刪除），保存時會改記錄目前幾何。");
                }
            }
        }

        return canvas;
    }

    private MaskConflictChoice AskChoice(string title, string message)
    {
        // 沒有接上對話框時（例如測試），一律採最保守的「僅先檢視」，絕不刪除。
        return RequestMaskChoice?.Invoke(title, message) ?? MaskConflictChoice.ViewOnly;
    }

    private void PersistCurrentCanvas()
    {
        // 畫布尚未真正載入（例如剛建構時的 1×1 佔位畫布）時，禁止寫回磁碟。
        var target = _loadTracker.PersistTarget;
        if (target is null || CurrentBitmap is null)
            return;
        var (persistImageId, persistViewId) = target.Value;
        var project = _session.ActiveProject;
        if (project is null)
            return;
        try
        {
            if (_layer == AnnotationLayerType.FocusLearning)
            {
                var check = _editor.ValidateFocusSave();
                if (!check.Success && _editor.Canvas.HasAny(_editor.Canvas.Focus))
                {
                    RequestNotice?.Invoke("重點學習區", check.Message);
                    return;
                }
            }

            _session.Segmentations.SaveCanvas(project.RootPath, _document, persistImageId, persistViewId, _editor.Canvas);
            if (_loadedViewGeometry is not null)
                _session.Segmentations.SetViewGeometry(project.RootPath, _document, persistImageId, persistViewId, _loadedViewGeometry);
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
        }
    }

    private void SaveCurrent(bool jumpNext, bool asOk)
    {
        if (SelectedImage is null)
            return;
        var target = _loadTracker.PersistTarget;
        if (!_loadTracker.IsLoaded)
        {
            StatusText = "畫布尚未載入，未保存。";
            return;
        }

        if (target is null)
        {
            RequestNotice?.Invoke("保存", "目前為保護舊遮罩的檢視狀態，本次不會寫回磁碟。若確定要以目前畫布覆蓋，請重新開啟此圖並選擇「清空重建」。");
            return;
        }

        var (imageId, viewId) = target.Value;
        var project = _session.ActiveProject!;
        try
        {
            if (_layer == AnnotationLayerType.FocusLearning)
            {
                var check = _session.Segmentations.SaveFocusLearning(project.RootPath, _document, imageId, viewId, _editor.Canvas);
                if (!check.Success)
                {
                    RequestNotice?.Invoke("重點學習區", check.Message);
                    return;
                }
            }
            else if (asOk)
            {
                _session.Segmentations.SaveAsOk(project.RootPath, _document, imageId, viewId, _editor.Canvas);
            }
            else
            {
                _session.Segmentations.SaveCanvas(project.RootPath, _document, imageId, viewId, _editor.Canvas);
            }

            if (_loadedViewGeometry is not null)
            {
                _session.Segmentations.SetViewGeometry(project.RootPath, _document, imageId, viewId, _loadedViewGeometry);
            }

            StatusText = asOk ? "已保存為 OK 圖。" : "已保存當前缺陷標注。";
            ReloadImageList(keepSelection: true);
            ReloadComponents();
            if (jumpNext)
                MoveNext();
        }
        catch (Exception ex)
        {
            RequestNotice?.Invoke("保存失敗", ex.Message);
        }
    }

    private void MoveNext()
    {
        if (SelectedImage is null || Images.Count == 0)
            return;
        int idx = Images.IndexOf(SelectedImage);
        if (idx >= 0 && idx + 1 < Images.Count)
            SelectedImage = Images[idx + 1];
        else
            StatusText = "已是清單最後一張。";
    }

    private void SaveTestResult()
    {
        var project = _session.ActiveProject;
        if (project is null || SelectedImage is null)
        {
            var none = SaveTestResultAsLabel.Execute();
            RequestNotice?.Invoke("保存測試結果為標注", none.Message);
            return;
        }

        if (_loadTracker.PersistTarget is null)
        {
            RequestNotice?.Invoke("保存測試結果為標注", "畫布尚未載入或目前為保護舊遮罩的檢視狀態，未寫回標注。");
            return;
        }

        var infer = _session.Training.LoadThresholdsOrDefault(project.RootPath, _nodeId);
        var result = SaveTestResultAsLabel.Execute(
            _session.Training,
            _session.Segmentations,
            project,
            _document,
            (_loadTracker.LoadedImageId ?? SelectedImage.ImageId),
            (_loadTracker.LoadedViewId ?? _editor.CurrentViewId),
            _editor.Canvas,
            _editor,
            infer);
        RequestNotice?.Invoke("保存測試結果為標注", result.Message);
        StatusText = result.Message;
        RequestRefresh?.Invoke();
    }

    private void PreviewSmart()
    {
        var preview = _editor.PreviewSmart();
        StatusText = preview.Message;
        if (!preview.Success)
            RequestNotice?.Invoke("智能標注", preview.Message);
        RequestRefresh?.Invoke();
    }

    private void ApplySmart()
    {
        var result = _editor.ApplySmartPreview();
        StatusText = result.Message;
        if (!result.Success)
            RequestNotice?.Invoke("智能標注", result.Message);
        RequestRefresh?.Invoke();
    }

    private void ApplyMorphology()
    {
        byte classId = _layer == AnnotationLayerType.Defect ? LabelPaletteService.ResolvePaintId(_document.Palette) : (byte)0;
        int radius = MorphRadius;
        var shape = MorphSquare ? StructuringElementShape.Square : StructuringElementShape.Circle;
        var result = _editor.Morphology(classId, radius, shape);
        StatusText = result.Message;
        if (!result.Success)
            RequestNotice?.Invoke("腐蝕膨脹", result.Message);
        RequestRefresh?.Invoke();
    }

    private void AddLabel()
    {
        try
        {
            LabelPaletteService.Add(_document.Palette, NewLabelName, NewLabelColor);
            PersistPalette();
            ReloadLabels();
        }
        catch (Exception ex)
        {
            RequestNotice?.Invoke("新增標籤", ex.Message);
        }
    }

    private void RenameLabel()
    {
        if (SelectedLabel is null) return;
        try
        {
            LabelPaletteService.Rename(_document.Palette, SelectedLabel.Id, NewLabelName);
            PersistPalette();
            ReloadLabels();
        }
        catch (Exception ex)
        {
            RequestNotice?.Invoke("重新命名", ex.Message);
        }
    }

    private void RecolorLabel()
    {
        if (SelectedLabel is null) return;
        try
        {
            LabelPaletteService.ChangeColor(_document.Palette, SelectedLabel.Id, NewLabelColor);
            PersistPalette();
            ReloadLabels();
            RequestRefresh?.Invoke();
        }
        catch (Exception ex)
        {
            RequestNotice?.Invoke("修改顏色", ex.Message);
        }
    }

    private void DeleteLabel()
    {
        if (SelectedLabel is null) return;
        if (RequestConfirm?.Invoke("刪除標籤", $"確定刪除類別「{SelectedLabel.Name}」並清理對應遮罩嗎？") != true)
            return;
        var result = _editor.DeleteClass(SelectedLabel.Id, remapToDefault: false);
        if (!result.Success)
        {
            RequestNotice?.Invoke("刪除標籤", result.Message);
            return;
        }

        var project = _session.ActiveProject!;
        _session.Segmentations.RemapClassOnDisk(project.RootPath, _document, SelectedLabel.Id, 0);
        PersistPalette();
        ReloadLabels();
        RequestRefresh?.Invoke();
    }

    private void ApplyDrawingColor()
    {
        try
        {
            LabelPaletteService.SetDrawingColor(_document.Palette, DrawingColor);
            PersistPalette();
            StatusText = "已更新繪製過程顏色。";
        }
        catch (Exception ex)
        {
            RequestNotice?.Invoke("繪製過程顏色", ex.Message);
        }
    }

    private void PersistPalette()
    {
        var project = _session.ActiveProject;
        if (project is null) return;
        _session.Segmentations.SaveDocument(project.RootPath, _document);
    }

    private void ReloadLabels()
    {
        Labels.Clear();
        foreach (var label in _document.Palette.Classes)
        {
            Labels.Add(new LabelClassItem
            {
                Id = label.Id,
                Name = label.Name,
                Color = label.Color,
                Visible = label.Visible,
                DisplayText = $"{(label.Visible ? "☑" : "☐")}  {label.Name}  {label.Color}"
            });
        }

        var targets = new List<string> { "所有類別" };
        targets.AddRange(Labels.Select(l => l.Name));
        EraseTargetNames = targets;
        OnPropertyChanged(nameof(EraseTargetNames));
        SelectedLabel = Labels.FirstOrDefault(l => l.Id == _document.Palette.SelectedLabelId) ?? Labels.FirstOrDefault();
    }

    private void ReloadComponents()
    {
        Components.Clear();
        var project = _session.ActiveProject;
        if (project is null || CurrentBitmap is null)
            return;

        PersistCurrentCanvas();
        var targets = new List<(string ImageId, string ViewId, int Width, int Height)>();
        IEnumerable<SegmentationImageItem> source = _listScope switch
        {
            AnnotationListScope.CurrentImage when SelectedImage is not null => [SelectedImage],
            AnnotationListScope.CurrentFilteredList => Images,
            _ => project.Catalog.Images.Select(i => new SegmentationImageItem { ImageId = i.Id, FileName = i.FileName })
        };

        foreach (var image in source)
        {
            int w = CurrentBitmap.PixelWidth;
            int h = CurrentBitmap.PixelHeight;
            var record = project.Catalog.Images.FirstOrDefault(i => i.Id == image.ImageId);
            if (record is not null && record.Width > 0 && record.Height > 0 && image.ImageId != SelectedImage?.ImageId)
            {
                w = record.Width;
                h = record.Height;
            }

            if (_document.Images.TryGetValue(image.ImageId, out var stored))
            {
                foreach (var view in stored.Views.Values)
                {
                    // 舊版 bug 可能留下 1×1 紀錄；尺寸與影像不符時改用影像尺寸，空白者會在合併時略過。
                    bool same = view.Width == w && view.Height == h;
                    targets.Add((image.ImageId, view.ViewId, same ? view.Width : w, same ? view.Height : h));
                }
            }
            else
            {
                targets.Add((image.ImageId, ViewClipBuilder.FullViewId, w, h));
            }
        }

        List<AnnotationComponentInfo> all;
        try
        {
            all = _session.Segmentations.CollectComponents(project.RootPath, _document, targets);
        }
        catch (Exception ex)
        {
            StatusText = "讀取標注失敗：" + ex.Message;
            return;
        }

        byte? classId = byte.TryParse(FilterClassId, out var parsed) ? parsed : null;
        var criteria = new AnnotationFilterCriteria
        {
            ClassId = classId,
            Collection = (AnnotationCollectionKind)Math.Clamp(FilterCollectionIndex, 0, 5)
        };
        var filtered = AnnotationQueryEngine.Filter(all, criteria, _document.Images);
        foreach (var item in filtered)
        {
            Components.Add(new AnnotationComponentItem
            {
                Info = item,
                DisplayText = $"{item.ClassName}  {item.ImageId[..Math.Min(6, item.ImageId.Length)]}  面積 {item.Area}  ({item.X:0},{item.Y:0})"
            });
        }

        var report = AnnotationQueryEngine.BuildDistribution(filtered, CurrentBitmap.PixelWidth, CurrentBitmap.PixelHeight);
        FillBars(ClassBars, report.ClassDistribution);
        FillBars(WidthBars, report.WidthHistogram);
        FillBars(HeightBars, report.HeightHistogram);
        FillBars(AngleBars, report.AngleHistogram);
        FillBars(AreaBars, report.AreaHistogram);
        FillBars(PositionBars, report.Quadrants);
        DistributionSummary = $"連通區域 {report.TotalComponents} 個；類別桶合計 {AnnotationQueryEngine.HistogramTotal(report.ClassDistribution)}。";
        OnPropertyChanged(nameof(DistributionSummary));
    }

    private static void FillBars(ObservableCollection<HistogramBarItem> target, IReadOnlyList<HistogramBucket> buckets)
    {
        target.Clear();
        int max = Math.Max(1, buckets.Count == 0 ? 1 : buckets.Max(b => b.Count));
        foreach (var bucket in buckets)
        {
            target.Add(new HistogramBarItem
            {
                Label = bucket.Label,
                Count = bucket.Count,
                BarWidth = 8 + 160.0 * bucket.Count / max
            });
        }
    }

    private string? FindPrecedingViewConverter()
    {
        var project = _session.ActiveProject;
        if (project is null) return null;
        foreach (var edge in FlowGraph.Incoming(project.Flow, _nodeId))
        {
            var node = FlowGraph.FindNode(project.Flow, edge.FromNodeId);
            if (node is not null && string.Equals(node.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
                return node.Id;
        }

        return null;
    }

    private static string FormatStatus(SegmentationImageRecord? record)
    {
        if (record is null)
            return "未標注";
        var parts = new List<string>();
        parts.Add(record.Status switch
        {
            SegmentationImageStatus.Ok => "OK",
            SegmentationImageStatus.Ng => "NG",
            _ => "未標注"
        });
        if (record.HasFocusLearning) parts.Add("重點學習");
        if (record.HasIgnore) parts.Add("不學習");
        return string.Join("／", parts);
    }
}

public enum SegmentationCanvasToolKind
{
    CircleBrush,
    SquareBrush,
    LineBrush,
    SquareLineBrush,
    PenFill,
    PencilFill,
    TwoPointCircle,
    MagicWand,
    SmartForeground,
    SmartBackground,
    Eraser,
    Pan
}

public sealed class SegmentationImageItem
{
    public string ImageId { get; set; } = "";
    public string FileName { get; set; } = "";
    public string StatusText { get; set; } = "";
    public string DisplayText { get; set; } = "";
}

public sealed class SegmentationViewChoice
{
    public string ViewId { get; set; } = "";
    public string DisplayText { get; set; } = "";
    public ViewItem? View { get; set; }
}

public sealed class LabelClassItem
{
    public byte Id { get; set; }
    public string Name { get; set; } = "";
    public string Color { get; set; } = "";
    public bool Visible { get; set; }
    public string DisplayText { get; set; } = "";
}

public sealed class AnnotationComponentItem
{
    public AnnotationComponentInfo Info { get; set; } = new();
    public string DisplayText { get; set; } = "";
}

public sealed class HistogramBarItem
{
    public string Label { get; set; } = "";
    public int Count { get; set; }
    public double BarWidth { get; set; }
}

public sealed class TagChoiceLite
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}
