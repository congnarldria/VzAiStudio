using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using VzAiStudio.Core.Segmentation.Sam;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Sam;

/// <summary>以 Microsoft.ML.OnnxRuntime 執行 SAM encoder／decoder。預設 CPU FP32；CUDA 失敗時回退 CPU。</summary>
public sealed class OnnxSamBackend : ISamBackend
{
    private readonly InferenceSession _encoder;
    private readonly InferenceSession _decoder;
    private readonly SessionOptions _encoderOptions;
    private readonly SessionOptions _decoderOptions;
    private readonly string _encoderInput;
    private readonly string _encoderOutput;
    private readonly Dictionary<string, string> _decoderInputs;
    private readonly string _lowResOutput;
    private readonly string _scoreOutput;
    private bool _disposed;

    public SamModelSpec Spec { get; }
    public string DeviceStatus { get; }
    public bool UsedCuda { get; }

    private OnnxSamBackend(
        InferenceSession encoder,
        InferenceSession decoder,
        SessionOptions encoderOptions,
        SessionOptions decoderOptions,
        SamModelSpec spec,
        string deviceStatus,
        bool usedCuda,
        string encoderInput,
        string encoderOutput,
        Dictionary<string, string> decoderInputs,
        string lowResOutput,
        string scoreOutput)
    {
        _encoder = encoder;
        _decoder = decoder;
        _encoderOptions = encoderOptions;
        _decoderOptions = decoderOptions;
        Spec = spec;
        DeviceStatus = deviceStatus;
        UsedCuda = usedCuda;
        _encoderInput = encoderInput;
        _encoderOutput = encoderOutput;
        _decoderInputs = decoderInputs;
        _lowResOutput = lowResOutput;
        _scoreOutput = scoreOutput;
    }

    /// <summary>依權重狀態建立後端。找不到權重時擲出 SamException，呼叫端應先 Probe。</summary>
    public static OnnxSamBackend Create(SamWeightStatus status, ComputeDeviceMode requestedMode, int cpuThreads, int maxGpuCount, int gpuIndex)
    {
        if (!status.Ready || status.Manifest is null)
            throw new SamException(string.IsNullOrWhiteSpace(status.Reason) ? "SAM 權重尚未就緒。" : status.Reason);

        var spec = status.Manifest.ToSpec();
        var (tryCuda, cpuStatus) = SamDevice.ResolveAttempt(requestedMode, maxGpuCount);
        int threads = ComputeDeviceSelector.ClampCpuThreads(cpuThreads);

        if (tryCuda)
        {
            try
            {
                var created = CreateSessions(status, spec, threads, useCuda: true, gpuIndex);
                created.LogReady();
                return created;
            }
            catch (Exception ex)
            {
                StudioLogService.Default.Warn($"SAM CUDA 工作階段建立失敗，改回退 CPU（FP32）：{ex.Message}");
            }
        }

        var cpu = CreateSessions(status, spec, threads, useCuda: false, gpuIndex: 0);
        // 若本來想用 CUDA 但失敗，覆寫成回退訊息。
        if (tryCuda)
        {
            cpu = cpu.WithStatus(SamDevice.CudaFallbackMessage);
        }
        else if (!string.IsNullOrWhiteSpace(cpuStatus) && cpuStatus != SamDevice.CpuDefaultMessage)
        {
            cpu = cpu.WithStatus(cpuStatus);
        }

        cpu.LogReady();
        return cpu;
    }

    public IReadOnlyList<SamTensor> Encode(float[] image, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        int s = Spec.InputSize;
        if (image.Length != 3 * s * s)
            throw new SamException("SAM encoder 輸入尺寸與模型不符。");

        var tensor = new DenseTensor<float>(image, new[] { 1, 3, s, s });
        using var results = Run(_encoder, [NamedOnnxValue.CreateFromTensor(_encoderInput, tensor)], ct);
        var output = results.FirstOrDefault(r => r.Name == _encoderOutput) ?? results.First();
        var data = output.AsEnumerable<float>().ToArray();
        var shape = output.AsTensor<float>().Dimensions.ToArray().Select(d => (long)d).ToArray();
        ct.ThrowIfCancellationRequested();
        return [new SamTensor(_encoderOutput, data, shape)];
    }

    public SamDecoderOutput Decode(IReadOnlyList<SamTensor> features, float[] coords, float[] labels, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        if (features.Count == 0)
            throw new SamException("缺少 SAM encoder 特徵，無法解碼。");
        if (coords.Length != labels.Length * 2)
            throw new SamException("SAM 提示座標與標籤數量不一致。");

        var embedding = features[0];
        int n = labels.Length;
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor(_decoderInputs["embedding"], new DenseTensor<float>(embedding.Data, embedding.Shape.Select(v => (int)v).ToArray())),
            NamedOnnxValue.CreateFromTensor(_decoderInputs["coords"], new DenseTensor<float>(coords, new[] { 1, n, 2 })),
            NamedOnnxValue.CreateFromTensor(_decoderInputs["labels"], new DenseTensor<float>(labels, new[] { 1, n }))
        };

        int maskSize = Spec.MaskSize;
        if (_decoderInputs.TryGetValue("mask_input", out var maskInputName))
            inputs.Add(NamedOnnxValue.CreateFromTensor(maskInputName, new DenseTensor<float>(new float[maskSize * maskSize], new[] { 1, 1, maskSize, maskSize })));
        if (_decoderInputs.TryGetValue("has_mask_input", out var hasMaskName))
            inputs.Add(NamedOnnxValue.CreateFromTensor(hasMaskName, new DenseTensor<float>(new[] { 0f }, new[] { 1 })));
        if (_decoderInputs.TryGetValue("orig_im_size", out var origName))
        {
            // 官方 SAM ONNX decoder 需要原圖尺寸；實際遮罩仍用 low_res 再自行還原，這裡填模型輸入邊長即可。
            inputs.Add(NamedOnnxValue.CreateFromTensor(origName, new DenseTensor<float>(new[] { (float)Spec.InputSize, Spec.InputSize }, new[] { 2 })));
        }

        using var results = Run(_decoder, inputs, ct);
        var low = results.FirstOrDefault(r => r.Name == _lowResOutput)
                  ?? results.FirstOrDefault(r => r.Name.Contains("low_res", StringComparison.OrdinalIgnoreCase))
                  ?? throw new SamException("SAM decoder 沒有輸出 low_res_masks。");
        var scores = results.FirstOrDefault(r => r.Name == _scoreOutput)
                     ?? results.FirstOrDefault(r => r.Name.Contains("iou", StringComparison.OrdinalIgnoreCase))
                     ?? throw new SamException("SAM decoder 沒有輸出 iou_predictions。");

        var lowData = low.AsEnumerable<float>().ToArray();
        var scoreData = scores.AsEnumerable<float>().ToArray();
        ct.ThrowIfCancellationRequested();
        return new SamDecoderOutput(lowData, scoreData);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _encoder.Dispose();
        _decoder.Dispose();
        _encoderOptions.Dispose();
        _decoderOptions.Dispose();
    }

    private OnnxSamBackend WithStatus(string status) => new(
        _encoder, _decoder, _encoderOptions, _decoderOptions, Spec, status, UsedCuda,
        _encoderInput, _encoderOutput, _decoderInputs, _lowResOutput, _scoreOutput);

    private void LogReady()
    {
        StudioLogService.Default.Info($"SAM 模型已載入：{Spec.Name}｜授權 {Spec.License}｜{DeviceStatus}");
    }

    private static OnnxSamBackend CreateSessions(SamWeightStatus status, SamModelSpec spec, int threads, bool useCuda, int gpuIndex)
    {
        var encoderOptions = CreateOptions(threads, useCuda, gpuIndex);
        var decoderOptions = CreateOptions(threads, useCuda, gpuIndex);
        InferenceSession? encoder = null;
        InferenceSession? decoder = null;
        try
        {
            encoder = new InferenceSession(status.EncoderPath, encoderOptions);
            decoder = new InferenceSession(status.DecoderPath, decoderOptions);
            string encoderInput = PickName(encoder.InputMetadata.Keys, ["image", "input_image", "images"], encoder.InputMetadata.Keys.First());
            string encoderOutput = PickName(encoder.OutputMetadata.Keys, ["image_embeddings", "embeddings", "embedding"], encoder.OutputMetadata.Keys.First());
            var decoderInputs = BindDecoderInputs(decoder);
            string lowRes = PickName(decoder.OutputMetadata.Keys, ["low_res_masks", "low_res_logits"], decoder.OutputMetadata.Keys.First());
            string scores = PickName(decoder.OutputMetadata.Keys, ["iou_predictions", "iou"], decoder.OutputMetadata.Keys.Skip(1).FirstOrDefault() ?? decoder.OutputMetadata.Keys.First());
            string device = useCuda ? SamDevice.CudaSelectedMessage : SamDevice.CpuDefaultMessage;
            return new OnnxSamBackend(encoder, decoder, encoderOptions, decoderOptions, spec, device, useCuda,
                encoderInput, encoderOutput, decoderInputs, lowRes, scores);
        }
        catch
        {
            encoder?.Dispose();
            decoder?.Dispose();
            encoderOptions.Dispose();
            decoderOptions.Dispose();
            throw;
        }
    }

    private static SessionOptions CreateOptions(int threads, bool useCuda, int gpuIndex)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Max(1, threads),
            InterOpNumThreads = 1
        };
        // CPU 路徑強制 FP32：不啟用 FP16，也不把預設執行提供者設成 CUDA。
        options.AppendExecutionProvider_CPU();
        if (useCuda)
        {
            if (!TryAppendCuda(options, gpuIndex))
                throw new SamException("這個 ONNX Runtime 組建沒有 CUDA 執行提供者。");
        }

        return options;
    }

    /// <summary>CPU 版套件沒有 CUDA EP。用反射呼叫，避免在無 GPU 組建上直接相依該 API 而載入失敗。</summary>
    private static bool TryAppendCuda(SessionOptions options, int gpuIndex)
    {
        try
        {
            var method = typeof(SessionOptions).GetMethod("AppendExecutionProvider_CUDA", [typeof(int)]);
            if (method is null)
                return false;
            method.Invoke(options, [Math.Max(0, gpuIndex)]);
            return true;
        }
        catch (Exception ex)
        {
            StudioLogService.Default.Warn("SAM 無法附加 CUDA 執行提供者：" + (ex.InnerException?.Message ?? ex.Message));
            return false;
        }
    }

    private static Dictionary<string, string> BindDecoderInputs(InferenceSession decoder)
    {
        var names = decoder.InputMetadata.Keys.ToList();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["embedding"] = PickName(names, ["image_embeddings", "embeddings", "embedding"], names[0]),
            ["coords"] = PickName(names, ["point_coords", "coords", "points"], names.ElementAtOrDefault(1) ?? names[0]),
            ["labels"] = PickName(names, ["point_labels", "labels"], names.ElementAtOrDefault(2) ?? names[0])
        };
        TryBind(map, names, "mask_input", ["mask_input"]);
        TryBind(map, names, "has_mask_input", ["has_mask_input"]);
        TryBind(map, names, "orig_im_size", ["orig_im_size", "orig_img_size"]);
        return map;
    }

    private static void TryBind(Dictionary<string, string> map, List<string> names, string key, string[] candidates)
    {
        foreach (var c in candidates)
        {
            var hit = names.FirstOrDefault(n => string.Equals(n, c, StringComparison.OrdinalIgnoreCase));
            if (hit is not null)
            {
                map[key] = hit;
                return;
            }
        }
    }

    private static string PickName(IEnumerable<string> names, string[] preferred, string fallback)
    {
        var list = names.ToList();
        foreach (var p in preferred)
        {
            var hit = list.FirstOrDefault(n => string.Equals(n, p, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }

        return fallback;
    }

    private static IDisposableReadOnlyCollection<DisposableNamedOnnxValue> Run(
        InferenceSession session,
        IReadOnlyCollection<NamedOnnxValue> inputs,
        CancellationToken ct)
    {
        using var runOptions = new RunOptions();
        using var reg = ct.Register(() =>
        {
            try { runOptions.Terminate = true; } catch { /* 工作階段已結束時忽略 */ }
        });
        try
        {
            ct.ThrowIfCancellationRequested();
            return session.Run(inputs, session.OutputNames, runOptions);
        }
        catch (OnnxRuntimeException ex) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException("SAM 運算已取消。", ex, ct);
        }
    }
}
