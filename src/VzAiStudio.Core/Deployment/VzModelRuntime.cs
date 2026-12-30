using System.Diagnostics;
using VzAiStudio.Core.Decision;
using VzAiStudio.Core.Pipeline;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Deployment;

/// <summary>
/// 產線輕量推論入口。載入單一 .vzmodel 後，可直接對記憶體影像做多段串接推論。
/// 無 GPU 或無 nvcuda.dll 時，Auto 會安全回退 CPU FP32，並回報繁體中文狀態。
/// </summary>
public sealed class VzModelRuntime : IDisposable
{
    private readonly object _gate = new();
    private readonly IVzStageInferenceBackend _backend;
    private readonly IVzModuleInferenceBackend _moduleBackend;
    private readonly SegmentationCropViewService _crop = new();
    private readonly string _extractDir;
    private readonly Dictionary<string, string> _weightPaths;
    private VzModelManifest _manifest;
    private VzModelRuntimeConfig _config;
    private VzDeviceResolution _device;
    private int _cpuShareToken;
    private bool _cpuShareIsCpu;
    private bool _disposed;

    private VzModelRuntime(
        string vzModelPath,
        VzModelManifest manifest,
        VzModelRuntimeConfig config,
        VzDeviceResolution device,
        IVzStageInferenceBackend backend,
        string extractDir,
        Dictionary<string, string> weightPaths,
        IVzModuleInferenceBackend? moduleBackend = null)
    {
        ModelPath = vzModelPath;
        _manifest = manifest;
        _config = config;
        _device = device;
        _backend = backend;
        _moduleBackend = moduleBackend ?? new NativeVzModuleInferenceBackend();
        _extractDir = extractDir;
        _weightPaths = weightPaths;
    }

    /// <summary>已載入的 .vzmodel 路徑。</summary>
    public string ModelPath { get; }

    /// <summary>唯讀結構清單。</summary>
    public VzModelManifest Manifest
    {
        get
        {
            lock (_gate)
                return _manifest.Clone();
        }
    }

    /// <summary>目前可調參數。</summary>
    public VzModelRuntimeConfig RuntimeConfig
    {
        get
        {
            lock (_gate)
                return _config.Clone();
        }
    }

    /// <summary>載入或最近一次解析後的繁中裝置狀態。</summary>
    public string DeviceStatusMessage
    {
        get
        {
            lock (_gate)
                return _device.Message;
        }
    }

    /// <summary>實際解析到的裝置。</summary>
    public VzDeviceMode ResolvedDevice
    {
        get
        {
            lock (_gate)
                return _device.Resolved;
        }
    }

    /// <summary>是否使用 FP16。</summary>
    public bool UsedFp16
    {
        get
        {
            lock (_gate)
                return _device.UseFp16;
        }
    }

    /// <summary>
    /// 載入 .vzmodel。device 預設 Auto：有 GPU 用 CUDA，否則回退 CPU FP32。
    /// 探測過程不會因缺少 nvcuda.dll 而崩潰。
    /// </summary>
    public static VzModelRuntime Load(
        string vzModelPath,
        VzDeviceMode device = VzDeviceMode.Auto,
        IVzStageInferenceBackend? backend = null,
        IVzModuleInferenceBackend? moduleBackend = null)
    {
        if (string.IsNullOrWhiteSpace(vzModelPath))
            throw new VzModelException(".vzmodel 路徑不可空白。");

        VzModelManifest manifest;
        VzModelRuntimeConfig config;
        using (var zip = VzModelPackager.OpenRead(vzModelPath))
        {
            manifest = VzModelPackager.ReadManifest(zip);
            config = VzModelPackager.ReadRuntimeConfig(zip);
        }

        VzModelPackager.EnsureRuntimeDoesNotMutateStructure(config, manifest);

        var requested = device;
        if (device == VzDeviceMode.Auto)
            requested = config.DeviceMode;

        var resolution = VzDeviceResolver.Resolve(requested, config.EnableFp16, config.GpuIndex);
        if (!resolution.Success)
            throw new VzModelException(resolution.Message);

        string extractDir = Path.Combine(Path.GetTempPath(), "VzAiStudioVzModel", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(extractDir);
        Dictionary<string, string> weights;
        try
        {
            weights = VzModelPackager.ExtractWeights(vzModelPath, extractDir);
        }
        catch
        {
            TryDeleteDir(extractDir);
            throw;
        }

        var runtime = new VzModelRuntime(
            Path.GetFullPath(vzModelPath),
            manifest,
            config,
            resolution,
            backend ?? new NativeVzStageInferenceBackend(),
            extractDir,
            weights,
            moduleBackend);
        VzAiStudio.Runtime.VzCpuShare.PrepareBeforeNativeLoad();
        if (string.Equals(config.CpuThreadMode, "fixed", StringComparison.OrdinalIgnoreCase) && config.CpuThreads > 0)
            VzAiStudio.Runtime.VzCpuShare.SetFixedThreads(config.CpuThreads);
        runtime._cpuShareIsCpu = resolution.Resolved != VzDeviceMode.Cuda;
        runtime._cpuShareToken = VzAiStudio.Runtime.VzCpuShare.RegisterSession(runtime._cpuShareIsCpu);
        return runtime;
    }

    /// <summary>
    /// 對記憶體影像執行多段串接推論，含預設不旋轉／可選旋轉裁切、AND／OR 過濾與綜合判定。
    /// </summary>
    public VzInspectionResult Infer(VzImageBuffer image)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(image);
        image = image.ValidateAndNormalize();

        var total = Stopwatch.StartNew();
        VzModelManifest manifest;
        VzModelRuntimeConfig config;
        VzDeviceResolution device;
        lock (_gate)
        {
            manifest = _manifest.Clone();
            config = _config.Clone();
            device = _device;
        }

        if (device.Resolved != VzDeviceMode.Cuda)
            VzAiStudio.Runtime.VzCpuShare.ApplyInferThreads();

        var result = new VzInspectionResult
        {
            ResolvedDevice = device.Resolved == VzDeviceMode.Cuda ? "CUDA" : "CPU",
            UsedFp16 = device.UseFp16,
            DeviceStatusMessage = device.Message
        };

        try
        {
            if (config.InputWidth != manifest.TrainInputWidth || config.InputHeight != manifest.TrainInputHeight)
            {
                result.Warnings.Add(
                    $"推論輸入解析度 {config.InputWidth}×{config.InputHeight} 與訓練尺寸 {manifest.TrainInputWidth}×{manifest.TrainInputHeight} 不一致，結果可能偏離訓練分佈。");
            }

            var rgb = image.ToRgb();
            var (work, roiOffsetX, roiOffsetY) = ApplyRoi(rgb, config.Roi);
            var defects = new List<MappedDefect>();
            byte[]? lastMask = null;
            int lastW = work.Width;
            int lastH = work.Height;
            string lastSegStageId = "";

            for (int stageIndex = 0; stageIndex < manifest.Stages.Count; stageIndex++)
            {
                var stage = manifest.Stages[stageIndex];
                var sw = Stopwatch.StartNew();
                if (stage.Kind == VzPipelineStageKind.Segmentation)
                {
                    var output = RunSegmentation(stage, work, manifest, config, device);
                    if (!output.Success)
                        throw new VzModelException(output.Message);
                    lastMask = VzMaskPostProcessor.Apply(output.ClassMask, output.Width, output.Height, config);
                    lastW = output.Width;
                    lastH = output.Height;
                    lastSegStageId = stage.Id;

                    bool hasLaterCrop = manifest.Stages.Skip(stageIndex + 1).Any(s => s.Kind == VzPipelineStageKind.CropView);
                    if (!hasLaterCrop)
                    {
                        defects.AddRange(ExtractDefectsFromMask(
                            lastMask, lastW, lastH, output.Scores, manifest, roiOffsetX, roiOffsetY, rgb.Width, rgb.Height));
                    }
                }
                else if (stage.Kind == VzPipelineStageKind.CropView)
                {
                    if (lastMask is null)
                        throw new VzModelException($"裁切階段「{stage.Id}」之前沒有可用的上游分割遮罩。");

                    var options = new SegmentationCropOptions
                    {
                        ClassName = string.IsNullOrWhiteSpace(stage.CropClassName) ? null : stage.CropClassName,
                        ClassId = stage.CropClassId,
                        ClassNames = BuildClassNameMap(manifest, stage),
                        ComponentMode = config.CropLargestComponentOnly
                            ? CropComponentMode.LargestComponent
                            : CropComponentMode.AllComponents,
                        Padding = config.CropPadding,
                        EnableRotationDeskew = config.EnableRotationDeskew
                    };

                    var views = _crop.BuildCropViews(work, lastMask, options);
                    VzPipelineStageSpec? downstream = null;
                    int downstreamIndex = -1;
                    for (int j = stageIndex + 1; j < manifest.Stages.Count; j++)
                    {
                        if (manifest.Stages[j].Kind == VzPipelineStageKind.Segmentation)
                        {
                            downstream = manifest.Stages[j];
                            downstreamIndex = j;
                            break;
                        }
                    }

                    defects.Clear();
                    if (downstream is null)
                    {
                        result.Warnings.Add($"裁切階段「{stage.Id}」之後沒有下游分割，僅完成裁切。");
                    }
                    else
                    {
                        double downstreamMs = 0;
                        foreach (var view in views)
                        {
                            var down = RunSegmentation(downstream, view.Image, manifest, config, device);
                            if (!down.Success)
                                throw new VzModelException(down.Message);
                            downstreamMs += down.ElapsedMs;
                            var processed = VzMaskPostProcessor.Apply(down.ClassMask, down.Width, down.Height, config);
                            var localDefects = ExtractLocalDefects(processed, down.Width, down.Height, down.Scores, manifest, downstream);
                            foreach (var local in localDefects)
                            {
                                var mapped = _crop.MapDefectToOriginal(view, local);
                                mapped = OffsetMapped(mapped, roiOffsetX, roiOffsetY);
                                defects.Add(mapped);
                            }
                        }

                        sw.Stop();
                        result.StageTimings.Add(new VzStageTiming
                        {
                            StageId = stage.Id,
                            StageName = string.IsNullOrWhiteSpace(stage.Name) ? stage.Id : stage.Name,
                            ElapsedMs = sw.Elapsed.TotalMilliseconds
                        });
                        result.StageTimings.Add(new VzStageTiming
                        {
                            StageId = downstream.Id,
                            StageName = string.IsNullOrWhiteSpace(downstream.Name) ? downstream.Id : downstream.Name,
                            ElapsedMs = downstreamMs
                        });
                        lastSegStageId = downstream.Id;
                        stageIndex = downstreamIndex;
                        continue;
                    }
                }
                else
                {
                    var module = RunModule(stage, work, manifest, config, device);
                    if (!module.Success)
                        throw new VzModelException(module.Message);
                    foreach (var region in module.Regions)
                    {
                        defects.Add(new MappedDefect
                        {
                            ClassId = region.ClassId,
                            ClassName = region.ClassName,
                            Area = region.Area,
                            Score = region.Score,
                            Box = new CropBox(region.X + roiOffsetX, region.Y + roiOffsetY, region.Width, region.Height)
                        });
                    }

                    if (string.Equals(module.Verdict, "NG", StringComparison.OrdinalIgnoreCase) && defects.Count == 0)
                    {
                        defects.Add(new MappedDefect
                        {
                            ClassId = 1,
                            ClassName = "NG",
                            Area = 1,
                            Score = 1,
                            Box = new CropBox(roiOffsetX, roiOffsetY, 1, 1)
                        });
                    }
                }

                sw.Stop();
                result.StageTimings.Add(new VzStageTiming
                {
                    StageId = stage.Id,
                    StageName = string.IsNullOrWhiteSpace(stage.Name) ? stage.Id : stage.Name,
                    ElapsedMs = sw.Elapsed.TotalMilliseconds
                });
            }

            _ = lastSegStageId;
            var samples = defects.Select(ToFilterSample).ToList();
            var decision = BooleanRuleEvaluator.FilterThenDecide(
                config.RegionFilter,
                config.ComprehensiveDecision,
                samples,
                rgb.Width,
                rgb.Height);

            result.Success = true;
            result.Verdict = decision.Verdict;
            result.HitRuleIds = decision.HitRuleIds;
            result.HitRuleNames = decision.HitRuleNames;
            result.Defects = decision.Regions.Select(ToDefectRegion).ToList();
            result.Message = decision.Message;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Verdict = "NG";
            result.ErrorMessage = ex.Message;
            result.Message = "推論失敗：" + ex.Message;
        }

        total.Stop();
        result.TotalElapsedMs = total.Elapsed.TotalMilliseconds;
        return result;
    }

    /// <summary>
    /// 即時更新可調參數並生效。若嘗試修改 manifest 唯讀結構參數，會丟出繁中例外。
    /// </summary>
    public void UpdateRuntimeConfig(Action<VzModelRuntimeConfig> edit)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(edit);
        lock (_gate)
        {
            var next = _config.Clone();
            edit(next);
            next.Clamp();
            VzModelPackager.EnsureRuntimeDoesNotMutateStructure(next, _manifest);
            next.RegionFilter?.Validate();
            next.ComprehensiveDecision?.Validate();
            _config = next;
            var requested = next.DeviceMode;
            var resolution = VzDeviceResolver.Resolve(requested, next.EnableFp16, next.GpuIndex);
            if (!resolution.Success)
                throw new VzModelException(resolution.Message);
            _device = resolution;
        }
    }

    /// <summary>嘗試修改唯讀 manifest。一律拒絕並丟出繁中例外。</summary>
    public void UpdateManifest(Action<VzModelManifest> edit)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(edit);
        var probe = _manifest.Clone();
        edit(probe);
        if (!string.Equals(probe.Backbone, _manifest.Backbone, StringComparison.Ordinal))
        {
            throw new VzModelReadOnlyParameterException(
                "Backbone",
                $"骨幹架構屬於 manifest 唯讀結構參數，禁止修改。目前值為「{_manifest.Backbone}」。");
        }

        if (probe.InputChannels != _manifest.InputChannels)
        {
            throw new VzModelReadOnlyParameterException(
                "InputChannels",
                $"輸入通道數屬於 manifest 唯讀結構參數，禁止修改。目前值為 {_manifest.InputChannels}。");
        }

        if (probe.ClassCount != _manifest.ClassCount)
        {
            throw new VzModelReadOnlyParameterException(
                "ClassCount",
                $"類別數量屬於 manifest 唯讀結構參數，禁止修改。目前值為 {_manifest.ClassCount}。");
        }

        if (!probe.Normalization.EqualsConstants(_manifest.Normalization))
        {
            throw new VzModelReadOnlyParameterException(
                "Normalization",
                "訓練正規化常數屬於 manifest 唯讀結構參數，禁止修改。");
        }

        throw new VzModelReadOnlyParameterException(
            "Manifest",
            "manifest.json 內的結構規格全部唯讀，產線程式不可修改。");
    }

    /// <summary>把修改後的 runtime_config.json 原子性回存進 .vzmodel，不破壞權重與唯讀 manifest。</summary>
    public void SaveRuntimeConfig(string? targetPath = null)
    {
        ThrowIfDisposed();
        VzModelRuntimeConfig config;
        lock (_gate)
            config = _config.Clone();
        VzModelPackager.SaveRuntimeConfig(ModelPath, config, targetPath);
        if (!string.IsNullOrWhiteSpace(targetPath))
        {
            // 若另存新檔，記憶體中的來源路徑維持不變。
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        VzAiStudio.Runtime.VzCpuShare.UnregisterSession(_cpuShareToken, _cpuShareIsCpu);
        _cpuShareToken = 0;
        TryDeleteDir(_extractDir);
    }

    private VzModuleInferenceOutput RunModule(
        VzPipelineStageSpec stage,
        RgbImageBuffer image,
        VzModelManifest manifest,
        VzModelRuntimeConfig config,
        VzDeviceResolution device)
    {
        string weightsPath = "";
        if (!string.IsNullOrWhiteSpace(stage.WeightsFile))
            _weightPaths.TryGetValue(stage.WeightsFile, out weightsPath!);

        return _moduleBackend.Infer(new VzStageInferenceRequest
        {
            StageId = stage.Id,
            Stage = stage,
            WeightsPath = weightsPath ?? "",
            Image = ToInferBuffer(image),
            Manifest = manifest,
            Config = config,
            ResolvedDevice = device.Resolved,
            UseFp16 = device.UseFp16
        });
    }

    /// <summary>灰階影像維持 1 通道，彩色維持 3 通道。</summary>
    private static VzImageBuffer ToInferBuffer(RgbImageBuffer image) =>
        image.IsGrayscale
            ? VzImageBuffer.FromGray(image.Width, image.Height, image.ToGrayscaleBytes())
            : VzImageBuffer.FromRgb(image);

    private VzStageInferenceOutput RunSegmentation(
        VzPipelineStageSpec stage,
        RgbImageBuffer image,
        VzModelManifest manifest,
        VzModelRuntimeConfig config,
        VzDeviceResolution device)
    {
        string weightsPath = "";
        if (!string.IsNullOrWhiteSpace(stage.WeightsFile))
            _weightPaths.TryGetValue(stage.WeightsFile, out weightsPath!);

        if (config.SplitW <= 1 && config.SplitH <= 1)
        {
            return _backend.Infer(new VzStageInferenceRequest
            {
                StageId = stage.Id,
                Stage = stage,
                WeightsPath = weightsPath ?? "",
                Image = ToInferBuffer(image),
                Manifest = manifest,
                Config = config,
                ResolvedDevice = device.Resolved,
                UseFp16 = device.UseFp16
            });
        }

        return InferSplit(stage, image, manifest, config, device, weightsPath ?? "");
    }

    private VzStageInferenceOutput InferSplit(
        VzPipelineStageSpec stage,
        RgbImageBuffer image,
        VzModelManifest manifest,
        VzModelRuntimeConfig config,
        VzDeviceResolution device,
        string weightsPath)
    {
        int splitW = Math.Max(1, config.SplitW);
        int splitH = Math.Max(1, config.SplitH);
        int overlap = Math.Max(0, config.TileOverlap);
        int tileW = Math.Max(1, (int)Math.Ceiling(image.Width / (double)splitW) + overlap);
        int tileH = Math.Max(1, (int)Math.Ceiling(image.Height / (double)splitH) + overlap);
        var merged = new byte[image.Width * image.Height];
        var scores = new float[merged.Length];
        double elapsed = 0;

        for (int row = 0; row < splitH; row++)
        {
            for (int col = 0; col < splitW; col++)
            {
                int x0 = Math.Clamp(col * (image.Width / splitW) - (col == 0 ? 0 : overlap / 2), 0, image.Width - 1);
                int y0 = Math.Clamp(row * (image.Height / splitH) - (row == 0 ? 0 : overlap / 2), 0, image.Height - 1);
                int tw = Math.Min(tileW, image.Width - x0);
                int th = Math.Min(tileH, image.Height - y0);
                var tile = SegmentationCropViewService.CropAxisAligned(image, x0, y0, tw, th);
                var output = _backend.Infer(new VzStageInferenceRequest
                {
                    StageId = stage.Id,
                    Stage = stage,
                    WeightsPath = weightsPath,
                    Image = ToInferBuffer(tile),
                    Manifest = manifest,
                    Config = config,
                    ResolvedDevice = device.Resolved,
                    UseFp16 = device.UseFp16
                });
                if (!output.Success)
                    return output;
                elapsed += output.ElapsedMs;
                for (int y = 0; y < th && y < output.Height; y++)
                {
                    for (int x = 0; x < tw && x < output.Width; x++)
                    {
                        int dx = x0 + x;
                        int dy = y0 + y;
                        if ((uint)dx >= (uint)image.Width || (uint)dy >= (uint)image.Height)
                            continue;
                        int di = dy * image.Width + dx;
                        byte label = output.ClassMask[y * output.Width + x];
                        float score = output.Scores.Length > y * output.Width + x
                            ? output.Scores[y * output.Width + x]
                            : (label == 0 ? 0f : 1f);
                        if (label != 0 && score >= scores[di])
                        {
                            merged[di] = label;
                            scores[di] = score;
                        }
                    }
                }
            }
        }

        return new VzStageInferenceOutput
        {
            Success = true,
            Message = "分段推論完成。",
            ClassMask = merged,
            Scores = scores,
            Width = image.Width,
            Height = image.Height,
            ElapsedMs = elapsed
        };
    }

    private static (RgbImageBuffer Image, int OffsetX, int OffsetY) ApplyRoi(RgbImageBuffer image, VzRoiRect roi)
    {
        if (roi is null || !roi.Enabled)
            return (image, 0, 0);
        int x = Math.Clamp(roi.X, 0, image.Width - 1);
        int y = Math.Clamp(roi.Y, 0, image.Height - 1);
        int w = Math.Clamp(roi.Width, 1, image.Width - x);
        int h = Math.Clamp(roi.Height, 1, image.Height - y);
        return (SegmentationCropViewService.CropAxisAligned(image, x, y, w, h), x, y);
    }

    private static Dictionary<int, string> BuildClassNameMap(VzModelManifest manifest, VzPipelineStageSpec stage)
    {
        var map = new Dictionary<int, string>();
        foreach (var c in manifest.Classes)
            map[c.Id] = c.Name;
        foreach (var c in stage.Classes)
            map[c.Id] = c.Name;
        return map;
    }

    private static List<MappedDefect> ExtractDefectsFromMask(
        byte[] mask,
        int width,
        int height,
        float[] scores,
        VzModelManifest manifest,
        int offsetX,
        int offsetY,
        int originalWidth,
        int originalHeight)
    {
        var names = manifest.Classes.ToDictionary(c => c.Id, c => c.Name);
        var components = CropMaskGeometry.ExtractComponents(
            mask, width, height, id => id != 0, id => names.TryGetValue(id, out var n) ? n : $"類別{id}", 1);
        var list = new List<MappedDefect>();
        foreach (var c in components)
        {
            double score = MeanScore(scores, width, c);
            var box = new CropBox(c.MinX + offsetX, c.MinY + offsetY, c.MaxX - c.MinX + 1, c.MaxY - c.MinY + 1);
            list.Add(new MappedDefect
            {
                Id = Guid.NewGuid().ToString("N"),
                ClassId = c.ClassId,
                ClassName = c.ClassName,
                Score = score,
                Area = c.Area,
                Box = box,
                Center = new CropPoint(box.CenterX, box.CenterY),
                Contour =
                [
                    new CropPoint(box.X, box.Y),
                    new CropPoint(box.X + box.Width, box.Y),
                    new CropPoint(box.X + box.Width, box.Y + box.Height),
                    new CropPoint(box.X, box.Y + box.Height)
                ]
            });
        }

        _ = originalWidth;
        _ = originalHeight;
        return list;
    }

    private static List<CropDefectSample> ExtractLocalDefects(
        byte[] mask,
        int width,
        int height,
        float[] scores,
        VzModelManifest manifest,
        VzPipelineStageSpec stage)
    {
        var names = BuildClassNameMap(manifest, stage);
        var components = CropMaskGeometry.ExtractComponents(
            mask, width, height, id => id != 0, id => names.TryGetValue(id, out var n) ? n : $"類別{id}", 1);
        var list = new List<CropDefectSample>();
        foreach (var c in components)
        {
            var localMask = new byte[width * height];
            foreach (var p in c.Pixels)
                localMask[(int)p.Y * width + (int)p.X] = (byte)c.ClassId;
            list.Add(new CropDefectSample
            {
                ClassId = c.ClassId,
                ClassName = c.ClassName,
                Score = MeanScore(scores, width, c),
                Box = new CropBox(c.MinX, c.MinY, c.MaxX - c.MinX + 1, c.MaxY - c.MinY + 1),
                Center = new CropPoint((c.MinX + c.MaxX) / 2.0, (c.MinY + c.MaxY) / 2.0),
                Contour =
                [
                    new CropPoint(c.MinX, c.MinY),
                    new CropPoint(c.MaxX, c.MinY),
                    new CropPoint(c.MaxX, c.MaxY),
                    new CropPoint(c.MinX, c.MaxY)
                ],
                Mask = localMask,
                MaskWidth = width,
                MaskHeight = height
            });
        }

        return list;
    }

    private static double MeanScore(float[] scores, int width, MaskComponent component)
    {
        if (scores is null || scores.Length == 0 || component.Pixels.Count == 0)
            return 1.0;
        double sum = 0;
        int count = 0;
        foreach (var p in component.Pixels)
        {
            int i = (int)p.Y * width + (int)p.X;
            if ((uint)i < (uint)scores.Length)
            {
                sum += scores[i];
                count++;
            }
        }

        return count == 0 ? 1.0 : sum / count;
    }

    private static MappedDefect OffsetMapped(MappedDefect defect, int offsetX, int offsetY)
    {
        if (offsetX == 0 && offsetY == 0)
            return defect;
        defect.Box = new CropBox(defect.Box.X + offsetX, defect.Box.Y + offsetY, defect.Box.Width, defect.Box.Height);
        defect.Center = new CropPoint(defect.Center.X + offsetX, defect.Center.Y + offsetY);
        defect.Contour = defect.Contour.Select(p => new CropPoint(p.X + offsetX, p.Y + offsetY)).ToList();
        return defect;
    }

    private static FilterRegionSample ToFilterSample(MappedDefect defect) => new()
    {
        Id = defect.Id,
        ClassName = defect.ClassName,
        ClassId = defect.ClassId,
        Area = defect.Area,
        Score = defect.Score,
        Width = defect.Box.Width,
        Height = defect.Box.Height,
        X = defect.Box.X,
        Y = defect.Box.Y,
        CenterX = defect.Center.X,
        CenterY = defect.Center.Y,
        Contour = defect.Contour.Select(p => new FilterPoint(p.X, p.Y)).ToList()
    };

    private static VzDefectRegion ToDefectRegion(FilterRegionSample sample) => new()
    {
        Id = sample.Id,
        ClassId = sample.ClassId,
        ClassName = sample.ClassName,
        Area = sample.Area,
        Score = sample.Score,
        X = sample.X,
        Y = sample.Y,
        Width = sample.Width,
        Height = sample.Height,
        CenterX = sample.CenterX,
        CenterY = sample.CenterY,
        Contour = sample.Contour.ToList()
    };

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(VzModelRuntime), "VzModelRuntime 已釋放。");
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // 暫存目錄清理失敗不影響推論結果。
        }
    }
}
