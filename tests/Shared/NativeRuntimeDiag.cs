using System.Text.Json;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Tests;

/// <summary>把實機重跑需要的原生引擎、LibTorch 與訓練曲線診斷寫到測試輸出。</summary>
internal static class NativeRuntimeDiag
{
    public static NativeDeviceProbe ProbeAndPin()
    {
        NativeSegmentationBridge.PreferredNativeDirectory = AppContext.BaseDirectory;
        VzAiStudio.Runtime.VzNativeBridge.PreferredNativeDirectory = AppContext.BaseDirectory;
        var probe = new NativeSegmentationBridge().Probe();
        NativeSegmentationBridge.FillLoadedNative(probe);
        return probe;
    }

    public static void Write(Action<string> write, NativeDeviceProbe? probe = null)
    {
        probe ??= ProbeAndPin();
        write(NativeSegmentationBridge.DescribeLoadedNative());
        write($"LibTorch：版本 {Empty(probe.TorchVersion)}，CUDA 版={(probe.LibTorchHasCuda ? "是" : "否")}，後端={(probe.LibTorchHasCuda ? "CUDA LibTorch 的 CPU/GPU" : "CPU LibTorch（MKL/oneDNN）")}");
        write($"探測：DllLoaded={probe.DllLoaded}，HasLibTorch={probe.HasLibTorch}，CudaAvailable={probe.CudaAvailable}，NvCuda={probe.NvCudaPresent}，resolvedDevice={Empty(probe.ResolvedDevice)}，裝置={Empty(probe.DeviceName)}");
        if (!string.IsNullOrWhiteSpace(probe.Message))
            write("探測訊息：" + probe.Message);
    }

    public static void WriteTrainCurves(Action<string> write, string title, string json)
    {
        write(title);
        if (string.IsNullOrWhiteSpace(json))
        {
            write("  （沒有訓練 JSON）");
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("resolvedDevice", out var rd))
                write("  resolvedDevice=" + rd.GetString());
            if (root.TryGetProperty("deviceMode", out var dm))
                write("  deviceMode=" + dm.GetString());
            if (root.TryGetProperty("device", out var dv))
                write("  device=" + dv.GetString());
            if (!root.TryGetProperty("curves", out var curves) || curves.ValueKind != JsonValueKind.Array)
            {
                write("  （沒有 curves）");
                return;
            }
            foreach (var p in curves.EnumerateArray())
            {
                int epoch = p.TryGetProperty("epoch", out var e) ? e.GetInt32() : 0;
                double loss = p.TryGetProperty("loss", out var l) ? l.GetDouble() : double.NaN;
                string extra = "";
                if (p.TryGetProperty("pixelRecall", out var rec) && rec.ValueKind == JsonValueKind.Number)
                    extra += $" recall {rec.GetDouble():0.######}";
                if (p.TryGetProperty("classIoU", out var iou) && iou.ValueKind == JsonValueKind.Array)
                    extra += " classIoU " + FormatNumberArray(iou);
                if (p.TryGetProperty("classLoss", out var cl) && cl.ValueKind == JsonValueKind.Array)
                    extra += " classLoss " + FormatNumberArray(cl);
                write($"  epoch {epoch} loss {loss:0.######}{extra}");
            }
        }
        catch (JsonException ex)
        {
            write("  無法解析訓練 JSON：" + ex.Message);
        }
    }

    public static bool TryCuda(out string reason)
    {
        var probe = ProbeAndPin();
        if (!probe.DllLoaded)
        {
            reason = "略過 CUDA 測試：原生 DLL 未載入。" + probe.Message;
            return false;
        }
        if (!probe.HasLibTorch)
        {
            reason = "略過 CUDA 測試：原生引擎沒有 LibTorch。" + probe.Message;
            return false;
        }
        if (!probe.LibTorchHasCuda)
        {
            reason = "略過 CUDA 測試：目前載入的是 CPU 版 LibTorch，沒有 CUDA 後端。";
            return false;
        }
        if (!probe.NvCudaPresent)
        {
            reason = "略過 CUDA 測試：找不到 nvcuda.dll，本機沒有 NVIDIA 驅動。";
            return false;
        }
        if (!probe.CudaAvailable)
        {
            reason = "略過 CUDA 測試：CUDA 不可用。" + (string.IsNullOrWhiteSpace(probe.Message) ? "" : probe.Message);
            return false;
        }
        reason = "";
        return true;
    }

    public static string FormatNumberArray(JsonElement array)
    {
        var parts = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            parts.Add(item.ValueKind == JsonValueKind.Number ? item.GetDouble().ToString("0.######") : item.ToString());
        }
        return "[" + string.Join(",", parts) + "]";
    }

    private static string Empty(string? s) => string.IsNullOrWhiteSpace(s) ? "（空白）" : s;
}
