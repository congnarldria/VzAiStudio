using System.Diagnostics;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Runtime;

namespace VzAiStudio.Core.Inference;

/// <summary>工作站整條流程對單張影像的推論結果，供無頭比對使用。</summary>
public sealed class WorkstationFlowResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public bool IsOk { get; init; } = true;
    public string DecisionClass { get; init; } = "OK";
    public string DeviceStatusMessage { get; init; } = "";
    public VzDeviceMode ResolvedDevice { get; init; } = VzDeviceMode.Cpu;
    public double TotalElapsedMs { get; init; }
    public List<WorkstationStageTiming> StageTimings { get; init; } = [];
    public List<WorkstationBox> Instances { get; init; } = [];
    public List<WorkstationBox> Defects { get; init; } = [];
}

/// <summary>工作站單一節點耗時。</summary>
public sealed class WorkstationStageTiming
{
    public string NodeId { get; init; } = "";
    public string Name { get; init; } = "";
    public string TypeId { get; init; } = "";
    public double ElapsedMs { get; init; }
}

/// <summary>原圖座標的軸對齊框與可選遮罩。</summary>
public sealed class WorkstationBox
{
    public int Index { get; init; }
    public int InstanceIndex { get; init; } = -1;
    public string ClassName { get; init; } = "";
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public byte[]? Mask { get; init; }
    public int MaskWidth { get; init; }
    public int MaskHeight { get; init; }
}

/// <summary>
/// 以工作站既有路徑跑完整條流程：各節點走 <see cref="OneClickInferenceService"/>，
/// 綜合判定走 <see cref="JudgmentService"/>。不另寫一套推論。
/// </summary>
public sealed class WorkstationFlowRunner
{
    private readonly StudioSession _session;
    private readonly OneClickInferenceService _infer;

    public WorkstationFlowRunner(StudioSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _infer = new OneClickInferenceService(session);
    }

    public WorkstationFlowResult Run(
        OpenProjectState project,
        string imageId,
        RgbImageBuffer image,
        ComputeDeviceMode device,
        int cpuThreads = 1)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(image);
        var probe = new NativeSegmentationBridge().Probe();
        var resolved = HardwareRuntime.ResolveInfer(device, probe.CudaAvailable, requestedFp16: false, cpuThreads);
        string status = resolved.Success
            ? resolved.Message
            : (string.IsNullOrWhiteSpace(resolved.Message) ? "無法解析推論裝置。" : resolved.Message);
        var actual = resolved.Resolved == ComputeDeviceMode.Cuda ? VzDeviceMode.Cuda : VzDeviceMode.Cpu;
        if (!resolved.Success)
        {
            return new WorkstationFlowResult
            {
                Success = false,
                Message = status,
                DeviceStatusMessage = status,
                ResolvedDevice = actual
            };
        }

        using (HardwareRuntime.ForceInfer(device, cpuThreads))
        {
            var total = Stopwatch.StartNew();
            var timings = new List<WorkstationStageTiming>();
            var (ok, order, sortMsg) = FlowGraph.TopologicalSort(project.Flow);
            if (!ok)
                return Fail(sortMsg, status, actual);

            JudgmentEvaluationResult? verdict = null;
            foreach (var nodeId in order)
            {
                var node = FlowGraph.FindNode(project.Flow, nodeId);
                if (node is null)
                    continue;
                if (string.Equals(node.TypeId, ToolRegistry.InputTypeId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(node.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var sw = Stopwatch.StartNew();
                if (string.Equals(node.TypeId, ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var doc = _session.Judgments.LoadOrCreate(project, node.Id);
                        var library = _session.JudgmentFunctions.LoadShared();
                        verdict = _session.Judgments.Evaluate(project, doc, imageId, JudgmentImage.FromRgb(image), library);
                    }
                    catch (Exception ex)
                    {
                        return Fail("綜合判定失敗：" + ex.Message, status, actual);
                    }
                }
                else
                {
                    var call = _infer.InferDecoded(project, node, imageId, imageId, imageId, image, writeProbCache: true);
                    if (!call.Success)
                        return Fail($"節點「{node.DisplayName}」推論失敗：{call.Message}", status, actual);
                }

                timings.Add(new WorkstationStageTiming
                {
                    NodeId = node.Id,
                    Name = node.DisplayName,
                    TypeId = node.TypeId,
                    ElapsedMs = sw.Elapsed.TotalMilliseconds
                });
            }

            var sample = BuildSample(project, imageId, image);
            var instances = CollectInstances(sample);
            var defects = CollectDefects(project, sample, image.Width, image.Height);
            bool isOk;
            string decision;
            if (verdict is not null)
            {
                isOk = IsOkClass(verdict.FinalClass);
                decision = string.IsNullOrWhiteSpace(verdict.FinalClass) ? (isOk ? "OK" : "NG") : verdict.FinalClass;
            }
            else
            {
                isOk = defects.Count == 0;
                decision = isOk ? "OK" : "NG";
            }

            return new WorkstationFlowResult
            {
                Success = true,
                Message = verdict?.Message ?? (isOk ? "未檢出缺陷。" : $"檢出 {defects.Count} 個缺陷。"),
                IsOk = isOk,
                DecisionClass = decision,
                DeviceStatusMessage = status,
                ResolvedDevice = actual,
                TotalElapsedMs = total.Elapsed.TotalMilliseconds,
                StageTimings = timings,
                Instances = instances,
                Defects = defects
            };
        }
    }

    private JudgmentSample BuildSample(OpenProjectState project, string imageId, RgbImageBuffer image)
    {
        var integration = project.Flow.Nodes.FirstOrDefault(n =>
            string.Equals(n.TypeId, ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase));
        if (integration is not null)
        {
            var doc = _session.Judgments.LoadOrCreate(project, integration.Id);
            return _session.Judgments.BuildSample(project, doc, imageId, JudgmentImage.FromRgb(image));
        }

        return JudgmentSampleBuilder.Build(project, project.Flow, imageId, JudgmentImage.FromRgb(image));
    }

    private static List<WorkstationBox> CollectInstances(JudgmentSample sample)
    {
        var list = new List<WorkstationBox>();
        if (sample.HasInstanceFlow && sample.Instances.Count > 0)
        {
            foreach (var inst in sample.Instances.OrderBy(i => i.Y).ThenBy(i => i.X))
            {
                list.Add(new WorkstationBox
                {
                    Index = inst.Index,
                    ClassName = inst.FinalClass,
                    X = (int)Math.Round(inst.X),
                    Y = (int)Math.Round(inst.Y),
                    Width = Math.Max(1, (int)Math.Round(inst.Width)),
                    Height = Math.Max(1, (int)Math.Round(inst.Height))
                });
            }
            return list;
        }

        return list;
    }

    private static List<WorkstationBox> CollectDefects(OpenProjectState project, JudgmentSample sample, int width, int height)
    {
        var list = new List<WorkstationBox>();
        int index = 0;
        foreach (var node in project.Flow.Nodes)
        {
            if (node.TypeId is not ("segment" or "unsuper-segment" or "el-unsuper-segment" or "detection" or "vlm-detection"))
                continue;
            if (FlowNodeRoles.IsLocateTarget(project.RootPath, project.Flow, node))
                continue;
            var built = sample.Resolve(node.Id);
            if (built is null)
                continue;
            foreach (var region in built.Regions.OrderBy(r => r.Y).ThenBy(r => r.X))
            {
                list.Add(new WorkstationBox
                {
                    Index = index++,
                    InstanceIndex = region.InstanceIndex,
                    ClassName = region.ClassName,
                    X = (int)Math.Round(region.X),
                    Y = (int)Math.Round(region.Y),
                    Width = Math.Max(1, (int)Math.Round(region.Width)),
                    Height = Math.Max(1, (int)Math.Round(region.Height)),
                    Mask = Rasterize(region, width, height),
                    MaskWidth = width,
                    MaskHeight = height
                });
            }
        }
        return list;
    }

    private static byte[] Rasterize(JudgmentRegion region, int width, int height)
    {
        var mask = new byte[checked(width * height)];
        foreach (int idx in region.PixelIndices)
        {
            if ((uint)idx < (uint)mask.Length)
                mask[idx] = 255;
        }
        return mask;
    }

    private static WorkstationFlowResult Fail(string message, string status, VzDeviceMode device) => new()
    {
        Success = false,
        Message = message,
        DeviceStatusMessage = status,
        ResolvedDevice = device
    };

    private static bool IsOkClass(string? name) =>
        string.IsNullOrWhiteSpace(name) ||
        name.StartsWith("OK", StringComparison.OrdinalIgnoreCase) ||
        name is "良品" or "合格";
}
