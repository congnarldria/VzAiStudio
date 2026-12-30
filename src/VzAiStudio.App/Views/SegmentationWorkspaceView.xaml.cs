using System.Windows;
using System.Windows.Controls;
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
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private bool _morphPanelOpen;
    private bool _initialized;

    /// <summary>使用者按下「← 返回主流程」時觸發，由宿主（主視窗或薄外殼視窗）決定如何關閉。</summary>
    public event Action? RequestClose;

    public SegmentationViewModel ViewModel => _vm;

    public SegmentationWorkspaceView(StudioSession session, string nodeId)
    {
        InitializeComponent();
        _session = session;
        _nodeId = nodeId;
        _vm = new SegmentationViewModel(session, nodeId);
        DataContext = _vm;
        _vm.RequestRefresh += RefreshCanvas;
        _vm.RequestFit += () => Canvas.FitToWindow();
        _vm.RequestClose += () => RequestClose?.Invoke();
        _vm.RequestConfirm += (title, message) =>
        {
            var dlg = new ConfirmDialog(title, message) { Owner = OwnerWindow() };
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
        _vm.RequestOpenAiPreLabelDialog += async () =>
        {
            var settings = VzAiStudio.Core.AutoLabeling.AiGatewaySettingsStore.Load();
            var dlg = new AiPreLabelDialog(_vm.Images.Count, settings.SelectedProviderId) { Owner = OwnerWindow() };
            if (dlg.ShowDialog() != true)
                return;

            settings.SelectedProviderId = dlg.SelectedProviderId;
            VzAiStudio.Core.AutoLabeling.AiGatewaySettingsStore.Save(settings);

            var (ok, message) = await _vm.RunAiPreLabelBatchAsync(dlg.SelectionRequest, dlg.SelectedProviderId);
            if (!ok)
                new NoticeDialog("AI 不規則預標", message, isError: false) { Owner = OwnerWindow() }.ShowDialog();
            RefreshCanvas();
        };
        _vm.RequestOpenTraining += () =>
        {
            // 開啟訓練前先把目前畫布寫回，確保訓練讀到最新標注。
            _vm.FlushPendingAnnotation();
            var train = new SegmentationTrainingWindow(_session, _nodeId) { Owner = OwnerWindow() };
            train.ShowDialog();
            RefreshCanvas();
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
            // 事件都接好之後才載入第一張圖，確保需要詢問時會跳出三選一對話框。
            _vm.LoadInitialImage();
            RefreshCanvas();
            // 開啟時預設工具為「圓形筆」、預設圖層為「缺陷標注」，立即標示出來。
            UpdateToolHighlight();
            Focus();
        };
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private Window? OwnerWindow() => Window.GetWindow(this);

    /// <summary>離開工作區前，把目前畫布的標注寫回（與切換圖像時的自動保存行為一致）。</summary>
    public void FlushPendingAnnotation() => _vm.FlushPendingAnnotation();

    /// <summary>畫布正在畫筆劃或平移時，上下鍵不應切換影像。</summary>
    public bool IsCanvasStrokeInProgress => Canvas.IsStrokeInProgress;

    /// <summary>依專案影像識別碼切換標注畫布。切換前會先處理尚未寫入的標注。</summary>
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

    private void OnImageListLoaded(object sender, RoutedEventArgs e) => UpdateImageListVisibleRange();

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
        _vm.StatusText = "操作提示：A 放大／D 縮小畫筆，Ctrl+Z 復原，Ctrl+Y 重做，Enter 完成多邊形或套用貼邊，Esc 取消預覽。" + _vm.SmartHint;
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
            (ToolEdgeSnapPointButton, SegmentationCanvasTool.EdgeSnapPoint)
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
        bool hint = tool is SegmentationCanvasTool.Pan or SegmentationCanvasTool.PenFill or SegmentationCanvasTool.TwoPointCircle;

        PropBrushPanel.Visibility = !_morphPanelOpen && brush ? Visibility.Visible : Visibility.Collapsed;
        PropMagicPanel.Visibility = !_morphPanelOpen && tool == SegmentationCanvasTool.MagicWand ? Visibility.Visible : Visibility.Collapsed;
        PropEraserPanel.Visibility = !_morphPanelOpen && tool == SegmentationCanvasTool.Eraser ? Visibility.Visible : Visibility.Collapsed;
        PropSmartPanel.Visibility = !_morphPanelOpen && smart ? Visibility.Visible : Visibility.Collapsed;
        PropEdgePanel.Visibility = !_morphPanelOpen && edge ? Visibility.Visible : Visibility.Collapsed;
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

    private void OnLabelDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox { SelectedItem: LabelClassItem item })
            _vm.ToggleLabelVisible(item.Id);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e) => HandleShortcut(e);

    /// <summary>
    /// 處理工作區快捷鍵：Ctrl+Z 復原、Ctrl+Y 重做、A／D 調整畫筆大小、Enter 套用貼邊或完成多邊形、Esc 取消預覽。
    /// 內嵌在主視窗時，由主視窗的 PreviewKeyDown 轉呼叫此方法，避免被主視窗的 Ctrl+Z（流程復原）等快捷鍵搶走。
    /// </summary>
    public bool HandleShortcut(KeyEventArgs e)
    {
        if (e.Handled)
            return false;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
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
            if (_vm.HasEdgeSnapPreview)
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
            // Esc 同時清除多邊形預覽與貼邊預覽；貼邊預覽取消時不改動正式標注。
            _vm.CancelEdgeSnap();
            Canvas.CancelPreview();
            e.Handled = true;
            return true;
        }

        // 上下鍵快速換圖。文字框與下拉選單內不攔截；畫筆拖曳中也不切圖。
        if (key is Key.Up or Key.Down &&
            Keyboard.FocusedElement is not TextBox &&
            Keyboard.FocusedElement is not ComboBox &&
            !Canvas.IsStrokeInProgress)
        {
            _vm.TryNavigateImage(key == Key.Up ? -1 : 1);
            e.Handled = true;
            return true;
        }

        return false;
    }
}
