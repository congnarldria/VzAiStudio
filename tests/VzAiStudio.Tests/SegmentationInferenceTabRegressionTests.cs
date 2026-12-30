using System;
using System.IO;
using System.Text.RegularExpressions;
using VzAiStudio.App.Services;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>
/// 回歸測試：
/// 1. 只點右側「推理參數」分頁（延遲建立訓練 ViewModel）不得自動開始評估、推理或訓練。
/// 2. 全資料夾推理／評估在最後一張之後的整理階段要如實顯示文字，結束後進度區塊要回到就緒（隱藏）。
/// 3. 右側面板改為最右緣直排步驟分頁，訓練步驟上方有「訓練」「推理」大按鈕。
/// Linux 無法執行 WPF，因此以原始碼結構檢查為主；LongOperationHub 可直接測試。
/// </summary>
public class SegmentationInferenceTabRegressionTests
{
    private static string Read(params string[] parts) =>
        File.ReadAllText(FindRepoFile(Path.Combine(parts)));

    private static string TrainingVm() =>
        Read("src", "VzAiStudio.App", "ViewModels", "SegmentationTrainingViewModel.cs");

    [Fact]
    public void LoadEval_DoesNotStartEvaluation_WhenTrainingViewModelIsCreated()
    {
        var src = TrainingVm();
        var m = Regex.Match(src, @"private void LoadEval\(\)\s*\{(?<body>.*?)\n    \}", RegexOptions.Singleline);
        Assert.True(m.Success, "找不到 LoadEval()");
        var body = m.Groups["body"].Value;
        Assert.DoesNotContain("Evaluate()", body);
        Assert.DoesNotContain("InferAsync", body);
        Assert.DoesNotContain("TryBegin", body);
        Assert.Contains("TryLoadEval", body);
    }

    [Fact]
    public void TabSelection_OnlySwitchesDisplay_AndNeverStartsLongOperation()
    {
        var code = Read("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml.cs");
        foreach (var handler in new[] { "OnRightTabSelectionChanged", "OnStepAnnotationChecked", "OnStepTrainingChecked", "SelectTrainingTab", "SelectInferenceTab" })
        {
            var m = Regex.Match(code, @"void " + handler + @"\([^)]*\)\s*\{(?<body>.*?)\n    \}", RegexOptions.Singleline);
            Assert.True(m.Success, "找不到 " + handler);
            var body = m.Groups["body"].Value;
            Assert.DoesNotContain("InferCommand", body);
            Assert.DoesNotContain("StartTrainCommand", body);
            Assert.DoesNotContain("EvaluateCommand", body);
            Assert.DoesNotContain("InferAsync", body);
        }

        var xaml = Read("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml");
        // 推理與訓練只能由按鈕觸發：分頁本身沒有綁定任何命令。
        Assert.DoesNotContain("<TabItem[^>]*Command=", xaml);
        Assert.Contains("x:Name=\"EmbeddedInferAllButton\"", xaml);
        Assert.Contains("Command=\"{Binding InferCommand}\"", xaml);
    }

    [Fact]
    public void InferenceAndEvaluation_ReportTailPhase_BeforeFinishing()
    {
        var src = TrainingVm();
        Assert.Contains("正在整理推理結果…", src);
        Assert.Contains("正在整理評估結果…", src);
        Assert.Contains("正在計算詳細評估指標與閾值曲線…", src);
    }

    [Fact]
    public void Hub_HidesProgressPanel_WhenOperationFinishes()
    {
        var hub = new LongOperationHub();
        Assert.True(hub.TryBegin("分割全資料夾推論", "正在準備推理…", out _));
        Assert.True(hub.IsVisible);
        hub.Report("正在推理 影像 338/338：a.png", 338, 338, "影像 338/338", force: true);
        hub.Report("正在整理推理結果…", 338, 338, "影像 338/338", force: true);
        Assert.Equal("正在整理推理結果…", hub.StatusText);
        hub.Finish("完成", "推理完成，共 338 張。");
        Assert.False(hub.IsRunning);
        Assert.False(hub.HasActiveOperation);
        Assert.False(hub.IsVisible);

        // 停止與失敗同樣回到就緒。
        Assert.True(hub.TryBegin("分割評估", "正在準備評估…", out _));
        hub.RequestStop();
        hub.Finish("已停止", "評估已停止。");
        Assert.False(hub.IsVisible);
        Assert.True(hub.TryBegin("分割訓練", "準備", out _));
        hub.Finish("失敗", "失敗");
        Assert.False(hub.IsVisible);
        Assert.False(hub.HasActiveOperation);
    }

    [Fact]
    public void RightPanel_UsesVerticalStepTabs_AndBigTrainInferButtons()
    {
        var xaml = Read("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml");
        Assert.Contains("x:Name=\"StepAnnotationRadio\"", xaml);
        Assert.Contains("x:Name=\"StepTrainingRadio\"", xaml);
        Assert.Contains("① 標注管理", xaml);
        Assert.Contains("② 訓練", xaml);
        Assert.Contains("x:Name=\"RightAddImagesIconButton\"", xaml);
        Assert.Contains("x:Name=\"RightAddFolderIconButton\"", xaml);
        Assert.Contains("x:Name=\"RightExportIconButton\"", xaml);
        Assert.Contains("加入影像 — ", xaml);
        Assert.Contains("加入資料夾 — ", xaml);
        Assert.Contains("x:Name=\"TrainingAssistantButton\"", xaml);
        Assert.Contains("Content=\"訓練\"", xaml);
        Assert.Contains("Content=\"推理\"", xaml);
        Assert.DoesNotContain("返回主流程", xaml);
        // 沒有對應功能的「還原參數」不做假按鈕。
        Assert.DoesNotContain("Content=\"還原參數\"", xaml);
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
