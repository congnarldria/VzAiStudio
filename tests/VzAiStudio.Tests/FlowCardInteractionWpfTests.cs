using VzAiStudio.Tests.TestSupport;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;
using VzAiStudio.App.Controls;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Flow;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>實際 WPF 流程畫布控制項的單擊、拖曳、雙擊與動作圖示測試。</summary>
public sealed class FlowCardInteractionWpfTests
{
    [Theory]
    [InlineData("input")]
    [InlineData("segment")]
    [InlineData("paired-view")]
    [InlineData("paired-segment")]
    public void Cards_SingleClickDrag_DoubleClickOpens(string kind)
    {
        RunSta(() =>
        {
            var (canvas, editor) = CreateCanvas(true);
            var id = NodeId(editor, kind);
            var selected = new List<string>();
            var opened = new List<string>();
            var legacy = new List<string>();
            var edits = 0;
            canvas.NodeSelected += selected.Add;
            canvas.NodeLeftClicked += n =>
            {
                Assert.False(Interaction(canvas).IsDragPending);
                Assert.False(Inner(canvas).IsMouseCaptured);
                opened.Add(n);
            };
            canvas.RequestOpenShell += legacy.Add;
            canvas.DocumentEdited += () => edits++;

            var start = Center(editor, id);
            Assert.True(canvas.HandleCardPress(start, 1));
            Assert.Equal(id, selected.Last());
            Assert.Equal(id, editor.SelectedNodeId);
            Assert.Empty(opened);

            var end = new Point(start.X + 30, start.Y + 45);
            canvas.HandleCanvasMove(end, true);
            canvas.HandleCanvasRelease(end);
            Assert.Equal(1, edits);
            Assert.Empty(opened);
            Assert.Equal(end, Center(editor, id));
            if (FlowPairing.FindPairForNode(editor.Document, id) is { } pair)
                Assert.Equal(pair.ViewConverter.Y, pair.Module.Y);

            Assert.True(canvas.HandleCardPress(end, 1));
            canvas.HandleCanvasRelease(end);
            Assert.Empty(opened);
            Assert.True(canvas.HandleCardPress(end, 2));
            Assert.Equal(new[] { id }, opened);
            canvas.HandleCanvasMove(new Point(end.X + 100, end.Y + 100), true);
            canvas.HandleCanvasRelease(end);
            Assert.Equal(end, Center(editor, id));
            Assert.Equal(1, edits);
            Assert.Empty(legacy);
            Assert.False(Interaction(canvas).IsDragPending);

            Layout(canvas);
            var card = Descendants(Inner(canvas)).OfType<Border>()
                .First(b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "FlowNode_" + id);
            Assert.Contains(FlowCardInteraction.Hint, Assert.IsType<string>(card.ToolTip));
        });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void JobIcons_FireOnceDirectly_WithoutSelectingOpeningOrDragging(bool paired, bool enabled)
    {
        RunSta(() =>
        {
            var (canvas, editor) = CreateCanvas(paired, enabled);
            var id = NodeId(editor, paired ? "paired-segment" : "segment");
            var train = new List<string>();
            var infer = new List<string>();
            var selected = new List<string>();
            var opened = new List<string>();
            canvas.RequestStartTrain += train.Add;
            canvas.RequestStartInfer += infer.Add;
            canvas.NodeSelected += selected.Add;
            canvas.NodeLeftClicked += opened.Add;
            canvas.RequestOpenShell += opened.Add;

            var before = editor.Document.Nodes.Select(n => (n.Id, n.X, n.Y)).ToArray();
            editor.SelectedNodeId = FlowGraph.FindInputNode(editor.Document)!.Id;
            var initial = editor.SelectedNodeId;

            foreach (var index in new[] { 0, 1 })
            {
                Layout(canvas);
                var icons = Descendants(Inner(canvas)).OfType<StackPanel>().First(p => Equals(p.Tag, "FlowJobIcons"));
                var button = (Button)icons.Children[index];
                foreach (var count in new[] { 1, 2 })
                {
                    var down = MouseArgs(UIElement.PreviewMouseLeftButtonDownEvent, button);
                    button.RaiseEvent(down);
                    Assert.True(down.Handled);

                    // 即使按下事件傳到畫布，動作圖示也不可變成卡片手勢。
                    InvokeCanvasDown(canvas, button);
                    var center = Center(editor, id);
                    Assert.False(canvas.HandleCardPress(center, count, FlowCanvasControl.IsCardAction(button)));
                    canvas.HandleCanvasMove(new Point(center.X + 60, center.Y + 60), true);
                    Assert.False(Interaction(canvas).IsDragPending);

                    var up = MouseArgs(UIElement.PreviewMouseLeftButtonUpEvent, button);
                    button.RaiseEvent(up);
                    Assert.True(up.Handled);
                }
            }

            Assert.Equal(enabled ? new[] { id, id } : Array.Empty<string>(), train);
            Assert.Equal(enabled ? new[] { id, id } : Array.Empty<string>(), infer);
            Assert.Empty(selected);
            Assert.Empty(opened);
            Assert.Equal(initial, editor.SelectedNodeId);
            Assert.Equal(before, editor.Document.Nodes.Select(n => (n.Id, n.X, n.Y)).ToArray());
        });
    }

    [Fact]
    public void OutputPort_StillConnectsWithoutOpeningWorkspace()
    {
        RunSta(() =>
        {
            var (canvas, editor) = CreateCanvas(true);
            var input = FlowGraph.FindInputNode(editor.Document)!;
            var target = FlowPairing.GetPairs(editor.Document).Single().ViewConverter;
            var connections = new List<(string, string)>();
            var opened = new List<string>();
            canvas.RequestConnect += (a, b) => connections.Add((a, b));
            canvas.NodeLeftClicked += opened.Add;

            var port = Descendants(Inner(canvas)).OfType<Ellipse>()
                .First(e => e.Tag is ValueTuple<string, bool> tag && tag.Item1 == input.Id && tag.Item2);
            var args = MouseArgs(UIElement.MouseLeftButtonDownEvent, port);
            typeof(FlowCanvasControl).GetMethod("OnPortMouseDown", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(canvas, new object[] { port, args });
            Assert.True(args.Handled);
            Assert.False(Interaction(canvas).IsDragPending);

            canvas.HandleCanvasRelease(Center(editor, target.Id));
            Assert.Equal(new[] { (input.Id, target.Id) }, connections);
            Assert.Empty(opened);
        });
    }

    private static void InvokeCanvasDown(FlowCanvasControl canvas, UIElement source)
    {
        var args = MouseArgs(UIElement.MouseLeftButtonDownEvent, source);
        // RoutedEventArgs.Source 可指定事件來源，模擬動作按鈕冒泡到畫布。
        args.Source = source;
        typeof(FlowCanvasControl).GetMethod("OnCanvasMouseDown", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(canvas, new object[] { Inner(canvas), args });
        Assert.False(args.Handled);
    }

    private static MouseButtonEventArgs MouseArgs(RoutedEvent routedEvent, object source) =>
        new(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = routedEvent,
            Source = source
        };

    private static (FlowCanvasControl Canvas, FlowEditorState Editor) CreateCanvas(bool paired, bool enabled = true)
    {
        var editor = new FlowEditorState();
        var input = FlowGraph.FindInputNode(editor.Document)!;
        var added = editor.AddNode("segment", input.Id);
        Assert.True(added.Success, added.Message);
        if (!paired)
            editor.Document.Edges.RemoveAll(e => e.ToNodeId == added.NodeId);
        for (int i = 0; i < editor.Document.Nodes.Count; i++)
        {
            editor.Document.Nodes[i].X = 40 + i * 500;
            editor.Document.Nodes[i].Y = 40;
        }
        foreach (var pair in FlowPairing.GetPairs(editor.Document))
        {
            pair.Module.X = pair.ViewConverter.X + FlowLayoutMetrics.NodeWidth;
            pair.Module.Y = pair.ViewConverter.Y;
        }

        var canvas = new FlowCanvasControl
        {
            QueryJobVisual = n => new FlowNodeJobVisual
            {
                NodeId = n.Id,
                TypeId = n.TypeId,
                ShowIcons = n.TypeId == "segment",
                TrainEnabled = enabled,
                InferEnabled = enabled
            }
        };
        canvas.Bind(editor, "測試流程");
        Layout(canvas);
        return (canvas, editor);
    }

    private static string NodeId(FlowEditorState editor, string kind) => kind switch
    {
        "input" => FlowGraph.FindInputNode(editor.Document)!.Id,
        "paired-view" => FlowPairing.GetPairs(editor.Document).Single().ViewConverter.Id,
        _ => editor.Document.Nodes.Single(n => n.TypeId == "segment").Id
    };

    private static Point Center(FlowEditorState editor, string id)
    {
        var r = FlowPairing.GetVisualBounds(editor.Document, FlowGraph.FindNode(editor.Document, id)!);
        return new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
    }

    private static Canvas Inner(FlowCanvasControl canvas) => (Canvas)canvas.FindName("FlowCanvas");

    private static FlowCardInteraction Interaction(FlowCanvasControl canvas) =>
        (FlowCardInteraction)typeof(FlowCanvasControl)
            .GetField("_cardInteraction", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(canvas)!;

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child))
                yield return nested;
        }
    }

    private static void Layout(FrameworkElement element)
    {
        element.ApplyTemplate();
        element.Measure(new Size(1680, 720));
        element.Arrange(new Rect(0, 0, 1680, 720));
        element.UpdateLayout();
    }

    private static void RunSta(Action action, [System.Runtime.CompilerServices.CallerMemberName] string caller = "", [System.Runtime.CompilerServices.CallerFilePath] string file = "")
    {
        Exception? failure = null;
        WpfTestHost.Run(caller, file, () =>
        {
            try
            {
                if (Application.Current is null)
                    _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                if (!Application.Current!.Resources.MergedDictionaries.Any(d =>
                        d.Source is not null && d.Source.OriginalString.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase)))
                {
                    Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/VzAiStudio.App;component/Themes/DarkTheme.xaml", UriKind.Absolute)
                    });
                }
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                if (Mouse.Captured is not null)
                    Mouse.Capture(null);
            }
        });
        if (failure is not null)
            throw new Xunit.Sdk.XunitException("流程卡 WPF 測試失敗：" + failure);
    }
}
