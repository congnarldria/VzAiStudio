using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using VzAiStudio.Core.Segmentation.Sam;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Sam;

/// <summary>
/// 以 Microsoft.ML.OnnxRuntime 執行 SAM encoder／decoder。
/// 同時相容 SAM 1（MobileSAM／EfficientSAM 單輸出 image_embeddings）與 SAM 2.1／HQ-SAM 2（三輸出 high_res_feats_0、high_res_feats_1、image_embed）。
/// encoder 可走 CUDA；失敗或無 GPU 時回退 CPU FP32。
/// </summary>
public sealed class OnnxSamBackend : ISamBackend
{
    private readonly InferenceSession _encoder;
    private readonly InferenceSession _decoder;
    private readonly SessionOptions _encoderOptions;
    private readonly SessionOptions _decoderOptions;
    private readonly string _encoderInput;
    private readonly string _encoderOutput;
    private readonly IReadOnlyList<string> _encoderOutputs;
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
        IReadOnlyList<string> encoderOutputs,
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
        _encoderOutputs = encoderOutputs;
        _decoderInputs = decoderInputs;
        _lowResOutput = lowResOutput;
        _scoreOutput = scoreOutput;
    }

    /// <summary>依權重狀態建立後端。找不到權重時擲出 SamException，呼叫端應先 Probe。</summary>
    public static OnnxSamBackend Create(SamWeightStatus status, ComputeDeviceMode requestedMode, int cpuThreads, int maxGpuCount, int gpuIndex)
        => Create(status, requestedMode, cpuThreads, maxGpuCount, gpuIndex, new SamCudaRuntimeProbe(), new OnnxSamCudaProviderFactory());

    /// <summary>
    /// 獨立 worker 專用：只載入 ONNX Runtime 與 sam-cuda 的 CUDA 12.8，不呼叫 LibTorch。
    /// Auto／CUDA 時若無法建立 CUDA 工作階段就擲出，讓主程式改走行程內 CPU。
    /// </summary>
    public static OnnxSamBackend CreateForWorker(
        SamWeightStatus status,
        ComputeDeviceMode requestedMode,
        int cpuThreads,
        int gpuIndex)
        => CreateForWorker(status, requestedMode, cpuThreads, gpuIndex, new SamCudaRuntimeProbe(), new OnnxSamCudaProviderFactory());

    internal static OnnxSamBackend CreateForWorker(
        SamWeightStatus status,
        ComputeDeviceMode requestedMode,
        int cpuThreads,
        int gpuIndex,
        ISamCudaProbe probe,
        ISamCudaProviderFactory cudaFactory)
    {
        if (!status.Ready || status.Manifest is null)
            throw new SamException(string.IsNullOrWhiteSpace(status.Reason) ? "SAM 權重尚未就緒。" : status.Reason);

        var spec = status.Manifest.ToSpec();
        int threads = ComputeDeviceSelector.ClampCpuThreads(cpuThreads);

        // worker 允許用 CPU 跑協定測試；正式標注只在 CUDA 成功時才採用 worker。
        if (requestedMode == ComputeDeviceMode.Cpu)
        {
            var cpuOnly = CreateSessions(status, spec, threads, useCuda: false, gpuIndex: 0, cudaFactory);
            cpuOnly.LogReady();
            return cpuOnly;
        }

        var plan = SamProviderSelector.Plan(requestedMode, maxGpuCount: 1, probe);
        if (!plan.UseCuda)
            throw new SamException(string.IsNullOrWhiteSpace(plan.Status) ? SamDevice.CudaFallbackMessage : plan.Status);

        var runtime = probe.Probe();
        if (!SamCudaRuntimeProbe.TryPrepareWorkerNativeSearchPath(runtime, out var prepareError))
            throw new SamException(prepareError);

        var created = CreateSessions(status, spec, threads, useCuda: true, gpuIndex, cudaFactory);
        created.LogReady();
        return created;
    }

    /// <summary>測試可注入假探測與假提供者工廠，模擬 CUDA 失敗後回退 CPU。</summary>
    internal static OnnxSamBackend Create(
        SamWeightStatus status,
        ComputeDeviceMode requestedMode,
        int cpuThreads,
        int maxGpuCount,
        int gpuIndex,
        ISamCudaProbe probe,
        ISamCudaProviderFactory cudaFactory)
    {
        if (!status.Ready || status.Manifest is null)
            throw new SamException(string.IsNullOrWhiteSpace(status.Reason) ? "SAM 權重尚未就緒。" : status.Reason);

        var spec = status.Manifest.ToSpec();
        int threads = ComputeDeviceSelector.ClampCpuThreads(cpuThreads);
        var plan = SamProviderSelector.Plan(requestedMode, maxGpuCount, probe);
        StudioLogService.Default.Info("SAM 裝置選擇：" + plan.LogReason);

        if (plan.UseCuda)
        {
            try
            {
                VzAiStudio.Runtime.LibTorchCudaPin.EnsureCublasWorkspaceConfig();
                var runtime = probe.Probe();
                if (!SamCudaRuntimeProbe.TryPrepareNativeSearchPath(runtime, out var prepareError))
                    throw new SamException(prepareError);

                var created = CreateSessions(status, spec, threads, useCuda: true, gpuIndex, cudaFactory);
                created.LogReady();
                return created;
            }
            catch (Exception ex)
            {
                var fallback = SamProviderSelector.FallbackAfterCudaFailure(ex.Message);
                StudioLogService.Default.Warn(fallback.LogReason);
                plan = fallback;
            }
        }

        var cpu = CreateSessions(status, spec, threads, useCuda: false, gpuIndex: 0, cudaFactory);
        if (!string.IsNullOrWhiteSpace(plan.Status) && plan.Status != SamDevice.CpuDefaultMessage)
        {
            string statusText = plan.Status.Trim();
            if (statusText.IndexOf("實際裝置", StringComparison.Ordinal) < 0)
            {
                if (!statusText.EndsWith("。", StringComparison.Ordinal))
                    statusText += "。";
                statusText += "實際裝置：CPU。";
            }
            cpu = cpu.WithStatus(statusText);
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

        var tensors = new List<SamTensor>(_encoderOutputs.Count);
        foreach (var outName in _encoderOutputs)
        {
            var output = results.FirstOrDefault(r => string.Equals(r.Name, outName, StringComparison.OrdinalIgnoreCase));
            if (output is null)
                continue;
            var data = output.AsEnumerable<float>().ToArray();
            var shape = output.AsTensor<float>().Dimensions.ToArray().Select(d => (long)d).ToArray();
            tensors.Add(new SamTensor(outName, data, shape));
        }

        if (tensors.Count == 0)
        {
            var first = results.First();
            var data = first.AsEnumerable<float>().ToArray();
            var shape = first.AsTensor<float>().Dimensions.ToArray().Select(d => (long)d).ToArray();
            tensors.Add(new SamTensor(_encoderOutput, data, shape));
        }

        ct.ThrowIfCancellationRequested();
        return tensors;
    }

    public SamDecoderOutput Decode(IReadOnlyList<SamTensor> features, float[] coords, float[] labels, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        if (features.Count == 0)
            throw new SamException("缺少 SAM encoder 特徵，無法解碼。");
        if (coords.Length != labels.Length * 2)
            throw new SamException("SAM 提示座標與標籤數量不一致。");

        var featureBindings = ResolveDecoderFeatureTensors(_decoderInputs, features, _encoderOutput);
        int n = labels.Length;
        var inputs = new List<NamedOnnxValue>();
        foreach (var (inputName, tensor) in featureBindings)
        {
            inputs.Add(NamedOnnxValue.CreateFromTensor(
                inputName,
                new DenseTensor<float>(tensor.Data, tensor.Shape.Select(v => (int)v).ToArray())));
        }

        inputs.Add(NamedOnnxValue.CreateFromTensor(_decoderInputs["coords"], new DenseTensor<float>(coords, new[] { 1, n, 2 })));
        inputs.Add(NamedOnnxValue.CreateFromTensor(_decoderInputs["labels"], new DenseTensor<float>(labels, new[] { 1, n })));

        int maskSize = Spec.MaskSize;
        if (_decoderInputs.TryGetValue("mask_input", out var maskInputName))
            inputs.Add(NamedOnnxValue.CreateFromTensor(maskInputName, new DenseTensor<float>(new float[maskSize * maskSize], new[] { 1, 1, maskSize, maskSize })));
        if (_decoderInputs.TryGetValue("has_mask_input", out var hasMaskName))
            inputs.Add(NamedOnnxValue.CreateFromTensor(hasMaskName, new DenseTensor<float>(new[] { 0f }, new[] { 1 })));
        if (_decoderInputs.TryGetValue("orig_im_size", out var origName))
        {
            // 官方 SAM 1 ONNX decoder 需要原圖尺寸；實際遮罩仍用 low_res 再自行還原，這裡填模型輸入邊長即可。
            inputs.Add(NamedOnnxValue.CreateFromTensor(origName, new DenseTensor<float>(new[] { (float)Spec.InputSize, Spec.InputSize }, new[] { 2 })));
        }

        using var results = Run(_decoder, inputs, ct);
        var low = results.FirstOrDefault(r => r.Name == _lowResOutput)
                  ?? results.FirstOrDefault(r => r.Name.Contains("low_res", StringComparison.OrdinalIgnoreCase))
                  ?? results.FirstOrDefault(r => string.Equals(r.Name, "masks", StringComparison.OrdinalIgnoreCase))
                  ?? throw new SamException("SAM decoder 沒有輸出 low_res_masks 或 masks。");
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
        _encoderInput, _encoderOutput, _encoderOutputs, _decoderInputs, _lowResOutput, _scoreOutput);

    private void LogReady()
    {
        StudioLogService.Default.Info($"SAM 模型已載入：{Spec.Name}（{Spec.Architecture}）｜授權 {Spec.License}｜{DeviceStatus}");
    }

    private static OnnxSamBackend CreateSessions(
        SamWeightStatus status,
        SamModelSpec spec,
        int threads,
        bool useCuda,
        int gpuIndex,
        ISamCudaProviderFactory cudaFactory)
    {
        // encoder 才需要 CUDA 加速；decoder 維持 CPU FP32，避免提示解碼再佔一份 GPU 記憶體。
        var encoderOptions = CreateOptions(threads, useCuda, gpuIndex, cudaFactory);
        var decoderOptions = CreateOptions(threads, useCuda: false, gpuIndex: 0, cudaFactory);
        InferenceSession? encoder = null;
        InferenceSession? decoder = null;
        try
        {
            encoder = new InferenceSession(status.EncoderPath, encoderOptions);
            decoder = new InferenceSession(status.DecoderPath, decoderOptions);
            string encoderInput = PickName(encoder.InputMetadata.Keys, ["image", "input_image", "images"], encoder.InputMetadata.Keys.First());
            var (encoderOutput, encoderOutputs) = SelectEncoderOutputs(encoder.OutputMetadata.Keys);
            var decoderInputs = BindDecoderInputNames(decoder.InputMetadata.Keys);
            string lowRes = PickName(decoder.OutputMetadata.Keys, ["low_res_masks", "low_res_logits", "masks"], decoder.OutputMetadata.Keys.First());
            string scores = PickName(decoder.OutputMetadata.Keys, ["iou_predictions", "iou"], decoder.OutputMetadata.Keys.Skip(1).FirstOrDefault() ?? decoder.OutputMetadata.Keys.First());
            string device = useCuda
                ? SamDevice.CudaSelectedMessage + "實際裝置：CUDA 12.8。"
                : SamDevice.CpuDefaultMessage + "實際裝置：CPU。";
            return new OnnxSamBackend(encoder, decoder, encoderOptions, decoderOptions, spec, device, useCuda,
                encoderInput, encoderOutput, encoderOutputs, decoderInputs, lowRes, scores);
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

    /// <summary>選取 encoder 輸出名稱：相容 SAM 1 單輸出與 SAM 2.1／HQ-SAM 2 三輸出（image_embed + high_res_feats_0/1）。</summary>
    internal static (string PrimaryOutput, IReadOnlyList<string> AllOutputs) SelectEncoderOutputs(IEnumerable<string> outputNames)
    {
        var names = outputNames.ToList();
        string primary = PickName(names, ["image_embeddings", "image_embed", "embeddings", "embedding"], names[0]);
        var ordered = new List<string> { primary };
        foreach (var candidate in new[] { "high_res_feats_0", "high_res_feat_0", "high_res_feats_1", "high_res_feat_1" })
        {
            var hit = names.FirstOrDefault(n => string.Equals(n, candidate, StringComparison.OrdinalIgnoreCase));
            if (hit is not null && !ordered.Contains(hit, StringComparer.OrdinalIgnoreCase))
                ordered.Add(hit);
        }

        return (primary, ordered);
    }

    /// <summary>依 decoder 輸入名稱建立綁定表（供單元測試與正式工作階段共用）。</summary>
    internal static Dictionary<string, string> BindDecoderInputNames(IEnumerable<string> inputNames)
    {
        var names = inputNames.ToList();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["embedding"] = PickName(names, ["image_embeddings", "image_embed", "embeddings", "embedding"], names[0]),
            ["coords"] = PickName(names, ["point_coords", "coords", "points"], names.ElementAtOrDefault(1) ?? names[0]),
            ["labels"] = PickName(names, ["point_labels", "labels"], names.ElementAtOrDefault(2) ?? names[0])
        };
        TryBind(map, names, "high_res_feats_0", ["high_res_feats_0", "high_res_feat_0"]);
        TryBind(map, names, "high_res_feats_1", ["high_res_feats_1", "high_res_feat_1"]);
        TryBind(map, names, "mask_input", ["mask_input"]);
        TryBind(map, names, "has_mask_input", ["has_mask_input"]);
        TryBind(map, names, "orig_im_size", ["orig_im_size", "orig_img_size"]);
        return map;
    }

    /// <summary>將 encoder 產出的 1 或 3 個特徵張量對應到 decoder 輸入名稱。</summary>
    internal static IReadOnlyList<(string InputName, SamTensor Tensor)> ResolveDecoderFeatureTensors(
        IReadOnlyDictionary<string, string> decoderInputs,
        IReadOnlyList<SamTensor> features,
        string primaryEncoderOutput)
    {
        var bindings = new List<(string, SamTensor)>();
        var embedding = features.FirstOrDefault(f => string.Equals(f.Name, primaryEncoderOutput, StringComparison.OrdinalIgnoreCase))
                        ?? features.FirstOrDefault(f => string.Equals(f.Name, "image_embed", StringComparison.OrdinalIgnoreCase)
                                                        || string.Equals(f.Name, "image_embeddings", StringComparison.OrdinalIgnoreCase))
                        ?? features[0];
        bindings.Add((decoderInputs["embedding"], embedding));

        if (decoderInputs.TryGetValue("high_res_feats_0", out var hr0Input))
        {
            var hr0 = features.FirstOrDefault(f => string.Equals(f.Name, hr0Input, StringComparison.OrdinalIgnoreCase)
                                                   || string.Equals(f.Name, "high_res_feats_0", StringComparison.OrdinalIgnoreCase)
                                                   || string.Equals(f.Name, "high_res_feat_0", StringComparison.OrdinalIgnoreCase))
                      ?? throw new SamException("SAM 2 decoder 需要 high_res_feats_0，但 encoder 未輸出此特徵張量。");
            bindings.Add((hr0Input, hr0));
        }

        if (decoderInputs.TryGetValue("high_res_feats_1", out var hr1Input))
        {
            var hr1 = features.FirstOrDefault(f => string.Equals(f.Name, hr1Input, StringComparison.OrdinalIgnoreCase)
                                                   || string.Equals(f.Name, "high_res_feats_1", StringComparison.OrdinalIgnoreCase)
                                                   || string.Equals(f.Name, "high_res_feat_1", StringComparison.OrdinalIgnoreCase))
                      ?? throw new SamException("SAM 2 decoder 需要 high_res_feats_1，但 encoder 未輸出此特徵張量。");
            bindings.Add((hr1Input, hr1));
        }

        return bindings;
    }

    private static SessionOptions CreateOptions(int threads, bool useCuda, int gpuIndex, ISamCudaProviderFactory cudaFactory)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Max(1, threads),
            InterOpNumThreads = 1
        };
        try
        {
            if (useCuda)
            {
                // CUDA 優先；不支援的節點再落到 CPU。附加失敗必須擲出，讓上層回退整段 CPU。
                if (!cudaFactory.TryAppendCuda(options, gpuIndex, out var error))
                    throw new SamException(string.IsNullOrWhiteSpace(error) ? "無法附加 CUDA 執行提供者。" : error);
            }

            // CPU 路徑強制 FP32：不啟用 FP16。
            options.AppendExecutionProvider_CPU();
            return options;
        }
        catch
        {
            options.Dispose();
            throw;
        }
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
