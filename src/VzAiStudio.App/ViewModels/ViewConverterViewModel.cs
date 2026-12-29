
using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Inference;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.ViewModels;

/// <summary>
/// 視圖轉換器畫面狀態。檔案讀寫交給 StudioSession，規則交給 ViewConverterEditorState。
/// </summary>
public sealed partial class ViewConverterViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly bool _suppressAppliedPopup;
    private readonly ImageLoaderService _loader = new();
    private readonly ViewConverterEditorState _editor;
    private string _searchText = "";
    private string _selectedImageTagId = "";
    private string _statusText = "就緒";
    private string _groupText = "尚未選取視圖";
    private string _autoSplitSummary = "尚未預覽自動切分";
    private string _maskHint = ViewMaskEngine.NoUpstreamMessage;
    private BitmapSource? _currentBitmap;
    private ViewConverterImageItem? _selectedImage;
    private bool _usePercent;
    private double _width;
    private double _height;
    private double _offsetX;
    private double _offsetY;
    private double _angle;
    private double _erode;
    private int _splitCols = 2;
    private int _splitRows = 2;
    private double _gapX;
    private double _gapY;
    private double _tileWidth = 512;
    private double _tileHeight = 512;
    private double _overlap;
    private bool _overlapPercent;
    private AutoSplitBoundaryMode _boundaryMode = AutoSplitBoundaryMode.ShiftIn;
    private bool _skipMasked;
    private bool _keepOk;
    private bool _keepAllNg = true;
    private bool _invertMask;
    private bool _useFullImageMask;
    private IReadOnlyList<AutoSplitTile> _previewTiles = Array.Empty<AutoSplitTile>();
    private string _alignSourceHint = "尚未偵測上游定位／幾何匹配節點";
    private bool _alignEnabled;
    private bool _alignCompensateRotation = true;
    private bool _alignCompensateScale = true;
    private int _alignRoiModeIndex;
    private double _alignRoiWidth = 256;
    private double _alignRoiHeight = 256;
    private double _alignSizeScale = 1.0;
    private double _alignOffsetX;
    private double _alignOffsetY;
    private double _alignReferenceAngleDeg;
    private double _alignExtraAngleDeg;
    private double _alignMinScore;
    private int _alignMaxTargets;

    public ViewConverterViewModel(StudioSession session, string nodeId, bool suppressAppliedPopup = false)
    {
        _session = session;
        _nodeId = nodeId;
        _suppressAppliedPopup = suppressAppliedPopup;
        var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        var document = session.ViewConverters.LoadOrCreate(project, nodeId);
        _editor = new ViewConverterEditorState(document);
        foreach (var image in project.Catalog.Images)
        {
            var w = image.Width > 0 ? image.Width : 1;
            var h = image.Height > 0 ? image.Height : 1;
            _editor.SetImageSize(image.Id, w, h);
            _editor.EnsureImage(image.Id);
        }

        _editor.FilterSources = project.Catalog.Images.Select(i => new ViewFilterSource
        {
            ImageId = i.Id,
            Judgment = i.JudgmentStatus
        }).ToList();

        ApplyCommand = new RelayCommand(Apply);
        CancelCommand = new RelayCommand(() => RequestClose?.Invoke(false));
        UndoCommand = new RelayCommand(() => Run(_editor.Undo));
        RedoCommand = new RelayCommand(() => Run(_editor.Redo));
        ResetCommand = new RelayCommand(() => Run(_editor.ResetToDefault));
        DeleteSelectedCommand = new RelayCommand(() => Run(_editor.DeleteSelectedViews));
        DeleteAllCommand = new RelayCommand(() => Run(_editor.DeleteAllViews));
        ApplyParamsCommand = new RelayCommand(ApplyParams);
        IndependentGroupCommand = new RelayCommand(() => Run(_editor.MakeIndependentGroup));
        SplitCommand = new RelayCommand(Split);
        MergeCommand = new RelayCommand(() => Run(_editor.MergeSelected));
        PreviewSplitCommand = new RelayCommand(PreviewSplit);
        GenerateTilesCommand = new RelayCommand(GenerateTiles);
        SaveSplitCommand = new RelayCommand(SaveSplitSettings);
        AutoMaskCommand = new RelayCommand(() => Run(_editor.GenerateAutoMask));
        ApplyFilterCommand = new RelayCommand(ApplyFilter);
        DrawViewToolCommand = new RelayCommand(() => RequestTool?.Invoke(CanvasToolKind.DrawView));
        SelectToolCommand = new RelayCommand(() => RequestTool?.Invoke(CanvasToolKind.Select));
        DrawMaskRectCommand = new RelayCommand(() => RequestTool?.Invoke(CanvasToolKind.DrawMaskRect));
        DrawMaskPolygonCommand = new RelayCommand(() => RequestTool?.Invoke(CanvasToolKind.DrawMaskPolygon));
        FitCommand = new RelayCommand(() => RequestFit?.Invoke());
        SaveAlignSettingsCommand = new RelayCommand(SaveAlignSettings);
        GenerateAlignedViewsCommand = new RelayCommand(GenerateAlignedViewsForCurrentImage);

        ReloadImageList();
        if (Images.Count > 0)
            SelectedImage = Images[0];
        LoadPanelFromDocument();
        LoadAlignSettingsFromDocument();
        BindDynamicCrop();
        BindRoiTemplateCommands();
    }

    public event Action? RequestRefresh;
    public event Action? RequestFit;
    public event Action<CanvasToolKind>? RequestTool;
    public event Action<bool>? RequestClose;
    public event Func<string, string, bool>? RequestConfirm;
    public event Action<string, string>? RequestNotice;

    public ObservableCollection<ViewConverterImageItem> Images { get; } = new();
    public ObservableCollection<ViewTagChoiceItem> ViewTags { get; } = new();
    public ObservableCollection<string> MaskItems { get; } = new();
    public IReadOnlyList<string> BoundaryModeNames { get; } = ["靠邊內縮（ShiftIn）", "保留邊緣餘塊（IncludePartial）", "固定大小並標記補邊（PadHint）"];
    public IReadOnlyList<string> AlignRoiModeNames { get; } = ["自動使用匹配框尺寸", "固定像素寬高"];

    public ICommand ApplyCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand UndoCommand { get; }
    public ICommand RedoCommand { get; }
    public ICommand ResetCommand { get; }
    public ICommand DeleteSelectedCommand { get; }
    public ICommand DeleteAllCommand { get; }
    public ICommand ApplyParamsCommand { get; }
    public ICommand IndependentGroupCommand { get; }
    public ICommand SplitCommand { get; }
    public ICommand MergeCommand { get; }
    public ICommand PreviewSplitCommand { get; }
    public ICommand GenerateTilesCommand { get; }
    public ICommand SaveSplitCommand { get; }
    public ICommand AutoMaskCommand { get; }
    public ICommand ApplyFilterCommand { get; }
    public ICommand DrawViewToolCommand { get; }
    public ICommand SelectToolCommand { get; }
    public ICommand DrawMaskRectCommand { get; }
    public ICommand DrawMaskPolygonCommand { get; }
    public ICommand SaveAlignSettingsCommand { get; }
    public ICommand GenerateAlignedViewsCommand { get; }
    public ICommand FitCommand { get; }

    public ViewConverterEditorState Editor => _editor;
    public IReadOnlyList<AutoSplitTile> PreviewTiles => _previewTiles;
    public BitmapSource? CurrentBitmap { get => _currentBitmap; private set => SetProperty(ref _currentBitmap, value); }
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string GroupText { get => _groupText; private set => SetProperty(ref _groupText, value); }
    public string AutoSplitSummary { get => _autoSplitSummary; private set => SetProperty(ref _autoSplitSummary, value); }
    public string MaskHint { get => _maskHint; private set => SetProperty(ref _maskHint, value); }
    public string NodeTitle { get; private set; } = "視圖轉換器";

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
                ReloadImageList();
        }
    }

    public string SelectedImageTagId
    {
        get => _selectedImageTagId;
        set
        {
            if (SetProperty(ref _selectedImageTagId, value))
                ReloadImageList();
        }
    }

    public ViewConverterImageItem? SelectedImage
    {
        get => _selectedImage;
        set
        {
            if (!SetProperty(ref _selectedImage, value) || value is null)
                return;
            LoadImage(value);
        }
    }

    public bool UsePercent { get => _usePercent; set { if (SetProperty(ref _usePercent, value)) RefreshParamPanel(); } }
    public double Width { get => _width; set => SetProperty(ref _width, value); }
    public double Height { get => _height; set => SetProperty(ref _height, value); }
    public double OffsetX { get => _offsetX; set => SetProperty(ref _offsetX, value); }
    public double OffsetY { get => _offsetY; set => SetProperty(ref _offsetY, value); }
    public double Angle { get => _angle; set => SetProperty(ref _angle, value); }
    public double Erode { get => _erode; set => SetProperty(ref _erode, value); }
    public int SplitCols { get => _splitCols; set => SetProperty(ref _splitCols, value); }
    public int SplitRows { get => _splitRows; set => SetProperty(ref _splitRows, value); }
    public double GapX { get => _gapX; set => SetProperty(ref _gapX, value); }
    public double GapY { get => _gapY; set => SetProperty(ref _gapY, value); }
    public double TileWidth { get => _tileWidth; set => SetProperty(ref _tileWidth, value); }
    public double TileHeight { get => _tileHeight; set => SetProperty(ref _tileHeight, value); }
    public double Overlap { get => _overlap; set => SetProperty(ref _overlap, value); }
    public bool OverlapPercent { get => _overlapPercent; set => SetProperty(ref _overlapPercent, value); }
    public int BoundaryModeIndex
    {
        get => (int)_boundaryMode;
        set
        {
            _boundaryMode = (AutoSplitBoundaryMode)Math.Clamp(value, 0, 2);
            OnPropertyChanged();
        }
    }
    public bool SkipMasked { get => _skipMasked; set => SetProperty(ref _skipMasked, value); }
    public bool KeepOk { get => _keepOk; set => SetProperty(ref _keepOk, value); }
    public bool KeepAllNg { get => _keepAllNg; set => SetProperty(ref _keepAllNg, value); }
    public bool InvertMask
    {
        get => _invertMask;
        set
        {
            if (SetProperty(ref _invertMask, value))
                Run(() => _editor.SetInvertMask(value));
        }
    }
    public bool UseFullImageMask
    {
        get => _useFullImageMask;
        set
        {
            if (SetProperty(ref _useFullImageMask, value))
                Run(() => _editor.SetUseFullImageTestMask(value));
        }
    }

    public IReadOnlyList<TagDefinition> ImageTags =>
        _session.ActiveProject?.Tags.Tags.Where(t => t.Kind == TagKind.Image).ToList() ?? [];

    public void NotifyCanvasEdited()
    {
        Persist();
        RefreshParamPanel();
        ReloadImageList(keepSelection: true);
        RefreshMasks();
        RequestRefresh?.Invoke();
    }

    public void ToggleViewTag(string tagId)
    {
        var ids = _editor.SelectedViewIds.ToList();
        if (ids.Count == 0)
        {
            RequestNotice?.Invoke("視圖 Tag", "請先選取至少一個視圖。");
            return;
        }

        Run(() => _editor.ToggleViewTag(ids, tagId, _session.ActiveProject!.Tags));
    }

    public void DeleteMask(string maskId) => Run(() => _editor.DeleteMask(maskId));

    private void LoadImage(ViewConverterImageItem item)
    {
        _editor.CurrentImageId = item.ImageId;
        _editor.SelectedViewIds.Clear();
        try
        {
            var project = _session.ActiveProject!;
            var record = project.Catalog.Images.First(i => i.Id == item.ImageId);
            var path = ProjectService.ResolveImagePath(project.RootPath, record);
            CurrentBitmap = File.Exists(path) ? _loader.LoadFullImage(path) : null;
            if (CurrentBitmap is not null)
                _editor.SetImageSize(item.ImageId, CurrentBitmap.PixelWidth, CurrentBitmap.PixelHeight);
        }
        catch (Exception ex)
        {
            CurrentBitmap = null;
            StatusText = "無法載入影像：" + ex.Message;
        }

        _invertMask = _editor.RequireCurrentImage().InvertMask;
        _useFullImageMask = _editor.RequireCurrentImage().UseFullImageAsTestMaskSource;
        OnPropertyChanged(nameof(InvertMask));
        OnPropertyChanged(nameof(UseFullImageMask));
        RefreshParamPanel();
        RefreshMasks();
        RequestRefresh?.Invoke();
        RequestFit?.Invoke();
    }

    private void ReloadImageList(bool keepSelection = false)
    {
        var project = _session.ActiveProject;
        if (project is null)
            return;
        var selectedId = keepSelection ? SelectedImage?.ImageId : null;
        Images.Clear();
        foreach (var image in VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId))
        {
            if (!string.IsNullOrWhiteSpace(SearchText) &&
                image.FileName.IndexOf(SearchText.Trim(), StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            if (!string.IsNullOrWhiteSpace(SelectedImageTagId) &&
                !image.TagIds.Any(id => string.Equals(id, SelectedImageTagId, StringComparison.OrdinalIgnoreCase)))
                continue;

            _editor.EnsureImage(image.Id);
            var count = _editor.Document.Images[image.Id].Views.Count;
            var kept = _editor.IsImageKept(image.Id);
            Images.Add(new ViewConverterImageItem(image.Id, image.FileName, count, kept));
        }

        if (selectedId is not null)
            SelectedImage = Images.FirstOrDefault(i => i.ImageId == selectedId) ?? Images.FirstOrDefault();
    }

    private void RefreshParamPanel()
    {
        var selected = _editor.SelectedViewIds.Count;
        if (selected == 0)
        {
            GroupText = "尚未選取視圖";
            RefreshViewTags();
            return;
        }

        try
        {
            var display = _editor.GetSelectedGroupParamsForDisplay();
            if (display is null)
                return;
            var unit = UsePercent ? ViewCoordUnit.Percent : ViewCoordUnit.Pixel;
            var image = _editor.RequireCurrentImage();
            var (w, h) = _editor.GetImageSize(image.ImageId);
            var view = image.Views.First(v => _editor.SelectedViewIds.Contains(v.ViewId));
            Width = ViewUnitConverter.ToDisplay(view.Width, unit, w);
            Height = ViewUnitConverter.ToDisplay(view.Height, unit, h);
            OffsetX = ViewUnitConverter.ToDisplay(display.OffsetX, unit, w);
            OffsetY = ViewUnitConverter.ToDisplay(display.OffsetY, unit, h);
            Angle = view.AngleDeg;
            Erode = unit == ViewCoordUnit.Percent ? ViewUnitConverter.PixelToPercentX(view.ErodeDilate, w) : view.ErodeDilate;
            GroupText = $"變換群組：{view.TransformGroupId[..Math.Min(8, view.TransformGroupId.Length)]} ｜ 選取 {selected} 個視圖";
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
        }

        RefreshViewTags();
    }

    private void RefreshViewTags()
    {
        ViewTags.Clear();
        var project = _session.ActiveProject;
        if (project is null)
            return;
        var selectedViews = _editor.Document.Images.Values.SelectMany(i => i.Views)
            .Where(v => _editor.SelectedViewIds.Contains(v.ViewId)).ToList();
        foreach (var tag in project.Tags.Tags.Where(t => t.Kind == TagKind.View))
        {
            bool all = selectedViews.Count > 0 && selectedViews.All(v => v.ViewTagIds.Contains(tag.Id));
            ViewTags.Add(new ViewTagChoiceItem(tag.Id, tag.Name, tag.Color, all));
        }
    }

    private void RefreshMasks()
    {
        MaskItems.Clear();
        if (string.IsNullOrWhiteSpace(_editor.CurrentImageId))
            return;
        foreach (var mask in _editor.RequireCurrentImage().Masks)
            MaskItems.Add($"{mask.Id[..8]} ｜ {(mask.Source == ViewMaskSource.Auto ? "自動" : "手動")} ｜ {(mask.Mode == ViewMaskMode.Exclude ? "排除" : "保留")} ｜ {mask.Shape}");
        MaskHint = ViewMaskEngine.NoUpstreamMessage + "。可改用手動繪製，或勾選「用整張圖作為測試來源」。";
    }

    private void LoadPanelFromDocument()
    {
        var split = _editor.Document.AutoSplit;
        TileWidth = split.TileWidth;
        TileHeight = split.TileHeight;
        Overlap = split.Overlap;
        OverlapPercent = split.OverlapUnit == AutoSplitOverlapUnit.Percent;
        BoundaryModeIndex = (int)split.BoundaryMode;
        SkipMasked = split.SkipFullyMasked;
        KeepOk = _editor.Document.Filter.KeepOk;
        KeepAllNg = _editor.Document.Filter.KeepAllNg;
        var node = FlowGraph.FindNode(_session.ActiveProject!.Flow, _nodeId);
        NodeTitle = node?.DisplayName ?? "視圖轉換器";
        OnPropertyChanged(nameof(NodeTitle));
    }

    private void ApplyParams()
    {
        Run(() => _editor.ApplyGroupParams(new ViewTransformParams
        {
            Width = Width,
            Height = Height,
            OffsetX = OffsetX,
            OffsetY = OffsetY,
            AngleDeg = Angle,
            ErodeDilate = Erode,
            Unit = UsePercent ? ViewCoordUnit.Percent : ViewCoordUnit.Pixel
        }));
    }

    private void Split() => Run(() => _editor.SplitSelected(SplitCols, SplitRows, GapX, GapY));

    private AutoSplitSettings CurrentSplitSettings() => new()
    {
        Enabled = true,
        TileWidth = TileWidth,
        TileHeight = TileHeight,
        Overlap = Overlap,
        OverlapUnit = OverlapPercent ? AutoSplitOverlapUnit.Percent : AutoSplitOverlapUnit.Pixel,
        BoundaryMode = _boundaryMode,
        SkipFullyMasked = SkipMasked
    };

    private void PreviewSplit()
    {
        try
        {
            var image = _editor.RequireCurrentImage();
            var (w, h) = _editor.GetImageSize(image.ImageId);
            var preview = AutoTilingEngine.Preview(w, h, CurrentSplitSettings(), image.Masks, image.InvertMask);
            _previewTiles = preview.Tiles;
            AutoSplitSummary = preview.SummaryText;
            RequestRefresh?.Invoke();
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
        }
    }

    private void GenerateTiles()
    {
        _editor.Document.AutoSplit = CurrentSplitSettings();
        Run(_editor.GenerateAutoTiles);
        PreviewSplit();
    }

    private void SaveSplitSettings() => Run(() => _editor.SaveAutoSplitSettings(CurrentSplitSettings()));

    private void ApplyFilter()
    {
        Run(() => _editor.UpdateFilter(new ViewFilterSettings
        {
            KeepOk = KeepOk,
            KeepAllNg = KeepAllNg,
            KeepNgClassIds = _editor.Document.Filter.KeepNgClassIds
        }));
        ReloadImageList(keepSelection: true);
    }


    public string AlignSourceHint { get => _alignSourceHint; set => SetProperty(ref _alignSourceHint, value); }
    public bool AlignEnabled { get => _alignEnabled; set => SetProperty(ref _alignEnabled, value); }
    public bool AlignCompensateRotation { get => _alignCompensateRotation; set => SetProperty(ref _alignCompensateRotation, value); }
    public bool AlignCompensateScale { get => _alignCompensateScale; set => SetProperty(ref _alignCompensateScale, value); }
    public int AlignRoiModeIndex { get => _alignRoiModeIndex; set => SetProperty(ref _alignRoiModeIndex, Math.Clamp(value, 0, 1)); }
    public double AlignRoiWidth { get => _alignRoiWidth; set => SetProperty(ref _alignRoiWidth, value); }
    public double AlignRoiHeight { get => _alignRoiHeight; set => SetProperty(ref _alignRoiHeight, value); }
    public double AlignSizeScale { get => _alignSizeScale; set => SetProperty(ref _alignSizeScale, value); }
    public double AlignOffsetX { get => _alignOffsetX; set => SetProperty(ref _alignOffsetX, value); }
    public double AlignOffsetY { get => _alignOffsetY; set => SetProperty(ref _alignOffsetY, value); }
    public double AlignReferenceAngleDeg { get => _alignReferenceAngleDeg; set => SetProperty(ref _alignReferenceAngleDeg, value); }
    public double AlignExtraAngleDeg { get => _alignExtraAngleDeg; set => SetProperty(ref _alignExtraAngleDeg, value); }
    public double AlignMinScore { get => _alignMinScore; set => SetProperty(ref _alignMinScore, value); }
    public int AlignMaxTargets { get => _alignMaxTargets; set => SetProperty(ref _alignMaxTargets, value); }

    private ViewLocationAlignSettings CurrentAlignSettings()
    {
        var cfg = new ViewLocationAlignSettings
        {
            Enabled = AlignEnabled,
            CompensateRotation = AlignCompensateRotation,
            CompensateScale = AlignCompensateScale,
            RoiMode = AlignRoiModeIndex == 1 ? ViewAlignmentRoiMode.FixedSize : ViewAlignmentRoiMode.AutoFromMatch,
            RoiWidth = AlignRoiWidth,
            RoiHeight = AlignRoiHeight,
            SizeScale = AlignSizeScale,
            OffsetX = AlignOffsetX,
            OffsetY = AlignOffsetY,
            ReferenceAngleDeg = AlignReferenceAngleDeg,
            ExtraAngleDeg = AlignExtraAngleDeg,
            MinScore = AlignMinScore,
            MaxTargets = AlignMaxTargets,
            PreferPoseOverRawPoints = _editor.Document.LocationAlign?.PreferPoseOverRawPoints ?? true
        };
        cfg.Clamp();
        return cfg;
    }

    private void LoadAlignSettingsFromDocument()
    {
        var project = _session.ActiveProject;
        if (project is not null)
        {
            var src = LocationAlignmentEngine.FindUpstreamAlignmentSource(project.Flow, _nodeId);
            AlignSourceHint = src is null
                ? "上游目前沒有「幾何匹配」或「定位」節點；請先在流程中將其接在本節點之前。"
                : $"已偵測到上游定位來源：{src.DisplayName}（{src.TypeId}）";
        }

        var cfg = _editor.Document.LocationAlign ?? new ViewLocationAlignSettings();
        AlignEnabled = cfg.Enabled;
        AlignCompensateRotation = cfg.CompensateRotation;
        AlignCompensateScale = cfg.CompensateScale;
        AlignRoiModeIndex = cfg.RoiMode == ViewAlignmentRoiMode.FixedSize ? 1 : 0;
        AlignRoiWidth = cfg.RoiWidth;
        AlignRoiHeight = cfg.RoiHeight;
        AlignSizeScale = cfg.SizeScale;
        AlignOffsetX = cfg.OffsetX;
        AlignOffsetY = cfg.OffsetY;
        AlignReferenceAngleDeg = cfg.ReferenceAngleDeg;
        AlignExtraAngleDeg = cfg.ExtraAngleDeg;
        AlignMinScore = cfg.MinScore;
        AlignMaxTargets = cfg.MaxTargets;
    }

    private void SyncAlignSettingsToDocument()
    {
        _editor.Document.LocationAlign = CurrentAlignSettings();
    }

    private void SaveAlignSettings()
    {
        SyncAlignSettingsToDocument();
        Persist();
        StatusText = AlignEnabled
            ? "已儲存定位對齊設定（推論時將自動跟隨上游目標中心與角度轉正裁切）。"
            : "已儲存定位對齊設定（目前未啟用自動對齊）。";
    }

    private void GenerateAlignedViewsForCurrentImage()
    {
        var project = _session.ActiveProject;
        if (project is null || SelectedImage is null)
        {
            StatusText = "請先選取一張影像。";
            return;
        }

        SyncAlignSettingsToDocument();
        var record = project.Catalog.Images.FirstOrDefault(i =>
            string.Equals(i.Id, SelectedImage.ImageId, StringComparison.OrdinalIgnoreCase));
        if (record is null)
        {
            StatusText = "找不到目前選取的影像紀錄。";
            return;
        }

        var path = ProjectService.ResolveImagePath(project.RootPath, record);
        if (!File.Exists(path))
        {
            StatusText = "影像檔不存在：" + record.FileName;
            return;
        }

        try
        {
            var decoded = OneClickInferenceService.DecodeImageFile(path);
            var resolution = _session.ViewConverters.GenerateAlignedViewsForImage(
                project, _nodeId, _editor.Document, record.Id, decoded,
                _session.GeometricMatches, _session.LocationTraining, new NativeSegmentationBridge());

            if (!resolution.Active)
            {
                StatusText = resolution.StatusNote;
                RequestNotice?.Invoke("定位對齊", resolution.StatusNote);
                return;
            }

            if (resolution.Views.Count == 0)
            {
                StatusText = resolution.StatusNote;
                RequestNotice?.Invoke("定位對齊", resolution.StatusNote);
                return;
            }

            var state = _editor.EnsureImage(record.Id);
            state.Views.Clear();
            foreach (var v in resolution.Views)
            {
                state.Views.Add(v.Clone());
                _editor.Document.TransformGroups[v.TransformGroupId] = new ViewTransformParams
                {
                    Width = v.Width,
                    Height = v.Height,
                    AngleDeg = v.AngleDeg,
                    ErodeDilate = v.ErodeDilate
                };
            }

            Persist();
            RefreshParamPanel();
            ReloadImageList(keepSelection: true);
            RequestRefresh?.Invoke();
            StatusText = resolution.StatusNote;
        }
        catch (Exception ex)
        {
            StatusText = "產生對齊視圖失敗：" + ex.Message;
            RequestNotice?.Invoke("定位對齊", StatusText);
        }
    }

    private void Apply()
    {
        SyncAlignSettingsToDocument();
        Persist();
        var project = _session.ActiveProject!;
        bool classify = _session.ViewConverters.HasClassifyLikeDownstream(project.Flow, _nodeId);
        var detection = _editor.DetectLargeChange();
        bool confirm = true;
        if (classify && detection.IsLargeChange && _editor.Document.LastApplied.Count > 0)
        {
            confirm = RequestConfirm?.Invoke("視圖改動幅度過大", ViewChangeDetector.WarningMessage + "\n\n" + detection.Summary) == true;
            if (!confirm)
            {
                StatusText = "已取消套用。";
                return;
            }
        }

        var result = _editor.Apply(confirmLargeChange: true, downstreamIsClassifyLike: classify);
        if (!result.Success)
        {
            RequestNotice?.Invoke("套用失敗", result.Message);
            return;
        }

        Persist();
        StatusText = "已套用視圖。";
        if (!_suppressAppliedPopup)
        {
            var downstream = FlowGraph.Outgoing(project.Flow, _nodeId)
                .Select(e => FlowGraph.FindNode(project.Flow, e.ToNodeId))
                .Where(n => n is not null)
                .Cast<FlowNodeRecord>()
                .ToList();
            var hint = downstream.Count == 0
                ? "已套用視圖。目前沒有下游節點。"
                : "已套用視圖。下游節點：" + string.Join("、", downstream.Select(n =>
                {
                    ToolRegistry.TryGet(n.TypeId, out var d);
                    return $"{n.DisplayName}（預計第 {d?.PlannedStage ?? 0} 階段）";
                }));
            RequestNotice?.Invoke("套用完成", hint + "\n\n下游分割節點可開啟標注工作區，或開啟訓練／測試／評估。無顯卡時可用 CPU 訓練與推理。");
        }

        RequestClose?.Invoke(true);
    }

    private void Persist()
    {
        if (_session.ActiveProject is null)
            return;
        _session.ViewConverters.Save(_session.ActiveProject.RootPath, _editor.Document);
    }

    private void Run(Func<ViewOperationResult> action)
    {
        var result = action();
        StatusText = result.Message;
        if (!result.Success)
            RequestNotice?.Invoke("視圖轉換器", result.Message);
        Persist();
        RefreshParamPanel();
        ReloadImageList(keepSelection: true);
        RefreshMasks();
        RequestRefresh?.Invoke();
    }
}

public sealed class ViewConverterImageItem
{
    public ViewConverterImageItem(string imageId, string fileName, int viewCount, bool kept)
    {
        ImageId = imageId;
        FileName = fileName;
        ViewCount = viewCount;
        Kept = kept;
        DisplayText = $"{fileName} ｜ 視圖 {viewCount} ｜ {(kept ? "保留" : "過濾排除")}";
    }

    public string ImageId { get; }
    public string FileName { get; }
    public int ViewCount { get; }
    public bool Kept { get; }
    public string DisplayText { get; }
}

public sealed class ViewTagChoiceItem
{
    public ViewTagChoiceItem(string id, string name, string color, bool assigned)
    {
        Id = id;
        Name = name;
        Color = color;
        Assigned = assigned;
        DisplayText = assigned ? $"☑ {name}" : $"☐ {name}";
    }

    public string Id { get; }
    public string Name { get; }
    public string Color { get; }
    public bool Assigned { get; }
    public string DisplayText { get; }
}

public enum CanvasToolKind
{
    Select,
    DrawView,
    DrawMaskRect,
    DrawMaskPolygon
}

