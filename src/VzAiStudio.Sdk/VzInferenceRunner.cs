using System.Diagnostics;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Sdk;

/// <summary>
/// C# 二次開發推理執行器。流程對齊：探測硬體 → 載入專案或模型封裝 → Infer → 讀取結果。
/// 實作 <see cref="IDisposable"/>，可重複釋放。
/// 本 SDK 僅支援 VzAiStudio 自有格式，不能載入其他軟體的模型封裝或推理執行庫。
/// </summary>
public sealed class VzInferenceRunner : IDisposable
{
    /// <summary>誠實聲明：本介面與其他軟體的格式不相容。</summary>
    public const string CompatibilityHonesty =
        "本 SDK 僅支援 VzAiStudio 自有格式，不能載入其他軟體的模型封裝或推理執行庫。";

    private readonly object _gate = new();
    private readonly VzInferenceOptions _options;
    private readonly SdkFlowPipeline _pipeline = new();
    private readonly ProjectService _projects = new();
    private readonly ModelExportService _exports = new();
    private OpenProjectState? _project;
    private string? _loadedKind;
    private string? _tempRoot;
    private bool _disposed;
    private HardwareSettingsDocument? _previousHardware;
    private int _cpuShareToken;
    private bool _cpuShareIsCpu;

    /// <summary>使用指定選項建立執行器。options 為 null 時使用預設值。</summary>
    public VzInferenceRunner(VzInferenceOptions? options = null)
    {
        _options = (options ?? VzInferenceOptions.CreateDefault()).Clone();
        _options.Clamp();
        VzAiStudio.Runtime.VzCpuShare.PrepareBeforeNativeLoad();
        if (string.Equals(_options.CpuThreadMode, "fixed", StringComparison.OrdinalIgnoreCase) && _options.CpuThreads > 0)
            VzAiStudio.Runtime.VzCpuShare.SetFixedThreads(_options.CpuThreads);
        else
            VzAiStudio.Runtime.VzCpuShare.SetFixedThreads(0);
        if (!string.IsNullOrWhiteSpace(_options.NativeDllDirectory))
            NativeSegmentationBridge.PreferredNativeDirectory = _options.NativeDllDirectory;
    }

    /// <summary>目前選項。</summary>
    public VzInferenceOptions Options => _options.Clone();

    /// <summary>是否已載入專案或模型封裝。</summary>
    public bool IsLoaded => _project is not null;

    /// <summary>已載入來源說明。</summary>
    public string LoadedDescription => _loadedKind ?? "";

    /// <summary>
    /// 探測硬體與 CPU／CUDA 狀態。無顯卡時不會崩潰，並回傳繁中說明。
    /// </summary>
    public VzHardwareStatus ProbeHardware()
    {
        ThrowIfDisposed();
        ApplyHardware();
        try
        {
            var probe = _pipeline.Native.Probe();
            var decision = ResolveDevice(probe.CudaAvailable);
            return new VzHardwareStatus
            {
                NativeDllLoaded = probe.DllLoaded,
                LibTorchLinked = probe.HasLibTorch,
                CudaAvailable = probe.CudaAvailable,
                NvCudaPresent = probe.NvCudaPresent,
                GpuName = probe.DeviceName ?? "",
                GpuCount = probe.DeviceCount,
                CpuThreads = decision.CpuThreads,
                TorchVersion = probe.TorchVersion ?? "",
                DefaultDevice = decision.Success
                    ? (decision.Resolved == ComputeDeviceMode.Cuda ? (string.IsNullOrWhiteSpace(probe.DeviceName) ? "CUDA" : probe.DeviceName) : "CPU")
                    : "CUDA",
                Message = BuildProbeMessage(probe, decision)
            };
        }
        finally
        {
            RestoreHardware();
        }
    }

    /// <summary>
    /// 載入專案資料夾內的樹狀流程、各節點參數、模型權重與綜合判定規則。
    /// 若指定 <paramref name="versionId"/>，會以該版本快照覆蓋流程與模型後再推理。
    /// </summary>
    public void LoadProject(string projectFolder, string? versionId = null)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(projectFolder))
            throw new InvalidOperationException("專案資料夾不可空白。");
        if (projectFolder.EndsWith(".vfmodel", StringComparison.OrdinalIgnoreCase) ||
            Directory.Exists(projectFolder) && Directory.GetFiles(projectFolder, "*.vfmodel").Length > 0)
            throw new InvalidOperationException("偵測到其他軟體的模型封裝。" + CompatibilityHonesty);

        if (!Directory.Exists(projectFolder))
            throw new InvalidOperationException($"找不到專案資料夾：{projectFolder}");
        if (!File.Exists(Path.Combine(projectFolder, StudioFormat.ProjectDescriptorFileName)))
            throw new InvalidOperationException($"不是有效的 VzAiStudio 專案（缺少 {StudioFormat.ProjectDescriptorFileName}）：{projectFolder}");

        try
        {
            OpenProjectState opened;
            if (!string.IsNullOrWhiteSpace(versionId))
            {
                var overlay = OverlayVersion(projectFolder, versionId);
                opened = _projects.Open(overlay);
            }
            else
            {
                opened = _projects.Open(projectFolder);
            }

            if (_options.StrictVerifyWeights)
                VerifyProjectWeights(opened);

            ReplaceProject(opened, string.IsNullOrWhiteSpace(versionId)
                ? $"專案：{opened.Document.Name}"
                : $"專案：{opened.Document.Name}（版本 {versionId}）");
            RegisterCpuShareSession();
            new SegmentationTrainingService().PreloadProjectRfDetrSeg(opened);
        }
        catch (StudioException ex)
        {
            throw new InvalidOperationException(ex.Message);
        }
    }

    /// <summary>
    /// 載入第 14 階段匯出的 VzAiStudio 模型封裝。會讀取 manifest.json，並驗證格式版本與不相容聲明。
    /// </summary>
    public void LoadModelPackage(string packageFolder)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(packageFolder))
            throw new InvalidOperationException("模型封裝資料夾不可空白。");
        if (packageFolder.EndsWith(".vfmodel", StringComparison.OrdinalIgnoreCase) ||
            File.Exists(packageFolder) && packageFolder.EndsWith(".vfmodel", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不可載入其他軟體的模型封裝。" + CompatibilityHonesty);
        if (!Directory.Exists(packageFolder))
            throw new InvalidOperationException($"找不到模型封裝資料夾：{packageFolder}");
        if (Directory.GetFiles(packageFolder, "*.vfmodel", SearchOption.AllDirectories).Length > 0)
            throw new InvalidOperationException("封裝內含其他軟體的模型檔。" + CompatibilityHonesty);

        var manifestPath = Path.Combine(packageFolder, "manifest.json");
        if (!File.Exists(manifestPath))
            throw new InvalidOperationException("模型封裝缺少 manifest.json。");

        ModelExportManifest manifest;
        try
        {
            manifest = _exports.ReadManifest(packageFolder);
        }
        catch (StudioException ex)
        {
            throw new InvalidOperationException(ex.Message + " " + CompatibilityHonesty);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("模型封裝清單損壞或無法解析：" + ex.Message);
        }

        if (!string.Equals(manifest.Format, "vzmodel-export", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"不支援的模型封裝格式：{manifest.Format}。{CompatibilityHonesty}");
        if (manifest.FormatVersion > 1)
            throw new InvalidOperationException($"模型封裝格式版本 {manifest.FormatVersion} 高於目前 SDK 支援的版本 1。");
        if (string.IsNullOrWhiteSpace(manifest.NodeId) || string.IsNullOrWhiteSpace(manifest.TypeId))
            throw new InvalidOperationException("模型封裝清單缺少 NodeId 或 TypeId。");

        if (_options.StrictVerifyWeights)
        {
            foreach (var relative in manifest.Files)
            {
                var path = Path.Combine(packageFolder, relative.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(path))
                    throw new InvalidOperationException($"模型封裝清單列出的檔案不存在：{relative}");
            }
        }

        var parent = Path.Combine(Path.GetTempPath(), "VzAiStudioSdk", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent);
        var created = _projects.Create(parent, "封裝專案", "SDK 模型封裝暫存專案");
        var editor = new FlowEditorState(created.Flow);
        var input = FlowGraph.FindInputNode(editor.Document) ?? throw new InvalidOperationException("無法建立暫存流程。");
        var added = editor.AddNode(manifest.TypeId, input.Id);
        if (!added.Success)
            throw new InvalidOperationException("無法把模型封裝類型加入暫存流程：" + added.Message);
        new FlowService().Save(created.RootPath, editor.Document);
        created.Flow = editor.Document;

        var destModels = Path.Combine(created.RootPath, StudioFormat.ModelsFolderName, manifest.NodeId);
        // 流程節點 Id 可能與匯出時不同，因此同時複製到實際節點 Id。
        var liveNode = created.Flow.Nodes.First(n => string.Equals(n.TypeId, manifest.TypeId, StringComparison.OrdinalIgnoreCase));
        destModels = Path.Combine(created.RootPath, StudioFormat.ModelsFolderName, liveNode.Id);
        CopyDirectory(packageFolder, destModels);
        ReplaceTempRoot(Path.GetDirectoryName(created.RootPath)!);
        ReplaceProject(created, $"模型封裝：{manifest.ModuleName}（{manifest.TypeId}）");
        RegisterCpuShareSession();
        new SegmentationTrainingService().PreloadProjectRfDetrSeg(created);
    }

    /// <summary>對單張影像執行流程推理與綜合判定。</summary>
    public VzInferenceResult Infer(VzImageInput image) => InferAsync(image).GetAwaiter().GetResult();

    /// <summary>非同步推理，支援取消。取消時回傳 Ok=false 與繁中說明，不會讓呼叫端收到未處理的 TaskCanceledException。</summary>
    public Task<VzInferenceResult> InferAsync(VzImageInput image, CancellationToken ct = default) =>
        Task.Run(() => InferCore(image, ct));

    /// <summary>批次推理。任一張失敗不會中止後續影像，但取消權杖會立刻停止。</summary>
    public IReadOnlyList<VzInferenceResult> InferBatch(IEnumerable<VzImageInput> images, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(images);
        var list = new List<VzInferenceResult>();
        foreach (var image in images)
        {
            ct.ThrowIfCancellationRequested();
            list.Add(InferCore(image, ct));
        }

        return list;
    }

    /// <summary>釋放執行器。可重複呼叫。</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            RestoreHardware();
            CleanupTemp();
            UnregisterCpuShareSession();
            _project = null;
        }
    }

    private VzInferenceResult InferCore(VzImageInput image, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var result = new VzInferenceResult
        {
            RequestedDevice = DeviceName(_options.DeviceMode),
            ImageWidth = image?.Width ?? 0,
            ImageHeight = image?.Height ?? 0,
            Channels = image?.Channels ?? 0
        };

        try
        {
            ThrowIfDisposed();
            if (image is null)
                throw new InvalidOperationException("影像輸入不可為 null。");
            if (_project is null)
                throw new InvalidOperationException("尚未載入專案或模型封裝。請先呼叫 LoadProject 或 LoadModelPackage。");

            ct.ThrowIfCancellationRequested();
            ApplyHardware();
            var probe = _pipeline.Native.Probe();
            var decision = ResolveDevice(probe.CudaAvailable);
            result.DeviceMessage = decision.Message;
            result.UsedFp16 = decision.UseFp16;
            result.ResolvedDevice = decision.Resolved == ComputeDeviceMode.Cuda
                ? (string.IsNullOrWhiteSpace(probe.DeviceName) ? "CUDA" : probe.DeviceName)
                : "CPU";

            if (!decision.Success)
            {
                result.Ok = false;
                result.ErrorMessage = decision.Message;
                result.Judgment = new VzJudgmentResult { Verdict = "Unknown", Reason = decision.Message };
                return result;
            }

            if (decision.Resolved == ComputeDeviceMode.Cpu)
            {
                result.UsedFp16 = false;
                VzAiStudio.Runtime.VzCpuShare.ApplyInferThreads();
            }

            var imageId = "sdk" + Guid.NewGuid().ToString("N")[..12];
            int cpuThreads = string.Equals(_options.CpuThreadMode, "fixed", StringComparison.OrdinalIgnoreCase)
                ? _options.CpuThreads
                : 0;
            var nodes = _pipeline.Run(_project, image, imageId, decision.Resolved, cpuThreads, ct);
            result.Nodes = nodes;
            result.Judgment = _pipeline.EvaluateJudgment(_project, image, imageId, nodes);
            result.Ok = true;
            if (nodes.Any(n => n.Status == VzNodeStatus.Failed))
            {
                result.Ok = false;
                result.ErrorMessage = string.Join("；", nodes.Where(n => n.Status == VzNodeStatus.Failed).Select(n => n.NodeName + "：" + n.ErrorOrNote));
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            result.Ok = false;
            result.ErrorMessage = "推理已取消。";
            result.Judgment = new VzJudgmentResult { Verdict = "Unknown", Reason = "推理已取消。" };
            return result;
        }
        catch (ObjectDisposedException ex)
        {
            result.Ok = false;
            result.ErrorMessage = ex.Message;
            return result;
        }
        catch (Exception ex)
        {
            result.Ok = false;
            result.ErrorMessage = ex.Message;
            result.Judgment = new VzJudgmentResult { Verdict = "Unknown", Reason = ex.Message };
            return result;
        }
        finally
        {
            sw.Stop();
            result.TotalElapsedMs = sw.Elapsed.TotalMilliseconds;
            RestoreHardware();
        }
    }

    private ComputeDeviceDecision ResolveDevice(bool cudaAvailable)
    {
        var requested = _options.DeviceMode switch
        {
            VzDeviceMode.Cuda => ComputeDeviceMode.Cuda,
            VzDeviceMode.Cpu => ComputeDeviceMode.Cpu,
            _ => ComputeDeviceMode.Auto
        };
        return ComputeDeviceSelector.Resolve(requested, cudaAvailable, requestedFp16: false, _options.CpuThreads, _options.MaxGpuCount);
    }

    private void ApplyHardware()
    {
        _previousHardware ??= HardwareRuntime.Current;
        var settings = HardwareRuntime.Current;
        settings.Infer.DeviceMode = _options.DeviceMode switch
        {
            VzDeviceMode.Cuda => ComputeDeviceMode.Cuda,
            VzDeviceMode.Cpu => ComputeDeviceMode.Cpu,
            _ => ComputeDeviceMode.Auto
        };
        settings.Infer.MaxGpuCount = _options.MaxGpuCount;
        settings.Infer.CpuThreads = string.Equals(_options.CpuThreadMode, "fixed", StringComparison.OrdinalIgnoreCase)
            ? _options.CpuThreads
            : 0;
        if (_options.GpuPriority is { Count: > 0 })
            settings.Infer.GpuPriority = _options.GpuPriority.ToList();
        HardwareRuntime.Apply(settings);
        if (!string.IsNullOrWhiteSpace(_options.NativeDllDirectory))
            NativeSegmentationBridge.PreferredNativeDirectory = _options.NativeDllDirectory;
    }

    private void RestoreHardware()
    {
        if (_previousHardware is null)
            return;
        HardwareRuntime.Apply(_previousHardware);
        _previousHardware = null;
    }

    private void VerifyProjectWeights(OpenProjectState project)
    {
        var models = Path.Combine(project.RootPath, StudioFormat.ModelsFolderName);
        if (!Directory.Exists(models))
            return;
        foreach (var dir in Directory.GetDirectories(models))
        {
            foreach (var file in Directory.GetFiles(dir, "model.*"))
            {
                var info = new FileInfo(file);
                if (info.Length <= 0)
                    throw new InvalidOperationException($"權重檔是空的，無法通過一致性檢查：{file}");
            }
        }
    }

    private string OverlayVersion(string projectFolder, string versionId)
    {
        var versionDir = Path.Combine(projectFolder, StudioFormat.VersionsFolderName, versionId);
        if (!Directory.Exists(versionDir))
            throw new InvalidOperationException($"找不到版本快照：{versionId}");
        var descriptor = Path.Combine(versionDir, StudioFormat.VersionDescriptorFileName);
        if (!File.Exists(descriptor))
            throw new InvalidOperationException($"版本快照缺少 {StudioFormat.VersionDescriptorFileName}。");

        var temp = Path.Combine(Path.GetTempPath(), "VzAiStudioSdk", Guid.NewGuid().ToString("N"), "版本專案");
        CopyDirectory(projectFolder, temp);
        foreach (var name in new[] { StudioFormat.LabelsFolderName, StudioFormat.ModelsFolderName, StudioFormat.ViewsFolderName, StudioFormat.JudgmentsFolderName, StudioFormat.ToolsFolderName })
        {
            var source = Path.Combine(versionDir, name);
            var dest = Path.Combine(temp, name);
            if (!Directory.Exists(source))
                continue;
            if (Directory.Exists(dest))
                Directory.Delete(dest, true);
            CopyDirectory(source, dest);
        }

        var versionFlow = Path.Combine(versionDir, StudioFormat.VersionFlowFileName);
        if (File.Exists(versionFlow))
            File.Copy(versionFlow, Path.Combine(temp, StudioFormat.FlowFileName), overwrite: true);

        ReplaceTempRoot(Path.GetDirectoryName(temp)!);
        return temp;
    }

    private void ReplaceProject(OpenProjectState project, string description)
    {
        UnregisterCpuShareSession();
        _project = project;
        _loadedKind = description;
    }

    private void RegisterCpuShareSession()
    {
        UnregisterCpuShareSession();
        var probe = _pipeline.Native.Probe();
        var decision = ResolveDevice(probe.CudaAvailable);
        _cpuShareIsCpu = !decision.Success || decision.Resolved != ComputeDeviceMode.Cuda;
        _cpuShareToken = VzAiStudio.Runtime.VzCpuShare.RegisterSession(_cpuShareIsCpu);
    }

    private void UnregisterCpuShareSession()
    {
        if (_cpuShareToken <= 0)
            return;
        VzAiStudio.Runtime.VzCpuShare.UnregisterSession(_cpuShareToken, _cpuShareIsCpu);
        _cpuShareToken = 0;
    }

    private void ReplaceTempRoot(string tempRoot)
    {
        CleanupTemp();
        _tempRoot = tempRoot;
    }

    private void CleanupTemp()
    {
        if (string.IsNullOrWhiteSpace(_tempRoot))
            return;
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, true);
        }
        catch
        {
            // 暫存清理失敗不影響呼叫端。
        }

        _tempRoot = null;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(VzInferenceRunner), "推理執行器已釋放，無法再呼叫 Infer。請重新建立 VzInferenceRunner。");
    }

    private static string DeviceName(VzDeviceMode mode) => mode switch
    {
        VzDeviceMode.Cuda => "CUDA",
        VzDeviceMode.Cpu => "CPU",
        _ => "Auto"
    };

    private static string BuildProbeMessage(NativeDeviceProbe probe, ComputeDeviceDecision decision)
    {
        var parts = new List<string>();
        if (!probe.DllLoaded)
            parts.Add(string.IsNullOrWhiteSpace(probe.Message) ? "尚未載入 VzAiStudio.Native。" : probe.Message);
        else if (!probe.HasLibTorch)
            parts.Add(string.IsNullOrWhiteSpace(probe.Message) ? "已載入原生 DLL，但未連結 LibTorch。傳統工具與 EL 工具仍可執行。" : probe.Message);
        if (!decision.Success)
            parts.Add(decision.Message);
        else if (!string.IsNullOrWhiteSpace(decision.Message))
            parts.Add(decision.Message);
        if (parts.Count == 0)
            parts.Add("硬體探測完成。");
        return string.Join(" ", parts);
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, dir);
            if (relative.StartsWith(StudioFormat.VersionsFolderName, StringComparison.OrdinalIgnoreCase) &&
                source.EndsWith(Path.DirectorySeparatorChar) == false)
            {
                // 版本 overlay 的目的地仍複製 versions 以外的工作內容；完整專案複製時保留 versions。
            }

            Directory.CreateDirectory(Path.Combine(dest, relative));
        }

        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(dest, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}
