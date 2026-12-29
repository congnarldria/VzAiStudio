using System.Text.Json;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Deployment;

/// <summary>
/// 預設階段後端：呼叫既有 NativeSegmentationBridge。
/// 缺 DLL 或無 LibTorch 時誠實失敗，絕不產生假遮罩。
/// </summary>
public sealed class NativeVzStageInferenceBackend : IVzStageInferenceBackend
{
    private readonly NativeSegmentationBridge _native;

    /// <summary>使用指定或預設的原生橋接。</summary>
    public NativeVzStageInferenceBackend(NativeSegmentationBridge? native = null)
    {
        _native = native ?? new NativeSegmentationBridge();
    }

    /// <inheritdoc />
    public VzStageInferenceOutput Infer(VzStageInferenceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Image);

        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success)
        {
            return new VzStageInferenceOutput
            {
                Success = false,
                Message = string.IsNullOrWhiteSpace(ready.Message)
                    ? "原生推論引擎尚未就緒，已拒絕產生假結果。"
                    : ready.Message
            };
        }

        if (string.IsNullOrWhiteSpace(request.WeightsPath) || !File.Exists(request.WeightsPath))
        {
            return new VzStageInferenceOutput
            {
                Success = false,
                Message = $"找不到階段「{request.StageId}」的權重檔。"
            };
        }

        // 灰階模型以 1 通道直通；只有彩色模型才展開成 3 通道。
        int declared = request.Stage.InputChannels > 0 ? request.Stage.InputChannels : request.Manifest.InputChannels;
        bool gray = declared == 1 || request.Image.Channels == 1;
        int channels = gray ? 1 : 3;
        var rgb = request.Image.ToRgb();
        byte[] pixels = gray
            ? (request.Image.Channels == 1 ? request.Image.Pixels : rgb.ToGrayscaleBytes())
            : rgb.Rgb;
        int classes = Math.Max(1, request.Manifest.ClassCount);
        var scores = new float[classes * rgb.Width * rgb.Height];
        string json = BuildInferJson(request);
        var call = _native.Infer(json, pixels, rgb.Width, rgb.Height, channels, scores);
        if (!call.Success)
        {
            return new VzStageInferenceOutput
            {
                Success = false,
                Message = string.IsNullOrWhiteSpace(call.Message) ? "原生分割推論失敗。" : call.Message
            };
        }

        var mask = new byte[rgb.Width * rgb.Height];
        var pixelScore = new float[mask.Length];
        int plane = rgb.Width * rgb.Height;
        // 與 Runtime SDK 相同：版本 1 預設類別機率門檻；可改成 argmax。
        bool classThreshold = request.Config.LabelDecisionMode == VzAiStudio.Runtime.VzLabelDecisionMode.ClassProbabilityThreshold;
        const float thresh = 0.5f;
        for (int i = 0; i < plane; i++)
        {
            int best = 0;
            float bestScore = 0;
            if (classThreshold)
            {
                for (int c = 1; c < classes; c++)
                {
                    float s = scores[c * plane + i];
                    if (s >= thresh && s > bestScore)
                    {
                        bestScore = s;
                        best = c;
                    }
                }
            }
            else
            {
                bestScore = scores[i];
                for (int c = 1; c < classes; c++)
                {
                    float s = scores[c * plane + i];
                    if (s > bestScore)
                    {
                        bestScore = s;
                        best = c;
                    }
                }
                if (!(best > 0 && bestScore >= thresh))
                {
                    best = 0;
                    bestScore = scores[i];
                }
            }

            mask[i] = (byte)Math.Clamp(best, 0, 255);
            pixelScore[i] = bestScore;
        }

        double elapsed = 0;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Json) ? "{}" : call.Json);
            if (doc.RootElement.TryGetProperty("elapsedMs", out var e))
                elapsed = e.GetDouble();
        }
        catch (JsonException)
        {
            // 耗時解析失敗不影響遮罩。
        }

        return new VzStageInferenceOutput
        {
            Success = true,
            Message = "原生分割推論完成。",
            ClassMask = mask,
            Scores = pixelScore,
            Width = rgb.Width,
            Height = rgb.Height,
            ElapsedMs = elapsed
        };
    }

    private static string BuildInferJson(VzStageInferenceRequest request)
    {
        var stage = request.Stage;
        var manifest = request.Manifest;
        string backbone = string.IsNullOrWhiteSpace(stage.Backbone) ? manifest.Backbone : stage.Backbone;
        int channels = stage.InputChannels > 0 ? stage.InputChannels : manifest.InputChannels;
        string channelMode = channels <= 1 ? "Gray" : "Color";
        int classes = stage.Classes.Count > 0 ? stage.Classes.Count : Math.Max(1, manifest.ClassCount);
        bool cuda = request.ResolvedDevice == VzDeviceMode.Cuda;
        bool fp16 = cuda && request.UseFp16;
        string device = request.ResolvedDevice switch
        {
            VzDeviceMode.Cuda => "cuda",
            VzDeviceMode.Cpu => "cpu",
            _ => "auto"
        };
        string weights = request.WeightsPath.Replace("\\", "\\\\").Replace("\"", "\\\"");
        int batch = Math.Max(1, request.Config.BatchSize);
        return $$"""
            {
              "weights": "{{weights}}",
              "architecture": "{{Escape(backbone)}}",
              "backbone": "{{Escape(backbone)}}",
              "channelMode": "{{channelMode}}",
              "inferMode": "{{(request.Config.FastDecisionMode ? "FastStart" : "HighPrecision")}}",
              "numClasses": {{classes}},
              "inputWidth": {{request.Config.InputWidth}},
              "inputHeight": {{request.Config.InputHeight}},
              "batchSize": {{batch}},
              "useFp16": {{(fp16 ? "true" : "false")}},
              "stableTransform": {{(request.Config.FastDecisionMode ? "false" : "true")}},
              "preferCuda": {{(cuda ? "true" : "false")}},
              "deviceMode": "{{device}}",
              "cpuThreads": {{HardwareRuntime.Current.Infer.CpuThreads}},
              "gpuIndex": {{request.Config.GpuIndex}}
            }
            """;
    }

    private static string Escape(string s) =>
        (s ?? "").Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
