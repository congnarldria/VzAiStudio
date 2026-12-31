using Microsoft.Win32;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using VzAiStudio.App.Controls;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>
/// 分割標注工作區（UserControl）。
/// 可內嵌在主視窗中切換顯示，也可由 <see cref="SegmentationWindow"/> 薄外殼包住供其他對話框使用。
/// </summary>
public partial class SegmentationWorkspaceView : UserControl
{
    private readonly SegmentationViewModel _vm;
    private SegmentationTrainingViewModel? _trainingVm;
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private bool _morphPanelOpen;
    private bool _initialized;
    private bool _applyingToolbarHeight;
    private bool _toolbarHeightReady;
    private double _storedToolbarHeight;

    /// <summary>使用者按下「← 返回主流程」時觸發，由宿主（主視窗或薄外殼視窗）決定如何關閉。</summary>
    public event Action? RequestClose;
    public event Action? RequestOpenExternalData;
    /// <summary>訓練／推理 ViewModel 建立完成時通知主視窗，讓流程列重用同一份狀態。</summary>
    public event Action<SegmentationTrainingViewModel>? TrainingViewModelReady;

    public SegmentationViewModel ViewModel => _vm;
    public SegmentationTrainingViewModel TrainingViewModel => EnsureTrainingViewModel();

    public SegmentationWorkspaceView(StudioSession session, string nodeId, VzAiStudio.App.Services.FullImageCache? sharedImages = null)
    {
        InitializeComponent();
        _session = session;
        _nodeId = nodeId;
        _vm = new SegmentationViewModel(session, nodeId, sharedImages);
        // 延遲建立訓練／推理 ViewModel：切到「訓練參數」或「推理參數」分頁時才載入，避免雙擊開啟分割節點時卡住。
        DataContext = _vm;
        LoadToolbarHeightFromPreferences();
        ApplyToolbarHeight();
        Unloaded += (_, _) => PersistToolbarHeight();
        _vm.RequestRefresh += RefreshCanvas;
        InitBrushSizeCombo();
        _vm.RequestFit += () => Canvas.FitToWindow();
        _vm.RequestZoom100 += () => Canvas.ZoomActualSize();
        Canvas.ContextMenuRequested += ShowCanvasContextMenu;
        _vm.RequestClose += () => RequestClose?.Invoke();
        _vm.RequestConfirm += (title, message) =>
        {
            var dlg = new ConfirmDialog(title, message) { Owner = OwnerWindow() };
            return dlg.ShowDialog() == true;
        };
        _vm.RequestConfirmDefaultCancel += (title, message) =>
        {
            var dlg = new ConfirmDialog(title, message, defaultCancel: true) { Owner = OwnerWindow() };
            return dlg.ShowDialog() == true;
        };
        _vm.RequestMaskChoice += (title, message) =>
        {
            // 尺寸不符時「保留舊遮罩」與「僅先檢視」都會保留原檔；幾何改變時保留舊遮罩可繼續編輯。
            var dlg = new MaskChoiceDialog(title, message, "保留舊遮罩", "清空重建", "僅先檢視") { Owner = OwnerWindow() };
            dlg.ShowDialog();
            return dlg.Choice;
        };
        _vm.RequestNotice += (title, message) =>
        {
            new NoticeDialog(title, message, isError: false) { Owner = OwnerWindow() }.ShowDialog();
        };
        _vm.RequestFocusComponent += info => Canvas.FocusComponent(info);
        _vm.RequestRestoreImageListSelection += RestoreImageListSelection;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.RequestOpenAiPreLabelDialog += async options =>
        {
            var settings = VzAiStudio.Core.AutoLabeling.AiGatewaySettingsStore.Load();
            var dlg = new AiPreLabelDialog(
                _vm.Images.Count,
                settings.SelectedProviderId,
                options.SelectedImageIds,
                options.PreferListSelectedMode) { Owner = OwnerWindow() };
            var accepted = dlg.ShowDialog() == true;
            if (dlg.OpenSettingsRequested)
            {
                OpenGatewaySettingsFromWorkspace();
                return;
            }

            if (!accepted)
                return;

            settings.SelectedProviderId = dlg.SelectedProviderId;
            VzAiStudio.Core.AutoLabeling.AiGatewaySettingsStore.Save(settings);

            bool cloud = dlg.SelectedProviderId is VzAiStudio.Core.AutoLabeling.AutoLabelProviderCatalog.OpenRouterFreeId
                or VzAiStudio.Core.AutoLabeling.AutoLabelProviderCatalog.OpenRouterPaidId;
            if (cloud)
            {
                settings = VzAiStudio.Core.AutoLabeling.AiGatewaySettingsStore.Load();
                if (!VzAiStudio.Core.AutoLabeling.CloudVisionKeyStore.HasKey())
                {
                    new NoticeDialog("AI 不規則預標", "尚未設定 API 金鑰。請到 AI 標註設定頁填入金鑰後再使用雲端預標。", isError: true) { Owner = OwnerWindow() }.ShowDialog();
                    OpenGatewaySettingsFromWorkspace();
                    return;
                }

                var project = _session.ActiveProject;
                var endpoint = string.IsNullOrWhiteSpace(settings.CloudBaseUrl)
                    ? VzAiStudio.Core.AutoLabeling.AiGatewaySettingsDocument.DefaultCloudBaseUrl
                    : settings.CloudBaseUrl;
                if (project is not null && VzAiStudio.Core.AutoLabeling.CloudPrelabelConsentStore.NeedsConsent(project.Document, endpoint))
                {
                    bool paid = dlg.SelectedProviderId == VzAiStudio.Core.AutoLabeling.AutoLabelProviderCatalog.OpenRouterPaidId;
                    var ask = MessageBox.Show(
                        OwnerWindow(),
                        VzAiStudio.Core.AutoLabeling.CloudPrelabelConsentStore.BuildConsentMessage(endpoint, paid),
                        "雲端預標同意",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);
                    if (ask != MessageBoxResult.Yes)
                        return;
                    VzAiStudio.Core.AutoLabeling.CloudPrelabelConsentStore.Grant(project, endpoint);
                }
            }

            var (ok, message) = await _vm.RunAiPreLabelBatchAsync(dlg.SelectionRequest, dlg.SelectedProviderId);
            if (!ok)
                new NoticeDialog("AI 不規則預標", message, isError: false) { Owner = OwnerWindow() }.ShowDialog();
            RefreshCanvas();
        };
        _vm.RequestOpenTraining += () =>
        {
            // 單一主視窗內嵌：直接寫回標注並切換到右側「訓練參數」分頁，不再彈出獨立訓練視窗。
            _vm.FlushPendingAnnotation();
            SelectTrainingTab();
        };
        _vm.RequestRoiSelect += () =>
        {
            Canvas.RoiSelecting = true;
            _vm.StatusText = "請在畫布拖曳矩形以設定魔術棒／智能標注 ROI。";
        };
        _vm.RequestTool += tool =>
        {
            Canvas.Tool = tool switch
            {
                SegmentationCanvasToolKind.SquareBrush => SegmentationCanvasTool.SquareBrush,
                SegmentationCanvasToolKind.LineBrush => SegmentationCanvasTool.LineBrush,
                SegmentationCanvasToolKind.SquareLineBrush => SegmentationCanvasTool.SquareLineBrush,
                SegmentationCanvasToolKind.PenFill => SegmentationCanvasTool.PenFill,
                SegmentationCanvasToolKind.PencilFill => SegmentationCanvasTool.PencilFill,
                SegmentationCanvasToolKind.TwoPointCircle => SegmentationCanvasTool.TwoPointCircle,
                SegmentationCanvasToolKind.MagicWand => SegmentationCanvasTool.MagicWand,
                SegmentationCanvasToolKind.SmartForeground => SegmentationCanvasTool.SmartForeground,
                SegmentationCanvasToolKind.SmartBackground => SegmentationCanvasTool.SmartBackground,
                SegmentationCanvasToolKind.Eraser => SegmentationCanvasTool.Eraser,
                SegmentationCanvasToolKind.Pan => SegmentationCanvasTool.Pan,
                SegmentationCanvasToolKind.EdgeSnapBox => SegmentationCanvasTool.EdgeSnapBox,
                SegmentationCanvasToolKind.EdgeSnapPoint => SegmentationCanvasTool.EdgeSnapPoint,
                SegmentationCanvasToolKind.Sam => SegmentationCanvasTool.Sam,
                _ => SegmentationCanvasTool.CircleBrush
            };
            // 選了任何繪圖工具，就離開腐蝕膨脹屬性面板。
            _morphPanelOpen = false;
            _vm.StatusText = "目前工具：" + SegmentationToolDisplayNames.GetDisplayName(tool.ToString());
            UpdateToolHighlight();
        };
        Canvas.DocumentEdited += () => _vm.NotifyCanvasEdited();
        Canvas.EdgeSnapBoxSelected += rect => _vm.PreviewEdgeSnapBox(rect);
        Canvas.EdgeSnapPointClicked += pt => _vm.PreviewEdgeSnapPoint(pt.X, pt.Y);
        Canvas.SamPointClicked += async (pt, positive) => await _vm.HandleSamPointAsync(pt.X, pt.Y, positive);
        Canvas.SamBoxSelected += async rect => await _vm.HandleSamBoxAsync(rect);
        Canvas.StatusHint += hint => _vm.StatusText = hint;
        Canvas.ZoomChanged += zoom => _vm.UpdateZoom(zoom);
        Canvas.HoverPixelChanged += (pt, r, g, b, isGray) => _vm.UpdateHoverPixel(pt, r, g, b, isGray);
        Loaded += (_, _) =>
        {
            if (_initialized)
            {
                RefreshCanvas();
                return;
            }
            _initialized = true;
            // 版面完成後再套一次高度，避免首次配置時可用高度仍是 0。
            ApplyToolbarHeight();
            _toolbarHeightReady = WorkspaceLayoutGrid.ActualHeight > 1;
            // 事件都接好之後才載入第一張圖，確保需要詢問時會跳出三選一對話框。
            _vm.LoadInitialImage();
            _vm.RefreshSamAvailability();
            if (!_vm.SamReady)
                _vm.StatusText = _vm.SamUnavailableReason;
            RefreshCanvas();
            // 開啟時預設工具為「平移／檢視」，要畫時再選筆刷，避免誤點畫出缺陷點；預設圖層為「缺陷標注」。
            Canvas.Tool = SegmentationCanvasTool.Pan;
            _vm.CurrentToolKind = SegmentationCanvasToolKind.Pan;
            UpdateToolHighlight();
            Focus();
        };
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private Window? OwnerWindow() => Window.GetWindow(this);

    private void OpenGatewaySettingsFromWorkspace()
    {
        var owner = OwnerWindow();
        if (owner?.DataContext is MainViewModel main)
        {
            new AiGatewaySettingsDialog(main) { Owner = owner }.ShowDialog();
            return;
        }

        new NoticeDialog("AI 標註設定", "找不到主視窗，無法開啟設定頁。請從狀態列的「AI 標註」開啟。", isError: true) { Owner = owner }.ShowDialog();
    }

    /// <summary>離開工作區前，把目前畫布的標注寫回（與切換圖像時的自動保存行為一致）。</summary>
    public void FlushPendingAnnotation() => _vm.FlushPendingAnnotation();

    /// <summary>關閉工作區時釋放目前畫面的影像租約。</summary>
    public void ReleaseDisplayLease() => _vm.ReleaseDisplayLease();

    private bool _syncingImageListSelection;

    private void OnImageListLoaded(object sender, RoutedEventArgs e)
    {
        RestoreImageListSelection();
        UpdateImageListVisibleRange();
    }

    private void OnImageListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingImageListSelection)
            return;
        _vm.SetListSelectedImages(ImageListBox.SelectedItems.OfType<SegmentationImageItem>());
        if (ImageListBox.SelectedItem is SegmentationImageItem focused &&
            !ReferenceEquals(_vm.SelectedImage, focused))
        {
            _vm.SelectedImage = focused;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SegmentationViewModel.SelectedImage) || _syncingImageListSelection)
            return;
        if (_vm.SelectedImage is null)
            return;
        // 鍵盤或指令切換目前影像時，若該張已在多選集合中就只改焦點；否則改為只選這一張。
        if (ImageListBox.SelectedItems.Contains(_vm.SelectedImage))
        {
            if (!ReferenceEquals(ImageListBox.SelectedItem, _vm.SelectedImage))
            {
                _syncingImageListSelection = true;
                try
                {
                    var snapshot = ImageListBox.SelectedItems.Cast<object>().ToList();
                    ImageListBox.SelectedItem = _vm.SelectedImage;
                    foreach (var item in snapshot)
                    {
                        if (!ImageListBox.SelectedItems.Contains(item))
                            ImageListBox.SelectedItems.Add(item);
                    }
                }
                finally
                {
                    _syncingImageListSelection = false;
                }
            }
            return;
        }

        _syncingImageListSelection = true;
        try
        {
            ImageListBox.SelectedItems.Clear();
            ImageListBox.SelectedItem = _vm.SelectedImage;
        }
        finally
        {
            _syncingImageListSelection = false;
        }
        _vm.SetListSelectedImages([_vm.SelectedImage]);
    }

    /// <summary>右鍵點在未選取項目上時，先只選該張，再開啟內容選單。</summary>
    private void OnImageListPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (item?.DataContext is not SegmentationImageItem image)
            return;
        if (ImageListBox.SelectedItems.Contains(image))
            return;

        _syncingImageListSelection = true;
        try
        {
            ImageListBox.SelectedItems.Clear();
            ImageListBox.SelectedItem = image;
        }
        finally
        {
            _syncingImageListSelection = false;
        }
        _vm.SetListSelectedImages([image]);
        if (!ReferenceEquals(_vm.SelectedImage, image))
            _vm.SelectedImage = image;
    }

    private void RestoreImageListSelection()
    {
        if (ImageListBox is null)
            return;
        _syncingImageListSelection = true;
        try
        {
            ImageListBox.SelectedItems.Clear();
            foreach (var id in _vm.ListSelectedImageIds)
            {
                var match = _vm.Images.FirstOrDefault(i => string.Equals(i.ImageId, id, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                    ImageListBox.SelectedItems.Add(match);
            }

            if (_vm.SelectedImage is not null && !ImageListBox.SelectedItems.Contains(_vm.SelectedImage))
                ImageListBox.SelectedItems.Add(_vm.SelectedImage);
            if (_vm.SelectedImage is not null)
            {
                var snapshot = ImageListBox.SelectedItems.Cast<object>().ToList();
                ImageListBox.SelectedItem = _vm.SelectedImage;
                foreach (var item in snapshot)
                {
                    if (!ImageListBox.SelectedItems.Contains(item))
                        ImageListBox.SelectedItems.Add(item);
                }
            }
        }
        finally
        {
            _syncingImageListSelection = false;
        }
        _vm.SetListSelectedImages(ImageListBox.SelectedItems.OfType<SegmentationImageItem>());
    }

    private void OnImageListAiPreLabelClick(object sender, RoutedEventArgs e) =>
        _vm.OpenAiPreLabelFromListCommand.Execute(null);

    private void OnImageListClearSelectedClick(object sender, RoutedEventArgs e) =>
        _vm.ClearSelectedImagesCommand.Execute(null);

    private void OnImageListPreviousClick(object sender, RoutedEventArgs e) =>
        _vm.PreviousImageCommand.Execute(null);

    private void OnImageListNextClick(object sender, RoutedEventArgs e) =>
        _vm.NextImageCommand.Execute(null);

    private void OnImageListSaveClick(object sender, RoutedEventArgs e) =>
        _vm.SaveCommand.Execute(null);

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
                return match;
            current = current is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    private void OnImageListScrollChanged(object sender, System.Windows.Controls.ScrollChangedEventArgs e) =>
        UpdateImageListVisibleRange();

    private void UpdateImageListVisibleRange()
    {
        if (ImageListBox.Items.Count == 0)
        {
            _vm.NotifyVisibleImageRange(0, -1);
            return;
        }

        int first = int.MaxValue;
        int last = -1;
        for (int i = 0; i < ImageListBox.Items.Count; i++)
        {
            if (ImageListBox.ItemContainerGenerator.ContainerFromIndex(i) is System.Windows.Controls.ListBoxItem)
            {
                if (i < first) first = i;
                if (i > last) last = i;
            }
        }

        if (last < 0)
        {
            first = 0;
            last = Math.Min(ImageListBox.Items.Count - 1, 11);
        }

        _vm.NotifyVisibleImageRange(first, last);
    }

    /// <summary>結束 SAM worker 與行程內引擎。切換專案或關閉工作區時呼叫。</summary>
    public void ReleaseSam() => _vm.ReleaseSam();

    /// <summary>畫布正在畫筆劃或平移時，主視窗不應以方向鍵切換圖庫。</summary>
    public bool IsCanvasStrokeInProgress => Canvas.IsStrokeInProgress;

    /// <summary>切換模板或套用前，先結束或取消尚未放開的筆劃。</summary>
    public void FinishOrCancelStroke() => Canvas.FinishOrCancelInProgressStroke();

    /// <summary>依專案影像識別碼切換標注畫布。切換前會先寫回目前標注。</summary>
    public bool TrySelectImageByProjectId(string imageId)
    {
        if (string.IsNullOrWhiteSpace(imageId))
            return false;
        var item = _vm.Images.FirstOrDefault(i => string.Equals(i.ImageId, imageId, StringComparison.OrdinalIgnoreCase));
        if (item is null)
            return false;
        if (ReferenceEquals(_vm.SelectedImage, item))
            return true;
        _vm.SelectedImage = item;
        return true;
    }

    /// <summary>是否還有尚未寫入的標注或訓練／推理參數。</summary>
    public bool HasUnsavedChanges => _vm.HasUnsavedAnnotation || (_trainingVm?.ParametersDirty ?? false);

    /// <summary>切換流程節點而釋放工作區前，把已修改但尚未寫入的訓練／推理參數存檔。</summary>
    public void SaveParametersIfDirty()
    {
        if (_trainingVm is not null && _trainingVm.ParametersDirty)
            _trainingVm.SaveUiParameters();
    }

    /// <summary>離開前保存：寫回標注，並保存已開啟的訓練／推理參數。</summary>
    public void SaveBeforeLeave()
    {
        _vm.FlushPendingAnnotation();
        if (_trainingVm is not null && _trainingVm.ParametersDirty)
            _trainingVm.SaveUiParameters();
    }

    /// <summary>離開前不保存：丟棄尚未寫入的自動儲存。</summary>
    public void DiscardBeforeLeave()
    {
        _vm.DiscardPendingAutoSave();
        _trainingVm?.DiscardUiParameterChanges();
    }

    private void RefreshCanvas()
    {
        Canvas.OverlayOpacity = _vm.OverlayOpacity;
        Canvas.LayerVisibility = _vm.BuildLayerVisibility();
        Canvas.ShowLabelNames = _vm.ShowLabelNames;
        Canvas.ShowDefectScores = _vm.ShowDefectScores;
        Canvas.PredictionMask = _vm.CurrentPredictionMask;
        Canvas.PredictionRegions = _vm.CurrentPredictionRegions;
        Canvas.Bind(_vm.Editor, _vm.CurrentBitmap, _vm.Highlight);
        _vm.UpdateZoom(Canvas.CurrentZoom);
        UpdateToolHighlight();
    }

    private void OnMorphPanelClick(object sender, RoutedEventArgs e)
    {
        _morphPanelOpen = !_morphPanelOpen;
        _vm.StatusText = _morphPanelOpen
            ? "腐蝕膨脹：在上方屬性列設定半徑（正值膨脹、負值腐蝕）後按「套用腐蝕膨脹」。"
            : "已關閉腐蝕膨脹屬性列。";
        UpdateToolHighlight();
    }

    private void OnHelpClick(object sender, RoutedEventArgs e)
    {
        // 點擊「?」時把操作說明顯示在狀態列；滑鼠移上則由 ToolTip 顯示。
        _vm.StatusText = "操作提示：A 放大／D 縮小畫筆，Ctrl+Z 復原，Ctrl+Y 重做，Enter 完成多邊形或套用貼邊／SAM 草稿，Esc 取消預覽。" + _vm.SmartHint + " " + _vm.SamHint;
    }

    /// <summary>把目前選取的圖層與繪圖工具按鈕換成醒目的選取樣式，其餘按鈕恢復一般樣式，並更新單行動態屬性列。</summary>
    private void UpdateToolHighlight()
    {
        var normal = (Style)FindResource("SegModePillStyle");
        var active = (Style)FindResource("SegModePillActiveStyle");

        LayerDefectButton.Style = _vm.CurrentLayer == AnnotationLayerType.Defect ? active : normal;
        LayerFocusButton.Style = _vm.CurrentLayer == AnnotationLayerType.FocusLearning ? active : normal;
        LayerIgnoreButton.Style = _vm.CurrentLayer == AnnotationLayerType.Ignore ? active : normal;

        var iconNormal = (Style)FindResource("SegIconToolButtonStyle");
        var iconActive = (Style)FindResource("SegIconToolActiveButtonStyle");

        (Button Button, SegmentationCanvasTool Tool)[] tools =
        [
            (ToolCircleBrushButton, SegmentationCanvasTool.CircleBrush),
            (ToolSquareBrushButton, SegmentationCanvasTool.SquareBrush),
            (ToolLineBrushButton, SegmentationCanvasTool.LineBrush),
            (ToolSquareLineBrushButton, SegmentationCanvasTool.SquareLineBrush),
            (ToolPenFillButton, SegmentationCanvasTool.PenFill),
            (ToolPencilFillButton, SegmentationCanvasTool.PencilFill),
            (ToolTwoPointCircleButton, SegmentationCanvasTool.TwoPointCircle),
            (ToolMagicWandButton, SegmentationCanvasTool.MagicWand),
            (ToolSmartForegroundButton, SegmentationCanvasTool.SmartForeground),
            (ToolSmartBackgroundButton, SegmentationCanvasTool.SmartBackground),
            (ToolEraserButton, SegmentationCanvasTool.Eraser),
            (ToolPanButton, SegmentationCanvasTool.Pan),
            (ToolEdgeSnapBoxButton, SegmentationCanvasTool.EdgeSnapBox),
            (ToolEdgeSnapPointButton, SegmentationCanvasTool.EdgeSnapPoint),
            (ToolSamButton, SegmentationCanvasTool.Sam)
        ];
        foreach (var (button, tool) in tools)
            button.Style = !_morphPanelOpen && Canvas.Tool == tool ? iconActive : iconNormal;
        MorphPanelButton.Style = _morphPanelOpen ? iconActive : iconNormal;

        UpdatePropertyPanels();
    }

    /// <summary>單行屬性列只顯示目前選中工具相關的控制項。</summary>
    private void UpdatePropertyPanels()
    {
        var tool = Canvas.Tool;
        bool brush = tool is SegmentationCanvasTool.CircleBrush or SegmentationCanvasTool.SquareBrush
            or SegmentationCanvasTool.LineBrush or SegmentationCanvasTool.SquareLineBrush
            or SegmentationCanvasTool.PencilFill;
        bool smart = tool is SegmentationCanvasTool.SmartForeground or SegmentationCanvasTool.SmartBackground;
        bool edge = tool is SegmentationCanvasTool.EdgeSnapBox or SegmentationCanvasTool.EdgeSnapPoint;
        bool sam = tool is SegmentationCanvasTool.Sam;
        bool hint = tool is SegmentationCanvasTool.Pan or SegmentationCanvasTool.PenFill or SegmentationCanvasTool.TwoPointCircle;

        PropBrushPanel.Visibility = !_morphPanelOpen && brush ? Visibility.Visible : Visibility.Collapsed;
        PropMagicPanel.Visibility = !_morphPanelOpen && tool == SegmentationCanvasTool.MagicWand ? Visibility.Visible : Visibility.Collapsed;
        PropEraserPanel.Visibility = !_morphPanelOpen && tool == SegmentationCanvasTool.Eraser ? Visibility.Visible : Visibility.Collapsed;
        PropSmartPanel.Visibility = !_morphPanelOpen && smart ? Visibility.Visible : Visibility.Collapsed;
        PropEdgePanel.Visibility = !_morphPanelOpen && edge ? Visibility.Visible : Visibility.Collapsed;
        PropSamPanel.Visibility = !_morphPanelOpen && sam ? Visibility.Visible : Visibility.Collapsed;
        PropHintPanel.Visibility = !_morphPanelOpen && hint ? Visibility.Visible : Visibility.Collapsed;
        PropMorphPanel.Visibility = _morphPanelOpen ? Visibility.Visible : Visibility.Collapsed;

        PropHintText.Text = tool switch
        {
            SegmentationCanvasTool.Pan => "平移 — 拖曳移動畫布檢視位置，不會修改標注。",
            SegmentationCanvasTool.PenFill => "鋼筆填充 — 逐點點出多邊形頂點，按 Enter 閉合填充，Esc 取消。",
            SegmentationCanvasTool.TwoPointCircle => "兩點畫圓 — 先點圓心，再點圓周上一點，Esc 取消。",
            _ => string.Empty
        };
    }

    /// <summary>畫布右鍵選單：只放目前工作區真的能執行的操作。SAM 工具的右鍵仍用於負樣本。</summary>
    private void ShowCanvasContextMenu()
    {
        var menu = new ContextMenu { PlacementTarget = Canvas };
        var brushMenu = new MenuItem { Header = "筆刷大小" };
        foreach (var preset in BrushSizePresets.All)
        {
            int size = preset.Size;
            brushMenu.Items.Add(MakeMenuItem($"{preset.Name} {size} px", () => _vm.BrushSize = size));
        }

        brushMenu.Items.Add(MakeMenuItem("自訂…", () =>
        {
            BrushSizePresetCombo.Focus();
            _vm.StatusText = "請在筆刷大小下拉選單輸入 1～512 的整數。";
        }));
        menu.Items.Add(brushMenu);
        menu.Items.Add(MakeMenuItem(
            _vm.CurrentToolKind == SegmentationCanvasToolKind.Eraser ? "切換到筆刷" : "切換到橡皮擦",
            () =>
            {
                var next = _vm.CurrentToolKind == SegmentationCanvasToolKind.Eraser
                    ? SegmentationCanvasToolKind.CircleBrush
                    : SegmentationCanvasToolKind.Eraser;
                _vm.ToolCommand.Execute(next.ToString());
            }));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("復原", () => _vm.UndoCommand.Execute(null), _vm.Editor.CanUndo));
        menu.Items.Add(MakeMenuItem("重做", () => _vm.RedoCommand.Execute(null), _vm.Editor.CanRedo));
        menu.Items.Add(MakeMenuItem("清除目前遮罩", () => _vm.ClearCurrentCommand.Execute(null)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("縮放至適合", () => _vm.FitCommand.Execute(null)));
        menu.Items.Add(MakeMenuItem("100%", () => _vm.Zoom100Command.Execute(null)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("上一張", () => _vm.PreviousImageCommand.Execute(null), _vm.Images.Count > 0));
        menu.Items.Add(MakeMenuItem("下一張", () => _vm.NextImageCommand.Execute(null), _vm.Images.Count > 0));
        menu.Items.Add(MakeMenuItem("保存", () => _vm.SaveCommand.Execute(null)));
        menu.IsOpen = true;
    }

    private static MenuItem MakeMenuItem(string header, Action action, bool enabled = true)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    private void OnLabelDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox { SelectedItem: LabelClassItem item })
            _vm.ToggleLabelVisible(item.Id);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e) => HandleShortcut(e);

    // ───────────── 可編輯的筆刷大小下拉選單 ─────────────
    private bool _syncingBrushCombo;
    private string _brushComboCommitted = "";

    private void InitBrushSizeCombo()
    {
        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SegmentationViewModel.BrushSizeEditText))
                SyncBrushSizeCombo();
            else if (args.PropertyName == nameof(SegmentationViewModel.HasBrushSizeHint))
                BrushSizeHintText.Visibility = _vm.HasBrushSizeHint ? Visibility.Visible : Visibility.Collapsed;
        };
        Loaded += (_, _) => SyncBrushSizeCombo();
        SyncBrushSizeCombo();
    }

    /// <summary>把 ViewModel 目前的筆刷大小寫回下拉選單的選取項目與輸入框。</summary>
    private void SyncBrushSizeCombo()
    {
        bool previous = _syncingBrushCombo;
        _syncingBrushCombo = true;
        try
        {
            BrushSizePresetCombo.SelectedItem = _vm.SelectedBrushSizePreset;
            _brushComboCommitted = _vm.BrushSizeEditText;
            BrushSizePresetCombo.Text = _brushComboCommitted;
        }
        finally
        {
            _syncingBrushCombo = previous;
        }
    }

    private TextBox? BrushSizeComboEditor() =>
        BrushSizePresetCombo.Template?.FindName("PART_EditableTextBox", BrushSizePresetCombo) as TextBox;

    /// <summary>套用框內輸入的文字。沒有改動時不處理。</summary>
    private void CommitBrushSizeInput()
    {
        if (_vm is null || _syncingBrushCombo)
            return;
        string text = BrushSizePresetCombo.Text ?? "";
        if (text == _brushComboCommitted)
            return;
        _syncingBrushCombo = true;
        try
        {
            _vm.ApplyBrushSizeInput(text);
        }
        finally
        {
            _syncingBrushCombo = false;
        }
        SyncBrushSizeCombo();
        RefreshCanvas();
    }

    private void OnBrushSizeComboSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null || _syncingBrushCombo || e.AddedItems.Count == 0)
            return;
        if (e.AddedItems[0] is not BrushSizePresetItem item)
            return;
        // 延後套用，避免在 SelectionChanged 進行中移除清單裡的「自訂」項目。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _vm.BrushSize = item.Size;
            SyncBrushSizeCombo();
            RefreshCanvas();
        }));
    }

    private void OnBrushSizeComboDropDownClosed(object? sender, EventArgs e)
    {
        // 選完後把焦點交回畫布，A／D 快捷鍵才能繼續使用。排在套用選取之後執行。
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            CommitBrushSizeInput();
            ReleaseBrushSizeComboFocus();
        }));
    }

    private void OnBrushSizeComboFocusChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            // 進入輸入框時全選，直接打數字就會取代原本的文字。
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                if (BrushSizePresetCombo.IsKeyboardFocusWithin && BrushSizePresetCombo.Text == _brushComboCommitted)
                    BrushSizeComboEditor()?.SelectAll();
            }));
        }
        else if (!BrushSizePresetCombo.IsDropDownOpen)
        {
            CommitBrushSizeInput();
        }
    }

    private void ReleaseBrushSizeComboFocus()
    {
        if (!BrushSizePresetCombo.IsKeyboardFocusWithin)
            return;
        if (!Canvas.Focus())
            Keyboard.ClearFocus();
    }

    /// <summary>在筆刷大小輸入框內：Enter 套用、Esc 還原，其餘按鍵交給輸入框。</summary>
    private bool HandleBrushSizeComboKey(KeyEventArgs e, Key key)
    {
        if (!BrushSizePresetCombo.IsKeyboardFocusWithin)
            return false;
        bool edited = (BrushSizePresetCombo.Text ?? "") != _brushComboCommitted;
        if (key == Key.Enter && (!BrushSizePresetCombo.IsDropDownOpen || edited))
        {
            e.Handled = true;
            CommitBrushSizeInput();
            BrushSizePresetCombo.IsDropDownOpen = false;
            ReleaseBrushSizeComboFocus();
            return true;
        }
        if (key == Key.Escape && !BrushSizePresetCombo.IsDropDownOpen)
        {
            e.Handled = true;
            SyncBrushSizeCombo();
            ReleaseBrushSizeComboFocus();
            return true;
        }
        return false;
    }

    /// <summary>
    /// 處理工作區快捷鍵：Ctrl+Z 復原、Ctrl+Y 重做、A／D 調整畫筆大小、Enter 套用貼邊或完成多邊形、Esc 取消預覽。
    /// 內嵌在主視窗時，由主視窗的 PreviewKeyDown 轉呼叫此方法，避免被主視窗的 Ctrl+Z（流程復原）等快捷鍵搶走。
    /// </summary>
    public bool HandleShortcut(KeyEventArgs e)
    {
        if (e.Handled)
            return false;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (HandleBrushSizeComboKey(e, key))
            return true;
        // 焦點還在筆刷大小輸入區時，不觸發復原、A／D 調整等畫布快捷鍵。
        if (BrushSizePresetCombo.IsKeyboardFocusWithin)
            return false;
        // 調色盤開著時，按鍵只給調色盤用。
        if (_colorPopup is { IsOpen: true })
        {
            if (key == Key.Escape) { _colorPopup.IsOpen = false; e.Handled = true; return true; }
            return false;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && key == Key.Z)
        {
            _vm.UndoCommand.Execute(null);
            e.Handled = true;
            return true;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control && key == Key.Y)
        {
            _vm.RedoCommand.Execute(null);
            e.Handled = true;
            return true;
        }

        // 在文字輸入框內打字時，A／D 不應改變畫筆大小。
        if (Keyboard.FocusedElement is TextBox && (key == Key.A || key == Key.D))
            return false;

        if (Keyboard.Modifiers == ModifierKeys.None && key == Key.A)
        {
            _vm.AdjustBrush(1);
            RefreshCanvas();
            e.Handled = true;
            return true;
        }

        if (Keyboard.Modifiers == ModifierKeys.None && key == Key.D)
        {
            _vm.AdjustBrush(-1);
            RefreshCanvas();
            e.Handled = true;
            return true;
        }

        if (key == Key.Enter && Keyboard.FocusedElement is not TextBox)
        {
            // 有貼邊預覽時，Enter 代表「套用貼邊」；否則維持原本完成多邊形的行為。
            if (_vm.HasSamPreview)
            {
                if (Keyboard.Modifiers == ModifierKeys.Shift)
                    _vm.SubtractSamCommand.Execute(null);
                else
                    _vm.AcceptSamCommand.Execute(null);
                Canvas.CancelPreview();
            }
            else if (_vm.HasEdgeSnapPreview)
            {
                _vm.ApplyEdgeSnap();
                Canvas.CancelPreview();
            }
            else
            {
                Canvas.FinishPolyline();
            }

            e.Handled = true;
            return true;
        }

        if (key == Key.Escape)
        {
            // Esc 同時清除多邊形預覽、貼邊預覽與 SAM 草稿；取消時不改動正式標注。
            if (_vm.HasSamPreview || _vm.HasSamPrompt)
                _vm.DiscardSamCommand.Execute(null);
            _vm.CancelEdgeSnap();
            Canvas.CancelPreview();
            e.Handled = true;
            return true;
        }

        return false;
    }

    /// <summary>從使用者偏好設定讀取上次調好的工具區高度；讀不到就用預設高度。</summary>
    private void LoadToolbarHeightFromPreferences()
    {
        try
        {
            _storedToolbarHeight = _session.Preferences.LoadPreferences().SegmentationToolbarHeight;
        }
        catch
        {
            _storedToolbarHeight = 0;
        }
    }

    /// <summary>依目前工作區高度套用工具區高度，並夾在最小／最大範圍內。</summary>
    private void ApplyToolbarHeight()
    {
        double available = WorkspaceLayoutGrid.ActualHeight;
        double height = SegmentationToolbarLayout.ResolveHeight(_storedToolbarHeight, available);
        _applyingToolbarHeight = true;
        try
        {
            ToolbarRow.MaxHeight = SegmentationToolbarLayout.ResolveMaxHeight(available);
            ToolbarRow.Height = new GridLength(height);
        }
        finally
        {
            _applyingToolbarHeight = false;
        }
    }

    /// <summary>把目前工具區高度寫入 preferences.json，不碰 recent-projects.json。</summary>
    private void PersistToolbarHeight(double? explicitHeight = null)
    {
        if (_applyingToolbarHeight)
            return;

        double available = WorkspaceLayoutGrid.ActualHeight;
        double height = explicitHeight
            ?? (ToolbarRow.Height.IsAbsolute
                ? ToolbarRow.Height.Value
                : (ToolbarRow.ActualHeight > 1
                    ? ToolbarRow.ActualHeight
                    : SegmentationToolbarLayout.ResolveHeight(_storedToolbarHeight, available)));
        height = SegmentationToolbarLayout.ResolveHeight(height, available);

        // 接近預設高度時記成 0，下次仍走預設值。
        _storedToolbarHeight = Math.Abs(height - SegmentationToolbarLayout.DefaultHeight) < 0.5
            ? 0
            : SegmentationToolbarLayout.ClampStored(height);

        try
        {
            var pref = _session.Preferences.LoadPreferences();
            pref.SegmentationToolbarHeight = _storedToolbarHeight;
            _session.Preferences.SavePreferences(pref);
        }
        catch
        {
            // 偏好設定寫入失敗不影響標注操作，下次開啟時回到預設高度即可。
        }
    }

    /// <summary>
    /// 標題列與屬性列在可用寬度足夠時拉滿，讓右側按鈕維持靠右；
    /// 寬度不足時維持最小寬度並改橫向捲動，避免控制項被裁切或重疊。
    /// </summary>
    private void OnToolbarBarScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not ScrollViewer scroll || scroll.Content is not FrameworkElement content)
            return;
        double width = Math.Max(content.MinWidth, scroll.ViewportWidth);
        if (double.IsNaN(width) || width <= 0)
            return;
        if (Math.Abs(content.Width - width) > 0.5)
            content.Width = width;
    }

    /// <summary>工作區尺寸改變時，重新夾住工具區高度，避免畫布被擠到沒有。</summary>
    private void OnWorkspaceLayoutSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.HeightChanged)
            return;

        if (!_toolbarHeightReady)
        {
            // 第一次量到實際高度時，才把偏好設定中的高度套上去。
            ApplyToolbarHeight();
            _toolbarHeightReady = WorkspaceLayoutGrid.ActualHeight > 1;
        }
        else
        {
            // 之後只夾住目前高度，避免拖曳中的高度被舊的儲存值蓋回去。
            double available = WorkspaceLayoutGrid.ActualHeight;
            double max = SegmentationToolbarLayout.ResolveMaxHeight(available);
            double current = ToolbarRow.ActualHeight > 1 ? ToolbarRow.ActualHeight : ToolbarRow.Height.Value;
            double clamped = Math.Clamp(current, SegmentationToolbarLayout.MinHeight, max);
            _applyingToolbarHeight = true;
            try
            {
                ToolbarRow.MaxHeight = max;
                if (Math.Abs(clamped - current) > 0.5)
                    ToolbarRow.Height = new GridLength(clamped);
            }
            finally
            {
                _applyingToolbarHeight = false;
            }
        }

        // 畫布尺寸變了，立刻重繪，讓縮放／平移／筆刷座標跟著新的 ActualWidth／ActualHeight。
        Canvas.InvalidateVisual();
    }

    /// <summary>拖曳結束後記住目前高度。</summary>
    private void OnToolbarSplitterDragCompleted(object sender, DragCompletedEventArgs e)
    {
        PersistToolbarHeight();
        Canvas.InvalidateVisual();
    }

    /// <summary>雙擊分隔線：恢復預設高度並寫回偏好設定。</summary>
    private void OnToolbarSplitterDoubleClick(object sender, MouseButtonEventArgs e)
    {
        _storedToolbarHeight = 0;
        ApplyToolbarHeight();
        PersistToolbarHeight(0);
        Canvas.InvalidateVisual();
        e.Handled = true;
    }

    /// <summary>改用流程列已建立的同一份訓練狀態，避免節點圖示與內嵌工作區各走一套。</summary>
    public void UseTrainingViewModel(SegmentationTrainingViewModel vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        if (_trainingVm is not null && !ReferenceEquals(_trainingVm, vm))
        {
            _trainingVm.RequestRefreshCurves -= DrawEmbeddedCurves;
        }

        _trainingVm = vm;
        TrainingParamsTab.DataContext = vm;
        InferenceParamsTab.DataContext = vm;
        TrainingStepHeader.DataContext = vm;
        vm.RequestOpenExternalData -= OnTrainingOpenExternalData;
        vm.RequestOpenExternalData += OnTrainingOpenExternalData;
        vm.RequestNotice -= OnTrainingNotice;
        vm.RequestNotice += OnTrainingNotice;
        vm.RequestRefreshCurves -= DrawEmbeddedCurves;
        vm.RequestRefreshCurves += DrawEmbeddedCurves;
        TrainingViewModelReady?.Invoke(vm);
    }

    private void OnTrainingOpenExternalData() => RequestOpenExternalData?.Invoke();

    private void OnTrainingNotice(string title, string message)
    {
        new NoticeDialog(title, message, isError: false) { Owner = OwnerWindow() }.ShowDialog();
        RefreshCanvas();
    }

    private SegmentationTrainingViewModel EnsureTrainingViewModel()
    {
        if (_trainingVm is not null)
            return _trainingVm;
        _trainingVm = new SegmentationTrainingViewModel(_session, _nodeId);
        TrainingParamsTab.DataContext = _trainingVm;
        InferenceParamsTab.DataContext = _trainingVm;
        // 「訓練」「推理」大按鈕與模型訓練助手面板也綁定同一個訓練 ViewModel。
        TrainingStepHeader.DataContext = _trainingVm;
        _trainingVm.RequestOpenExternalData += OnTrainingOpenExternalData;
        _trainingVm.RequestNotice += OnTrainingNotice;
        _trainingVm.RequestRefreshCurves += DrawEmbeddedCurves;
        TrainingViewModelReady?.Invoke(_trainingVm);
        return _trainingVm;
    }

    /// <summary>切換右側分頁到「訓練參數」，並先寫回目前畫布標注。</summary>
    public void SelectTrainingTab()
    {
        _vm.FlushPendingAnnotation();
        EnsureTrainingViewModel();
        ShowTrainingStep();
        RightSideTabControl.SelectedItem = TrainingParamsTab;
    }

    /// <summary>切換右側分頁到「推理參數」，並先寫回目前畫布標注。</summary>
    public void SelectInferenceTab()
    {
        _vm.FlushPendingAnnotation();
        EnsureTrainingViewModel();
        ShowTrainingStep();
        RightSideTabControl.SelectedItem = InferenceParamsTab;
    }

    /// <summary>節點角色變更後更新顯示。</summary>
    public void RefreshNodeRole()
    {
        _vm.RefreshNodeRole();
        RefreshCanvas();
    }

    /// <summary>再點一次同一節點時回到「① 標注管理」。訓練 ViewModel 會保留，進行中的訓練不受影響。</summary>
    public void ReturnToAnnotationStep()
    {
        if (TrainingStepPanel.Visibility == Visibility.Visible)
            StepAnnotationRadio.IsChecked = true;
    }

    /// <summary>切到最右緣步驟「② 訓練」。只切換顯示，不會開始訓練、推理或評估。</summary>
    private void ShowTrainingStep()
    {
        EnsureTrainingViewModel();
        StepTrainingRadio.IsChecked = true;
        AnnotationStepTabControl.Visibility = Visibility.Collapsed;
        TrainingStepPanel.Visibility = Visibility.Visible;
    }

    private void OnStepAnnotationChecked(object sender, RoutedEventArgs e)
    {
        if (AnnotationStepTabControl is null || TrainingStepPanel is null)
            return;
        AnnotationStepTabControl.Visibility = Visibility.Visible;
        TrainingStepPanel.Visibility = Visibility.Collapsed;
    }

    private void OnStepTrainingChecked(object sender, RoutedEventArgs e)
    {
        if (AnnotationStepTabControl is null || TrainingStepPanel is null)
            return;
        // 延遲建立訓練 ViewModel；建構只讀取已保存的設定與評估摘要，不會啟動任何長時間作業。
        EnsureTrainingViewModel();
        AnnotationStepTabControl.Visibility = Visibility.Collapsed;
        TrainingStepPanel.Visibility = Visibility.Visible;
        DrawEmbeddedCurves();
    }

    /// <summary>模型訓練助手：展開或收合既有的自動參數搜尋面板。</summary>
    private void OnTrainingAssistantClick(object sender, RoutedEventArgs e)
    {
        EnsureTrainingViewModel();
        TrainingAssistantPanel.Visibility = TrainingAssistantPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private ViewModels.MainViewModel? FindMainViewModel() =>
        Window.GetWindow(this)?.DataContext as ViewModels.MainViewModel;

    private void OnRightAddImagesClick(object sender, RoutedEventArgs e)
    {
        var main = FindMainViewModel();
        if (main is null)
        {
            _vm.StatusText = "目前無法加入影像：找不到主視窗的圖庫匯入功能。";
            return;
        }
        _vm.FlushPendingAnnotation();
        main.ImportMultipleImagesCommand.Execute(null);
    }

    private void OnRightAddFolderClick(object sender, RoutedEventArgs e)
    {
        var main = FindMainViewModel();
        if (main is null)
        {
            _vm.StatusText = "目前無法加入資料夾：找不到主視窗的圖庫匯入功能。";
            return;
        }
        _vm.FlushPendingAnnotation();
        main.ImportFolderCommand.Execute(null);
    }

    private void OnRightTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, RightSideTabControl))
            return;
        if (RightSideTabControl.SelectedItem == TrainingParamsTab || RightSideTabControl.SelectedItem == InferenceParamsTab)
        {
            _vm.FlushPendingAnnotation();
            EnsureTrainingViewModel();
            DrawEmbeddedCurves();
        }
    }

    private async void OnExportVzModelClick(object sender, RoutedEventArgs e) =>
        await FlowExportRunner.RunAsync(_session, OwnerWindow());

    private void DrawEmbeddedCurves()
    {
        if (EmbeddedCurveChart is null || _trainingVm is null)
            return;
        EmbeddedCurveChart.SetData(_trainingVm.CurvePoints.ToList(), _trainingVm.BestEpochForChart);
    }
}
