using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using VzAiStudio.App.Controls;
using VzAiStudio.App.ViewModels;
using VzAiStudio.App.Views;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Services;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>
/// 階段 1 P0 回歸測試：
/// 1. 切換工程時，新工程的 flow.vzflow.json 與節點資料不可被上一個工程的流程覆蓋或封存。
/// 2. 綜合判定工作區、視圖轉換器在 STA 執行緒建構與綁定不可拋出例外。
/// 3. 分割標注進入時預設工具必須是「平移／檢視」，不可是筆刷。
/// </summary>
public sealed class P0ProjectSwitchAndWindowRegressionTests
{
    // 1×1 PNG，供圖庫載入並觸發綜合判定。
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public void SwitchActiveProject_DoesNotOverwriteNewProjectFlowOrArchiveItsNodes()
    {
        var root = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var settingsBackup = BackupUserSettings();
        try
        {
            var vm = new MainViewModel();
            var ws = Path.Combine(root, "工作區");
            Assert.Null(vm.TryCreateWorkspace(ws, "回歸工作區"));

            // 工程 A：輸入 → 視圖轉換 → 分割 → 綜合判定
            Assert.Null(vm.TryCreateProject("工程A", null));
            var projectA = vm.Session.ActiveProject!;
            var flowA = new FlowEditorState(projectA.Flow);
            var inputA = FlowGraph.FindInputNode(flowA.Document)!.Id;
            var segA = flowA.AddNode("segment", inputA);
            Assert.True(segA.Success, segA.Message);
            var intA = flowA.AddNode(ToolRegistry.IntegrationTypeId, segA.NodeId);
            Assert.True(intA.Success, intA.Message);
            vm.Session.ActiveProject!.Flow = FlowGraph.Clone(flowA.Document);
            vm.Session.SaveActiveProjectFlow();
            vm.ReloadFlowFromSession();
            var imageA = Path.Combine(root, "a.png");
            File.WriteAllBytes(imageA, OnePixelPng);
            vm.Session.ImportImages(new[] { imageA });

            // 工程 B：另一組節點，並放入分割標注、模型與判定檔，確認切換後不會被封存。
            Assert.Null(vm.TryCreateProject("工程B", null));
            var projectB = vm.Session.ActiveProject!;
            var flowB = new FlowEditorState(projectB.Flow);
            var inputB = FlowGraph.FindInputNode(flowB.Document)!.Id;
            var segB = flowB.AddNode("segment", inputB);
            Assert.True(segB.Success, segB.Message);
            var intB = flowB.AddNode(ToolRegistry.IntegrationTypeId, segB.NodeId);
            Assert.True(intB.Success, intB.Message);
            flowB.RenameNode(segB.NodeId!, "牙傷有監督分割");
            flowB.RenameNode(intB.NodeId!, "牙傷綜合判定");
            projectB.Flow = FlowGraph.Clone(flowB.Document);
            vm.Session.SaveActiveProjectFlow();
            vm.Session.Segmentations.LoadOrCreate(projectB, segB.NodeId!);
            vm.Session.Judgments.LoadOrCreate(projectB, intB.NodeId!);
            var modelDirB = Path.Combine(projectB.RootPath, "models", segB.NodeId!);
            Directory.CreateDirectory(modelDirB);
            File.WriteAllText(Path.Combine(modelDirB, "marker.txt"), "keep");
            var imageB = Path.Combine(root, "b.png");
            File.WriteAllBytes(imageB, OnePixelPng);
            vm.Session.ImportImages(new[] { imageB });
            var rootB = projectB.RootPath;
            var idB = projectB.Document.Id;
            var flowPathB = Path.Combine(rootB, "flow.vzflow.json");
            var flowBefore = File.ReadAllText(flowPathB);
            var idsB = projectB.Flow.Nodes.Select(n => n.Id).OrderBy(x => x, StringComparer.Ordinal).ToList();

            // 回到工程 A，讓流程編輯器載入 A 的流程，再從下拉清單切到工程 B。
            var idA = projectA.Document.Id;
            vm.SelectedOpenedProject = vm.OpenedProjects.First(p => p.Id == idA);
            Assert.Equal(idA, vm.Session.ActiveProject!.Document.Id);
            var idsA = vm.Session.ActiveProject.Flow.Nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);

            vm.SelectedOpenedProject = vm.OpenedProjects.First(p => p.Id == idB);
            Assert.Equal(idB, vm.Session.ActiveProject!.Document.Id);

            // 模擬切換後開啟綜合判定等工作區時的流程存檔。
            vm.Session.SaveActiveProjectFlow();

            var reloadedB = vm.Session.Flows.LoadOrCreate(rootB);
            var idsAfter = reloadedB.Nodes.Select(n => n.Id).OrderBy(x => x, StringComparer.Ordinal).ToList();
            Assert.Equal(idsB, idsAfter);
            Assert.DoesNotContain(idsAfter, id => idsA.Contains(id));
            Assert.Contains(reloadedB.Nodes, n => n.DisplayName == "牙傷有監督分割");
            Assert.Contains(reloadedB.Nodes, n => n.DisplayName == "牙傷綜合判定");
            Assert.Equal(flowBefore, File.ReadAllText(flowPathB));

            // 流程編輯器畫布也必須是工程 B 的節點。
            Assert.Equal(idsB, vm.FlowEditor.Document.Nodes.Select(n => n.Id).OrderBy(x => x, StringComparer.Ordinal).ToList());

            // 工程 B 原本的標注、模型、判定檔仍在原位，沒有被移到 temp/deleted-*。
            Assert.True(Directory.Exists(Path.Combine(rootB, "labels", segB.NodeId!)), "工程 B 的分割標注被封存");
            Assert.True(File.Exists(Path.Combine(modelDirB, "marker.txt")), "工程 B 的模型被封存");
            Assert.True(File.Exists(Path.Combine(rootB, "judgments", intB.NodeId! + ".vzjudge.json")), "工程 B 的判定檔被封存");
        }
        finally
        {
            RestoreUserSettings(settingsBackup);
            try { Directory.Delete(root, recursive: true); } catch { /* 清理失敗不影響判定 */ }
        }
    }

    [Fact]
    public void JudgmentWorkbenchAndViewConverter_ConstructOnStaThread_WithoutExceptionsOrBindingErrors()
    {
        var root = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Exception? failure = null;
        var bindingErrors = new List<string>();
        var thread = new Thread(() =>
        {
            try
            {
                EnsureApplicationResources();
                var session = new StudioSession(Path.Combine(root, "_settings"));
                session.CreateWorkspace(Path.Combine(root, "工作區"), "視窗回歸");
                var project = session.CreateProject("視窗工程");
                var flow = new FlowEditorState(project.Flow);
                var input = FlowGraph.FindInputNode(flow.Document)!.Id;
                var seg = flow.AddNode("segment", input);
                Assert.True(seg.Success, seg.Message);
                var integ = flow.AddNode(ToolRegistry.IntegrationTypeId, seg.NodeId);
                Assert.True(integ.Success, integ.Message);
                project.Flow = FlowGraph.Clone(flow.Document);
                session.SaveActiveProjectFlow();
                var viewId = project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.ViewConverterTypeId).Id;

                var listener = new BindingErrorListener(bindingErrors);
                PresentationTraceSources.Refresh();
                var source = PresentationTraceSources.DataBindingSource;
                source.Listeners.Add(listener);
                source.Switch.Level = SourceLevels.Error | SourceLevels.Warning;
                try
                {
                    var judgment = new JudgmentWorkbenchWindow(session, integ.NodeId!, Array.Empty<JudgmentWorkbenchImage>(), 0);
                    judgment.ApplyTemplate();
                    judgment.Close();

                    var converter = new ViewConverterWindow(session, viewId, suppressAppliedPopup: true);
                    converter.ApplyTemplate();
                    converter.Measure(new Size(1200, 800));
                    converter.Arrange(new Rect(0, 0, 1200, 800));
                    converter.UpdateLayout();
                    converter.Close();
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

        Assert.Null(failure);
        Assert.True(bindingErrors.Count == 0, "綁定錯誤：" + string.Join(Environment.NewLine, bindingErrors));
    }

    [Fact]
    public void SegmentationDefaults_ArePanTool_NotBrush()
    {
        var canvasTool = RunOnSta(() => new SegmentationCanvasControl().Tool);
        Assert.Equal(SegmentationCanvasTool.Pan, canvasTool);

        var root = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var session = new StudioSession(Path.Combine(root, "_settings"));
            session.CreateWorkspace(Path.Combine(root, "工作區"), "工具回歸");
            var project = session.CreateProject("工具工程");
            var flow = new FlowEditorState(project.Flow);
            var input = FlowGraph.FindInputNode(flow.Document)!.Id;
            var seg = flow.AddNode("segment", input);
            Assert.True(seg.Success, seg.Message);
            project.Flow = FlowGraph.Clone(flow.Document);
            session.SaveActiveProjectFlow();

            var vm = new SegmentationViewModel(session, seg.NodeId!);
            Assert.Equal(SegmentationCanvasToolKind.Pan, vm.CurrentToolKind);
            Assert.NotEqual(SegmentationCanvasToolKind.CircleBrush, vm.CurrentToolKind);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* 清理失敗不影響判定 */ }
        }
    }

    private static T RunOnSta<T>(Func<T> action)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw failure;
        return result;
    }

    private static void EnsureApplicationResources()
    {
        if (Application.Current is null)
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var merged = Application.Current!.Resources.MergedDictionaries;
        if (!merged.Any(d => d.Source is not null && d.Source.OriginalString.Contains("DarkTheme", StringComparison.OrdinalIgnoreCase)))
        {
            merged.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/VzAiStudio.App;component/Themes/DarkTheme.xaml", UriKind.Absolute)
            });
        }
    }

    private static string UserSettingsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VzAiStudio");

    /// <summary>MainViewModel 會寫入使用者設定目錄，測試前備份、測試後還原，避免污染最近開啟清單。</summary>
    private static string? BackupUserSettings()
    {
        if (!Directory.Exists(UserSettingsDir))
            return null;
        var backup = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", "settings-backup-" + Guid.NewGuid().ToString("N"));
        CopyDirectory(UserSettingsDir, backup);
        return backup;
    }

    private static void RestoreUserSettings(string? backup)
    {
        try
        {
            if (backup is null)
                return;
            if (Directory.Exists(UserSettingsDir))
                Directory.Delete(UserSettingsDir, recursive: true);
            CopyDirectory(backup, UserSettingsDir);
            Directory.Delete(backup, recursive: true);
        }
        catch
        {
            // 還原失敗不影響測試判定。
        }
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(source))
            CopyDirectory(dir, Path.Combine(dest, Path.GetFileName(dir)));
    }

    private sealed class BindingErrorListener : TraceListener
    {
        private readonly List<string> _errors;
        public BindingErrorListener(List<string> errors) => _errors = errors;
        public override void Write(string? message) { }
        public override void WriteLine(string? message)
        {
            if (!string.IsNullOrWhiteSpace(message))
                _errors.Add(message);
        }
    }
}
