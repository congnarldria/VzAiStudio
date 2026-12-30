using VzAiStudio.Core.Hardware;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

public sealed class HardwareUsageStatusTests
{
    [Fact]
    public void Sampler_ReadsRealPrivateBytes_AndNeverInventsVramOnCpu()
    {
        var sample = new ProcessHardwareSampler().Sample();
        Assert.NotNull(sample.RamPrivateBytes);
        Assert.True(sample.RamPrivateBytes > 0);
        Assert.NotNull(sample.RamWorkingSetBytes);
        Assert.True(sample.RamWorkingSetBytes > 0);
        Assert.NotNull(sample.SystemRamTotalBytes);
        Assert.True(sample.SystemRamTotalBytes > sample.RamPrivateBytes);

        if (sample.VramState == VramReadState.CpuMode)
        {
            Assert.Null(sample.VramProcessBytes);
            Assert.Equal(HardwareUsageFormatter.CpuModeVramText, HardwareUsageFormatter.FormatVramShort(sample));
        }
        else if (sample.VramState == VramReadState.Unavailable)
        {
            Assert.Null(sample.VramProcessBytes);
            Assert.Equal(HardwareUsageFormatter.UnavailableVramText, HardwareUsageFormatter.FormatVramShort(sample));
            Assert.False(string.IsNullOrWhiteSpace(sample.VramError));
        }
        else
        {
            Assert.NotNull(sample.VramProcessBytes);
            Assert.True(sample.VramProcessBytes >= 0);
        }
    }

    [Fact]
    public void Formatter_CpuModeAndUnavailable_DoNotInventNumbers()
    {
        var cpu = new HardwareUsageSnapshot { VramState = VramReadState.CpuMode, RamPrivateBytes = 50L * 1024 * 1024 };
        Assert.Equal("VRAM —（CPU 模式）", HardwareUsageFormatter.FormatVramShort(cpu));
        Assert.Contains("硬體使用狀態", HardwareUsageFormatter.FormatTooltip(cpu, cpu.RamPrivateBytes, null, null));
        Assert.DoesNotContain("VRAM 0", HardwareUsageFormatter.FormatVramShort(cpu));

        var missing = new HardwareUsageSnapshot
        {
            VramState = VramReadState.Unavailable,
            VramError = "QueryVideoMemoryInfo 失敗。"
        };
        Assert.Equal("VRAM 無法取得", HardwareUsageFormatter.FormatVramShort(missing));
        Assert.Contains("QueryVideoMemoryInfo 失敗。", HardwareUsageFormatter.FormatTooltip(missing, null, null, null));
    }

    [Fact]
    public void Formatter_OverNinetyPercent_UsesCapacity()
    {
        var ramHot = new HardwareUsageSnapshot
        {
            RamPrivateBytes = 95,
            SystemRamTotalBytes = 100
        };
        Assert.True(ramHot.RamOverNinetyPercent);

        var vramHot = new HardwareUsageSnapshot
        {
            VramState = VramReadState.Available,
            VramProcessBytes = 91,
            VramBudgetBytes = 100
        };
        Assert.True(vramHot.VramOverNinetyPercent);

        string ramTip = HardwareUsageFormatter.FormatTooltip(ramHot, ramHot.RamPrivateBytes, null, null);
        Assert.Contains("⚠ 本程式 RAM 已超過系統實體記憶體的 90%。", ramTip);
        Assert.DoesNotContain("提醒：", ramTip);

        string vramTip = HardwareUsageFormatter.FormatTooltip(vramHot, null, null, vramHot.VramProcessBytes);
        Assert.Contains("⚠ 本程序 VRAM 已超過預算或全卡總量的 90%。", vramTip);
        Assert.DoesNotContain("提醒：", vramTip);
    }

    [Fact]
    public void TrainJob_WritesPeakRamToStudioLog()
    {
        using var tmp = new TempWorkspace();
        var logs = new StudioLogService(tmp.Root);
        var monitor = HardwareUsageMonitor.Shared;
        var previous = monitor.LogSink;
        monitor.LogSink = line => logs.Write("資訊", line);
        try
        {
            using (monitor.BeginTrainJob("分割訓練"))
            {
                var block = new byte[2 * 1024 * 1024];
                block[0] = 1;
                monitor.SampleNow();
                GC.KeepAlive(block);
            }

            var entries = logs.Read();
            Assert.Contains(entries, e => e.Message.Contains("硬體使用狀態：分割訓練結束。峰值 RAM", StringComparison.Ordinal));
            Assert.Contains(entries, e => e.Message.Contains("峰值 VRAM", StringComparison.Ordinal));
        }
        finally
        {
            monitor.LogSink = previous;
        }
    }
}
