using System.Text.Json;
using VzAiStudio.Tests;
using Xunit;
using Xunit.Abstractions;

namespace VzAiStudio.HeadlessTests;

/// <summary>
/// 以合成工程實際訓練、匯出 .vzmodel，再用 FlowCli compare 比對工作站與 SDK。
/// 影像寬度涵蓋 4 的倍數與非 4 的倍數，BMP 每列有無補位都要一致。
/// CPU 路徑固定 --device cpu；CUDA 路徑只在 CUDA 可用時執行。
/// </summary>
public sealed class WorkstationSdkParityTests(ITestOutputHelper log)
{
    private static readonly int[] Widths = [780, 781, 782, 658, 659];

    [Theory]
    [InlineData(false, FlowShape.Single)]
    [InlineData(true, FlowShape.Single)]
    [InlineData(false, FlowShape.TwoStage)]
    [InlineData(true, FlowShape.TwoStage)]
    [InlineData(false, FlowShape.LegacyTwoStage)]
    [InlineData(true, FlowShape.LegacyTwoStage)]
    public void 工作站與SDK結果一致(bool color, FlowShape shape) =>
        RunParity(color, shape, "cpu");

    [CudaTheory]
    [InlineData(false, FlowShape.Single)]
    [InlineData(true, FlowShape.Single)]
    [InlineData(false, FlowShape.TwoStage)]
    [InlineData(true, FlowShape.TwoStage)]
    [InlineData(false, FlowShape.LegacyTwoStage)]
    [InlineData(true, FlowShape.LegacyTwoStage)]
    public void 工作站與SDK結果一致_CUDA(bool color, FlowShape shape) =>
        RunParity(color, shape, "cuda");

    private void RunParity(bool color, FlowShape shape, string device)
    {
        SyntheticFlow.RequireNative();
        NativeRuntimeDiag.Write(log.WriteLine);
        log.WriteLine("比對裝置：" + device);
        using var f = SyntheticFlow.Create(color, shape);
        foreach (int w in Widths)
            f.WriteImage($"w{w}.bmp", w, w > 700 ? 582 : 492, w);

        var export = f.ExportCli();
        Assert.True(export.ExitCode == 0, export.Output);
        var compare = f.CompareCli(device);
        log.WriteLine(compare.Output);
        Assert.True(compare.ExitCode == 0, compare.Output);
        Assert.Contains(device == "cuda" ? "cuda" : "cpu", compare.Output, StringComparison.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(f.OutDir, "summary.json")));
        var root = doc.RootElement;
        Assert.Equal(Widths.Length, root.GetProperty("imageCount").GetInt32());
        Assert.Equal(0, root.GetProperty("maxInstanceRectDiff").GetDouble());
        Assert.Equal(0, root.GetProperty("maxDefectRectDiff").GetDouble());
        // IoU 恰為 1 表示遮罩逐像素相同，不只是超過 compare 的 0.99 門檻。
        Assert.Equal(1, root.GetProperty("minMaskIoU").GetDouble());
        foreach (var image in root.GetProperty("images").EnumerateArray())
        {
            Assert.True(image.GetProperty("workstationDefectCount").GetInt32() > 0, "合成影像必須有檢出，否則比對沒有意義。");
            if (shape == FlowShape.TwoStage)
            {
                Assert.Equal(image.GetProperty("sdkInstanceCount").GetInt32(), image.GetProperty("workstationInstanceCount").GetInt32());
                Assert.Equal(3, image.GetProperty("workstationInstanceCount").GetInt32());
            }
        }
    }
}
