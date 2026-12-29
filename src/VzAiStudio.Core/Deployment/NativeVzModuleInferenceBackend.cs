using System.Text.Json;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Deployment;

/// <summary>
/// 八大原生模組的預設推論後端。缺 DLL 或無 LibTorch 時誠實失敗，不產生假結果。
/// 灰階模型以 1 通道直通，不強制轉 3 通道。
/// </summary>
public sealed class NativeVzModuleInferenceBackend : IVzModuleInferenceBackend
{
    private readonly NativeSegmentationBridge _native;

    /// <summary>使用指定或預設原生橋接。</summary>
    public NativeVzModuleInferenceBackend(NativeSegmentationBridge? native = null)
    {
        _native = native ?? new NativeSegmentationBridge();
    }

    /// <inheritdoc />
    public VzModuleInferenceOutput Infer(VzStageInferenceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Image);

        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success)
        {
            return Fail(string.IsNullOrWhiteSpace(ready.Message)
                ? "原生推論引擎尚未就緒，已拒絕產生假結果。"
                : ready.Message);
        }

        if (string.IsNullOrWhiteSpace(request.WeightsPath) || !File.Exists(request.WeightsPath))
            return Fail($"找不到階段「{request.StageId}」的權重檔。");

        int channels = ResolveChannels(request);
        byte[] pixels = channels == 1
            ? (request.Image.Channels == 1 ? request.Image.Pixels : request.Image.ToRgb().ToGrayscaleBytes())
            : request.Image.ToRgb().Rgb;

        string json = BuildInferJson(request, channels);
        NativeCallResult call = request.Stage.Kind switch
        {
            VzPipelineStageKind.Detection => _native.InferDetection(json, pixels, request.Image.Width, request.Image.Height, channels),
            VzPipelineStageKind.Classification => InferClassification(request, json, pixels, channels),
            VzPipelineStageKind.Location or VzPipelineStageKind.AssemblyCheck =>
                _native.InferLocation(json, pixels, request.Image.Width, request.Image.Height, channels),
            VzPipelineStageKind.Ocr => _native.InferOcr(json, pixels, request.Image.Width, request.Image.Height, channels),
            VzPipelineStageKind.UnsupervisedSegmentation => InferUnsuperSeg(request, json, pixels, channels),
            VzPipelineStageKind.UnsupervisedAnomaly => InferUnsuperCls(request, json, pixels, channels),
            _ => new NativeCallResult { Success = false, Message = $"不支援的模組階段：{request.Stage.Kind}" }
        };

        if (!call.Success)
            return Fail(string.IsNullOrWhiteSpace(call.Message) ? "原生模組推論失敗。" : call.Message);

        return ParseOutput(request, call);
    }

    private NativeCallResult InferClassification(VzStageInferenceRequest request, string json, byte[] pixels, int channels)
    {
        var cam = new float[request.Image.Width * request.Image.Height];
        return _native.InferClassification(json, pixels, request.Image.Width, request.Image.Height, channels, cam);
    }

    private NativeCallResult InferUnsuperSeg(VzStageInferenceRequest request, string json, byte[] pixels, int channels)
    {
        var scores = new float[request.Image.Width * request.Image.Height];
        return _native.InferUnsuperSeg(json, pixels, request.Image.Width, request.Image.Height, channels, scores);
    }

    private NativeCallResult InferUnsuperCls(VzStageInferenceRequest request, string json, byte[] pixels, int channels)
    {
        var scores = new float[request.Image.Width * request.Image.Height];
        return _native.InferUnsuperCls(json, pixels, request.Image.Width, request.Image.Height, channels, scores);
    }

    private static int ResolveChannels(VzStageInferenceRequest request)
    {
        int declared = request.Stage.InputChannels > 0 ? request.Stage.InputChannels : request.Manifest.InputChannels;
        if (declared == 1 || request.Image.Channels == 1)
            return 1;
        return 3;
    }

    private static string BuildInferJson(VzStageInferenceRequest request, int channels)
    {
        string device = request.ResolvedDevice switch
        {
            VzDeviceMode.Cuda => "cuda",
            VzDeviceMode.Cpu => "cpu",
            _ => "auto"
        };
        string weights = request.WeightsPath.Replace("\\", "\\\\").Replace("\"", "\\\"");
        string channelMode = channels == 1 ? "Gray" : "Color";
        int classes = request.Stage.Classes.Count > 0 ? request.Stage.Classes.Count : Math.Max(1, request.Manifest.ClassCount);
        return $$"""
            {
              "weights": "{{weights}}",
              "architecture": "{{request.Stage.Backbone}}",
              "channelMode": "{{channelMode}}",
              "numClasses": {{classes}},
              "inputWidth": {{request.Config.InputWidth}},
              "inputHeight": {{request.Config.InputHeight}},
              "deviceMode": "{{device}}",
              "cpuThreads": {{HardwareRuntime.Current.Infer.CpuThreads}},
              "scoreFloor": 0.3
            }
            """;
    }

    private static VzModuleInferenceOutput ParseOutput(VzStageInferenceRequest request, NativeCallResult call)
    {
        var output = new VzModuleInferenceOutput
        {
            Success = true,
            Message = call.Message,
            Json = call.Json ?? "",
            Verdict = "OK"
        };

        try
        {
            using var doc = JsonDocument.Parse(SanitizeNativeJson(call.Json));
            var root = doc.RootElement;
            if (root.TryGetProperty("elapsedMs", out var e) && e.ValueKind == JsonValueKind.Number)
                output.ElapsedMs = e.GetDouble();

            if (request.Stage.Kind == VzPipelineStageKind.Classification)
            {
                int classId = root.TryGetProperty("classId", out var cid) ? cid.GetInt32() : 0;
                string name = root.TryGetProperty("className", out var cn) ? cn.GetString() ?? "" : "";
                bool ng = name.Contains("NG", StringComparison.OrdinalIgnoreCase) || classId > 1;
                output.Verdict = ng ? "NG" : "OK";
                output.Regions.Add(new VzDefectRegion
                {
                    ClassId = classId,
                    ClassName = string.IsNullOrWhiteSpace(name) ? (ng ? "NG" : "OK") : name,
                    Score = root.TryGetProperty("confidence", out var cf) ? cf.GetDouble() : 1,
                    Area = request.Image.Width * request.Image.Height
                });
            }
            else if (request.Stage.Kind is VzPipelineStageKind.UnsupervisedAnomaly or VzPipelineStageKind.UnsupervisedSegmentation)
            {
                bool ng = (root.TryGetProperty("isNg", out var n) && n.ValueKind == JsonValueKind.True) ||
                          (root.TryGetProperty("judgment", out var j) && string.Equals(j.GetString(), "NG", StringComparison.OrdinalIgnoreCase));
                output.Verdict = ng ? "NG" : "OK";
            }
            else
            {
                CollectBoxes(root, output);
                output.Verdict = output.Regions.Count > 0 ? "NG" : "OK";
                if (request.Stage.Kind == VzPipelineStageKind.Ocr)
                    output.Verdict = output.Regions.Count > 0 ? "OK" : "NG";
                if (request.Stage.Kind is VzPipelineStageKind.Location or VzPipelineStageKind.AssemblyCheck)
                    output.Verdict = output.Regions.Count > 0 ? "OK" : "NG";
            }
        }
        catch (JsonException)
        {
            output.Message = "原生推論成功，但回傳 JSON 無法解析。";
        }

        return output;
    }

    private static void CollectBoxes(JsonElement root, VzModuleInferenceOutput output)
    {
        foreach (var name in new[] { "boxes", "points", "keypoints", "chars" })
        {
            if (!root.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                double Num(string a, string b, double fallback)
                {
                    if (item.TryGetProperty(a, out var va) && va.ValueKind == JsonValueKind.Number) return va.GetDouble();
                    if (item.TryGetProperty(b, out var vb) && vb.ValueKind == JsonValueKind.Number) return vb.GetDouble();
                    return fallback;
                }

                output.Regions.Add(new VzDefectRegion
                {
                    ClassId = (int)Num("classId", "id", 1),
                    ClassName = item.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "",
                    X = Num("x", "cx", 0),
                    Y = Num("y", "cy", 0),
                    Width = Num("w", "width", 1),
                    Height = Num("h", "height", 1),
                    Score = Num("score", "confidence", 1),
                    Area = Math.Max(1, Num("w", "width", 1) * Num("h", "height", 1))
                });
            }
        }
    }

    /// <summary>把原生 JSON 中的 NaN／Infinity 換成 0，避免 System.Text.Json 解析失敗。</summary>
    private static string SanitizeNativeJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return "{}";
        return json
            .Replace(": -nan", ": 0", StringComparison.OrdinalIgnoreCase)
            .Replace(": nan", ": 0", StringComparison.OrdinalIgnoreCase)
            .Replace(": -inf", ": 0", StringComparison.OrdinalIgnoreCase)
            .Replace(": inf", ": 0", StringComparison.OrdinalIgnoreCase)
            .Replace(":-nan", ":0", StringComparison.OrdinalIgnoreCase)
            .Replace(":nan", ":0", StringComparison.OrdinalIgnoreCase)
            .Replace(":-inf", ":0", StringComparison.OrdinalIgnoreCase)
            .Replace(":inf", ":0", StringComparison.OrdinalIgnoreCase);
    }

    private static VzModuleInferenceOutput Fail(string message) => new()
    {
        Success = false,
        Message = message
    };
}
