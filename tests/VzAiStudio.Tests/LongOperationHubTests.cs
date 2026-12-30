using VzAiStudio.App.Services;
using VzAiStudio.Core.Training;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>長時間作業進度中樞：取消、進度回報、重複啟動防護。</summary>
public sealed class LongOperationHubTests
{
    [Fact]
    public void 重複啟動會被拒絕_結束後可再次啟動()
    {
        var hub = new LongOperationHub();
        Assert.True(hub.TryBegin("測試作業", "開始", out var token));
        Assert.True(hub.HasActiveOperation);
        Assert.False(hub.TryBegin("另一個作業", "開始", out _));
        hub.Finish("完成", "完成");
        Assert.False(hub.HasActiveOperation);
        Assert.True(hub.TryBegin("再次啟動", "開始", out _));
        hub.Finish("完成", "完成");
        Assert.False(token.IsCancellationRequested);
    }

    [Fact]
    public void 停止會取消權杖且結束後狀態乾淨()
    {
        var hub = new LongOperationHub();
        Assert.True(hub.TryBegin("訓練", "正在訓練", out var token));
        hub.RequestStop();
        Assert.True(token.IsCancellationRequested);
        hub.Finish("已停止", "訓練已停止。已保留最後一個完整輪次的檢查點。");
        Assert.False(hub.HasActiveOperation);
        Assert.False(hub.IsRunning);
        Assert.True(hub.TryBegin("訓練", "再次訓練", out var token2));
        Assert.False(token2.IsCancellationRequested);
        hub.Finish("完成", "完成");
    }

    [Fact]
    public void 進度回報使用真實完成量且資料不足時顯示估算中()
    {
        var hub = new LongOperationHub();
        Assert.True(hub.TryBegin("推理", "正在推理", out _));
        hub.Report("正在推理 影像 0/451", 0, 451, "影像 0/451", force: true);
        Assert.Equal("0%", hub.PercentText);
        Assert.Contains("估算中", hub.RemainingText);
        hub.Report("正在推理 影像 120/451：a.bmp", 120, 451, "影像 120/451", force: true);
        Assert.Equal(120.0 / 451.0 * 100.0, hub.Percent, 3);
        Assert.Equal("影像 120/451", hub.CountText);
        Assert.Contains("正在推理 影像 120/451", hub.StatusText);
        hub.Report("正在匯出模型", 0, 0, "", force: true);
        Assert.True(hub.IsIndeterminate);
        Assert.Equal("總量未知", hub.PercentText);
        hub.Finish("完成", "完成");
        Assert.Equal("100%", hub.PercentText);
    }

    [Fact]
    public void 剩餘時間文字格式為繁中()
    {
        Assert.Equal("預估剩餘：估算中…", LongOperationHub.BuildRemainingText(0, 10, TimeSpan.FromSeconds(5), false));
        Assert.Equal("預估剩餘約 2 分 30 秒", LongOperationHub.BuildRemainingText(5, 10, TimeSpan.FromSeconds(150), false));
        Assert.Contains("無法估算", LongOperationHub.BuildRemainingText(1, 0, TimeSpan.FromSeconds(5), true));
        Assert.Equal("45 秒", LongOperationHub.FormatDuration(TimeSpan.FromSeconds(45)));
    }

    [Fact]
    public void 原生批次進度JSON可解析且整輪進度不當成批次()
    {
        var batch = NativeTrainProgress.Parse(3, 50, 0.2, 0, 0, "{\"kind\":\"batch\",\"epoch\":3,\"batch\":4,\"batches\":8,\"loss\":0.2}");
        Assert.True(batch.IsBatch);
        Assert.Equal(4, batch.Batch);
        Assert.Equal(8, batch.Batches);
        Assert.Equal(0.5, batch.EpochFraction, 3);
        var epoch = NativeTrainProgress.Parse(3, 50, 0.2, 0.9, 0.8, "{\"epoch\":3,\"loss\":0.2}");
        Assert.False(epoch.IsBatch);
    }
}
