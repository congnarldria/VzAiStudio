using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>
/// 原生訓練／推論進度寫入 studio.log：節流、格式、詳細 batch 開關。
/// </summary>
public sealed class NativeProgressLogTests : IDisposable
{
    public NativeProgressLogTests()
    {
        NativeProgressLog.DetailedBatchProgressOverride = true;
        NativeProgressLog.TestWriter = null;
    }

    public void Dispose()
    {
        NativeProgressLog.DetailedBatchProgressOverride = null;
        NativeProgressLog.TestWriter = null;
    }

    [Fact]
    public void Throttle_RequiresBothTwoSecondsAndBatchStride()
    {
        var throttle = new NativeProgressThrottle(TimeSpan.FromSeconds(2), batchStride: 10);
        var t0 = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

        Assert.True(throttle.ShouldLog(t0, 1));
        Assert.False(throttle.ShouldLog(t0.AddSeconds(0.5), 2));
        Assert.False(throttle.ShouldLog(t0.AddSeconds(2.1), 5));
        Assert.True(throttle.ShouldLog(t0.AddSeconds(2.1), 11));
        Assert.False(throttle.ShouldLog(t0.AddSeconds(3.0), 21));
        Assert.True(throttle.ShouldLog(t0.AddSeconds(4.2), 21));
    }

    [Fact]
    public void Formatter_EpochLineContainsRequiredFields()
    {
        var context = new NativeProgressLogContext
        {
            OperationName = "分割訓練",
            NodeId = "segment-1",
            NodeName = "牙傷分割",
            DeviceText = "CUDA"
        };
        var progress = NativeTrainProgress.Parse(
            3, 50, 0.1234, 0.91, 0.88,
            """{"epoch":3,"loss":0.1234,"pixelRecall":0.91,"pixelPrecision":0.88,"learningRate":0.001,"valDice":0.9,"elapsedMs":12300}""");

        string line = NativeProgressLogFormatter.FormatEpoch(
            context, progress, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(580));

        Assert.Contains("分割訓練「牙傷分割」", line);
        Assert.Contains("第 3/50 輪結束", line);
        Assert.Contains("Loss=0.1234", line);
        Assert.Contains("Dice=0.9", line);
        Assert.Contains("學習率=0.001", line);
        Assert.Contains("耗時", line);
        Assert.Contains("預估剩餘", line);
        Assert.Contains("裝置 CUDA", line);
    }

    [Fact]
    public void Formatter_ClassificationUsesAccuracy()
    {
        var context = new NativeProgressLogContext
        {
            OperationName = "分類訓練",
            NodeName = "瑕疵分類",
            DeviceText = "CPU"
        };
        var progress = NativeTrainProgress.Parse(2, 10, 0.4, 0.85, 0.15, """{"epoch":2,"loss":0.4,"accuracy":0.85}""");
        string line = NativeProgressLogFormatter.FormatEpoch(context, progress, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(32));
        Assert.Contains("準確率=0.85", line);
        Assert.Contains("裝置 CPU", line);
        Assert.DoesNotContain("Dice=", line);
    }

    [Fact]
    public void Session_LogsEveryEpochAndThrottlesBatch_AndHonorsSwitch()
    {
        var lines = new List<string>();
        NativeProgressLog.TestWriter = (_, message) => lines.Add(message);
        NativeProgressLog.DetailedBatchProgressOverride = true;

        var device = new ComputeDeviceDecision
        {
            Success = true,
            Requested = ComputeDeviceMode.Auto,
            Resolved = ComputeDeviceMode.Cpu,
            Message = ComputeDeviceSelector.AutoFallbackMessage
        };

        using (var session = NativeProgressLog.Begin("分割訓練", "segment-1", "牙傷分割", device))
        {
            NativeProgressLog.ReportNative(1, 4, 0.5, 0.1, 0.1, """{"kind":"batch","epoch":1,"batch":1,"batches":40,"loss":0.5}""");
            NativeProgressLog.ReportNative(1, 4, 0.4, 0.1, 0.1, """{"kind":"batch","epoch":1,"batch":2,"batches":40,"loss":0.4}""");
            NativeProgressLog.ReportNative(1, 4, 0.3, 0.7, 0.6, """{"epoch":1,"loss":0.3,"pixelRecall":0.7,"pixelPrecision":0.6,"learningRate":0.001}""");
            session.Complete("完成", "訓練完成。");
        }

        Assert.Contains(lines, l => l.Contains("開始"));
        Assert.Contains(lines, l => l.Contains("回退 CPU"));
        Assert.Contains(lines, l => l.Contains("第 1/4 輪結束"));
        Assert.Contains(lines, l => l.Contains("訓練完成"));
        Assert.Equal(1, lines.Count(l => l.Contains("批次")));

        lines.Clear();
        NativeProgressLog.DetailedBatchProgressOverride = false;
        using (var session = NativeProgressLog.Begin("分割訓練", "segment-1", "牙傷分割", device))
        {
            NativeProgressLog.ReportNative(1, 4, 0.5, 0.1, 0.1, """{"kind":"batch","epoch":1,"batch":1,"batches":40,"loss":0.5}""");
            NativeProgressLog.ReportNative(1, 4, 0.3, 0.7, 0.6, """{"epoch":1,"loss":0.3,"learningRate":0.001}""");
            session.Complete("已停止", "訓練已停止。");
        }

        Assert.DoesNotContain(lines, l => l.Contains("批次"));
        Assert.Contains(lines, l => l.Contains("第 1/4 輪結束"));
        Assert.Contains(lines, l => l.Contains("訓練已停止"));
    }

    [Fact]
    public void Preferences_DefaultEnablesDetailedBatchProgress()
    {
        var pref = new StudioPreferencesDocument();
        Assert.True(pref.LogDetailedBatchProgress);

        var root = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var service = new StudioPreferencesService(root);
            service.SavePreferences(new StudioPreferencesDocument { LogDetailedBatchProgress = false });
            Assert.False(service.LoadPreferences().LogDetailedBatchProgress);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void AsyncQueue_WritesToStudioLogAndRotationStillWorks()
    {
        var root = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var log = new StudioLogService(root, maxBytes: 400, keepFiles: 5);
            var queue = new StudioLogAsyncQueue(() => log);
            for (int i = 0; i < 80; i++)
                queue.Enqueue("資訊", "輪替測試訊息 " + i + " " + new string('x', 40));

            Assert.True(queue.Flush(TimeSpan.FromSeconds(5)));
            Assert.True(File.Exists(log.FilePath));
            Assert.True(File.Exists(log.FilePath + ".1"));
            for (int i = 1; i <= 5; i++)
                Assert.True(File.Exists(log.FilePath + "." + i), "缺少 studio.log." + i);
            Assert.False(File.Exists(log.FilePath + ".6"));
            Assert.Contains("輪替測試訊息 79", File.ReadAllText(log.FilePath));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
