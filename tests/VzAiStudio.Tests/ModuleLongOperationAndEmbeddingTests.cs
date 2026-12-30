using System;
using System.IO;
using System.Threading;
using VzAiStudio.Core.Deployment;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>
/// 分類、檢測、定位、OCR、非監督／EL、VLM、傳統視覺工具的長流程背景化，
/// 以及流程大項目改為主視窗內嵌顯示的結構檢查。
/// </summary>
public class ModuleLongOperationAndEmbeddingTests
{
    private static string Read(params string[] parts) => File.ReadAllText(FindRepoFile(Path.Combine(parts)));

    [Theory]
    [InlineData("ClassificationTrainingViewModel.cs")]
    [InlineData("DetectionTrainingViewModel.cs")]
    [InlineData("LocationTrainingViewModel.cs")]
    [InlineData("OcrTrainingViewModel.cs")]
    [InlineData("AnomalyWorkbenchViewModel.cs")]
    [InlineData("VlmDetectionViewModel.cs")]
    [InlineData("VisionToolWorkbenchViewModel.cs")]
    [InlineData("ElAssemblyViewModel.cs")]
    [InlineData("ElOcrViewModel.cs")]
    public void ModuleViewModels_UseSharedLongOperationHub(string file)
    {
        var src = Read("src", "VzAiStudio.App", "ViewModels", file);
        Assert.Contains("LongOperationHub.Shared", src);
        Assert.Contains("TryBegin(", src);
        Assert.Contains("hub.Finish(", src);
        Assert.Contains("Task.Run(", src);
        Assert.DoesNotContain("Dispatcher.Invoke(() =>\n                    {\n                        StatusText", src);
    }

    [Theory]
    [InlineData("DetectionWindow")]
    [InlineData("ClassificationWindow")]
    [InlineData("LocationWindow")]
    [InlineData("OcrWindow")]
    [InlineData("VlmDetectionWindow")]
    [InlineData("VisionToolWorkbenchWindow")]
    [InlineData("AnomalyWorkbenchWindow")]
    [InlineData("GeometricMatchWindow")]
    [InlineData("ElAssemblyWindow")]
    [InlineData("ElOcrWindow")]
    [InlineData("DetectionTrainingWindow")]
    [InlineData("ClassificationTrainingWindow")]
    [InlineData("LocationTrainingWindow")]
    [InlineData("OcrTrainingWindow")]
    public void ModuleWorkspaces_AreUserControls_WithoutBackToFlowButton(string name)
    {
        var xaml = Read("src", "VzAiStudio.App", "Views", name + ".xaml");
        Assert.StartsWith("<UserControl", xaml.TrimStart());
        Assert.DoesNotContain("WindowStartupLocation", xaml);
        if (xaml.Contains("返回主流程"))
            Assert.Contains("Content=\"返回主流程\" Visibility=\"Collapsed\"", xaml);
    }

    [Fact]
    public void MainWindow_EmbedsModuleWorkspaces_InsteadOfDialogs()
    {
        var code = Read("src", "VzAiStudio.App", "Views", "MainWindow.xaml.cs");
        Assert.Contains("ShowEmbeddedModuleWorkspace(", code);
        Assert.Contains("IsEmbeddableModuleType(", code);
        foreach (var bad in new[]
                 {
                     "new DetectionWindow(_vm.Session, nodeId) { Owner = this }.ShowDialog()",
                     "new ClassificationWindow(_vm.Session, nodeId) { Owner = this }.ShowDialog()",
                     "new VlmDetectionWindow(_vm.Session, nodeId) { Owner = this }.ShowDialog()",
                     "new OcrWindow(_vm.Session, nodeId) { Owner = this }.ShowDialog()",
                     "new DetectionTrainingWindow(_vm.Session, nodeId) { Owner = this }.ShowDialog()",
                     "new ClassificationTrainingWindow(_vm.Session, nodeId) { Owner = this }.ShowDialog()",
                     "new OcrTrainingWindow(_vm.Session, nodeId) { Owner = this }.ShowDialog()"
                 })
        {
            Assert.DoesNotContain(bad, code);
        }
    }

    [Fact]
    public void VzModelExport_CancelledBeforeWrite_DoesNotCreateFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vz-export-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var dest = Path.Combine(dir, "cancelled.vzmodel");
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var request = new VzModelExportRequest();
            Assert.ThrowsAny<Exception>(() => VzModelPackager.Export(request, dest, cts.Token));
            Assert.False(File.Exists(dest));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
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
        throw new FileNotFoundException("找不到 " + relative);
    }
}
