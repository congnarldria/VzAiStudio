using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.ViewModels;

/// <summary>
/// 分割標注工作區畫面狀態。檔案讀寫交給 StudioSession，演算法交給 Core。
/// </summary>
public sealed partial class SegmentationViewModel : ViewModelBase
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
    private SegmentationCanvasToolKind _currentToolKind = SegmentationCanvasToolKind.Pan;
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
    // 標注篩選：類別屬性下拉選單的選取索引（0＝全部屬性）。
    private int _filterAttributeIndex;
    private string _selectedLabelAttribute = LabelClassAttributes.NgDefect;
    // 標注篩選：位置、寬、高、角度、面積的範圍文字（空白＝不限制）。
    private string _filterMinX = "";
    private string _filterMaxX = "";
    private string _filterMinY = "";
    private string _filterMaxY = "";
    private string _filterMinWidth = "";
    private string _filterMaxWidth = "";
    private string _filterMinHeight = "";
    private string _filterMaxHeight = "";
    private string _filterMinAngle = "";
    private string _filterMaxAngle = "";
    private string _filterMinArea = "";
    private string _filterMaxArea = "";
    private string _filterSummary = "未設定篩選條件，顯示全部標注。";
    private string _smartHint = SmartSegmentationEngine.UsageHint;
    private AnnotationComponentInfo? _highlight;

    // ── VZA-9：畫布載入狀態追蹤 ──
    // 只有真正載入過某張影像／視圖的畫布後，才允許把畫布寫回磁碟；
    // 寫回時一律使用「畫布當初載入時的影像與視圖」，避免換圖時把上一張的遮罩寫到新圖。
    private readonly SegmentationCanvasLoadTracker _loadTracker = new();
    private ViewItem? _loadedViewGeometry;
    private bool _suppressViewSwitch;
    private bool _suppressListReload;
    private string _upstreamNote = "";

    // ── 分割工作區看圖／圖層顯示與即時資訊狀態 ──
    private bool _showDefectLayer = true;
    private bool _showIgnoreLayer = true;
    private bool _showPredictionLayer = true;
    private bool _showFocusLayer = true;
    private bool _showLabelNames = true;
    private bool _showDefectScores = true;
    private bool _isImageInfoVisible;
    private string _currentImagePath = "";
    private string _currentImageFileName = "尚未載入影像";
    private string _currentImageDimensionsText = "-";
    private string _currentImageChannelText = "-";
    private string _currentViewIdText = "-";
    private string _currentZoomText = "Zoom: 1.00x";
    private string _hoverCoordText = "X: -, Y: -";
    private string _judgmentBadgeText = "未檢";
    private bool _isJudgmentOk;
    private bool _isJudgmentNg;
    private byte[]? _currentPredictionMask;
    private IReadOnlyList<PredictedRegion> _currentPredictionRegions = Array.Empty<PredictedRegion>();

    public SegmentationViewModel(StudioSession session, string nodeId, VzAiStudio.App.Services.FullImageCache? sharedImages = null)
    {
        _session = session;
        _nodeId = nodeId;
        _fullImageCache = sharedImages ?? new VzAiStudio.App.Services.FullImageCache();
        var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        _document = session.Segmentations.LoadOrCreate(project, nodeId);
        _editor = new SegmentationEditorState(_document, new MaskCanvas(1, 1));
        _useDefaultLabel = _document.Palette.UseDefaultLabel;
        _drawingColor = _document.Palette.DrawingColor;
        // 讀取上次使用的標注填色不透明度；舊設定檔沒有此欄位時為標準 45%。
        try
        {
            _overlayOpacity = AnnotationOverlayComposer.ClampOpacity(session.Preferences.LoadPreferences().AnnotationFillOpacity);
        }
        catch
        {
            _overlayOpacity = AnnotationOverlayComposer.DefaultFillOpacity;
        }

        var node = FlowGraph.FindNode(project.Flow, nodeId);
        NodeTitle = (node?.DisplayName ?? "分割") + " — 分割標注工作區";

        BindCommands();
        InitializeImageList();
        ReloadLabels();
        ReloadImageList();
        // 不在建構式載入第一張圖：此時視窗還沒接上 RequestMaskChoice，
        // 若第一張圖遇到遮罩尺寸不符或上游視圖幾何改變，三選一對話框不會出現，只會默默變成「僅先檢視」。
        // 改由視窗在接好事件後呼叫 LoadInitialImage()。
    }

    public event Action? RequestRefresh;
    public event Action? RequestFit;
    public event Action<SegmentationCanvasToolKind>? RequestTool;

    /// <summary>目前選取的標注工具。進入分割標注時預設為「平移／檢視」，避免誤點畫出筆刷點。</summary>
    public SegmentationCanvasToolKind CurrentToolKind
    {
        get => _currentToolKind;
        set => SetProperty(ref _currentToolKind, value);
    }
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

    /// <summary>3×3 九宮格位置分佈（左上到右下共 9 格）。</summary>
    public ObservableCollection<HistogramBarItem> NineGridCells { get; } = new();

    /// <summary>X 軸相對位置區間統計。</summary>
    public ObservableCollection<HistogramBarItem> PositionXBars { get; } = new();

    /// <summary>Y 軸相對位置區間統計。</summary>
    public ObservableCollection<HistogramBarItem> PositionYBars { get; } = new();

    /// <summary>標注篩選「屬性」下拉選單的選項。</summary>
    public ObservableCollection<string> AttributeFilterNames { get; } = new(LabelClassAttributes.BuildFilterChoices(null));

    /// <summary>類別屬性編輯下拉選單的選項。</summary>
    public ObservableCollection<string> LabelAttributeChoices { get; } = new(LabelClassAttributes.BuiltInChoices);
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

    public bool ShowDefectLayer { get => _showDefectLayer; set { if (SetProperty(ref _showDefectLayer, value)) RequestRefresh?.Invoke(); } }
    public bool ShowIgnoreLayer { get => _showIgnoreLayer; set { if (SetProperty(ref _showIgnoreLayer, value)) RequestRefresh?.Invoke(); } }
    public bool ShowPredictionLayer { get => _showPredictionLayer; set { if (SetProperty(ref _showPredictionLayer, value)) RequestRefresh?.Invoke(); } }
    public bool ShowFocusLayer { get => _showFocusLayer; set { if (SetProperty(ref _showFocusLayer, value)) RequestRefresh?.Invoke(); } }
    public bool ShowLabelNames { get => _showLabelNames; set { if (SetProperty(ref _showLabelNames, value)) RequestRefresh?.Invoke(); } }
    public bool ShowDefectScores { get => _showDefectScores; set { if (SetProperty(ref _showDefectScores, value)) RequestRefresh?.Invoke(); } }

    public bool IsImageInfoVisible { get => _isImageInfoVisible; set => SetProperty(ref _isImageInfoVisible, value); }
    public string CurrentImagePath { get => _currentImagePath; private set => SetProperty(ref _currentImagePath, value); }
    public string CurrentImageFileName { get => _currentImageFileName; private set => SetProperty(ref _currentImageFileName, value); }
    public string CurrentImageDimensionsText { get => _currentImageDimensionsText; private set => SetProperty(ref _currentImageDimensionsText, value); }
    public string CurrentImageChannelText { get => _currentImageChannelText; private set => SetProperty(ref _currentImageChannelText, value); }
    public string CurrentViewIdText { get => _currentViewIdText; private set => SetProperty(ref _currentViewIdText, value); }
    public string CurrentZoomText { get => _currentZoomText; private set => SetProperty(ref _currentZoomText, value); }
    public string HoverCoordText { get => _hoverCoordText; private set => SetProperty(ref _hoverCoordText, value); }
    public string JudgmentBadgeText { get => _judgmentBadgeText; private set => SetProperty(ref _judgmentBadgeText, value); }
    public bool IsJudgmentOk { get => _isJudgmentOk; private set => SetProperty(ref _isJudgmentOk, value); }
    public bool IsJudgmentNg { get => _isJudgmentNg; private set => SetProperty(ref _isJudgmentNg, value); }
    public byte[]? CurrentPredictionMask => _currentPredictionMask;
    public IReadOnlyList<PredictedRegion> CurrentPredictionRegions => _currentPredictionRegions;
    public ICommand? ToggleImageInfoCommand { get; private set; }

    public OverlayVisibilityOptions BuildLayerVisibility() => new()
    {
        ShowDefect = _showDefectLayer,
        ShowIgnore = _showIgnoreLayer,
        ShowPrediction = _showPredictionLayer,
        ShowFocus = _showFocusLayer
    };

    public void UpdateZoom(double zoom)
    {
        CurrentZoomText = string.Create(CultureInfo.InvariantCulture, $"Zoom: {zoom:0.00}x");
    }

    public void UpdateHoverPixel(MaskPoint? pixel, byte r, byte g, byte b, bool isGrayscale)
    {
        if (pixel is null)
        {
            HoverCoordText = "X: -, Y: -";
            return;
        }

        if (isGrayscale)
        {
            HoverCoordText = string.Create(CultureInfo.InvariantCulture, $"X: {pixel.Value.X}, Y: {pixel.Value.Y} | R: {r}, G: {g}, B: {b} | Gray: {r}");
        }
        else
        {
            HoverCoordText = string.Create(CultureInfo.InvariantCulture, $"X: {pixel.Value.X}, Y: {pixel.Value.Y} | R: {r}, G: {g}, B: {b}");
        }
    }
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
    public ICommand ApplyEdgeSnapCommand { get; private set; } = null!;
    public ICommand CancelEdgeSnapCommand { get; private set; } = null!;
    public ICommand FitCommand { get; private set; } = null!;
    public ICommand AddLabelCommand { get; private set; } = null!;
    public ICommand RenameLabelCommand { get; private set; } = null!;
    public ICommand RecolorLabelCommand { get; private set; } = null!;
    public ICommand DeleteLabelCommand { get; private set; } = null!;
    public ICommand ApplyDrawingColorCommand { get; private set; } = null!;
    public ICommand ApplyLabelAttributeCommand { get; private set; } = null!;
    public ICommand RefreshComponentsCommand { get; private set; } = null!;
    public ICommand ResetAnnotationFilterCommand { get; private set; } = null!;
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
        set
        {
            // 重載清單時文字框可能回寫，此時不可再進一次重載，否則清單會整份重複。
            if (_suppressListReload)
            {
                _searchText = value ?? "";
                return;
            }
            if (SetProperty(ref _searchText, value ?? ""))
                ReloadImageList(keepSelection: true);
        }
    }

    public string SelectedImageTagId
    {
        get => _selectedImageTagId;
        set
        {
            // ComboBox 在 ItemsSource 被清空時會把 SelectedValue 寫成 null，若此時重載就會疊出第二份清單，Tag 也會變空白。
            if (_suppressListReload)
            {
                _selectedImageTagId = value ?? "";
                return;
            }
            if (SetProperty(ref _selectedImageTagId, value ?? ""))
                ReloadImageList(keepSelection: true);
        }
    }

    public SegmentationImageItem? SelectedImage
    {
        get => _selectedImage;
        set
        {
            if (_suppressListReload)
            {
                _selectedImage = value;
                OnPropertyChanged();
                return;
            }
            if (!SetProperty(ref _selectedImage, value) || value is null)
                return;
            BeginLoadImage(value);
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
            if (_document.Palette.LockedLabelId is byte lockedId && lockedId != value.Id)
            {
                var lockedName = _document.Palette.Classes.FirstOrDefault(c => c.Id == lockedId)?.Name ?? lockedId.ToString();
                StatusText = $"標籤已鎖定為「{lockedName}」，繪製仍使用鎖定的類別；取消「鎖定單一標籤」後才會改用「{value.Name}」。";
            }
            // 切換類別後，筆刷游標預覽要立即換成該類別顏色。
            RequestRefresh?.Invoke();
            SyncSelectedLabelAttribute();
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

    /// <summary>標注填色不透明度（0.0～1.0）。0 代表透明（純外框），仍保留彩色輪廓。</summary>
    public double OverlayOpacity
    {
        get => _overlayOpacity;
        set
        {
            if (SetProperty(ref _overlayOpacity, AnnotationOverlayComposer.ClampOpacity(value)))
            {
                OnPropertyChanged(nameof(OverlayOpacityPercentText));
                PersistOverlayOpacity();
                RequestRefresh?.Invoke();
            }
        }
    }

    /// <summary>透明度滑桿旁的即時百分比文字。</summary>
    public string OverlayOpacityPercentText => $"{AnnotationOverlayComposer.ToPercent(_overlayOpacity)}%";

    /// <summary>透明度快捷按鈕：參數為百分比字串（0、25、45、75、100）。</summary>
    public ICommand SetOverlayOpacityCommand { get; private set; } = null!;

    /// <summary>常用高對比類別顏色快捷色票。</summary>
    public IReadOnlyList<string> QuickLabelColors { get; } =
    [
        "#E74C3C", "#FF8C00", "#F1C40F", "#00E676", "#00FFFF",
        "#3B9EFF", "#FF00FF", "#FFFFFF", "#9B59B6", "#2ECC71"
    ];

    /// <summary>點選快捷色票：立即把目前選取的類別改成該顏色，並同步更新遮罩疊加與筆刷游標。</summary>
    public ICommand QuickRecolorCommand { get; private set; } = null!;

    private void PersistOverlayOpacity()
    {
        try
        {
            var pref = _session.Preferences.LoadPreferences();
            pref.AnnotationFillOpacity = _overlayOpacity;
            _session.Preferences.SavePreferences(pref);
        }
        catch
        {
            // 偏好設定寫入失敗不影響標注操作，下次開啟時回到預設值即可。
        }
    }

    private void ApplyQuickColor(object? parameter)
    {
        if (parameter is not string hex)
            return;
        NewLabelColor = hex;
        if (SelectedLabel is null)
        {
            StatusText = $"已選顏色 {hex}，請先在清單選取要修改顏色的類別。";
            return;
        }

        RecolorLabel();
        StatusText = $"已將類別「{SelectedLabel?.Name}」顏色改為 {hex}，遮罩與筆刷游標已同步更新。";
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

    /// <summary>鎖定單一標籤：勾選時把目前選取的類別鎖定為繪製類別，之後點選其他類別也不會改變畫筆類別。</summary>
    public bool IsLabelLocked
    {
        get => _document.Palette.LockedLabelId is not null;
        set
        {
            if (value)
            {
                var target = SelectedLabel ?? Labels.FirstOrDefault();
                if (target is null)
                {
                    StatusText = "沒有可鎖定的標籤。";
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(LockedLabelText));
                    return;
                }

                _document.Palette.LockedLabelId = target.Id;
                StatusText = $"已鎖定單一標籤「{target.Name}」，缺陷圖層的畫筆、填充、智能標注與腐蝕膨脹都會使用此類別。";
            }
            else
            {
                _document.Palette.LockedLabelId = null;
                StatusText = "已解除標籤鎖定，繪製類別恢復依「使用預設標籤」與目前選取的類別決定。";
            }

            PersistPalette();
            OnPropertyChanged();
            OnPropertyChanged(nameof(LockedLabelText));
            RequestRefresh?.Invoke();
        }
    }

    /// <summary>鎖定狀態說明文字。</summary>
    public string LockedLabelText
    {
        get
        {
            if (_document.Palette.LockedLabelId is not byte id)
                return "未鎖定";
            var name = _document.Palette.Classes.FirstOrDefault(c => c.Id == id)?.Name ?? $"類別{id}";
            return $"已鎖定：{name}";
        }
    }

    /// <summary>貼邊標注靈敏度 0～100，調整後若有預覽會即時重算。</summary>
    public double EdgeSnapSensitivity
    {
        get => _editor.EdgeSnapOptions.Sensitivity;
        set
        {
            double v = Math.Clamp(Math.Round(value), 0, 100);
            if (Math.Abs(_editor.EdgeSnapOptions.Sensitivity - v) < 1e-9)
                return;
            _editor.EdgeSnapOptions.Sensitivity = v;
            OnPropertyChanged();
            RecomputeEdgeSnap();
        }
    }

    /// <summary>是否排除純黑／暗背景。</summary>
    public bool EdgeSnapExcludeDark
    {
        get => _editor.EdgeSnapOptions.ExcludeDarkBackground;
        set
        {
            if (_editor.EdgeSnapOptions.ExcludeDarkBackground == value)
                return;
            _editor.EdgeSnapOptions.ExcludeDarkBackground = value;
            OnPropertyChanged();
            RecomputeEdgeSnap();
        }
    }

    /// <summary>暗背景亮度閾值 0～255。</summary>
    public double EdgeSnapDarkThreshold
    {
        get => _editor.EdgeSnapOptions.DarkThreshold;
        set
        {
            double v = Math.Clamp(Math.Round(value), 0, 255);
            if (Math.Abs(_editor.EdgeSnapOptions.DarkThreshold - v) < 1e-9)
                return;
            _editor.EdgeSnapOptions.DarkThreshold = v;
            OnPropertyChanged();
            RecomputeEdgeSnap();
        }
    }

    /// <summary>貼邊邊緣平滑半徑 0～5。</summary>
    public int EdgeSnapSmoothRadius
    {
        get => _editor.EdgeSnapOptions.SmoothRadius;
        set
        {
            int v = Math.Clamp(value, 0, 5);
            if (_editor.EdgeSnapOptions.SmoothRadius == v)
                return;
            _editor.EdgeSnapOptions.SmoothRadius = v;
            OnPropertyChanged();
            RecomputeEdgeSnap();
        }
    }

    public bool HasEdgeSnapPreview => _editor.HasEdgeSnapPreview;

    /// <summary>貼邊框選：只產生預覽。</summary>
    public void PreviewEdgeSnapBox(MaskRect box)
    {
        var result = _editor.PreviewEdgeSnapBox(box);
        StatusText = result.Message;
        RequestRefresh?.Invoke();
    }

    /// <summary>貼邊點選：只產生預覽。</summary>
    public void PreviewEdgeSnapPoint(int x, int y)
    {
        var result = _editor.PreviewEdgeSnapPoint(x, y);
        StatusText = result.Message;
        RequestRefresh?.Invoke();
    }

    private void RecomputeEdgeSnap()
    {
        var result = _editor.RecomputeEdgeSnapPreview();
        if (result is not null)
            StatusText = "已依新的貼邊參數重算預覽。" + result.Message;
        RequestRefresh?.Invoke();
    }

    /// <summary>套用貼邊預覽到目前標籤並記入 Undo。回傳是否有處理貼邊預覽。</summary>
    public bool ApplyEdgeSnap()
    {
        if (!_editor.HasEdgeSnapPreview)
        {
            StatusText = "目前沒有貼邊預覽可套用。";
            return false;
        }

        var result = _editor.ApplyEdgeSnapPreview();
        if (result.Success)
            MarkAnnotationDirty();
        StatusText = result.Message;
        RequestRefresh?.Invoke();
        return true;
    }

    /// <summary>取消貼邊預覽，不改動正式標注。回傳是否原本有預覽。</summary>
    public bool CancelEdgeSnap()
    {
        bool had = _editor.HasEdgeSnapPreview || _editor.EdgeSnapLastResult is not null;
        _editor.CancelEdgeSnapPreview();
        if (had)
        {
            StatusText = "已取消貼邊預覽，正式標注未變更。";
            RequestRefresh?.Invoke();
        }

        return had;
    }

    public bool SmartFillHoles { get => _smartFillHoles; set { if (SetProperty(ref _smartFillHoles, value)) _editor.SmartFillHoles = value; } }
    public bool SmartSmooth { get => _smartSmooth; set { if (SetProperty(ref _smartSmooth, value)) _editor.SmartSmooth = value; } }
    public int MorphRadius { get => _morphRadius; set => SetProperty(ref _morphRadius, value); }
    public bool MorphSquare { get => _morphSquare; set => SetProperty(ref _morphSquare, value); }
    public string NewLabelName { get => _newLabelName; set => SetProperty(ref _newLabelName, value); }
    public string NewLabelColor { get => _newLabelColor; set => SetProperty(ref _newLabelColor, value); }
    public string DrawingColor { get => _drawingColor; set => SetProperty(ref _drawingColor, value); }
    public string FilterClassId { get => _filterClassId; set => SetProperty(ref _filterClassId, value); }
    public string FilterMinX { get => _filterMinX; set => SetProperty(ref _filterMinX, value); }
    public string FilterMaxX { get => _filterMaxX; set => SetProperty(ref _filterMaxX, value); }
    public string FilterMinY { get => _filterMinY; set => SetProperty(ref _filterMinY, value); }
    public string FilterMaxY { get => _filterMaxY; set => SetProperty(ref _filterMaxY, value); }
    public string FilterMinWidth { get => _filterMinWidth; set => SetProperty(ref _filterMinWidth, value); }
    public string FilterMaxWidth { get => _filterMaxWidth; set => SetProperty(ref _filterMaxWidth, value); }
    public string FilterMinHeight { get => _filterMinHeight; set => SetProperty(ref _filterMinHeight, value); }
    public string FilterMaxHeight { get => _filterMaxHeight; set => SetProperty(ref _filterMaxHeight, value); }
    public string FilterMinAngle { get => _filterMinAngle; set => SetProperty(ref _filterMinAngle, value); }
    public string FilterMaxAngle { get => _filterMaxAngle; set => SetProperty(ref _filterMaxAngle, value); }
    public string FilterMinArea { get => _filterMinArea; set => SetProperty(ref _filterMinArea, value); }
    public string FilterMaxArea { get => _filterMaxArea; set => SetProperty(ref _filterMaxArea, value); }

    /// <summary>標注篩選結果摘要（條件數、符合數、輸入錯誤說明）。</summary>
    public string FilterSummary { get => _filterSummary; private set => SetProperty(ref _filterSummary, value); }
    public int FilterCollectionIndex { get => _filterCollectionIndex; set => SetProperty(ref _filterCollectionIndex, value); }

    /// <summary>標注篩選「屬性」下拉選單索引（0＝全部屬性）。</summary>
    public int FilterAttributeIndex { get => _filterAttributeIndex; set => SetProperty(ref _filterAttributeIndex, value); }

    /// <summary>目前選取類別的類別屬性（可從下拉選擇或輸入自訂屬性）。</summary>
    public string SelectedLabelAttribute { get => _selectedLabelAttribute; set => SetProperty(ref _selectedLabelAttribute, value); }

    /// <summary>位置統計基準說明（原圖尺寸或標注座標範圍回退）。</summary>
    public string PositionBasisText { get; private set; } = "";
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
        MarkAnnotationDirty();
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
        BindAiPreLabelCommands();
        OpenTrainingCommand = new RelayCommand(() => RequestOpenTraining?.Invoke());
        UndoCommand = new RelayCommand(() => { if (_editor.Undo()) { MarkAnnotationDirty(); StatusText = "已復原。"; RequestRefresh?.Invoke(); } });
        RedoCommand = new RelayCommand(() => { if (_editor.Redo()) { MarkAnnotationDirty(); StatusText = "已重做。"; RequestRefresh?.Invoke(); } });
        InvertCommand = new RelayCommand(() => { _editor.Invert(); MarkAnnotationDirty(); StatusText = "已反選目前圖層。"; RequestRefresh?.Invoke(); });
        MorphologyCommand = new RelayCommand(ApplyMorphology);
        PreviewSmartCommand = new RelayCommand(PreviewSmart);
        ApplySmartCommand = new RelayCommand(ApplySmart);
        ClearSmartCommand = new RelayCommand(() => { _editor.ClearSmartStrokes(); StatusText = "已清除智能標注筆劃。"; RequestRefresh?.Invoke(); });
        ApplyEdgeSnapCommand = new RelayCommand(() => ApplyEdgeSnap());
        CancelEdgeSnapCommand = new RelayCommand(() => CancelEdgeSnap());
        FitCommand = new RelayCommand(() => RequestFit?.Invoke());
        ToggleImageInfoCommand = new RelayCommand(() => IsImageInfoVisible = !IsImageInfoVisible);
        AddLabelCommand = new RelayCommand(AddLabel);
        RenameLabelCommand = new RelayCommand(RenameLabel);
        RecolorLabelCommand = new RelayCommand(RecolorLabel);
        DeleteLabelCommand = new RelayCommand(DeleteLabel);
        ApplyDrawingColorCommand = new RelayCommand(ApplyDrawingColor);
        ApplyLabelAttributeCommand = new RelayCommand(ApplyLabelAttribute);
        SetOverlayOpacityCommand = new RelayCommand(parameter =>
        {
            if (parameter is string text && double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double percent))
            {
                OverlayOpacity = AnnotationOverlayComposer.FromPercent(percent);
                StatusText = AnnotationOverlayComposer.ToPercent(OverlayOpacity) == 0
                    ? "標注透明度：透明（純外框 0%），遮罩內部透明，僅保留彩色輪廓邊線。"
                    : $"標注透明度：{OverlayOpacityPercentText}。";
            }
        });
        QuickRecolorCommand = new RelayCommand(ApplyQuickColor);
        RefreshComponentsCommand = new RelayCommand(ReloadComponents);
        ResetAnnotationFilterCommand = new RelayCommand(ResetAnnotationFilter);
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
                CurrentToolKind = tool;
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
        if (_suppressListReload)
            return;

        var keepId = keepSelection ? SelectedImage?.ImageId : null;
        var keepTag = SelectedImageTagId ?? "";
        var keepSearch = SearchText ?? "";
        _suppressListReload = true;
        try
        {
            Images.Clear();
            ImageTags.Clear();
            ImageTags.Add(new TagChoiceLite { Id = "", Name = "（全部 Tag）" });
            foreach (var tag in project.Tags.Tags.Where(t => t.Kind == TagKind.Image))
                ImageTags.Add(new TagChoiceLite { Id = tag.Id, Name = tag.Name });

            foreach (var image in project.Catalog.Images)
            {
                if (!string.IsNullOrWhiteSpace(keepSearch) &&
                    image.FileName.IndexOf(keepSearch, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                if (!string.IsNullOrWhiteSpace(keepTag) &&
                    (image.TagIds is null || !image.TagIds.Contains(keepTag)))
                    continue;

                _document.Images.TryGetValue(image.Id, out var record);
                string path;
                try
                {
                    path = ProjectService.ResolveImagePath(project.RootPath, image);
                }
                catch
                {
                    path = "";
                }

                Images.Add(new SegmentationImageItem
                {
                    ImageId = image.Id,
                    FileName = image.FileName,
                    FilePath = path,
                    DisplayIndex = image.DisplayIndex,
                    StatusText = FormatStatus(record),
                    IsAnnotated = record is not null && record.Status != SegmentationImageStatus.Unlabeled,
                    DisplayText = $"{image.DisplayIndex:000}  {image.FileName}  [{FormatStatus(record)}]"
                });
            }

            // 下拉被清空後要寫回原本的 Tag，否則畫面會變成空白。
            _selectedImageTagId = keepTag;
            _searchText = keepSearch;
            OnPropertyChanged(nameof(SelectedImageTagId));
            OnPropertyChanged(nameof(SearchText));

            if (keepId is not null)
            {
                // 同一張圖只換清單項目，不重新載入畫布，避免保存後又觸發一次換圖。
                _selectedImage = Images.FirstOrDefault(i => i.ImageId == keepId) ?? Images.FirstOrDefault();
                OnPropertyChanged(nameof(SelectedImage));
            }
        }
        finally
        {
            _suppressListReload = false;
        }

        ReloadVisibleThumbnails();
    }

    private void LoadImage(SegmentationImageItem item) => BeginLoadImage(item);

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
            PersistCurrentCanvas(waitForDisk: false);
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
            lock (_documentGate)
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
        var imgBuf = RgbImageBufferConverter.FromBitmap(CurrentBitmap);
        _editor.CurrentImage = imgBuf;
        CurrentImageDimensionsText = string.Create(CultureInfo.InvariantCulture, $"{width} × {height}");
        CurrentImageChannelText = imgBuf.IsGrayscale ? "灰階 1ch" : "彩色 3ch";
        CurrentViewIdText = viewId == ViewClipBuilder.FullViewId ? "整張圖 (full)" : viewId;
        RefreshPredictionOverlayForCurrentImage(project.RootPath, imageId, width, height);
        _editor.Layer = _layer;
        _editor.BrushSize = BrushSize;
        _editor.MagicTolerance = MagicTolerance;
        _editor.MagicFillHoles = MagicFillHoles;
        _loadedViewGeometry = view;
        _loadTracker.MarkLoaded(imageId, viewId, writeBlocked);
        _dirtySave.MarkClean();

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

    private void RefreshPredictionOverlayForCurrentImage(string projectRoot, string imageId, int width, int height)
    {
        _currentPredictionMask = null;
        _currentPredictionRegions = Array.Empty<PredictedRegion>();

        if (!_session.Training.HasPrediction(projectRoot, _nodeId, imageId))
        {
            JudgmentBadgeText = "未檢";
            IsJudgmentOk = false;
            IsJudgmentNg = false;
            return;
        }

        try
        {
            var infer = _session.Training.LoadThresholdsOrDefault(projectRoot, _nodeId);
            var applied = _session.Training.RecalcFromCache(projectRoot, _nodeId, imageId, infer);
            int expected = checked(width * height);
            if (applied.Mask.Length == expected)
            {
                var binary = new byte[expected];
                for (int i = 0; i < expected; i++)
                {
                    if (applied.Mask[i] != 0)
                        binary[i] = 1;
                }
                _currentPredictionMask = binary;
            }
            _currentPredictionRegions = applied.Regions;
            bool isNg = applied.Regions.Count > 0;
            JudgmentBadgeText = isNg ? "NG" : "OK";
            IsJudgmentOk = !isNg;
            IsJudgmentNg = isNg;
        }
        catch
        {
            JudgmentBadgeText = "未檢";
            IsJudgmentOk = false;
            IsJudgmentNg = false;
        }
    }

    /// <summary>
    /// 載入遮罩並處理：尺寸不符（空白自動重建、非空白詢問）與上游視圖幾何改變（詢問，不自動刪除）。
    /// </summary>
    private MaskCanvas LoadCanvasWithProtection(string root, string imageId, string viewId, int width, int height, ViewItem? view, List<string> notes, ref bool writeBlocked)
    {
        // 上一張若還在背景存檔，先用記憶體快照，避免讀到尚未寫完的舊檔。
        if (TryGetPendingCanvas(imageId, viewId, width, height, out var pending))
            return pending;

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

    /// <summary>離開標注工作區或開啟訓練前，把目前畫布的標注寫回。離開時會等到磁碟寫完，避免遺失。</summary>
    public void FlushPendingAnnotation()
    {
        PersistCurrentCanvas(waitForDisk: true);
        _saveQueue.Flush();
    }

    /// <summary>畫布被編輯後標成 dirty。未標記者換圖不會寫檔。</summary>
    public void MarkAnnotationDirty() => _dirtySave.MarkDirty();

    private void PersistCurrentCanvas(bool waitForDisk = false)
    {
        // 畫布尚未真正載入（例如剛建構時的 1×1 佔位畫布）時，禁止寫回磁碟。
        var target = _loadTracker.PersistTarget;
        if (target is null || CurrentBitmap is null)
        {
            if (waitForDisk)
                _saveQueue.Flush();
            return;
        }

        if (!_dirtySave.ShouldSave())
        {
            if (waitForDisk)
                _saveQueue.Flush();
            return;
        }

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

            // 先快照，再背景寫入。換圖不必等硬碟，但快照綁定當初載入的影像與視圖。
            // 只有 dirty 才會走到這裡，未修改的影像不會寫檔，也不會留下自動保存日誌。
            var snapshot = _editor.Canvas.Clone();
            var geometry = _loadedViewGeometry;
            var root = project.RootPath;
            RememberPendingCanvas(persistImageId, persistViewId, snapshot);
            _dirtySave.MarkClean();
            _saveQueue.Enqueue(() =>
            {
                lock (_documentGate)
                {
                    _session.Segmentations.SaveCanvas(root, _document, persistImageId, persistViewId, snapshot);
                    if (geometry is not null)
                        _session.Segmentations.SetViewGeometry(root, _document, persistImageId, persistViewId, geometry);
                }

                _dirtySave.RecordSuccessfulWrite();
                lock (_documentGate)
                    _pendingCanvases.Remove(PendingKey(persistImageId, persistViewId));
                _session.Logs.Info("分割標注存檔（離開或切換時自動保存）：節點 " + _nodeId + "，影像 " + persistImageId + "，視圖 " + persistViewId);
            });

            if (waitForDisk)
                _saveQueue.Flush();
        }
        catch (Exception ex)
        {
            _dirtySave.RecordFailedWrite();
            StatusText = ex.Message;
            _session.Logs.Error("分割標注存檔", "切換或離開時保存標注失敗：\n" + ex, ex);
            if (waitForDisk)
                throw;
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
            // 手動保存前先等背景佇列寫完，避免舊快照覆蓋這次結果。
            _saveQueue.Flush();
            if (_layer == AnnotationLayerType.FocusLearning)
            {
                SegmentationOperationResult check;
                lock (_documentGate)
                    check = _session.Segmentations.SaveFocusLearning(project.RootPath, _document, imageId, viewId, _editor.Canvas);
                if (!check.Success)
                {
                    RequestNotice?.Invoke("重點學習區", check.Message);
                    return;
                }
            }
            else if (asOk)
            {
                lock (_documentGate)
                    _session.Segmentations.SaveAsOk(project.RootPath, _document, imageId, viewId, _editor.Canvas);
                _session.Logs.Info("分割標注存檔（保存為 OK）：節點 " + _nodeId + "，影像 " + imageId + "，視圖 " + viewId);
            }
            else
            {
                lock (_documentGate)
                    _session.Segmentations.SaveCanvas(project.RootPath, _document, imageId, viewId, _editor.Canvas);
                _session.Logs.Info("分割標注存檔：節點 " + _nodeId + "，影像 " + imageId + "，視圖 " + viewId);
            }

            if (_loadedViewGeometry is not null)
            {
                _session.Segmentations.SetViewGeometry(project.RootPath, _document, imageId, viewId, _loadedViewGeometry);
            }

            StatusText = asOk ? "已保存為 OK 圖。" : "已保存當前缺陷標注。";
            _dirtySave.MarkClean();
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
        if (result.Success)
            MarkAnnotationDirty();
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
        if (result.Success)
            MarkAnnotationDirty();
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
                DisplayText = $"{(label.Visible ? "☑" : "☐")}  {label.Name}  {label.Color}  ［{LabelClassAttributes.NormalizeClassAttribute(label.Attribute)}］"
            });
        }

        var targets = new List<string> { "所有類別" };
        targets.AddRange(Labels.Select(l => l.Name));
        EraseTargetNames = targets;
        OnPropertyChanged(nameof(EraseTargetNames));
        SelectedLabel = Labels.FirstOrDefault(l => l.Id == _document.Palette.SelectedLabelId) ?? Labels.FirstOrDefault();
        RefreshAttributeChoices();
        SyncSelectedLabelAttribute();
        LabelPaletteService.Normalize(_document.Palette);
        OnPropertyChanged(nameof(IsLabelLocked));
        OnPropertyChanged(nameof(LockedLabelText));
    }

    private void ReloadComponents()
    {
        Components.Clear();
        var project = _session.ActiveProject;
        if (project is null || CurrentBitmap is null)
            return;

        // 元件清單讀磁碟。只有目前畫布真的改過才先寫回，避免未修改影像被重寫。
        if (_dirtySave.IsDirty)
            PersistCurrentCanvas(waitForDisk: true);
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

        // 標注篩選：類別、屬性、集合、位置 X／Y、寬、高、角度、面積。輸入錯誤時誠實提示，不默默忽略條件。
        RefreshAttributeChoices();
        string? attributeFilter = FilterAttributeIndex > 0 && FilterAttributeIndex < AttributeFilterNames.Count
            ? AttributeFilterNames[FilterAttributeIndex]
            : null;
        var parsedFilter = AnnotationFilterInputParser.Parse(new AnnotationFilterInput
        {
            ClassIdText = FilterClassId,
            ClassAttribute = attributeFilter,
            Collection = (AnnotationCollectionKind)Math.Clamp(FilterCollectionIndex, 0, 5),
            MinX = FilterMinX,
            MaxX = FilterMaxX,
            MinY = FilterMinY,
            MaxY = FilterMaxY,
            MinWidth = FilterMinWidth,
            MaxWidth = FilterMaxWidth,
            MinHeight = FilterMinHeight,
            MaxHeight = FilterMaxHeight,
            MinAngle = FilterMinAngle,
            MaxAngle = FilterMaxAngle,
            MinArea = FilterMinArea,
            MaxArea = FilterMaxArea
        });
        if (!parsedFilter.Success)
        {
            FilterSummary = parsedFilter.Message;
            StatusText = parsedFilter.Message;
            DistributionSummary = parsedFilter.Message;
            OnPropertyChanged(nameof(DistributionSummary));
            return;
        }

        var filtered = AnnotationQueryEngine.Filter(all, parsedFilter.Criteria, _document.Images);
        FilterSummary = $"{parsedFilter.Message}符合 {filtered.Count} / {all.Count} 個標注區域。";
        foreach (var item in filtered)
        {
            Components.Add(new AnnotationComponentItem
            {
                Info = item,
                DisplayText = $"{item.ClassName}［{LabelClassAttributes.Resolve(item)}］  {item.ImageId[..Math.Min(6, item.ImageId.Length)]}  面積 {item.Area}  ({item.X:0},{item.Y:0})"
            });
        }

        var report = AnnotationQueryEngine.BuildDistribution(filtered, CurrentBitmap.PixelWidth, CurrentBitmap.PixelHeight);
        FillBars(ClassBars, report.ClassDistribution);
        FillBars(WidthBars, report.WidthHistogram);
        FillBars(HeightBars, report.HeightHistogram);
        FillBars(AngleBars, report.AngleHistogram);
        FillBars(AreaBars, report.AreaHistogram);
        FillBars(PositionBars, report.Quadrants);
        FillBars(NineGridCells, report.NineGrid);
        FillBars(PositionXBars, report.PositionXBins);
        FillBars(PositionYBars, report.PositionYBins);
        PositionBasisText = report.PositionBasisText;
        OnPropertyChanged(nameof(PositionBasisText));
        DistributionSummary = $"連通區域 {report.TotalComponents} 個；類別桶合計 {AnnotationQueryEngine.HistogramTotal(report.ClassDistribution)}；九宮格合計 {AnnotationQueryEngine.HistogramTotal(report.NineGrid)}。";
        OnPropertyChanged(nameof(DistributionSummary));
    }

    /// <summary>清除標注篩選的全部條件（類別、屬性、集合、位置、寬、高、角度、面積）並重新整理列表與分佈。</summary>
    private void ResetAnnotationFilter()
    {
        FilterClassId = "";
        FilterCollectionIndex = 0;
        OnPropertyChanged(nameof(FilterCollectionIndex));
        FilterAttributeIndex = 0;
        OnPropertyChanged(nameof(FilterAttributeIndex));
        FilterMinX = FilterMaxX = FilterMinY = FilterMaxY = "";
        FilterMinWidth = FilterMaxWidth = FilterMinHeight = FilterMaxHeight = "";
        FilterMinAngle = FilterMaxAngle = "";
        FilterMinArea = FilterMaxArea = "";
        ReloadComponents();
        StatusText = "已清除標注篩選條件。";
    }

    /// <summary>依調色盤實際存在的類別屬性，更新「屬性」篩選與類別屬性編輯的下拉選項，並保留目前選取的篩選屬性。</summary>
    private void RefreshAttributeChoices()
    {
        string? selected = FilterAttributeIndex > 0 && FilterAttributeIndex < AttributeFilterNames.Count
            ? AttributeFilterNames[FilterAttributeIndex]
            : null;
        var filterChoices = LabelClassAttributes.BuildFilterChoices(_document.Palette);
        if (!filterChoices.SequenceEqual(AttributeFilterNames, StringComparer.Ordinal))
        {
            AttributeFilterNames.Clear();
            foreach (var choice in filterChoices)
                AttributeFilterNames.Add(choice);
        }

        int index = selected is null ? 0 : AttributeFilterNames.IndexOf(selected);
        FilterAttributeIndex = Math.Max(0, index);
        OnPropertyChanged(nameof(FilterAttributeIndex));

        var assignable = LabelClassAttributes.BuildAssignableChoices(_document.Palette);
        if (!assignable.SequenceEqual(LabelAttributeChoices, StringComparer.Ordinal))
        {
            LabelAttributeChoices.Clear();
            foreach (var choice in assignable)
                LabelAttributeChoices.Add(choice);
        }
    }

    /// <summary>把類別屬性編輯欄同步成目前選取類別的屬性。</summary>
    private void SyncSelectedLabelAttribute()
    {
        var label = SelectedLabel is null ? null : _document.Palette.Classes.FirstOrDefault(c => c.Id == SelectedLabel.Id);
        SelectedLabelAttribute = LabelClassAttributes.NormalizeClassAttribute(label?.Attribute);
    }

    /// <summary>把類別屬性編輯欄的內容套用到目前選取的類別，並保存到專案。</summary>
    private void ApplyLabelAttribute()
    {
        if (SelectedLabel is null)
        {
            StatusText = "請先選取要設定屬性的類別。";
            return;
        }

        try
        {
            var applied = LabelClassAttributes.SetClassAttribute(_document.Palette, SelectedLabel.Id, SelectedLabelAttribute);
            PersistPalette();
            ReloadLabels();
            ReloadComponents();
            StatusText = $"已將類別「{SelectedLabel?.Name}」的類別屬性設為「{applied}」。";
        }
        catch (Exception ex)
        {
            RequestNotice?.Invoke("類別屬性", ex.Message);
        }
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
                BarWidth = 8 + 160.0 * bucket.Count / max,
                Percent = bucket.Percent,
                PercentText = $"{bucket.Percent:0.#}%",
                DetailText = $"{bucket.Count}（{bucket.Percent:0.#}%）"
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
    Pan,
    EdgeSnapBox,
    EdgeSnapPoint
}

public sealed class SegmentationImageItem : ViewModelBase
{
    private System.Windows.Media.Imaging.BitmapSource? _thumbnail;
    private bool _isThumbnailLoading;
    private bool _isAnnotated;

    public string ImageId { get; set; } = "";
    public string FileName { get; set; } = "";
    public string FilePath { get; set; } = "";
    public int DisplayIndex { get; set; }
    public string DisplayIndexText => DisplayIndex.ToString("000");
    public string StatusText { get; set; } = "";
    public string DisplayText { get; set; } = "";

    public bool IsAnnotated
    {
        get => _isAnnotated;
        set
        {
            if (SetProperty(ref _isAnnotated, value))
                OnPropertyChanged(nameof(AnnotationBadgeText));
        }
    }

    public string AnnotationBadgeText => IsAnnotated ? "已標註" : "未標註";

    public System.Windows.Media.Imaging.BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set => SetProperty(ref _thumbnail, value);
    }

    public bool IsThumbnailLoading
    {
        get => _isThumbnailLoading;
        set => SetProperty(ref _isThumbnailLoading, value);
    }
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

    /// <summary>佔比（百分比，0～100）。</summary>
    public double Percent { get; set; }

    /// <summary>佔比文字，例如「25%」。</summary>
    public string PercentText { get; set; } = "";

    /// <summary>筆數與佔比，例如「3（25%）」。</summary>
    public string DetailText { get; set; } = "";
}

public sealed class TagChoiceLite
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}
