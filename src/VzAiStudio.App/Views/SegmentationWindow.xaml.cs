using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VzAiStudio.App.Controls;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>
/// 第 6 階段分割標注工作視窗。
/// </summary>
public partial class SegmentationWindow : Window
{
    private readonly SegmentationViewModel _vm;

    public SegmentationWindow(StudioSession session, string nodeId)
    {
        InitializeComponent();
        _vm = new SegmentationViewModel(session, nodeId);
        DataContext = _vm;
        _vm.RequestRefresh += RefreshCanvas;
        _vm.RequestFit += () => Canvas.FitToWindow();
        _vm.RequestClose += Close;
        _vm.RequestConfirm += (title, message) =>
        {
            var dlg = new ConfirmDialog(title, message) { Owner = this };
            return dlg.ShowDialog() == true;
        };
        _vm.RequestMaskChoice += (title, message) =>
        {
            // 尺寸不符時「保留舊遮罩」與「僅先檢視」都會保留原檔；幾何改變時保留舊遮罩可繼續編輯。
            var dlg = new MaskChoiceDialog(title, message, "保留舊遮罩", "清空重建", "僅先檢視") { Owner = this };
            dlg.ShowDialog();
            return dlg.Choice;
        };
        _vm.RequestNotice += (title, message) =>
        {
            new NoticeDialog(title, message, isError: false) { Owner = this }.ShowDialog();
        };
        _vm.RequestFocusComponent += info => Canvas.FocusComponent(info);
        _vm.RequestOpenTraining += () =>
        {
            var train = new SegmentationTrainingWindow(session, nodeId) { Owner = this };
            train.ShowDialog();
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
            _vm.StatusText = "目前工具：" + SegmentationToolDisplayNames.GetDisplayName(tool.ToString());
            UpdateToolHighlight();
        };
        Canvas.DocumentEdited += () => _vm.NotifyCanvasEdited();
        Canvas.EdgeSnapBoxSelected += rect => _vm.PreviewEdgeSnapBox(rect);
        Canvas.EdgeSnapPointClicked += pt => _vm.PreviewEdgeSnapPoint(pt.X, pt.Y);
        Canvas.StatusHint += hint => _vm.StatusText = hint;
        Loaded += (_, _) =>
        {
            // 事件都接好之後才載入第一張圖，確保需要詢問時會跳出三選一對話框。
            _vm.LoadInitialImage();
            RefreshCanvas();
            // 開啟視窗時預設工具為「圓形筆」、預設圖層為「缺陷標注」，立即標示出來。
            UpdateToolHighlight();
        };
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void RefreshCanvas()
    {
        Canvas.OverlayOpacity = _vm.OverlayOpacity;
        Canvas.Bind(_vm.Editor, _vm.CurrentBitmap, _vm.Highlight);
        UpdateToolHighlight();
    }

    /// <summary>把目前選取的圖層與繪圖工具按鈕換成醒目的選取樣式，其餘按鈕恢復次要樣式。</summary>
    private void UpdateToolHighlight()
    {
        var normal = (Style)FindResource("SubtleButtonStyle");
        var active = (Style)FindResource("SegmentationActiveToolButtonStyle");

        LayerDefectButton.Style = _vm.CurrentLayer == AnnotationLayerType.Defect ? active : normal;
        LayerFocusButton.Style = _vm.CurrentLayer == AnnotationLayerType.FocusLearning ? active : normal;
        LayerIgnoreButton.Style = _vm.CurrentLayer == AnnotationLayerType.Ignore ? active : normal;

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
            button.Style = Canvas.Tool == tool ? active : normal;
    }

    private void OnLabelDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox { SelectedItem: LabelClassItem item })
            _vm.ToggleLabelVisible(item.Id);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Z)
        {
            _vm.UndoCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Y)
        {
            _vm.RedoCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.A)
        {
            _vm.AdjustBrush(1);
            RefreshCanvas();
            e.Handled = true;
        }
        else if (e.Key == Key.D)
        {
            _vm.AdjustBrush(-1);
            RefreshCanvas();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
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
        }
        else if (e.Key == Key.Escape)
        {
            // Esc 同時清除多邊形預覽與貼邊預覽；貼邊預覽取消時不改動正式標注。
            _vm.CancelEdgeSnap();
            Canvas.CancelPreview();
            e.Handled = true;
        }
    }
}
