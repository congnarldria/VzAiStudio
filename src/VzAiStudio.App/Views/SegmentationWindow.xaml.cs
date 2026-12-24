using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VzAiStudio.App.Controls;
using VzAiStudio.App.ViewModels;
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
                _ => SegmentationCanvasTool.CircleBrush
            };
            _vm.StatusText = "目前工具：" + tool;
        };
        Canvas.DocumentEdited += () => _vm.NotifyCanvasEdited();
        Canvas.StatusHint += hint => _vm.StatusText = hint;
        Loaded += (_, _) => RefreshCanvas();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void RefreshCanvas()
    {
        Canvas.OverlayOpacity = _vm.OverlayOpacity;
        Canvas.Bind(_vm.Editor, _vm.CurrentBitmap, _vm.Highlight);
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
            Canvas.FinishPolyline();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Canvas.CancelPreview();
            e.Handled = true;
        }
    }
}
