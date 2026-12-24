using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VzAiStudio.App.Controls;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.Views;

/// <summary>
/// 第 5 階段視圖轉換器工作視窗。
/// </summary>
public partial class ViewConverterWindow : Window
{
    private readonly ViewConverterViewModel _vm;

    public ViewConverterWindow(StudioSession session, string nodeId, bool suppressAppliedPopup = false)
    {
        InitializeComponent();
        _vm = new ViewConverterViewModel(session, nodeId, suppressAppliedPopup);
        DataContext = _vm;
        _vm.RequestRefresh += RefreshCanvas;
        _vm.RequestFit += () => Canvas.FitToWindow();
        _vm.RequestTool += tool =>
        {
            Canvas.Tool = tool switch
            {
                CanvasToolKind.DrawView => CanvasTool.DrawView,
                CanvasToolKind.DrawMaskRect => CanvasTool.DrawMaskRect,
                CanvasToolKind.DrawMaskPolygon => CanvasTool.DrawMaskPolygon,
                _ => CanvasTool.Select
            };
            _vm.StatusText = tool switch
            {
                CanvasToolKind.DrawView => "繪製視圖：在畫布拖曳矩形。",
                CanvasToolKind.DrawMaskRect => "繪製矩形遮罩：在畫布拖曳。",
                CanvasToolKind.DrawMaskPolygon => "繪製多邊形遮罩：逐點點擊，雙擊結束。",
                _ => "選取模式：可拖曳、縮放、旋轉視圖。"
            };
        };
        _vm.RequestClose += applied =>
        {
            DialogResult = applied;
            Close();
        };
        _vm.RequestConfirm += (title, message) =>
        {
            var dlg = new ConfirmDialog(title, message) { Owner = this };
            return dlg.ShowDialog() == true;
        };
        _vm.RequestNotice += (title, message) =>
        {
            new NoticeDialog(title, message, isError: false) { Owner = this }.ShowDialog();
        };
        Canvas.DocumentEdited += () => _vm.NotifyCanvasEdited();
        Canvas.StatusHint += hint => _vm.StatusText = hint;
        Canvas.ViewContextRequested += OnViewContext;
        Loaded += (_, _) => RefreshCanvas();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    public bool Applied => DialogResult == true;

    private void RefreshCanvas()
    {
        Canvas.Bind(_vm.Editor, _vm.CurrentBitmap, _vm.PreviewTiles);
    }

    private void OnViewContext(ViewItem? view)
    {
        var menu = new ContextMenu();
        menu.Items.Add(CreateItem("刪除選取視圖", () => _vm.DeleteSelectedCommand.Execute(null)));
        menu.Items.Add(CreateItem("獨立成新群組", () => _vm.IndependentGroupCommand.Execute(null)));
        foreach (var tag in _vm.ViewTags)
        {
            var id = tag.Id;
            menu.Items.Add(CreateItem((tag.Assigned ? "移除" : "指派") + "視圖 Tag：" + tag.Name, () => _vm.ToggleViewTag(id)));
        }

        menu.IsOpen = true;
    }

    private static MenuItem CreateItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private void OnMaskDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox list || list.SelectedItem is not string text)
            return;
        var idPrefix = text.Split('｜')[0].Trim();
        var mask = _vm.Editor.RequireCurrentImage().Masks.FirstOrDefault(m => m.Id.StartsWith(idPrefix, StringComparison.OrdinalIgnoreCase));
        if (mask is not null)
            _vm.DeleteMask(mask.Id);
    }

    private void OnViewTagDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox { SelectedItem: ViewTagChoiceItem tag })
            _vm.ToggleViewTag(tag.Id);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Z)
        {
            _vm.UndoCommand.Execute(null);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Y)
        {
            _vm.RedoCommand.Execute(null);
            e.Handled = true;
        }
    }
}

