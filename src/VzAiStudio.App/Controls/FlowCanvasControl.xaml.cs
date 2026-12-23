using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using VzAiStudio.Core.Flow;

namespace VzAiStudio.App.Controls;

/// <summary>
/// 第 4 階段算法畫布：由左到右顯示流程節點與連線，支援選取、拖曳、連接埠連線與右鍵選單。
/// 業務規則全部交給 Core 的 FlowEditorState，此控制項只負責呈現與互動。
/// </summary>
public partial class FlowCanvasControl : UserControl
{
    private FlowEditorState? _editor;
    private double _zoom = 1.0;
    private string? _dragNodeId;
    private Point _dragStart;
    private double _dragOriginX;
    private double _dragOriginY;
    private bool _dragging;
    private string? _connectFromId;
    private Line? _previewLine;
    private bool _connectMode;

    public FlowCanvasControl()
    {
        InitializeComponent();
        Focusable = true;
        PreviewKeyDown += OnPreviewKeyDown;
    }

    public event Action<string>? NodeSelected;
    public event Action? RequestAddNode;
    public event Action<string>? RequestAddChild;
    public event Action<string>? RequestAddIntegration;
    public event Action<string>? RequestRename;
    public event Action<string>? RequestNotes;
    public event Action<string>? RequestToggleEnabled;
    public event Action<string>? RequestManageLinks;
    public event Action<string>? RequestDelete;
    public event Action<string>? RequestOpenShell;
    public event Action<string>? RequestOpenTraining;
    public event Action<string, string>? RequestConnect;
    public event Action? RequestUndo;
    public event Action? RequestRedo;
    public event Action? RequestAutoLayout;
    public event Action? DocumentEdited;
    public event Action<string>? StatusHint;

    public bool IsCanvasFocused => IsKeyboardFocusWithin;

    public void Bind(FlowEditorState editor, string hint)
    {
        _editor = editor;
        HintText.Text = hint;
        Rebuild();
    }

    public void Rebuild()
    {
        FlowCanvas.Children.Clear();
        _previewLine = null;
        if (_editor is null)
            return;

        foreach (var edge in _editor.Document.Edges)
            DrawEdge(edge);

        foreach (var node in _editor.Document.Nodes)
            DrawNode(node);

        ApplyZoom();
        UpdateCanvasSize();
    }

    public void FitToContent()
    {
        if (_editor is null || _editor.Document.Nodes.Count == 0)
            return;

        double maxX = _editor.Document.Nodes.Max(n => n.X + FlowLayoutMetrics.NodeWidth);
        double maxY = _editor.Document.Nodes.Max(n => n.Y + FlowLayoutMetrics.NodeHeight);
        double viewW = Math.Max(120, CanvasScroll.ViewportWidth);
        double viewH = Math.Max(80, CanvasScroll.ViewportHeight);
        double scale = Math.Min(viewW / (maxX + 48), viewH / (maxY + 48));
        _zoom = Math.Clamp(scale, 0.45, 1.4);
        ApplyZoom();
        CanvasScroll.ScrollToHorizontalOffset(0);
        CanvasScroll.ScrollToVerticalOffset(0);
    }

    private void DrawEdge(FlowEdgeRecord edge)
    {
        if (_editor is null)
            return;
        var from = FlowGraph.FindNode(_editor.Document, edge.FromNodeId);
        var to = FlowGraph.FindNode(_editor.Document, edge.ToNodeId);
        if (from is null || to is null)
            return;

        var line = new Line
        {
            X1 = from.X + FlowLayoutMetrics.NodeWidth,
            Y1 = from.Y + FlowLayoutMetrics.NodeHeight / 2,
            X2 = to.X,
            Y2 = to.Y + FlowLayoutMetrics.NodeHeight / 2,
            Stroke = (Brush)FindResource("FlowEdgeBrush"),
            StrokeThickness = 1.8,
            IsHitTestVisible = false
        };
        FlowCanvas.Children.Add(line);
    }

    private void DrawNode(FlowNodeRecord node)
    {
        ToolRegistry.TryGet(node.TypeId, out var descriptor);
        var selected = _editor is not null &&
                       string.Equals(_editor.SelectedNodeId, node.Id, StringComparison.OrdinalIgnoreCase);

        var card = new Border
        {
            Style = (Style)FindResource("FlowNodeCardStyle"),
            BorderBrush = selected
                ? (Brush)FindResource("FlowNodeSelectedBrush")
                : (Brush)FindResource("BorderStrongBrush"),
            BorderThickness = selected ? new Thickness(1.8) : new Thickness(1),
            Opacity = node.Enabled ? 1.0 : 0.55,
            Tag = node.Id,
            Cursor = Cursors.Hand,
            ToolTip = BuildTooltip(node, descriptor)
        };

        var root = new DockPanel();
        var stripe = new Border
        {
            Width = 5,
            Background = CategoryBrush(descriptor?.Category ?? ToolCategory.Structure),
            CornerRadius = new CornerRadius(5, 0, 0, 5)
        };
        DockPanel.SetDock(stripe, Dock.Left);
        root.Children.Add(stripe);

        var body = new Grid { Margin = new Thickness(8, 6, 8, 6) };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var title = new TextBlock
        {
            Text = node.DisplayName,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12.5,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var typeLine = new TextBlock
        {
            Text = descriptor is null ? node.TypeId : $"{descriptor.DisplayName} · {descriptor.VersionSourceDisplayName}",
            FontSize = 10.5,
            Foreground = (Brush)FindResource("TextSecondaryBrush"),
            Margin = new Thickness(0, 2, 0, 0)
        };
        var status = new TextBlock
        {
            Text = node.Enabled
                ? (descriptor?.ShellStatusText ?? "外殼就緒")
                : "已停用（Bypass）",
            FontSize = 10,
            Foreground = (Brush)FindResource("TextMutedBrush"),
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetRow(typeLine, 1);
        Grid.SetRow(status, 2);
        body.Children.Add(title);
        body.Children.Add(typeLine);
        body.Children.Add(status);
        root.Children.Add(body);
        card.Child = root;

        Canvas.SetLeft(card, node.X);
        Canvas.SetTop(card, node.Y);
        FlowCanvas.Children.Add(card);

        if (descriptor is not null && descriptor.InputArity != FlowPortArity.None)
        {
            var inputPort = CreatePort(node.Id, isOutput: false);
            Canvas.SetLeft(inputPort, node.X - 5);
            Canvas.SetTop(inputPort, node.Y + FlowLayoutMetrics.NodeHeight / 2 - 5);
            FlowCanvas.Children.Add(inputPort);
        }

        if (descriptor is not null && descriptor.OutputArity != FlowPortArity.None)
        {
            var outputPort = CreatePort(node.Id, isOutput: true);
            Canvas.SetLeft(outputPort, node.X + FlowLayoutMetrics.NodeWidth - 5);
            Canvas.SetTop(outputPort, node.Y + FlowLayoutMetrics.NodeHeight / 2 - 5);
            FlowCanvas.Children.Add(outputPort);
        }
    }

    private Ellipse CreatePort(string nodeId, bool isOutput)
    {
        var port = new Ellipse
        {
            Style = (Style)FindResource("FlowPortStyle"),
            Tag = (nodeId, isOutput),
            ToolTip = isOutput ? "輸出埠：拖曳到另一節點的輸入埠" : "輸入埠"
        };
        port.MouseLeftButtonDown += OnPortMouseDown;
        return port;
    }

    private void OnPortMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Ellipse port || port.Tag is not ValueTuple<string, bool> tag)
            return;
        if (!tag.Item2)
            return;

        _connectFromId = tag.Item1;
        _previewLine = new Line
        {
            Stroke = (Brush)FindResource("AccentBlueBrush"),
            StrokeThickness = 1.6,
            StrokeDashArray = new DoubleCollection { 3, 2 },
            IsHitTestVisible = false
        };
        var node = FlowGraph.FindNode(_editor!.Document, tag.Item1);
        if (node is not null)
        {
            _previewLine.X1 = node.X + FlowLayoutMetrics.NodeWidth;
            _previewLine.Y1 = node.Y + FlowLayoutMetrics.NodeHeight / 2;
            _previewLine.X2 = _previewLine.X1;
            _previewLine.Y2 = _previewLine.Y1;
        }

        FlowCanvas.Children.Add(_previewLine);
        FlowCanvas.CaptureMouse();
        e.Handled = true;
        Focus();
    }

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        if (_editor is null)
            return;

        var pos = e.GetPosition(FlowCanvas);
        var node = HitNode(pos);
        if (node is null)
        {
            _editor.SelectedNodeId = null;
            NodeSelected?.Invoke("");
            Rebuild();
            return;
        }

        if (_connectMode)
        {
            if (_connectFromId is null)
            {
                _connectFromId = node.Id;
                StatusHint?.Invoke($"連接模式：已選起點「{node.DisplayName}」，請再點目標節點。");
            }
            else
            {
                var fromId = _connectFromId;
                _connectFromId = null;
                RequestConnect?.Invoke(fromId, node.Id);
            }

            e.Handled = true;
            return;
        }

        _editor.SelectedNodeId = node.Id;
        NodeSelected?.Invoke(node.Id);
        if (e.ClickCount >= 2)
        {
            RequestOpenShell?.Invoke(node.Id);
            e.Handled = true;
            return;
        }

        _dragNodeId = node.Id;
        _dragStart = pos;
        _dragOriginX = node.X;
        _dragOriginY = node.Y;
        _dragging = false;
        FlowCanvas.CaptureMouse();
        Rebuild();
        e.Handled = true;
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(FlowCanvas);
        if (_previewLine is not null)
        {
            _previewLine.X2 = pos.X;
            _previewLine.Y2 = pos.Y;
            return;
        }

        if (_dragNodeId is null || _editor is null || e.LeftButton != MouseButtonState.Pressed)
            return;

        var dx = pos.X - _dragStart.X;
        var dy = pos.Y - _dragStart.Y;
        if (!_dragging && Math.Abs(dx) < 3 && Math.Abs(dy) < 3)
            return;

        _dragging = true;
        _editor.MoveNode(_dragNodeId, Math.Max(8, _dragOriginX + dx), Math.Max(8, _dragOriginY + dy), recordHistory: false);
        Rebuild();
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(FlowCanvas);
        if (_connectFromId is not null)
        {
            var target = HitNode(pos) ?? HitInputPort(pos);
            var fromId = _connectFromId;
            _connectFromId = null;
            if (_previewLine is not null)
            {
                FlowCanvas.Children.Remove(_previewLine);
                _previewLine = null;
            }

            FlowCanvas.ReleaseMouseCapture();
            if (target is not null)
                RequestConnect?.Invoke(fromId, target.Id);
            else
                Rebuild();
            return;
        }

        if (_dragNodeId is not null && _editor is not null)
        {
            if (_dragging)
            {
                var node = FlowGraph.FindNode(_editor.Document, _dragNodeId);
                if (node is not null)
                {
                    // 拖曳過程不寫歷史，結束時再記錄一次，避免 Undo 被座標碎片塞滿。
                    var x = node.X;
                    var y = node.Y;
                    node.X = _dragOriginX;
                    node.Y = _dragOriginY;
                    _editor.MoveNode(_dragNodeId, x, y, recordHistory: true);
                    DocumentEdited?.Invoke();
                }
            }

            _dragNodeId = null;
            _dragging = false;
            FlowCanvas.ReleaseMouseCapture();
            Rebuild();
        }
    }

    private void OnCanvasRightClick(object sender, MouseButtonEventArgs e)
    {
        if (_editor is null)
            return;
        var node = HitNode(e.GetPosition(FlowCanvas));
        if (node is null)
            return;

        _editor.SelectedNodeId = node.Id;
        NodeSelected?.Invoke(node.Id);
        Rebuild();

        var menu = new ContextMenu();
        menu.Items.Add(CreateMenu("從此節點後新增子節點", () => RequestAddChild?.Invoke(node.Id)));
        menu.Items.Add(CreateMenu("新增綜合判定", () => RequestAddIntegration?.Invoke(node.Id)));
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateMenu("重新命名", () => RequestRename?.Invoke(node.Id)));
        menu.Items.Add(CreateMenu("備註", () => RequestNotes?.Invoke(node.Id)));
        menu.Items.Add(CreateMenu(node.Enabled ? "停用（Bypass）" : "啟用", () => RequestToggleEnabled?.Invoke(node.Id)));
        menu.Items.Add(CreateMenu("管理上游連線／斷線", () => RequestManageLinks?.Invoke(node.Id)));
        menu.Items.Add(CreateMenu("刪除節點", () => RequestDelete?.Invoke(node.Id)));
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateMenu(
            string.Equals(node.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase)
                ? "開啟視圖轉換器"
                : string.Equals(node.TypeId, "segment", StringComparison.OrdinalIgnoreCase)
                    ? "開啟分割標注工作區"
                    : string.Equals(node.TypeId, "detection", StringComparison.OrdinalIgnoreCase)
                        ? "開啟檢測標注工作區"
                    : string.Equals(node.TypeId, "vlm-detection", StringComparison.OrdinalIgnoreCase)
                        ? "開啟 VLM 檢測工作區"
                        : string.Equals(node.TypeId, "classify", StringComparison.OrdinalIgnoreCase)
                            ? "開啟分類標注與樣本分佈"
                            : string.Equals(node.TypeId, ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase)
                                ? "開啟綜合判定工作區"
                            : "打開節點面板",
            () => RequestOpenShell?.Invoke(node.Id)));
        if (string.Equals(node.TypeId, "segment", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(node.TypeId, "detection", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(node.TypeId, "classify", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(node.TypeId, "vlm-detection", StringComparison.OrdinalIgnoreCase))
            menu.Items.Add(CreateMenu("開啟訓練／測試／評估", () => RequestOpenTraining?.Invoke(node.Id)));
        menu.IsOpen = true;
        e.Handled = true;
    }

    private static MenuItem CreateMenu(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private FlowNodeRecord? HitNode(Point pos)
    {
        if (_editor is null)
            return null;
        return _editor.Document.Nodes.LastOrDefault(n =>
            pos.X >= n.X && pos.X <= n.X + FlowLayoutMetrics.NodeWidth &&
            pos.Y >= n.Y && pos.Y <= n.Y + FlowLayoutMetrics.NodeHeight);
    }

    private FlowNodeRecord? HitInputPort(Point pos)
    {
        if (_editor is null)
            return null;
        return _editor.Document.Nodes.FirstOrDefault(n =>
        {
            var cx = n.X;
            var cy = n.Y + FlowLayoutMetrics.NodeHeight / 2;
            return Math.Abs(pos.X - cx) <= 12 && Math.Abs(pos.Y - cy) <= 12;
        });
    }

    private void OnCanvasMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control)
            return;
        _zoom = Math.Clamp(_zoom + (e.Delta > 0 ? 0.08 : -0.08), 0.4, 1.8);
        ApplyZoom();
        e.Handled = true;
    }

    private void ApplyZoom()
    {
        FlowCanvas.LayoutTransform = new ScaleTransform(_zoom, _zoom);
    }

    private void UpdateCanvasSize()
    {
        if (_editor is null || _editor.Document.Nodes.Count == 0)
            return;
        FlowCanvas.Width = Math.Max(1200, _editor.Document.Nodes.Max(n => n.X + FlowLayoutMetrics.NodeWidth) + 80);
        FlowCanvas.Height = Math.Max(240, _editor.Document.Nodes.Max(n => n.Y + FlowLayoutMetrics.NodeHeight) + 80);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control)
            return;
        if (e.Key == Key.Z)
        {
            RequestUndo?.Invoke();
            e.Handled = true;
        }
        else if (e.Key == Key.Y)
        {
            RequestRedo?.Invoke();
            e.Handled = true;
        }
    }

    private void OnAddNodeClick(object sender, RoutedEventArgs e) => RequestAddNode?.Invoke();
    private void OnAutoLayoutClick(object sender, RoutedEventArgs e) => RequestAutoLayout?.Invoke();
    private void OnFitClick(object sender, RoutedEventArgs e) => FitToContent();
    private void OnUndoClick(object sender, RoutedEventArgs e) => RequestUndo?.Invoke();
    private void OnRedoClick(object sender, RoutedEventArgs e) => RequestRedo?.Invoke();
    private void OnOpenShellClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_editor?.SelectedNodeId))
            RequestOpenShell?.Invoke(_editor.SelectedNodeId);
        else
            StatusHint?.Invoke("請先選取視圖轉換器或分割節點。");
    }

    private void OnConnectModeChanged(object sender, RoutedEventArgs e)
    {
        _connectMode = ConnectModeToggle.IsChecked == true;
        StatusHint?.Invoke(_connectMode
            ? "連接模式：先點輸出埠，再點目標節點輸入埠。不合法連線會顯示原因。"
            : "已離開連接模式。");
    }

    private Brush CategoryBrush(ToolCategory category) => category switch
    {
        ToolCategory.Core31 => (Brush)FindResource("FlowCatCoreBrush"),
        ToolCategory.ElLightweight => (Brush)FindResource("FlowCatElBrush"),
        ToolCategory.TraditionalPreprocess => (Brush)FindResource("FlowCatTraditionalBrush"),
        ToolCategory.LargeModelCustom => (Brush)FindResource("FlowCatLargeModelBrush"),
        ToolCategory.AttachedCapability => (Brush)FindResource("FlowCatAttachedBrush"),
        _ => (Brush)FindResource("FlowCatStructureBrush")
    };

    private static string BuildTooltip(FlowNodeRecord node, ToolDescriptor? descriptor)
    {
        if (descriptor is null)
            return node.DisplayName;
        return $"{node.DisplayName}\n類型：{descriptor.DisplayName}\n版本：{descriptor.VersionSourceDisplayName}\n{descriptor.Description}\n{descriptor.ShellStatusText}";
    }
}
