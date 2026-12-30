using System.Windows.Automation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Flow;

namespace VzAiStudio.App.Controls;

/// <summary>
/// 第 4 階段算法畫布：由左到右顯示流程節點與連線，支援選取、拖曳、連接埠連線與右鍵選單。
/// 成對的「視圖轉換器 ＋ AI 模組」會合併顯示為同一個可整組拖曳、左右兩半可分別點擊的物件。
/// 業務規則全部交給 Core 的 FlowEditorState，此控制項只負責呈現與互動。
/// </summary>
public partial class FlowCanvasControl : UserControl
{
    private static readonly SolidColorBrush PairOuterSelectedBrush = CreateFrozenBrush(Color.FromArgb(185, 59, 158, 255));
    private static readonly SolidColorBrush PairHalfSelectedBgBrush = CreateFrozenBrush(Color.FromArgb(46, 59, 158, 255));

    private FlowEditorState? _editor;
    private double _zoom = 1.0;
    private string? _dragNodeId;
    private string? _dragPairModuleId;
    private Point _dragStart;
    private double _dragOriginX;
    private double _dragOriginY;
    private double _dragPairModuleOriginX;
    private double _dragPairModuleOriginY;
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
    public event Action<string, FlowNodeRole?>? RequestSetRole;
    /// <summary>分割節點右鍵設定判定方式。參數為節點識別碼與模式（null 表示沿用推理參數）。</summary>
    public event Action<string, VzAiStudio.Core.Training.SegmentationLabelDecisionMode?>? RequestSetLabelDecisionMode;
    /// <summary>由主視窗填入「此節點使用的影像」選單。</summary>
    public event Action<string, MenuItem>? FillImageScopeMenu;
    /// <summary>使用者以左鍵點選節點（不含右鍵選單）。</summary>
    public event Action<string>? NodeLeftClicked;
    public event Action? RequestAddNode;
    public event Action<string>? RequestAddChild;
    public event Action<string>? RequestAddIntegration;
    public event Action<string>? RequestRename;
    public event Action<string>? RequestNotes;
    public event Action<string>? RequestToggleEnabled;
    public event Action<string>? RequestManageLinks;
    public event Action<string>? RequestDelete;
    public event Action<string>? RequestDeletePair;
    public event Action<string>? RequestOpenShell;
    public event Action<string>? RequestOpenTraining;
    public event Action<string>? RequestStartTrain;
    public event Action<string>? RequestStartInfer;
    public event Action<string>? RequestStopJob;
    public event Action<string>? RequestNodeProperties;
    public event Action<string>? RequestManageTrainingSet;
    public event Action<string>? RequestExportExternalLabeling;
    public event Action<string>? RequestImportExternalLabeling;
    public event Action<string, string>? RequestConnect;
    public event Action? RequestUndo;
    public event Action? RequestRedo;
    public event Action? RequestAutoLayout;
    public event Action? RequestOpenTemplates;
    public event Action<string>? RequestAddNodeOfType;
    public event Action? RequestAddFromTemplate;
    public event Action? RequestOpenToolCatalog;
    public event Action? RequestOpenPreferences;
    public event Action? RequestOpenProjectInfo;
    public event Action? RequestOpenHardwareSettings;
    public event Action? RequestToggleFactoryMode;
    public event Action? DocumentEdited;
    public event Action<string>? StatusHint;

    /// <summary>流程模板功能是否已接上。未接上時空白處右鍵不顯示「從模板新增」。</summary>
    public bool FlowTemplateFeatureAvailable { get; set; }

    /// <summary>專案設定相關項目是否可用（已開啟專案）。</summary>
    public bool ProjectSettingsAvailable { get; set; }

    private string? _copiedNodeTypeId;

    /// <summary>向主視窗查詢節點框上的訓練／推論圖示狀態。沒有設定時不畫圖示。</summary>
    public Func<FlowNodeRecord, FlowNodeJobVisual?>? QueryJobVisual { get; set; }

    public bool IsCanvasFocused => IsKeyboardFocusWithin;

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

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
        {
            if (FlowPairing.IsInternalPairEdge(_editor.Document, edge))
                continue;
            DrawEdge(edge);
        }

        foreach (var pair in FlowPairing.GetPairs(_editor.Document))
            DrawPairedNode(pair);

        foreach (var node in FlowPairing.GetStandaloneNodes(_editor.Document))
            DrawNode(node);

        ApplyZoom();
        UpdateCanvasSize();
    }

    public void FitToContent()
    {
        if (_editor is null || _editor.Document.Nodes.Count == 0)
            return;

        double maxX = _editor.Document.Nodes.Max(n =>
        {
            var r = FlowPairing.GetVisualBounds(_editor.Document, n);
            return r.X + r.Width;
        });
        double maxY = _editor.Document.Nodes.Max(n =>
        {
            var r = FlowPairing.GetVisualBounds(_editor.Document, n);
            return r.Y + r.Height;
        });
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

        var fromRect = FlowPairing.GetVisualBounds(_editor.Document, from);
        var toRect = FlowPairing.GetVisualBounds(_editor.Document, to);

        var line = new Line
        {
            X1 = fromRect.X + fromRect.Width,
            Y1 = fromRect.Y + fromRect.Height / 2,
            X2 = toRect.X,
            Y2 = toRect.Y + toRect.Height / 2,
            Stroke = (Brush)FindResource("FlowEdgeBrush"),
            StrokeThickness = 1.8,
            IsHitTestVisible = false
        };
        FlowCanvas.Children.Add(line);
    }

    private void DrawPairedNode(FlowNodePair pair)
    {
        if (_editor is null)
            return;

        var vc = pair.ViewConverter;
        var mod = pair.Module;
        bool vcSelected = string.Equals(_editor.SelectedNodeId, vc.Id, StringComparison.OrdinalIgnoreCase);
        bool modSelected = string.Equals(_editor.SelectedNodeId, mod.Id, StringComparison.OrdinalIgnoreCase);
        bool anySelected = vcSelected || modSelected;

        var outer = new Border
        {
            Width = pair.Width,
            Height = pair.Height,
            Background = (Brush)FindResource("BgElevatedBrush"),
            BorderBrush = anySelected ? PairOuterSelectedBrush : (Brush)FindResource("BorderStrongBrush"),
            BorderThickness = anySelected ? new Thickness(1.5) : new Thickness(1),
            CornerRadius = new CornerRadius(6),
            SnapsToDevicePixels = true,
            Cursor = Cursors.Hand,
            Tag = pair
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftHalf = BuildPairedHalfCell(vc, isLeft: true, selected: vcSelected);
        Grid.SetColumn(leftHalf, 0);
        grid.Children.Add(leftHalf);

        var divider = new Border
        {
            Background = (Brush)FindResource("BorderStrongBrush"),
            IsHitTestVisible = false
        };
        Grid.SetColumn(divider, 1);
        grid.Children.Add(divider);

        var rightHalf = BuildPairedHalfCell(mod, isLeft: false, selected: modSelected);
        Grid.SetColumn(rightHalf, 2);
        grid.Children.Add(rightHalf);

        outer.Child = grid;
        Canvas.SetLeft(outer, pair.X);
        Canvas.SetTop(outer, pair.Y);
        FlowCanvas.Children.Add(outer);

        ToolRegistry.TryGet(vc.TypeId, out var vcDesc);
        if (vcDesc is not null && vcDesc.InputArity != FlowPortArity.None)
        {
            var inputPort = CreatePort(vc.Id, isOutput: false);
            Canvas.SetLeft(inputPort, pair.X - 5);
            Canvas.SetTop(inputPort, pair.Y + pair.Height / 2 - 5);
            FlowCanvas.Children.Add(inputPort);
        }

        ToolRegistry.TryGet(mod.TypeId, out var modDesc);
        if (modDesc is not null && modDesc.OutputArity != FlowPortArity.None)
        {
            var outputPort = CreatePort(mod.Id, isOutput: true);
            Canvas.SetLeft(outputPort, pair.X + pair.Width - 5);
            Canvas.SetTop(outputPort, pair.Y + pair.Height / 2 - 5);
            FlowCanvas.Children.Add(outputPort);
        }
    }

    private Border BuildPairedHalfCell(FlowNodeRecord node, bool isLeft, bool selected)
    {
        ToolRegistry.TryGet(node.TypeId, out var descriptor);

        var half = new Border
        {
            Background = selected ? PairHalfSelectedBgBrush : Brushes.Transparent,
            BorderBrush = selected ? (Brush)FindResource("FlowNodeSelectedBrush") : Brushes.Transparent,
            BorderThickness = selected ? new Thickness(1.6) : new Thickness(0),
            CornerRadius = isLeft ? new CornerRadius(5, 0, 0, 5) : new CornerRadius(0, 5, 5, 0),
            Opacity = node.Enabled ? 1.0 : 0.55,
            Tag = node.Id,
            ToolTip = BuildTooltip(node, descriptor) + (isLeft
                ? "\n（成對物件左半：單擊切到視圖轉換器，拖曳整組同步移動）"
                : "\n（成對物件右半：單擊切到配對模組工作區，拖曳整組同步移動）")
        };

        var root = new DockPanel();
        var stripe = new Border
        {
            Width = 5,
            Background = CategoryBrush(descriptor?.Category ?? ToolCategory.Structure),
            CornerRadius = isLeft ? new CornerRadius(4, 0, 0, 4) : new CornerRadius(0)
        };
        DockPanel.SetDock(stripe, Dock.Left);
        root.Children.Add(stripe);

        root.Children.Add(BuildNodeBody(node, descriptor));
        AutomationProperties.SetAutomationId(half, "FlowNode_" + node.Id);
        AutomationProperties.SetName(half, node.DisplayName);
        half.Child = root;
        return half;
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
        AutomationProperties.SetAutomationId(card, "FlowNode_" + node.Id);
        AutomationProperties.SetName(card, node.DisplayName);

        var root = new DockPanel();
        var stripe = new Border
        {
            Width = 5,
            Background = CategoryBrush(descriptor?.Category ?? ToolCategory.Structure),
            CornerRadius = new CornerRadius(5, 0, 0, 5)
        };
        DockPanel.SetDock(stripe, Dock.Left);
        root.Children.Add(stripe);

        root.Children.Add(BuildNodeBody(node, descriptor));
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

    private Grid BuildNodeBody(FlowNodeRecord node, ToolDescriptor? descriptor)
    {
        var body = new Grid { Margin = new Thickness(8, 6, 8, 6) };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var visual = QueryJobVisual?.Invoke(node);
        var titleRow = new DockPanel { LastChildFill = true };
        if (visual?.ShowIcons == true)
        {
            var icons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
                Background = Brushes.Transparent,
                Tag = "FlowJobIcons"
            };
            // 停用的按鈕不會收到滑鼠事件；圖示區自己吃掉點擊，避免變成選取節點或切換工作區。
            icons.PreviewMouseLeftButtonDown += (_, e) => e.Handled = true;
            icons.PreviewMouseLeftButtonUp += (_, e) => e.Handled = true;
            DockPanel.SetDock(icons, Dock.Right);
            icons.Children.Add(BuildJobIcon(
                visual.TrainIsStop ? "IconFlowStop" : "IconFlowBrain",
                visual.TrainEnabled,
                visual.TrainToolTip,
                visual.TrainIsStop
                    ? () => RequestStopJob?.Invoke(node.Id)
                    : () => RequestStartTrain?.Invoke(node.Id)));
            icons.Children.Add(BuildJobIcon(
                visual.InferIsStop ? "IconFlowStop" : "IconFlowPlay",
                visual.InferEnabled,
                visual.InferToolTip,
                visual.InferIsStop
                    ? () => RequestStopJob?.Invoke(node.Id)
                    : () => RequestStartInfer?.Invoke(node.Id)));
            titleRow.Children.Add(icons);
        }

        titleRow.Children.Add(new TextBlock
        {
            Text = node.DisplayName,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12.5,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        var typeLine = new TextBlock
        {
            Text = descriptor is null ? node.TypeId
                : node.Role == FlowNodeRole.LocateTarget ? $"{descriptor.DisplayName} · 定位目標"
                : $"{descriptor.DisplayName} · {descriptor.VersionSourceDisplayName}",
            FontSize = 10.5,
            Foreground = (Brush)FindResource("TextSecondaryBrush"),
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        FrameworkElement status;
        if (visual is { IsTraining: true } or { IsInferring: true })
        {
            var progress = new StackPanel { Margin = new Thickness(0, 2, 0, 0) };
            progress.Children.Add(new ProgressBar
            {
                Height = 3,
                Minimum = 0,
                Maximum = 100,
                Value = visual.ProgressPercent,
                Foreground = (Brush)FindResource("AccentBlueBrush"),
                Background = (Brush)FindResource("BgDeepBrush")
            });
            progress.Children.Add(new TextBlock
            {
                Text = $"{visual.ProgressPercent:0}%  {visual.RemainingText}",
                FontSize = 10,
                Foreground = (Brush)FindResource("TextSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            status = progress;
        }
        else
        {
            string idleText;
            if (!node.Enabled)
                idleText = "已停用（Bypass）";
            else if (visual?.ShowIcons == true)
                idleText = $"訓 {visual.TrainEstimateText} · 推 {visual.InferEstimateText}";
            else
                idleText = descriptor?.ShellStatusText ?? "外殼就緒";
            status = new TextBlock
            {
                Text = idleText,
                FontSize = 10,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                Margin = new Thickness(0, 3, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = visual?.ShowIcons == true
                    ? $"訓練預估：{visual.TrainEstimateText}；推論預估：{visual.InferEstimateText}"
                    : null
            };
        }
        Grid.SetRow(typeLine, 1);
        Grid.SetRow(status, 2);
        body.Children.Add(titleRow);
        body.Children.Add(typeLine);
        body.Children.Add(status);
        return body;
    }

    /// <summary>節點框上的小圖示。點擊只執行訓練或推論，不冒泡成選取節點。</summary>
    private Button BuildJobIcon(string geometryKey, bool enabled, string toolTip, Action action)
    {
        var path = new Path
        {
            Data = (Geometry)FindResource(geometryKey),
            Stretch = Stretch.Uniform,
            Width = 13,
            Height = 13,
            Stroke = (Brush)FindResource(enabled ? "TextPrimaryBrush" : "TextMutedBrush"),
            StrokeThickness = 1.3,
            Fill = geometryKey is "IconFlowPlay" or "IconFlowStop"
                ? (Brush)FindResource(enabled ? "TextPrimaryBrush" : "TextMutedBrush")
                : Brushes.Transparent,
            IsHitTestVisible = false
        };
        var button = new Button
        {
            Content = path,
            Width = 20,
            Height = 20,
            Margin = new Thickness(1, 0, 0, 0),
            Padding = new Thickness(1),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = enabled ? Cursors.Hand : Cursors.Arrow,
            IsEnabled = enabled,
            ToolTip = toolTip,
            Focusable = false
        };
        ToolTipService.SetShowOnDisabled(button, true);
        ToolTipService.SetInitialShowDelay(button, 150);
        // 先吃掉按下，避免畫布把它當成「點節點切換工作區」或開始拖曳；放開時才執行一次。
        button.PreviewMouseLeftButtonDown += (_, e) => e.Handled = true;
        button.PreviewMouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (enabled)
                action();
        };
        return button;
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
        if (!tag.Item2 || _editor is null)
            return;

        _connectFromId = tag.Item1;
        _previewLine = new Line
        {
            Stroke = (Brush)FindResource("AccentBlueBrush"),
            StrokeThickness = 1.6,
            StrokeDashArray = new DoubleCollection { 3, 2 },
            IsHitTestVisible = false
        };
        var node = FlowGraph.FindNode(_editor.Document, tag.Item1);
        if (node is not null)
        {
            var rect = FlowPairing.GetVisualBounds(_editor.Document, node);
            _previewLine.X1 = rect.X + rect.Width;
            _previewLine.Y1 = rect.Y + rect.Height / 2;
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

        if (e.OriginalSource is DependencyObject source &&
            (FindAncestor<Button>(source) is not null || IsInsideJobIcons(source)))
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
        NodeLeftClicked?.Invoke(node.Id);
        if (e.ClickCount >= 2)
        {
            RequestOpenShell?.Invoke(node.Id);
            e.Handled = true;
            return;
        }

        var pair = FlowPairing.FindPairForNode(_editor.Document, node.Id);
        if (pair is not null)
        {
            _dragNodeId = pair.ViewConverter.Id;
            _dragOriginX = pair.ViewConverter.X;
            _dragOriginY = pair.ViewConverter.Y;
            _dragPairModuleId = pair.Module.Id;
            _dragPairModuleOriginX = pair.Module.X;
            _dragPairModuleOriginY = pair.Module.Y;
        }
        else
        {
            _dragNodeId = node.Id;
            _dragOriginX = node.X;
            _dragOriginY = node.Y;
            _dragPairModuleId = null;
        }

        _dragStart = pos;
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
        // 不再把座標硬夾在 8 以上：輸入節點常位於 x=8，舊寫法會讓它完全無法往左（往上也只能移動 16）。
        // 允許負座標，節點可移入畫布置中時左側的空白區；座標只存在 flow.vzflow.json，載入、連線、Undo/Redo 皆支援負值。
        double nextX = _dragOriginX + dx;
        double nextY = _dragOriginY + dy;
        if (_dragPairModuleId is not null)
        {
            _editor.MoveNodes(
                new[]
                {
                    (_dragNodeId, nextX, nextY),
                    (_dragPairModuleId, nextX + FlowLayoutMetrics.NodeWidth, nextY)
                },
                recordHistory: false);
        }
        else
        {
            _editor.MoveNode(_dragNodeId, nextX, nextY, recordHistory: false);
        }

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
                if (_dragPairModuleId is not null)
                {
                    var vc = FlowGraph.FindNode(_editor.Document, _dragNodeId);
                    var mod = FlowGraph.FindNode(_editor.Document, _dragPairModuleId);
                    if (vc is not null && mod is not null)
                    {
                        // 拖曳過程不寫歷史，結束時先還原起點再用 MoveNodes 寫入單筆 Undo 快照。
                        var vx = vc.X;
                        var vy = vc.Y;
                        vc.X = _dragOriginX;
                        vc.Y = _dragOriginY;
                        mod.X = _dragPairModuleOriginX;
                        mod.Y = _dragPairModuleOriginY;
                        _editor.MoveNodes(
                            new[]
                            {
                                (_dragNodeId, vx, vy),
                                (_dragPairModuleId, vx + FlowLayoutMetrics.NodeWidth, vy)
                            },
                            recordHistory: true);
                        DocumentEdited?.Invoke();
                    }
                }
                else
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
            }

            _dragNodeId = null;
            _dragPairModuleId = null;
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
        {
            ShowEmptyAreaContextMenu();
            e.Handled = true;
            return;
        }

        _editor.SelectedNodeId = node.Id;
        NodeSelected?.Invoke(node.Id);
        Rebuild();

        var pair = FlowPairing.FindPairForNode(_editor.Document, node.Id);
        var menu = new ContextMenu();
        menu.Items.Add(CreateMenu("節點內容／屬性", () => RequestNodeProperties?.Invoke(node.Id)));
        if (VzAiStudio.Core.Diagnostics.StudioContextSummaryService.IsTrainableNode(node.TypeId))
            menu.Items.Add(CreateMenu("管理訓練集", () => RequestManageTrainingSet?.Invoke(node.Id)));
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateMenu("從此節點後新增子節點", () => RequestAddChild?.Invoke(node.Id)));
        menu.Items.Add(CreateMenu("新增綜合判定", () => RequestAddIntegration?.Invoke(node.Id)));
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateMenu("重新命名", () => RequestRename?.Invoke(node.Id)));
        menu.Items.Add(CreateMenu("備註", () => RequestNotes?.Invoke(node.Id)));
        menu.Items.Add(CreateMenu(node.Enabled ? "停用（Bypass）" : "啟用", () => RequestToggleEnabled?.Invoke(node.Id)));
        menu.Items.Add(CreateMenu("管理上游連線／斷線", () => RequestManageLinks?.Invoke(node.Id)));
        menu.Items.Add(CreateMenu("刪除節點", () => RequestDelete?.Invoke(node.Id)));
        if (pair is not null)
            menu.Items.Add(CreateMenu("刪除整組（視圖＋模組）", () => RequestDeletePair?.Invoke(node.Id)));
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
        if (string.Equals(node.TypeId, "segment", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(node.TypeId, "detection", StringComparison.OrdinalIgnoreCase))
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(CreateMenu("匯出到外部標註工具（X-AnyLabeling／ISAT）", () => RequestExportExternalLabeling?.Invoke(node.Id)));
            menu.Items.Add(CreateMenu("從外部標註工具匯入", () => RequestImportExternalLabeling?.Invoke(node.Id)));
        }
        if (FlowNodeJobReadiness.ShowsJobIcons(node.TypeId))
        {
            var job = QueryJobVisual?.Invoke(node);
            menu.Items.Add(new Separator());
            if (job is { IsTraining: true } or { IsInferring: true })
            {
                menu.Items.Add(CreateMenu("停止", () => RequestStopJob?.Invoke(node.Id)));
            }
            else
            {
                var train = CreateMenu("開始訓練", () => RequestStartTrain?.Invoke(node.Id));
                train.IsEnabled = job?.TrainEnabled == true;
                train.ToolTip = job?.TrainToolTip;
                var infer = CreateMenu("執行推論", () => RequestStartInfer?.Invoke(node.Id));
                infer.IsEnabled = job?.InferEnabled == true;
                infer.ToolTip = job?.InferToolTip;
                menu.Items.Add(train);
                menu.Items.Add(infer);
                var stop = CreateMenu("停止", () => RequestStopJob?.Invoke(node.Id));
                stop.IsEnabled = false;
                menu.Items.Add(stop);
            }
        }
        if (FlowNodeRoles.Supports(node.TypeId))
        {
            var roles = new MenuItem { Header = "節點角色" };
            foreach (var (role, text) in new (FlowNodeRole?, string)[]
            {
                (null, "自動（下游依它動態裁切時為定位目標）"),
                (FlowNodeRole.Defect, "找缺陷"),
                (FlowNodeRole.LocateTarget, "定位目標（找個體，不算缺陷）")
            })
            {
                var item = CreateMenu(text, () => RequestSetRole?.Invoke(node.Id, role));
                item.IsChecked = node.Role == role;
                roles.Items.Add(item);
            }
            menu.Items.Add(roles);
        }
        if (string.Equals(node.TypeId, "segment", StringComparison.OrdinalIgnoreCase))
        {
            var modes = new MenuItem { Header = "分割判定方式" };
            foreach (var (mode, text) in new (VzAiStudio.Core.Training.SegmentationLabelDecisionMode?, string)[]
            {
                (null, "沿用推理參數（預設 argmax）"),
                (VzAiStudio.Core.Training.SegmentationLabelDecisionMode.ArgMax, "argmax（先取最高類別）"),
                (VzAiStudio.Core.Training.SegmentationLabelDecisionMode.ClassProbabilityThreshold, "類別機率門檻（不必贏過背景）")
            })
            {
                var item = CreateMenu(text, () => RequestSetLabelDecisionMode?.Invoke(node.Id, mode));
                item.IsChecked = node.LabelDecisionMode == mode;
                modes.Items.Add(item);
            }
            menu.Items.Add(modes);
        }
        if (FillImageScopeMenu is not null && FlowNodeImageScopes.Supports(node.TypeId))
        {
            var scopeMenu = new MenuItem { Header = "此節點使用的影像" };
            FillImageScopeMenu(node.Id, scopeMenu);
            if (scopeMenu.Items.Count > 0) menu.Items.Add(scopeMenu);
        }
        menu.IsOpen = true;
        e.Handled = true;
    }

    /// <summary>流程列空白處右鍵選單。只放目前真的能執行的項目，不改既有工具列按鈕。</summary>
    public ContextMenu CreateEmptyAreaContextMenu()
    {
        var menu = new ContextMenu();
        var addRoot = new MenuItem { Header = "新增節點" };
        foreach (var group in ToolRegistry.FlowNodeTypes
                     .Where(t => !t.IsSingletonInput)
                     .GroupBy(t => t.Category))
        {
            var category = new MenuItem { Header = ToolRegistry.GetCategoryDisplayName(group.Key) };
            foreach (var tool in group)
            {
                var typeId = tool.TypeId;
                category.Items.Add(CreateMenu(tool.DisplayName, () => RequestAddNodeOfType?.Invoke(typeId)));
            }
            addRoot.Items.Add(category);
        }
        menu.Items.Add(addRoot);
        if (FlowTemplateFeatureAvailable)
            menu.Items.Add(CreateMenu("從模板新增", () => RequestAddFromTemplate?.Invoke()));
        menu.Items.Add(CreateMenu("開啟工具清單", () => RequestOpenToolCatalog?.Invoke()));
        menu.Items.Add(new Separator());

        var selected = string.IsNullOrWhiteSpace(_editor?.SelectedNodeId)
            ? null
            : FlowGraph.FindNode(_editor!.Document, _editor.SelectedNodeId);
        var copy = CreateMenu("複製選取節點", CopySelectedNode);
        copy.IsEnabled = selected is not null &&
                         !string.Equals(selected.TypeId, ToolRegistry.InputTypeId, StringComparison.OrdinalIgnoreCase);
        menu.Items.Add(copy);
        var paste = CreateMenu("貼上", PasteCopiedNode);
        paste.IsEnabled = !string.IsNullOrWhiteSpace(_copiedNodeTypeId);
        menu.Items.Add(paste);
        menu.Items.Add(new Separator());

        menu.Items.Add(CreateMenu("復原", () => RequestUndo?.Invoke()));
        menu.Items.Add(CreateMenu("重做", () => RequestRedo?.Invoke()));
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateMenu("重新排列", () => RequestAutoLayout?.Invoke()));
        menu.Items.Add(CreateMenu("置中適配", FitToContent));
        menu.Items.Add(CreateMenu("放大", ZoomInCanvas));
        menu.Items.Add(CreateMenu("縮小", ZoomOutCanvas));
        menu.Items.Add(CreateMenu("重設縮放", ResetCanvasZoom));
        menu.Items.Add(CreateMenu(_connectMode ? "離開連接模式" : "連接模式", ToggleConnectModeFromMenu));
        menu.Items.Add(new Separator());

        var projectInfo = CreateMenu("專案資訊", () => RequestOpenProjectInfo?.Invoke());
        projectInfo.IsEnabled = ProjectSettingsAvailable;
        menu.Items.Add(projectInfo);
        menu.Items.Add(CreateMenu("偏好設定", () => RequestOpenPreferences?.Invoke()));
        var hardware = CreateMenu("硬體選擇", () => RequestOpenHardwareSettings?.Invoke());
        menu.Items.Add(hardware);
        var factory = CreateMenu("工廠模式", () => RequestToggleFactoryMode?.Invoke());
        factory.IsEnabled = ProjectSettingsAvailable;
        menu.Items.Add(factory);
        return menu;
    }

    private void ShowEmptyAreaContextMenu()
    {
        var menu = CreateEmptyAreaContextMenu();
        menu.PlacementTarget = FlowCanvas;
        menu.IsOpen = true;
    }

    private void CopySelectedNode()
    {
        if (_editor is null || string.IsNullOrWhiteSpace(_editor.SelectedNodeId))
        {
            StatusHint?.Invoke("請先選取要複製的流程節點。");
            return;
        }

        var node = FlowGraph.FindNode(_editor.Document, _editor.SelectedNodeId);
        if (node is null || string.Equals(node.TypeId, ToolRegistry.InputTypeId, StringComparison.OrdinalIgnoreCase))
        {
            StatusHint?.Invoke("輸入節點是流程唯一入口，不能複製。");
            return;
        }

        _copiedNodeTypeId = node.TypeId;
        StatusHint?.Invoke($"已複製節點類型「{node.DisplayName}」。可貼上以新增相同類型的節點。");
    }

    private void PasteCopiedNode()
    {
        if (string.IsNullOrWhiteSpace(_copiedNodeTypeId))
        {
            StatusHint?.Invoke("目前沒有可貼上的流程節點。請先複製一個節點。");
            return;
        }

        RequestAddNodeOfType?.Invoke(_copiedNodeTypeId);
    }

    public void ZoomInCanvas()
    {
        _zoom = Math.Clamp(_zoom + 0.08, 0.4, 1.8);
        ApplyZoom();
    }

    public void ZoomOutCanvas()
    {
        _zoom = Math.Clamp(_zoom - 0.08, 0.4, 1.8);
        ApplyZoom();
    }

    public void ResetCanvasZoom()
    {
        _zoom = 1.0;
        ApplyZoom();
    }

    private void ToggleConnectModeFromMenu()
    {
        ConnectModeToggle.IsChecked = ConnectModeToggle.IsChecked != true;
    }

    private static MenuItem CreateMenu(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
                return match;
            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private static bool IsInsideJobIcons(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is FrameworkElement fe && Equals(fe.Tag, "FlowJobIcons"))
                return true;
            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private FlowNodeRecord? HitNode(Point pos)
    {
        if (_editor is null)
            return null;

        // 獨立節點繪製在配對節點之上，依繪製順序由上而下命中。
        var standalones = FlowPairing.GetStandaloneNodes(_editor.Document);
        for (int i = standalones.Count - 1; i >= 0; i--)
        {
            var n = standalones[i];
            if (pos.X >= n.X && pos.X <= n.X + FlowLayoutMetrics.NodeWidth &&
                pos.Y >= n.Y && pos.Y <= n.Y + FlowLayoutMetrics.NodeHeight)
                return n;
        }

        var pairs = FlowPairing.GetPairs(_editor.Document);
        for (int i = pairs.Count - 1; i >= 0; i--)
        {
            var pair = pairs[i];
            if (pos.X >= pair.X && pos.X <= pair.X + pair.Width &&
                pos.Y >= pair.Y && pos.Y <= pair.Y + pair.Height)
            {
                return pos.X < pair.X + FlowLayoutMetrics.NodeWidth
                    ? pair.ViewConverter
                    : pair.Module;
            }
        }

        return null;
    }

    private FlowNodeRecord? HitInputPort(Point pos)
    {
        if (_editor is null)
            return null;
        return _editor.Document.Nodes.FirstOrDefault(n =>
        {
            if (FlowPairing.IsPairModule(_editor.Document, n.Id))
                return false;
            var rect = FlowPairing.GetVisualBounds(_editor.Document, n);
            var cx = rect.X;
            var cy = rect.Y + rect.Height / 2;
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
        double maxX = _editor.Document.Nodes.Max(n =>
        {
            var r = FlowPairing.GetVisualBounds(_editor.Document, n);
            return r.X + r.Width;
        });
        double maxY = _editor.Document.Nodes.Max(n =>
        {
            var r = FlowPairing.GetVisualBounds(_editor.Document, n);
            return r.Y + r.Height;
        });
        FlowCanvas.Width = Math.Max(1200, maxX + 80);
        FlowCanvas.Height = Math.Max(240, maxY + 80);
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
        else if (e.Key == Key.C)
        {
            CopySelectedNode();
            e.Handled = true;
        }
        else if (e.Key == Key.V)
        {
            PasteCopiedNode();
            e.Handled = true;
        }
    }

    private void OnAddNodeClick(object sender, RoutedEventArgs e) => RequestAddNode?.Invoke();
    private void OnAutoLayoutClick(object sender, RoutedEventArgs e) => RequestAutoLayout?.Invoke();
    private void OnTemplatesClick(object sender, RoutedEventArgs e) => RequestOpenTemplates?.Invoke();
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
