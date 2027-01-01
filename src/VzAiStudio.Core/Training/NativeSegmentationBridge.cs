using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Hardware;
using VzAiStudio.Runtime.Pipeline;

namespace VzAiStudio.Core.Training;

/// <summary>
/// 呼叫唯一原生 DLL VzAiStudio.Native。缺 DLL 或無 LibTorch 時誠實回報，絕不產生假訓練結果。
/// </summary>
public sealed class NativeSegmentationBridge
{
    public const string DllName = "VzAiStudio.Native";
    private static readonly object Gate = new();
    private static bool _resolverSet;
    private static string? _preferredNativeDirectory;

    /// <summary>
    /// 二次開發可指定原生 DLL 搜尋目錄。未設定時仍搜尋執行目錄與 VZ_LIBTORCH_DIR。
    /// </summary>
    public static string? PreferredNativeDirectory
    {
        get
        {
            lock (Gate)
                return _preferredNativeDirectory;
        }
        set
        {
            lock (Gate)
                _preferredNativeDirectory = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
    }

    public NativeSegmentationBridge()
    {
        EnsureResolver();
    }

    public NativeDeviceProbe Probe()
    {
        var probe = new NativeDeviceProbe();
        try
        {
            EnsureResolver();
            int rc = Native.vz_probe_device(out var ptr);
            var json = PtrToStringAndFree(ptr);
            if (rc != 0)
            {
                probe.DllLoaded = true;
                probe.HasLibTorch = false;
                probe.Message = ReadLastError() ?? "探測原生裝置失敗。";
                FillLoadedNative(probe);
                return probe;
            }

            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            var root = doc.RootElement;
            probe.DllLoaded = true;
            probe.HasLibTorch = root.TryGetProperty("hasLibTorch", out var h) && h.GetBoolean();
            probe.TorchVersion = root.TryGetProperty("torchVersion", out var v) ? v.GetString() ?? "" : "";
            probe.CudaAvailable = root.TryGetProperty("cudaAvailable", out var c) && c.GetBoolean();
            probe.DeviceCount = root.TryGetProperty("deviceCount", out var d) ? d.GetInt32() : 0;
            probe.DeviceName = root.TryGetProperty("deviceName", out var n) ? n.GetString() ?? "" : "";
            probe.VramTotalMb = root.TryGetProperty("vramTotalMb", out var vt) ? vt.GetDouble() : 0;
            probe.VramFreeMb = root.TryGetProperty("vramFreeMb", out var vf) ? vf.GetDouble() : 0;
            probe.Message = root.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
            probe.LibTorchHasCuda = root.TryGetProperty("libtorchHasCuda", out var hc) && hc.GetBoolean();
            probe.SupportsPatchCore = root.TryGetProperty("supportsPatchCore", out var spc) && spc.GetBoolean();
            probe.SupportsEfficientAd = root.TryGetProperty("supportsEfficientAd", out var sea) && sea.GetBoolean();
            probe.ResolvedDevice = root.TryGetProperty("resolvedDevice", out var rd) ? rd.GetString() ?? "" : "";
            probe.NvCudaPresent = IsNvCudaPresent();
            FillLoadedNative(probe);
            if (!probe.HasLibTorch && string.IsNullOrWhiteSpace(probe.Message))
                probe.Message = "已載入 VzAiStudio.Native，但未連結 LibTorch，無法訓練或推理。";
            if (probe.HasLibTorch && !probe.CudaAvailable)
            {
                if (!probe.NvCudaPresent && probe.LibTorchHasCuda)
                    probe.Message = "已載入 CUDA 版 LibTorch，但找不到 nvcuda.dll（沒有 NVIDIA 驅動）。Auto 會改用 CPU；無顯卡電腦建議部署 CPU-only LibTorch。";
                else if (string.IsNullOrWhiteSpace(probe.Message) || probe.Message.Contains("CPU", StringComparison.Ordinal))
                    probe.Message = ComputeDeviceSelector.AutoFallbackMessage;
            }

            return probe;
        }
        catch (DllNotFoundException ex)
        {
            probe.DllLoaded = false;
            probe.HasLibTorch = false;
            probe.NvCudaPresent = IsNvCudaPresent();
            probe.Message = DescribeLoadFailure(ex);
            probe.LoadFailureKind = ClassifyLoadFailure();
            FillLoadedNative(probe);
            return probe;
        }
        catch (Exception ex)
        {
            probe.DllLoaded = false;
            probe.HasLibTorch = false;
            probe.NvCudaPresent = IsNvCudaPresent();
            probe.LoadFailureKind = ClassifyLoadFailure();
            probe.Message = "載入原生引擎失敗：" + ex.Message + "。" + DescribeLoadFailure(ex);
            FillLoadedNative(probe);
            return probe;
        }
    }

    public int CloneFromBlob(IntPtr ptr, int width, int height, int stride, int channels, byte[] output)
    {
        EnsureResolver();
        return Native.vz_clone_from_blob(ptr, width, height, stride, channels, output, output.Length);
    }

    public NativeCallResult EnsureReadyForCompute()
    {
        var probe = Probe();
        if (!probe.DllLoaded)
            return new NativeCallResult { Success = false, Message = probe.Message };
        if (!probe.HasLibTorch)
            return new NativeCallResult { Success = false, Message = string.IsNullOrWhiteSpace(probe.Message) ? "目前沒有 LibTorch，已拒絕產生假訓練結果。" : probe.Message };
        return new NativeCallResult { Success = true, Message = probe.Message, Json = "" };
    }

    public NativeCallResult Train(
        string configJson,
        string samplesJson,
        string outputDir,
        Func<bool>? shouldStop,
        Action<int, int, double, double, double>? progress,
        Action<NativeTrainProgress>? detailedProgress = null)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;

        using var hwJob = HardwareUsageMonitor.Shared.BeginTrainJob("分割訓練");
        var stop = new int[1];
        if (shouldStop?.Invoke() == true)
            stop[0] = 1;
        Native.vz_progress_cb? cb = null;
        if (progress is not null || shouldStop is not null || detailedProgress is not null || NativeProgressLog.HasActiveSession)
        {
            cb = (epoch, total, loss, recall, precision, json, user) =>
            {
                string text = json == IntPtr.Zero ? "" : (System.Runtime.InteropServices.Marshal.PtrToStringUTF8(json) ?? "");
                // 回呼執行緒只把進度交給記錄器入列，不在這裡寫檔。
                NativeProgressLog.ReportNative(epoch, total, loss, recall, precision, text);
                progress?.Invoke(epoch, total, loss, recall, precision);
                if (detailedProgress is not null)
                    detailedProgress(NativeTrainProgress.Parse(epoch, total, loss, recall, precision, text));
                if (shouldStop?.Invoke() == true)
                    stop[0] = 1;
            };
        }

        using var cts = new CancellationTokenSource();
        var watcher = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                if (shouldStop?.Invoke() == true)
                {
                    stop[0] = 1;
                    break;
                }

                Thread.Sleep(10);
            }
        });

        try
        {
            int rc = Native.vz_train_segmentation(configJson, samplesJson, outputDir, stop, cb, IntPtr.Zero, out var ptr);
            var json = PtrToStringAndFree(ptr);
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "訓練失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = BuildTrainSuccessMessage("訓練", json), Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫原生訓練失敗：" + ex.Message };
        }
        finally
        {
            cts.Cancel();
            try { watcher.Wait(200); } catch { /* 忽略 */ }
        }
    }

    /// <summary>以給定 logits 計算分割損失，供類別權重與舊版一致性測試使用。</summary>
    public NativeCallResult EvalSegmentationLoss(string configJson, float[] logits, int batch, int classes, int height, int width, int[] labels)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        try
        {
            int rc = Native.vz_eval_segmentation_loss(configJson, logits, batch, classes, height, width, labels, out var ptr);
            var json = PtrToStringAndFree(ptr);
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "分割損失評估失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "分割損失評估完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫原生分割損失評估失敗：" + ex.Message };
        }
    }

    public NativeCallResult Infer(string configJson, byte[] image, int width, int height, int channels, float[] outProb)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        HardwareUsageMonitor.Shared.NoteInferenceStarting();
        try
        {
            int rc = Native.vz_infer_segmentation(configJson, image, width, height, channels, outProb, outProb.Length, out var ptr);
            var json = VzJsonSafe.Sanitize(PtrToStringAndFree(ptr));
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "推理失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "推理完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫原生推理失敗：" + ex.Message };
        }
        finally
        {
            HardwareUsageMonitor.Shared.NoteInferenceFinished();
        }
    }

    /// <summary>
    /// 批次分割推理：將 batchCount 張同尺寸影像（連續排列）一次送入裝置前向計算。
    /// 若 outProbs 為 null，原生層將以極速判定模式執行並於 JSON 回傳 OK/NG 與缺陷面積／外接框。
    /// </summary>
    public NativeCallResult InferBatch(string configJson, byte[] images, int batchCount, int width, int height, int channels, float[]? outProbs)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        HardwareUsageMonitor.Shared.NoteInferenceStarting();
        try
        {
            int rc = Native.vz_infer_segmentation_batch(
                configJson,
                images,
                batchCount,
                width,
                height,
                channels,
                outProbs,
                outProbs?.Length ?? 0,
                out var ptr);
            var json = VzJsonSafe.Sanitize(PtrToStringAndFree(ptr));
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "批次推理失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "批次推理完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫原生批次推理失敗：" + ex.Message };
        }
        finally
        {
            HardwareUsageMonitor.Shared.NoteInferenceFinished();
        }
    }

    /// <summary>
    /// 極速判定模式分割推理：僅在 GPU/CPU 端計算 OK/NG、缺陷面積與外接框，不拷貝 float32 機率熱圖。
    /// </summary>
    public NativeCallResult InferFast(string configJson, byte[] image, int width, int height, int channels)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        HardwareUsageMonitor.Shared.NoteInferenceStarting();
        try
        {
            int rc = Native.vz_infer_segmentation_fast(configJson, image, width, height, channels, out var ptr);
            var json = VzJsonSafe.Sanitize(PtrToStringAndFree(ptr));
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "極速判定推理失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "極速判定推理完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫原生極速判定推理失敗：" + ex.Message };
        }
        finally
        {
            HardwareUsageMonitor.Shared.NoteInferenceFinished();
        }
    }

    public NativeCallResult RunSelfTest(string workDir, string deviceMode = "auto")
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        using var hwJob = HardwareUsageMonitor.Shared.BeginTrainJob("分割自我測試");
        try
        {
            var payload = "{\"workDir\":\"" + workDir.Replace("\\", "\\\\").Replace("\"", "\\\"") +
                          "\",\"device\":\"" + (deviceMode ?? "auto") + "\"}";
            int rc = Native.vz_run_self_test(payload, out var ptr);
            var json = PtrToStringAndFree(ptr);
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "自我測試失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "自我測試完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫自我測試失敗：" + ex.Message };
        }
    }


    /// <summary>
    /// P2-2：呼叫原生 LibTorch 執行訓練前推理速度實測（全程記憶體內執行，不落盤、不動任何權重或快取）。
    /// </summary>
    public NativeCallResult BenchmarkInferenceSpeed(string configJson)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        try
        {
            int rc = Native.vz_benchmark_inference_speed(configJson ?? "{}", out var ptr);
            var json = PtrToStringAndFree(ptr);
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "訓練前推理速度預估失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "訓練前推理速度預估完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫訓練前推理速度預估失敗：" + ex.Message };
        }
    }

    public int GetApiVersion()
    {
        try
        {
            EnsureResolver();
            return Native.vz_get_api_version();
        }
        catch
        {
            return 0;
        }
    }

    public NativeCallResult TrainDetection(
        string configJson,
        string samplesJson,
        string outputDir,
        Func<bool>? shouldStop,
        Action<int, int, double, double, double>? progress) =>
        RunTrain(Native.vz_train_detection, configJson, samplesJson, outputDir, shouldStop, progress, "檢測訓練");

    public NativeCallResult InferDetection(string configJson, byte[] image, int width, int height, int channels)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        HardwareUsageMonitor.Shared.NoteInferenceStarting();
        try
        {
            int rc = Native.vz_infer_detection(configJson, image, width, height, channels, out var ptr);
            var json = VzJsonSafe.Sanitize(PtrToStringAndFree(ptr));
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "檢測推理失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "檢測推理完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫原生檢測推理失敗：" + ex.Message };
        }
        finally
        {
            HardwareUsageMonitor.Shared.NoteInferenceFinished();
        }
    }

    public NativeCallResult RunDetectionSelfTest(string workDir, string deviceMode = "auto") =>
        RunNamedSelfTest(Native.vz_run_detection_self_test, workDir, deviceMode, "檢測自我測試");

    /// <summary>YOLO11 梯度、合成收斂、1／3 通道推論與 CPU 計時。缺 TorchScript 時誠實失敗。</summary>
    public NativeCallResult RunYoloSelfTest(string workDir, string deviceMode = "cpu") =>
        RunYoloSelfTest(workDir, deviceMode, bnEvalOnly: false);

    /// <summary>訓練數步後檢查 BatchNorm：batch 1／2 logits 差與 running_mean 是否被改寫。</summary>
    public NativeCallResult RunYoloBnEvalTest(string workDir, string deviceMode = "cpu") =>
        RunYoloSelfTest(workDir, deviceMode, bnEvalOnly: true);

    NativeCallResult RunYoloSelfTest(string workDir, string deviceMode, bool bnEvalOnly)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        try
        {
            var payload = "{\"workDir\":\"" + workDir.Replace("\\", "\\\\").Replace("\"", "\\\"") +
                          "\",\"device\":\"" + (deviceMode ?? "cpu") + "\",\"yolo\":true" +
                          (bnEvalOnly ? ",\"bnEval\":true" : "") + "}";
            int rc = Native.vz_run_detection_self_test(payload, out var ptr);
            var json = PtrToStringAndFree(ptr);
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "YOLO 自我測試失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "YOLO 自我測試完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫 YOLO 自我測試失敗：" + ex.Message };
        }
    }

    public NativeCallResult PreloadRfDetrSeg(string configJson)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        try
        {
            int rc = Native.vz_preload_rfdetr_seg(configJson, out var ptr);
            var json = PtrToStringAndFree(ptr);
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "RF-DETR-Seg 預載失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "RF-DETR-Seg 預載完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫 RF-DETR-Seg 預載失敗：" + ex.Message };
        }
    }

    public NativeCallResult RunRfDetrSegSelfTest(string workDir, string modelsDir, string deviceMode = "cpu")
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        try
        {
            var payload = "{\"workDir\":\"" + workDir.Replace("\\", "\\\\").Replace("\"", "\\\"") +
                          "\",\"modelsDir\":\"" + (modelsDir ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") +
                          "\",\"device\":\"" + (deviceMode ?? "cpu") + "\"}";
            int rc = Native.vz_run_rfdetr_seg_self_test(payload, out var ptr);
            var json = PtrToStringAndFree(ptr);
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "RF-DETR-Seg 自我測試失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "RF-DETR-Seg 自我測試完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫 RF-DETR-Seg 自我測試失敗：" + ex.Message };
        }
    }

    public NativeCallResult RunDetrSelfTest(string workDir, string modelsDir, string deviceMode = "cpu", int timeoutSeconds = 900)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        timeoutSeconds = Math.Clamp(timeoutSeconds <= 0 ? 900 : timeoutSeconds, 1, 7200);
        try
        {
            var payload = "{\"workDir\":\"" + workDir.Replace("\\", "\\\\").Replace("\"", "\\\"") +
                          "\",\"modelsDir\":\"" + (modelsDir ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") +
                          "\",\"device\":\"" + (deviceMode ?? "cpu") +
                          "\",\"timeoutSeconds\":" + timeoutSeconds + "}";
            var task = Task.Run(() =>
            {
                int rc = Native.vz_run_detr_self_test(payload, out var ptr);
                var json = PtrToStringAndFree(ptr);
                return (rc, json);
            });
            if (!task.Wait(TimeSpan.FromSeconds(timeoutSeconds + 5)))
            {
                return new NativeCallResult
                {
                    Success = false,
                    Message = "DETR 自我測試超過 " + timeoutSeconds + " 秒仍未完成，已停止等待。不可無限卡住。"
                };
            }
            var (rc, json) = task.Result;
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "DETR 自我測試失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "DETR 自我測試完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫 DETR 自我測試失敗：" + ex.Message };
        }
    }

    /// <summary>CPU 可跑：確認 TorchScript 子模組圖不再留下寫死的 device 常數。</summary>
    public NativeCallResult RunJitDeviceGraphSelfTest(string? modelsDir = null)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        try
        {
            var payload = "{\"modelsDir\":\"" + (modelsDir ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"}";
            int rc = Native.vz_run_jit_device_graph_self_test(payload, out var ptr);
            var json = PtrToStringAndFree(ptr);
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "圖裝置自我測試失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "圖裝置自我測試完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫圖裝置自我測試失敗：" + ex.Message };
        }
    }

    public NativeCallResult TrainClassification(
        string configJson,
        string samplesJson,
        string outputDir,
        Func<bool>? shouldStop,
        Action<int, int, double, double, double>? progress) =>
        RunTrain(Native.vz_train_classification, configJson, samplesJson, outputDir, shouldStop, progress, "分類訓練");

    public NativeCallResult InferClassification(string configJson, byte[] image, int width, int height, int channels, float[] cam)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        HardwareUsageMonitor.Shared.NoteInferenceStarting();
        try
        {
            int rc = Native.vz_infer_classification(configJson, image, width, height, channels, cam, cam.Length, out var ptr);
            var json = VzJsonSafe.Sanitize(PtrToStringAndFree(ptr));
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "分類推理失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "分類推理完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫原生分類推理失敗：" + ex.Message };
        }
        finally
        {
            HardwareUsageMonitor.Shared.NoteInferenceFinished();
        }
    }

    public NativeCallResult RunClassificationSelfTest(string workDir, string deviceMode = "auto") =>
        RunNamedSelfTest(Native.vz_run_classification_self_test, workDir, deviceMode, "分類自我測試");

    /// <summary>傳統幾何匹配。無 LibTorch 也可執行；缺 DLL 時由呼叫端改走 C# 引擎。</summary>
    public NativeCallResult GeomMatchFind(GeometricMatching.GeometricMatchDocument document, byte[] image, int width, int height, int channels)
    {
        try
        {
            EnsureResolver();
            var config = BuildGeomMatchJson(document);
            int rc = Native.vz_geom_match_find(config, image, width, height, channels, out var ptr);
            var json = VzJsonSafe.Sanitize(PtrToStringAndFree(ptr));
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "幾何匹配失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "幾何匹配完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫原生幾何匹配失敗：" + ex.Message };
        }
    }

    public NativeCallResult TrainLocation(string configJson, string samplesJson, string outputDir, Func<bool>? shouldStop, Action<int, int, double, double, double>? progress) =>
        RunTrain(Native.vz_train_location, configJson, samplesJson, outputDir, shouldStop, progress, "定位訓練");

    public NativeCallResult InferLocation(string configJson, byte[] image, int width, int height, int channels)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        HardwareUsageMonitor.Shared.NoteInferenceStarting();
        try
        {
            int rc = Native.vz_infer_location(configJson, image, width, height, channels, out var ptr);
            var json = VzJsonSafe.Sanitize(PtrToStringAndFree(ptr));
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "定位推理失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "定位推理完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫原生定位推理失敗：" + ex.Message };
        }
        finally
        {
            HardwareUsageMonitor.Shared.NoteInferenceFinished();
        }
    }

    public NativeCallResult RunLocationSelfTest(string workDir, string deviceMode = "auto") =>
        RunNamedSelfTest(Native.vz_run_location_self_test, workDir, deviceMode, "定位自我測試");

    public NativeCallResult TrainOcr(string configJson, string samplesJson, string outputDir, Func<bool>? shouldStop, Action<int, int, double, double, double>? progress) =>
        RunTrain(Native.vz_train_ocr, configJson, samplesJson, outputDir, shouldStop, progress, "OCR 訓練");

    public NativeCallResult InferOcr(string configJson, byte[] image, int width, int height, int channels)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        HardwareUsageMonitor.Shared.NoteInferenceStarting();
        try
        {
            int rc = Native.vz_infer_ocr(configJson, image, width, height, channels, out var ptr);
            var json = VzJsonSafe.Sanitize(PtrToStringAndFree(ptr));
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "OCR 推理失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "OCR 推理完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫原生 OCR 推理失敗：" + ex.Message };
        }
        finally
        {
            HardwareUsageMonitor.Shared.NoteInferenceFinished();
        }
    }

    public NativeCallResult RunOcrSelfTest(string workDir, string deviceMode = "auto") =>
        RunNamedSelfTest(Native.vz_run_ocr_self_test, workDir, deviceMode, "OCR 自我測試");

    public NativeCallResult TrainUnsuperSeg(string configJson, string samplesJson, string outputDir, Func<bool>? shouldStop, Action<int, int, double, double, double>? progress) =>
        RunTrain(Native.vz_train_unsuper_seg, configJson, samplesJson, outputDir, shouldStop, progress, "非監督分割訓練");

    public NativeCallResult InferUnsuperSeg(string configJson, byte[] image, int width, int height, int channels, float[] scores)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        HardwareUsageMonitor.Shared.NoteInferenceStarting();
        try
        {
            int rc = Native.vz_infer_unsuper_seg(configJson, image, width, height, channels, scores, scores.Length, out var ptr);
            var json = VzJsonSafe.Sanitize(PtrToStringAndFree(ptr));
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "非監督分割推理失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "非監督分割推理完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫原生非監督分割推理失敗：" + ex.Message };
        }
        finally
        {
            HardwareUsageMonitor.Shared.NoteInferenceFinished();
        }
    }

    public NativeCallResult RunUnsuperSegSelfTest(string workDir, string deviceMode = "auto") =>
        RunNamedSelfTest(Native.vz_run_unsuper_seg_self_test, workDir, deviceMode, "非監督分割自我測試");

    public NativeCallResult TrainUnsuperCls(string configJson, string samplesJson, string outputDir, Func<bool>? shouldStop, Action<int, int, double, double, double>? progress) =>
        RunTrain(Native.vz_train_unsuper_cls, configJson, samplesJson, outputDir, shouldStop, progress, "非監督分類訓練");

    public NativeCallResult InferUnsuperCls(string configJson, byte[] image, int width, int height, int channels, float[]? scores)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        HardwareUsageMonitor.Shared.NoteInferenceStarting();
        try
        {
            var buf = scores ?? [];
            int rc = Native.vz_infer_unsuper_cls(configJson, image, width, height, channels, buf.Length == 0 ? null : buf, buf.Length, out var ptr);
            var json = VzJsonSafe.Sanitize(PtrToStringAndFree(ptr));
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "非監督分類推理失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "非監督分類推理完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫原生非監督分類推理失敗：" + ex.Message };
        }
        finally
        {
            HardwareUsageMonitor.Shared.NoteInferenceFinished();
        }
    }

    public NativeCallResult RunUnsuperClsSelfTest(string workDir, string deviceMode = "auto") =>
        RunNamedSelfTest(Native.vz_run_unsuper_cls_self_test, workDir, deviceMode, "非監督分類自我測試");

    public NativeCallResult TrainVlmAdapter(
        string configJson,
        string samplesJson,
        string outputDir,
        Func<bool>? shouldStop,
        Action<int, int, double, double, double>? progress) =>
        RunTrain(Native.vz_train_vlm_adapter, configJson, samplesJson, outputDir, shouldStop, progress, "本機輕量視覺提示微調");

    public NativeCallResult InferVlmAdapter(string configJson, byte[] image, int width, int height, int channels)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        HardwareUsageMonitor.Shared.NoteInferenceStarting();
        try
        {
            int rc = Native.vz_infer_vlm_adapter(configJson, image, width, height, channels, out var ptr);
            var json = VzJsonSafe.Sanitize(PtrToStringAndFree(ptr));
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? "本機輕量視覺提示微調推理失敗。", Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = "本機輕量視覺提示微調推理完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫原生 VLM 微調推理失敗：" + ex.Message };
        }
        finally
        {
            HardwareUsageMonitor.Shared.NoteInferenceFinished();
        }
    }

    public NativeCallResult RunVlmAdapterSelfTest(string workDir, string deviceMode = "auto") =>
        RunNamedSelfTest(Native.vz_run_vlm_adapter_self_test, workDir, deviceMode, "VLM adapter 自我測試");

    private static string BuildGeomMatchJson(GeometricMatching.GeometricMatchDocument document)
    {
        var work = Path.Combine(Path.GetTempPath(), "VzAiStudioGeom", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var sb = new System.Text.StringBuilder();
        var cfg = document.Config;
        cfg.Clamp();
        sb.Append('{');
        sb.Append("\"angleMinDeg\":").Append(cfg.AngleMinDeg.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(',');
        sb.Append("\"angleMaxDeg\":").Append(cfg.AngleMaxDeg.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(',');
        sb.Append("\"angleStepDeg\":").Append(cfg.AngleStepDeg.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(',');
        sb.Append("\"scaleMin\":").Append(cfg.ScaleMin.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(',');
        sb.Append("\"scaleMax\":").Append(cfg.ScaleMax.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(',');
        sb.Append("\"scaleStep\":").Append(cfg.ScaleStep.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(',');
        sb.Append("\"minScore\":").Append(cfg.MinScore.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(',');
        sb.Append("\"maxOutputs\":").Append(cfg.MaxOutputs).Append(',');
        sb.Append("\"nmsIou\":").Append(cfg.NmsIou.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(',');
        sb.Append("\"roiX\":").Append(cfg.RoiX).Append(",\"roiY\":").Append(cfg.RoiY).Append(",\"roiW\":").Append(cfg.RoiW).Append(",\"roiH\":").Append(cfg.RoiH).Append(',');
        sb.Append("\"templates\":[");
        for (int i = 0; i < document.Templates.Count; i++)
        {
            var t = document.Templates[i];
            var imagePath = Path.Combine(work, $"t{i}.gray");
            File.WriteAllBytes(imagePath, t.Image);
            if (i > 0) sb.Append(',');
            sb.Append("{\"classId\":").Append(t.ClassId)
                .Append(",\"width\":").Append(t.Width)
                .Append(",\"height\":").Append(t.Height)
                .Append(",\"channels\":").Append(t.Channels <= 0 ? 1 : t.Channels)
                .Append(",\"imagePath\":\"").Append(EscapePath(imagePath)).Append("\"}");
        }

        sb.Append("]}");
        return sb.ToString();
    }

    private static string EscapePath(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private NativeCallResult RunTrain(
        TrainFn fn,
        string configJson,
        string samplesJson,
        string outputDir,
        Func<bool>? shouldStop,
        Action<int, int, double, double, double>? progress,
        string role)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;

        using var hwJob = HardwareUsageMonitor.Shared.BeginTrainJob(role);
        var stop = new int[1];
        if (shouldStop?.Invoke() == true)
            stop[0] = 1;
        Native.vz_progress_cb? cb = null;
        if (progress is not null || shouldStop is not null || NativeProgressLog.HasActiveSession)
        {
            cb = (epoch, total, loss, recall, precision, json, user) =>
            {
                string text = json == IntPtr.Zero ? "" : (System.Runtime.InteropServices.Marshal.PtrToStringUTF8(json) ?? "");
                NativeProgressLog.ReportNative(epoch, total, loss, recall, precision, text);
                progress?.Invoke(epoch, total, loss, recall, precision);
                if (shouldStop?.Invoke() == true)
                    stop[0] = 1;
            };
        }

        using var cts = new CancellationTokenSource();
        var watcher = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                if (shouldStop?.Invoke() == true)
                {
                    stop[0] = 1;
                    break;
                }

                Thread.Sleep(10);
            }
        });

        try
        {
            int rc = fn(configJson, samplesJson, outputDir, stop, cb, IntPtr.Zero, out var ptr);
            var json = PtrToStringAndFree(ptr);
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? (role + "失敗。"), Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = BuildTrainSuccessMessage(role, json), Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫原生" + role + "失敗：" + ex.Message };
        }
        finally
        {
            cts.Cancel();
            try { watcher.Wait(200); } catch { /* 忽略 */ }
        }
    }

    private NativeCallResult RunNamedSelfTest(SelfTestFn fn, string workDir, string deviceMode, string role)
    {
        var ready = EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        using var hwJob = HardwareUsageMonitor.Shared.BeginTrainJob(role);
        try
        {
            var payload = "{\"workDir\":\"" + workDir.Replace("\\", "\\\\").Replace("\"", "\\\"") +
                          "\",\"device\":\"" + (deviceMode ?? "auto") + "\"}";
            int rc = fn(payload, out var ptr);
            var json = PtrToStringAndFree(ptr);
            if (rc != 0)
                return new NativeCallResult { Success = false, Message = ReadLastError() ?? (role + "失敗。"), Json = json ?? "" };
            return new NativeCallResult { Success = true, Message = role + "完成。", Json = json ?? "" };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "呼叫" + role + "失敗：" + ex.Message };
        }
    }

    private delegate int TrainFn(
        string configJson,
        string samplesJson,
        string outputDir,
        int[] stopFlag,
        Native.vz_progress_cb? progress,
        IntPtr user,
        out IntPtr outJson);

    private delegate int SelfTestFn(string workDir, out IntPtr outJson);

    /// <summary>讀取目前行程已載入的 VzAiStudio.Native 路徑與檔案大小，供測試診斷。</summary>
    public static void FillLoadedNative(NativeDeviceProbe probe)
    {
        string? path = TryGetLoadedNativePath();
        if (string.IsNullOrWhiteSpace(path))
        {
            foreach (var candidate in CandidateNativePaths())
            {
                if (!File.Exists(candidate)) continue;
                path = candidate;
                break;
            }
        }
        probe.NativePath = path ?? "";
        try
        {
            probe.NativeBytes = !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch
        {
            probe.NativeBytes = 0;
        }
    }

    public static string DescribeLoadedNative()
    {
        var probe = new NativeDeviceProbe();
        FillLoadedNative(probe);
        string size = probe.NativeBytes > 0 ? probe.NativeBytes.ToString() : "未知";
        return string.IsNullOrWhiteSpace(probe.NativePath)
            ? "尚未找到已載入的 VzAiStudio.Native。"
            : $"原生 DLL：{probe.NativePath}，大小 {size} bytes";
    }

    private static string? TryGetLoadedNativePath()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                IntPtr handle = GetModuleHandleW("VzAiStudio.Native.dll");
                if (handle == IntPtr.Zero)
                    return null;
                var buf = new char[1024];
                uint n = GetModuleFileNameW(handle, buf, (uint)buf.Length);
                if (n == 0) return null;
                return new string(buf, 0, (int)n);
            }

            foreach (var asmPath in CandidateNativePaths())
            {
                if (File.Exists(asmPath))
                    return asmPath;
            }
        }
        catch
        {
            // 診斷失敗不影響探測。
        }
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetModuleFileNameW(IntPtr hModule, char[] lpFilename, uint nSize);

    public static IEnumerable<string> CandidateNativePaths()
    {
        var names = OperatingSystem.IsWindows()
            ? new[] { "VzAiStudio.Native.dll" }
            : new[] { "VzAiStudio.Native.so", "libVzAiStudio.Native.so" };

        var dirs = new List<string>();
        var preferred = PreferredNativeDirectory;
        if (!string.IsNullOrWhiteSpace(preferred))
            dirs.Add(preferred);

        var baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir))
            dirs.Add(baseDir);

        var env = Environment.GetEnvironmentVariable("VZ_LIBTORCH_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            dirs.Add(env);
            dirs.Add(Path.Combine(env, "lib"));
        }

        dirs.Add(@"D:\third_party\libtorch\lib");
        dirs.Add(@"D:\third_party\libtorch");

        foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var name in names)
                yield return Path.Combine(dir, name);
        }
    }

    /// <summary>Windows 檢查 nvcuda.dll；其他系統檢查 libcuda。用來區分「沒有 NVIDIA 驅動」與 DLL 載入失敗。</summary>
    public static bool IsNvCudaPresent()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var system = Environment.SystemDirectory;
                if (!string.IsNullOrWhiteSpace(system) && File.Exists(Path.Combine(system, "nvcuda.dll")))
                    return true;
                var path = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (File.Exists(Path.Combine(dir.Trim(), "nvcuda.dll")))
                        return true;
                }

                return false;
            }

            return File.Exists("/usr/lib/x86_64-linux-gnu/libcuda.so") ||
                   File.Exists("/usr/lib/x86_64-linux-gnu/libcuda.so.1") ||
                   File.Exists("/usr/lib64/libcuda.so") ||
                   File.Exists("/usr/lib64/libcuda.so.1");
        }
        catch
        {
            return false;
        }
    }

    public static bool CudaLibTorchPresent()
    {
        foreach (var dir in CandidateTorchLibDirs())
        {
            if (File.Exists(Path.Combine(dir, "torch_cuda.dll")) ||
                File.Exists(Path.Combine(dir, "libtorch_cuda.so")) ||
                File.Exists(Path.Combine(dir, "c10_cuda.dll")))
            {
                return true;
            }
        }

        return false;
    }

    public static string ClassifyLoadFailure()
    {
        bool nativeExists = CandidateNativePaths().Any(File.Exists);
        if (!nativeExists)
            return "MissingNativeDll";
        if (!IsNvCudaPresent() && CudaLibTorchPresent())
            return "MissingNvCuda";
        return "DllLoadFailed";
    }

    private static string DescribeLoadFailure(Exception ex)
    {
        var kind = ClassifyLoadFailure();
        if (kind == "MissingNativeDll")
            return "找不到 VzAiStudio.Native.dll。請先編譯原生專案，並確認程式目錄或 VZ_LIBTORCH_DIR。";
        if (kind == "MissingNvCuda")
            return "找不到 nvcuda.dll（沒有 NVIDIA 驅動）。這與 VzAiStudio.Native.dll 遺失不同。無顯卡電腦請部署 CPU-only LibTorch（例如 libtorch-win-shared-with-deps-2.9.1+cpu.zip），並讓程式載入對應的 torch_cpu／c10。";
        return "VzAiStudio.Native.dll 或其相依檔載入失敗：" + ex.Message + "。請確認 VZ_LIBTORCH_DIR\\lib 已加入搜尋路徑。";
    }

    public static IEnumerable<string> CandidateTorchLibDirs()
    {
        var env = Environment.GetEnvironmentVariable("VZ_LIBTORCH_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            yield return Path.Combine(env, "lib");
            yield return env;
        }

        yield return @"D:\third_party\libtorch\lib";
    }

    private static void EnsureResolver()
    {
        lock (Gate)
        {
            if (_resolverSet)
                return;
            VzAiStudio.Runtime.VzCpuShare.PrepareBeforeNativeLoad();
            VzAiStudio.Runtime.LibTorchCudaPin.PrepareProcessCudaRuntime();
            NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, Resolve);
            TryPrependTorchPath();
            _resolverSet = true;
        }
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!libraryName.Equals(DllName, StringComparison.OrdinalIgnoreCase) &&
            !libraryName.Equals(DllName + ".dll", StringComparison.OrdinalIgnoreCase))
        {
            return IntPtr.Zero;
        }

        foreach (var path in CandidateNativePaths())
        {
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle))
            {
                VzAiStudio.Runtime.NativeDllLoadLog.WriteOne("VzAiStudio.Native.dll");
                return handle;
            }
        }

        return IntPtr.Zero;
    }

    private static void TryPrependTorchPath()
    {
        try
        {
            var extra = CandidateTorchLibDirs().Where(Directory.Exists).ToList();
            if (extra.Count == 0)
                return;
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in extra)
            {
                if (path.IndexOf(dir, StringComparison.OrdinalIgnoreCase) < 0)
                    path = dir + Path.PathSeparator + path;
            }

            Environment.SetEnvironmentVariable("PATH", path);
        }
        catch
        {
            // PATH 調整失敗不應讓探測直接崩潰，後續會誠實回報缺 DLL。
        }
    }

    /// <summary>依據原生訓練回傳 JSON 的 stopped／savedCheckpoint 欄位產生誠實的繁中狀態訊息。</summary>
    public static string BuildTrainSuccessMessage(string role, string? json)
    {
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                bool stopped = root.TryGetProperty("stopped", out var st) && st.ValueKind == JsonValueKind.True;
                if (stopped)
                {
                    int finished = root.TryGetProperty("epochsFinished", out var ef) && ef.ValueKind == JsonValueKind.Number ? ef.GetInt32() : 0;
                    bool saved = !root.TryGetProperty("savedCheckpoint", out var sc) || sc.ValueKind != JsonValueKind.False;
                    return saved
                        ? $"{role}已中途停止（已完成 {finished} 輪）。"
                        : $"{role}已中途停止（尚未完成新輪次，未覆寫既有權重）。";
                }
            }
            catch
            {
                // 忽略 JSON 解析失敗，退回預設訊息。
            }
        }

        return role + "完成。";
    }

    /// <summary>檢查原生訓練回傳 JSON 是否明確標示未寫入新檢查點（例如於第 1 輪完成前即提早停止）。</summary>
    public static bool DidSaveCheckpoint(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return true;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("savedCheckpoint", out var sc) && sc.ValueKind == JsonValueKind.False)
                return false;
        }
        catch
        {
            // 忽略
        }

        return true;
    }

    private static string? PtrToStringAndFree(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero)
            return null;
        try
        {
            return Marshal.PtrToStringUTF8(ptr);
        }
        finally
        {
            Native.vz_free_string(ptr);
        }
    }

    private static string? ReadLastError()
    {
        try
        {
            var ptr = Native.vz_get_last_error();
            return ptr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(ptr);
        }
        catch
        {
            return null;
        }
    }

    private static class Native
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void vz_progress_cb(int epoch, int total, double loss, double recall, double precision, IntPtr json, IntPtr user);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_clone_from_blob(
            IntPtr ptr,
            int width,
            int height,
            int stride,
            int channels,
            byte[] output,
            int outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_get_api_version();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_probe_device(out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr vz_get_last_error();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void vz_free_string(IntPtr s);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int vz_train_segmentation(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string samplesJson,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string outputDir,
            int[] stopFlag,
            vz_progress_cb? progress,
            IntPtr user,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_infer_segmentation(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            byte[] image,
            int width,
            int height,
            int channels,
            float[] outProb,
            int outProbLen,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_infer_segmentation_batch(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            byte[] images,
            int batchCount,
            int width,
            int height,
            int channels,
            float[]? outProbs,
            int outProbsLen,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_infer_segmentation_fast(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            byte[] image,
            int width,
            int height,
            int channels,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_run_self_test(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string workDir,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int vz_train_detection(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string samplesJson,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string outputDir,
            int[] stopFlag,
            vz_progress_cb? progress,
            IntPtr user,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_infer_detection(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            byte[] image,
            int width,
            int height,
            int channels,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_run_detection_self_test(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string workDir,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_run_detr_self_test(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string workDir,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_run_rfdetr_seg_self_test(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string workDir,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_preload_rfdetr_seg(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_run_jit_device_graph_self_test(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string json,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int vz_train_classification(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string samplesJson,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string outputDir,
            int[] stopFlag,
            vz_progress_cb? progress,
            IntPtr user,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_infer_classification(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            byte[] image,
            int width,
            int height,
            int channels,
            float[] outCam,
            int outCamLen,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_run_classification_self_test(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string workDir,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_geom_match_find(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            byte[] image,
            int width,
            int height,
            int channels,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int vz_train_location(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string samplesJson,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string outputDir,
            int[] stopFlag,
            vz_progress_cb? progress,
            IntPtr user,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_infer_location(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            byte[] image,
            int width,
            int height,
            int channels,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_run_location_self_test(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string workDir,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int vz_train_ocr(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string samplesJson,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string outputDir,
            int[] stopFlag,
            vz_progress_cb? progress,
            IntPtr user,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_infer_ocr(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            byte[] image,
            int width,
            int height,
            int channels,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_run_ocr_self_test(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string workDir,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int vz_train_unsuper_seg(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string samplesJson,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string outputDir,
            int[] stopFlag,
            vz_progress_cb? progress,
            IntPtr user,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_infer_unsuper_seg(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            byte[] image,
            int width,
            int height,
            int channels,
            float[] outScore,
            int outScoreLen,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_run_unsuper_seg_self_test(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string workDir,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int vz_train_unsuper_cls(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string samplesJson,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string outputDir,
            int[] stopFlag,
            vz_progress_cb? progress,
            IntPtr user,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_infer_unsuper_cls(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            byte[] image,
            int width,
            int height,
            int channels,
            float[]? outScore,
            int outScoreLen,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_run_unsuper_cls_self_test(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string workDir,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int vz_train_vlm_adapter(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string samplesJson,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string outputDir,
            int[] stopFlag,
            vz_progress_cb? progress,
            IntPtr user,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_infer_vlm_adapter(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            byte[] image,
            int width,
            int height,
            int channels,
            out IntPtr outJson);


        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_eval_segmentation_loss(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            float[] logits,
            int batch,
            int classes,
            int height,
            int width,
            int[] labels,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_benchmark_inference_speed(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string configJson,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_run_vlm_adapter_self_test(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string workDir,
            out IntPtr outJson);
    }
}
