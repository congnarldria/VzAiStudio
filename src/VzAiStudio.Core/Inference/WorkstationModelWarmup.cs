using System.Diagnostics;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Templates;
using VzAiStudio.Core.Training;
using VzAiStudio.Runtime;

namespace VzAiStudio.Core.Inference;

/// <summary>工作站載入模型時的逐段預熱。不依賴真實圖片，後段直接用黑圖，避免第一段找不到工件。</summary>
public static class WorkstationModelWarmup
{
    private static readonly object Gate = new();
    private static readonly HashSet<string> Done = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>預熱工程內已訓練的分割模型。失敗只記 log，不阻止開啟工程。</summary>
    public static VzWarmupResult WarmupProject(StudioSession session, OpenProjectState project, ComputeDeviceMode device = ComputeDeviceMode.Auto)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        string key = project.RootPath + "|" + device;
        lock (Gate)
        {
            if (!Done.Add(key))
                return new VzWarmupResult { Skipped = true, Message = "此工程已預熱過。" };
        }

        var result = new VzWarmupResult();
        var options = ProjectWarmupStore.LoadOptions(project.RootPath);
        if (!options.Enabled)
        {
            result.Skipped = true;
            result.Message = "此工程已關閉預熱。";
            session.Logs.Info(result.Message);
            return result;
        }
        var total = Stopwatch.StartNew();
        try
        {
            var probe = session.Training.Native.Probe();
            if (!probe.HasLibTorch)
            {
                result.Skipped = true;
                result.Message = "沒有可用的原生引擎，略過工作站預熱。";
                return result;
            }

            using (HardwareRuntime.ForceInfer(device, 1))
            {
                foreach (var node in project.Flow.Nodes.Where(n => n.Enabled && n.TypeId == "segment"))
                {
                    var meta = session.Training.TryLoadMeta(project.RootPath, node.Id);
                    var weights = SegmentationTrainingService.WeightsPath(project.RootPath, node.Id);
                    if (meta is null || !File.Exists(weights)) continue;

                    int w = meta.InputWidth > 0 ? meta.InputWidth : 96;
                    int h = meta.InputHeight > 0 ? meta.InputHeight : 96;
                    int ch = string.Equals(meta.ChannelMode, "Gray", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(meta.ChannelMode, "Grayscale", StringComparison.OrdinalIgnoreCase) ? 1 : 3;
                    var infer = session.Training.LoadThresholdsOrDefault(project.RootPath, node.Id);
                    foreach (var size in WarmupSizes(w, h))
                    {
                        var one = WarmupNode(session, project, node.Id, size.W, size.H, ch, infer, options);
                        result.Stages.Add(one);
                        result.TotalRuns += one.Runs;
                        result.LastMs = one.LastMs;
                    }
                }
            }

            result.Ran = result.TotalRuns > 0;
            result.Skipped = result.TotalRuns == 0;
            total.Stop();
            result.ElapsedMs = total.Elapsed.TotalMilliseconds;
            result.Message = result.Ran
                ? $"工作站預熱完成：次數 {result.TotalRuns}，總耗時 {result.ElapsedMs:F1} ms，最後一次 {result.LastMs:F1} ms。"
                : "工程內沒有可預熱的分割權重。";
            session.Logs.Info(result.Message);
            return result;
        }
        catch (Exception ex)
        {
            result.Message = "工作站預熱失敗：" + ex.Message;
            session.Logs.Write("警告", result.Message);
            return result;
        }
    }

    /// <summary>測試可清掉已預熱紀錄。</summary>
    internal static void ResetForTests()
    {
        lock (Gate) Done.Clear();
    }

    private static List<(int W, int H)> WarmupSizes(int trainW, int trainH) =>
    [
        (trainW, trainH),
        (trainW + 17, trainH + 9),
        (Math.Max(32, trainW - 13), Math.Max(32, trainH - 7))
    ];

    private static VzWarmupStageResult WarmupNode(
        StudioSession session, OpenProjectState project, string nodeId,
        int width, int height, int channels, SegmentationInferConfig infer, VzWarmupOptions options)
    {
        options.Clamp();
        var times = new List<double>();
        var swAll = Stopwatch.StartNew();
        bool stable = false;
        var black = new byte[width * height * channels];
        for (int i = 0; i < options.MaxRuns; i++)
        {
            var sw = Stopwatch.StartNew();
            var call = session.Training.InferImage(project, nodeId, "__vz_warmup_" + nodeId + "_" + width + "x" + height, black, width, height, channels, infer, writeProbCache: false);
            sw.Stop();
            if (!call.Success)
                throw new InvalidOperationException(call.Message);
            times.Add(sw.Elapsed.TotalMilliseconds);
            if (times.Count >= options.MinRuns && times.Count >= 2)
            {
                double a = times[^2], b = times[^1];
                double denom = Math.Max(0.001, Math.Max(a, b));
                if (Math.Abs(a - b) / denom <= options.StableRatio)
                {
                    stable = true;
                    break;
                }
            }
        }
        swAll.Stop();
        return new VzWarmupStageResult
        {
            StageId = nodeId,
            StageName = nodeId,
            Width = width,
            Height = height,
            Batch = 1,
            Runs = times.Count,
            ElapsedMs = swAll.Elapsed.TotalMilliseconds,
            LastMs = times.Count == 0 ? 0 : times[^1],
            Stable = stable
        };
    }
}
