using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Tests;

/// <summary>
/// 流程列訓練／推論預估時間與就緒判斷。沒有真實耗時時不得捏造數字。
/// </summary>
public sealed class FlowNodeTrainInferStripTests
{
    [Fact]
    public void EstimateTrainMs_UsesLastRealDuration_OrEpochAverage()
    {
        Assert.Equal(48000, FlowNodeTimeEstimator.EstimateTrainMs(48000, 20, 2400, 20));
        Assert.Equal(24000, FlowNodeTimeEstimator.EstimateTrainMs(48000, 20, 2400, 10));
        Assert.Equal(12000, FlowNodeTimeEstimator.EstimateTrainMs(48000, 20, 0, 5));
        Assert.Null(FlowNodeTimeEstimator.EstimateTrainMs(0, 0, 0, 20));
    }

    [Fact]
    public void EstimateInferMs_IsPerImageTimesCount_AndMissingBasisIsNull()
    {
        Assert.Equal(1600, FlowNodeTimeEstimator.EstimateInferMs(80, 20));
        Assert.Null(FlowNodeTimeEstimator.EstimateInferMs(0, 20));
        Assert.Null(FlowNodeTimeEstimator.EstimateInferMs(80, 0));
    }

    [Fact]
    public void FormatEstimate_WithoutBasis_SaysNoEstimate()
    {
        Assert.Equal("尚無預估", FlowNodeTimeEstimator.FormatEstimate(null));
        Assert.Equal("約 0:32", FlowNodeTimeEstimator.FormatEstimate(32000));
        Assert.Equal("剩 0:32", FlowNodeTimeEstimator.FormatRemaining(32000));
        Assert.Equal("剩餘時間計算中", FlowNodeTimeEstimator.FormatRemaining(null));
    }

    [Fact]
    public void RemainingMs_UsesCompletedStepsAndElapsedTime()
    {
        Assert.Equal(30000, FlowNodeTimeEstimator.RemainingMs(10000, 1, 4));
        Assert.Null(FlowNodeTimeEstimator.RemainingMs(10000, 0, 4));
        Assert.Equal(50, FlowNodeTimeEstimator.ProgressPercent(1, 2));
    }

    [Fact]
    public void CountLabeledSegmentationImages_OnlyCountsOkAndNg()
    {
        var doc = new SegmentationAnnotationDocument
        {
            Images =
            {
                ["a"] = new SegmentationImageRecord { ImageId = "a", Status = SegmentationImageStatus.Ok },
                ["b"] = new SegmentationImageRecord { ImageId = "b", Status = SegmentationImageStatus.Ng },
                ["c"] = new SegmentationImageRecord { ImageId = "c", Status = SegmentationImageStatus.Unlabeled }
            }
        };
        Assert.Equal(2, FlowNodeJobReadiness.CountLabeledSegmentationImages(doc));
        Assert.True(FlowNodeJobReadiness.ShowsJobIcons("segment"));
        Assert.True(FlowNodeJobReadiness.ShowsJobIcons("classify"));
        Assert.False(FlowNodeJobReadiness.ShowsJobIcons("view-converter"));
        Assert.True(FlowNodeJobReadiness.SupportsStripJobs("segment"));
        Assert.False(FlowNodeJobReadiness.SupportsStripJobs("classify"));
    }

    [Fact]
    public void FlowCanvas_KeepsPersistentHost_AndAddsTrainInferActions()
    {
        var main = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "MainWindow.xaml")));
        var hostIdx = main.IndexOf("x:Name=\"SegmentationWorkspaceHost\"", StringComparison.Ordinal);
        var hostTagEnd = main.IndexOf("/>", hostIdx, StringComparison.Ordinal);
        var hostSnippet = main.Substring(hostIdx, hostTagEnd - hostIdx + 2);
        Assert.Contains("Grid.Row=\"2\"", hostSnippet);
        Assert.DoesNotContain("Grid.RowSpan=\"4\"", hostSnippet);
        Assert.Contains("SharedLongOperationProgressPanel", main);
        Assert.DoesNotContain("LongJobBar", main);

        var canvas = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Controls", "FlowCanvasControl.xaml.cs")));
        Assert.Contains("開始訓練", canvas);
        Assert.Contains("執行推論", canvas);
        Assert.Contains("停止", canvas);
        Assert.Contains("PreviewMouseLeftButtonDown", canvas);
        Assert.Contains("HorizontalScrollBarVisibility=\"Auto\"",
            File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Controls", "FlowCanvasControl.xaml"))));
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
}