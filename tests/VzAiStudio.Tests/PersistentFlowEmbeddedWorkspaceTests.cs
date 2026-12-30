using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using VzAiStudio.App.Views;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Services;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>
/// 階段 2B 回歸測試：驗證主視窗上方流程列常駐、移除「返回主流程」按鈕、
/// 不再彈出獨立工作區視窗，且三組內嵌工作區（視圖轉換、分割含訓練／推理參數、綜合判定含自定義缺陷）
/// 皆可在 STA 執行緒無錯誤、零 WPF 綁定錯誤建構與佈局。
/// </summary>
public sealed class PersistentFlowEmbeddedWorkspaceTests
{
    [Fact]
    public void MainWindow_And_SegmentationView_EnforcePersistentFlowBar_AndNoPopups()
    {
        var mainXaml = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "MainWindow.xaml")));
        Assert.Contains("x:Name=\"SegmentationWorkspaceHost\"", mainXaml);
        // 內嵌宿主必須嚴格位於流程圖下方的 Row 2，絕不可用 Row 0 / RowSpan 4 蓋住流程列。
        var hostIdx = mainXaml.IndexOf("x:Name=\"SegmentationWorkspaceHost\"", StringComparison.Ordinal);
        var hostTagEnd = mainXaml.IndexOf("/>", hostIdx, StringComparison.Ordinal);
        var hostSnippet = mainXaml.Substring(hostIdx, hostTagEnd - hostIdx + 2);
        Assert.Contains("Grid.Row=\"2\"", hostSnippet);
        Assert.DoesNotContain("Grid.Row=\"0\"", hostSnippet);
        Assert.DoesNotContain("Grid.RowSpan=\"4\"", hostSnippet);

        var mainCs = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "MainWindow.xaml.cs")));
        Assert.DoesNotContain("new ViewConverterWindow(", mainCs);
        Assert.DoesNotContain("new JudgmentWorkbenchWindow(", mainCs);
        Assert.DoesNotContain("new SegmentationTrainingWindow(", mainCs);
        Assert.Contains("ShowEmbeddedViewConverterWorkspace", mainCs);
        Assert.Contains("ShowEmbeddedSegmentationWorkspace", mainCs);
        Assert.Contains("ShowEmbeddedJudgmentWorkspace", mainCs);
        Assert.Contains("OnFlowNodeSelected", mainCs);

        var segXaml = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml")));
        Assert.DoesNotContain("BackButton", segXaml);
        Assert.DoesNotContain("返回主流程", segXaml);
        Assert.Contains("Header=\"訓練參數\"", segXaml);
        Assert.Contains("Header=\"推理參數\"", segXaml);

        var judgeXaml = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "JudgmentWorkspaceView.xaml")));
        Assert.Contains("Header=\"自定義缺陷\"", judgeXaml);
        Assert.Contains("Header=\"圖形化／腳本\"", judgeXaml);
        Assert.Contains("Header=\"AI Agent\"", judgeXaml);
    }

    [Fact]
    public void EmbeddedWorkspaces_ConstructAndLayout_WithoutExceptionsOrBindingErrors()
    {
        var root = Path.Combine(Path.GetTempPath(), "VzAiStudio_Stage2B_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Exception? failure = null;
        var bindingErrors = new List<string>();

        var thread = new Thread(() =>
        {
            try
            {
                EnsureApplicationResources();
                var session = new StudioSession(Path.Combine(root, "_settings"));
                session.CreateWorkspace(Path.Combine(root, "工作區"), "內嵌回歸");
                var project = session.CreateProject("內嵌工程");
                var flow = new FlowEditorState(project.Flow);
                var input = FlowGraph.FindInputNode(flow.Document)!.Id;
                var seg = flow.AddNode("segment", input);
                Assert.True(seg.Success, seg.Message);
                var integ = flow.AddNode(ToolRegistry.IntegrationTypeId, seg.NodeId);
                Assert.True(integ.Success, integ.Message);
                project.Flow = FlowGraph.Clone(flow.Document);
                session.SaveActiveProjectFlow();

                var viewId = project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.ViewConverterTypeId).Id;
                var segId = seg.NodeId!;
                var integId = integ.NodeId!;

                var listener = new EmbeddedBindingErrorListener(bindingErrors);
                PresentationTraceSources.Refresh();
                var source = PresentationTraceSources.DataBindingSource;
                source.Listeners.Add(listener);
                source.Switch.Level = SourceLevels.Error | SourceLevels.Warning;
                try
                {
                    var vcView = new ViewConverterWorkspaceView(session, viewId, suppressAppliedPopup: true);
                    MeasureAndLayout(vcView);

                    var segView = new SegmentationWorkspaceView(session, segId);
                    Assert.NotNull(segView.TrainingViewModel);
                    MeasureAndLayout(segView);
                    // 1600×900 於 120% 縮放後約 1333×750；1920×1080 於 120% 後約 1600×900。
                    MeasureAndLayout(segView, 1333, 710);
                    MeasureAndLayout(segView, 1600, 900);
                    MeasureAndLayout(segView, 1920, 1080);
                    segView.SelectTrainingTab();
                    MeasureAndLayout(segView);
                    segView.SelectInferenceTab();
                    MeasureAndLayout(segView);
                    segView.FlushPendingAnnotation();

                    var judgeView = new JudgmentWorkspaceView(session, integId, Array.Empty<JudgmentWorkbenchImage>(), 0);
                    Assert.NotNull(judgeView.Document);
                    MeasureAndLayout(judgeView);
                    judgeView.SaveRulesQuietly();
                }
                finally
                {
                    source.Listeners.Remove(listener);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        try { Directory.Delete(root, recursive: true); } catch { /* 清理失敗不影響判定 */ }

        if (failure is not null)
            throw new Xunit.Sdk.XunitException("內嵌工作區 STA 建構或佈局失敗：" + failure);
        Assert.Empty(bindingErrors);
    }

    private static void MeasureAndLayout(FrameworkElement element, double width = 1280, double height = 760)
    {
        element.ApplyTemplate();
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
    }

    private static void EnsureApplicationResources()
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
    }

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(relative);
    }

    private sealed class EmbeddedBindingErrorListener : TraceListener
    {
        private readonly List<string> _errors;
        public EmbeddedBindingErrorListener(List<string> errors) => _errors = errors;
        public override void Write(string? message) { }
        public override void WriteLine(string? message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;
            if (message.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("Cannot", StringComparison.OrdinalIgnoreCase))
                _errors.Add(message);
        }
    }
}