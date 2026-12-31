using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace VzAiStudio.Runtime
{
    /// <summary>
    /// 單一 .vzmodel 的產線推論實例。
    /// 載入時將權重解壓至純 ASCII 暫存目錄。不同相機／站別應各開一個實例，彼此可真正並行。
    /// 同一個實例的 Run／Warmup／UpdateRuntimeConfig／Dispose 會以實例鎖序列化；多執行緒共用同一個實例時不必再自行加鎖，但仍建議一條推論執行緒對應一個實例。
    /// </summary>
    public sealed class VzModelSession : IDisposable
    {
        private const string ManifestFileName = "manifest.json";
        private const string RuntimeConfigFileName = "runtime_config.json";
        private const string WeightsFolderName = "weights";

        private readonly string _extractDir;
        private readonly Dictionary<string, string> _weightPaths;
        private readonly object _configGate = new object();
        private readonly object _sessionGate = new object();
        private VzModelManifest _manifest;
        private VzRuntimeConfig _runtimeConfig;
        private VzDeviceMode _resolvedDevice;
        private bool _usedFp16;
        private string _deviceStatusMessage;
        private int _cpuIntraThreads;
        private int _cpuShareToken;
        private bool _cpuShareIsCpu;
        private bool _gcLatencyHeld;
        private bool _disposed;
        private string _manifestText = "";
        private volatile Pipeline.VzFlowEngine? _engine;
        private Pipeline.IVzInferenceBackend? _backend;
        private int _engineThreads;
        private VzWarmupOptions _warmupOptions = new VzWarmupOptions();
        private VzWarmupResult _lastWarmup = new VzWarmupResult { Skipped = true, Message = "尚未預熱。" };

        private VzModelSession(
            string modelPath,
            string extractDir,
            Dictionary<string, string> weightPaths,
            VzModelManifest manifest,
            VzRuntimeConfig runtimeConfig,
            VzDeviceMode resolvedDevice,
            bool usedFp16,
            string deviceStatusMessage,
            int cpuIntraThreads)
        {
            ModelPath = modelPath;
            _extractDir = extractDir;
            _weightPaths = weightPaths;
            _manifest = manifest;
            _runtimeConfig = runtimeConfig;
            _resolvedDevice = resolvedDevice;
            _usedFp16 = usedFp16;
            _deviceStatusMessage = deviceStatusMessage;
            _cpuIntraThreads = cpuIntraThreads;
        }

        /// <summary>原始 .vzmodel 路徑。</summary>
        public string ModelPath { get; }

        /// <summary>唯讀模型結構清單複本。</summary>
        public VzModelManifest Manifest => _manifest.Clone();

        /// <summary>目前產線可調參數複本。</summary>
        public VzRuntimeConfig RuntimeConfig
        {
            get { lock (_configGate) return _runtimeConfig.Clone(); }
        }

        /// <summary>實際解析後的運算裝置（Cuda 或 Cpu）。</summary>
        public VzDeviceMode ResolvedDevice => _resolvedDevice;

        /// <summary>是否實際啟用 CUDA FP16（CPU 強制為 false）。</summary>
        public bool UsedFp16 => _usedFp16;

        /// <summary>繁體中文裝置狀態說明。</summary>
        public string DeviceStatusMessage => _deviceStatusMessage;

        /// <summary>此實例的 CPU intra-op 執行緒數。0 表示自動（實體核心÷CPU 模型數）；大於 0 表示固定 N。</summary>
        public int CpuIntraThreads
        {
            get { lock (_sessionGate) return _cpuIntraThreads; }
            set { lock (_sessionGate) _cpuIntraThreads = Math.Max(0, Math.Min(256, value)); }
        }

        /// <summary>工作階段是否已釋放。</summary>
        public bool IsDisposed
        {
            get { lock (_sessionGate) return _disposed; }
        }

        /// <summary>最近一次預熱結果。Open 預設會預熱，因此載入後即可讀取。</summary>
        public VzWarmupResult LastWarmup => _lastWarmup;

        /// <summary>
        /// 開啟 .vzmodel 封裝並準備推論實例。
        /// cpuIntraThreads 預設 0（自動：實體核心÷同時開著的 CPU 模型數）。大於 0 表示固定 N。
        /// 原生 DLL 仍從 exe 旁、PreferredNativeDirectory 或 VZ_LIBTORCH_DIR 搜尋。
        /// </summary>
        public static VzModelSession Open(
            string vzModelPath,
            VzDeviceMode? overrideDevice = null,
            bool? overrideFp16 = null,
            int cpuIntraThreads = 0) => OpenCore(vzModelPath, overrideDevice, overrideFp16, cpuIntraThreads, null, null, true);

        /// <summary>
        /// 開啟 .vzmodel，並可指定 VzAiStudio.Native.dll 與 LibTorch DLL 目錄。
        /// 未填目錄時行為與舊多載相同。必須在第一次載入原生 DLL 之前呼叫。
        /// </summary>
        public static VzModelSession Open(string vzModelPath, VzModelOpenOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            VzNativeBridge.ConfigureDllDirectories(options.NativeDllDirectory, options.LibTorchDirectory);
            return OpenCore(vzModelPath, options.DeviceMode, options.EnableFp16, options.CpuIntraThreads, null, null, true, options);
        }

        internal static VzModelSession OpenCore(string vzModelPath, VzDeviceMode? overrideDevice, bool? overrideFp16, int cpuIntraThreads, Pipeline.IVzInferenceBackend? backend, VzWarmupOptions? warmup = null, bool autoWarmup = false, VzModelOpenOptions? openOptions = null)
        {
            if (string.IsNullOrWhiteSpace(vzModelPath) || !File.Exists(vzModelPath))
                throw new VzRuntimeException($"找不到 .vzmodel 檔案：{vzModelPath}", VzRuntimeErrorCode.ModelNotFound);

            string extractDir = VzNativeBridge.CreateAsciiTempDirectory("vzmodel");
            VzModelSession? session = null;
            try
            {
                VzModelManifest manifest;
                VzRuntimeConfig config;
                var weightPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string manifestText;

                using (var fs = File.OpenRead(vzModelPath))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
                {
                    var manifestEntry = FindEntry(zip, ManifestFileName)
                        ?? throw new VzRuntimeException(".vzmodel 缺少 manifest.json，檔案不完整。", VzRuntimeErrorCode.InvalidPackage);
                    var configEntry = FindEntry(zip, RuntimeConfigFileName)
                        ?? throw new VzRuntimeException(".vzmodel 缺少 runtime_config.json，檔案不完整。", VzRuntimeErrorCode.InvalidPackage);

                    manifestText = ReadEntryText(manifestEntry);
                    // 先檢查版本，較新的格式才不會變成難以理解的反序列化錯誤。
                    int version;
                    try { version = JObject.Parse(manifestText).GetValue("formatVersion", StringComparison.OrdinalIgnoreCase)?.Value<int>() ?? 1; }
                    catch (Exception ex) when (ex is Newtonsoft.Json.JsonException || ex is FormatException || ex is InvalidCastException || ex is ArgumentException)
                    { throw new VzRuntimeException("manifest.json 格式錯誤：" + ex.Message, VzRuntimeErrorCode.InvalidPackage, ex); }
                    if (version < 1 || version > VzModelManifest.MaxSupportedFormatVersion)
                        throw new VzRuntimeException($".vzmodel 格式版本 {version} 不受支援（最高支援 {VzModelManifest.MaxSupportedFormatVersion}），請更新 VzAiStudio.Runtime。", VzRuntimeErrorCode.InvalidPackage);
                    manifest = VzRuntimeJson.Deserialize<VzModelManifest>(manifestText, ManifestFileName);
                    config = VzRuntimeJson.Deserialize<VzRuntimeConfig>(ReadEntryText(configEntry), RuntimeConfigFileName);

                    if (!string.Equals(manifest.Format, VzModelManifest.FormatId, StringComparison.OrdinalIgnoreCase))
                        throw new VzRuntimeException($"不支援的模型封裝格式：{manifest.Format}（僅支援 VzAiStudio .vzmodel）。", VzRuntimeErrorCode.InvalidPackage);

                    ValidateReadOnlyFields(manifest, config);
                    config.Clamp();

                    int fileIndex = 0;
                    foreach (var entry in zip.Entries)
                    {
                        string norm = entry.FullName.Replace('\\', '/');
                        if (!norm.StartsWith(WeightsFolderName + "/", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(entry.Name))
                            continue;

                        // 以純 ASCII 檔名解壓至純 ASCII 暫存路徑，防止英文 Windows（CP1252）與中文檔名異常。
                        string safeName = VzNativeBridge.IsPureAscii(entry.Name)
                            ? entry.Name
                            : $"weight_{fileIndex++}{Path.GetExtension(entry.Name)}";
                        string dst = Path.Combine(extractDir, safeName);
                        using (var srcStream = entry.Open())
                        using (var dstStream = File.Create(dst))
                            srcStream.CopyTo(dstStream);

                        weightPaths[entry.Name] = dst;
                    }
                }

                if (overrideDevice.HasValue)
                    config.DeviceMode = overrideDevice.Value;
                if (overrideFp16.HasValue)
                    config.EnableFp16 = overrideFp16.Value;

                VzCpuShare.PrepareBeforeNativeLoad();
                int threads = cpuIntraThreads;
                if (threads <= 0)
                {
                    if (string.Equals(config.CpuThreadMode, "fixed", StringComparison.OrdinalIgnoreCase) && config.CpuThreads > 0)
                        threads = config.CpuThreads;
                    else
                        threads = 0;
                }

                var (resolved, fp16, statusMsg) = backend != null ? (VzDeviceMode.Cpu, false, "測試後端（CPU）。") : ResolveDevice(config);
                session = new VzModelSession(
                    Path.GetFullPath(vzModelPath),
                    extractDir,
                    weightPaths,
                    manifest,
                    config,
                    resolved,
                    fp16,
                    statusMsg,
                    Math.Max(0, Math.Min(256, threads)));
                session._manifestText = manifestText;
                session._backend = backend;
                session._cpuShareIsCpu = resolved != VzDeviceMode.Cuda;
                session._cpuShareToken = VzCpuShare.RegisterSession(session._cpuShareIsCpu);
                VzInferGcLatency.Enter();
                session._gcLatencyHeld = true;
                if (threads > 0)
                    VzCpuShare.SetFixedThreads(threads);
                if (manifest.IsFlowPackage)
                {
                    session._engine = session.CreateEngine(config, resolved, fp16);
                    session._engineThreads = session._cpuIntraThreads;
                }
                session._warmupOptions = ResolveWarmup(config, warmup, openOptions);
                if (autoWarmup)
                {
                    try
                    {
                        session.Warmup();
                    }
                    catch (Exception ex)
                    {
                        // 開啟模型不能因為預熱失敗而中斷；第一張真實圖仍會走正常推論。
                        session._lastWarmup = new VzWarmupResult
                        {
                            Ran = false,
                            Message = "預熱失敗：" + ex.Message
                        };
                        System.Diagnostics.Trace.WriteLine("[VzAiStudio] " + session._lastWarmup.Message);
                    }
                }
                return session;
            }
            catch
            {
                try { session?.Dispose(); } catch { }
                TryDeleteDirectory(extractDir);
                throw;
            }
        }

        /// <summary>動態更新產線可調參數（禁止修改唯讀結構欄位）。</summary>
        public void UpdateRuntimeConfig(Action<VzRuntimeConfig> edit)
        {
            if (edit == null) throw new ArgumentNullException(nameof(edit));
            lock (_sessionGate)
            {
            ThrowIfDisposed();

            lock (_configGate)
            {
                var draft = _runtimeConfig.Clone();
                edit(draft);
                ValidateReadOnlyFields(_manifest, draft);
                draft.Clamp();
                var (resolved, fp16, statusMsg) = _backend != null ? (VzDeviceMode.Cpu, false, _deviceStatusMessage) : ResolveDevice(draft);
                // 先驗證並建好新計畫，失敗時保留原設定。
                if (_manifest.IsFlowPackage) { _engine = CreateEngine(draft, resolved, fp16); _engineThreads = _cpuIntraThreads; }
                _runtimeConfig = draft;
                _resolvedDevice = resolved;
                _usedFp16 = fp16;
                _deviceStatusMessage = statusMsg;
            }
            }
        }

        /// <summary>將目前產線可調參數原子寫回 .vzmodel（或另存新檔），保留唯讀 manifest 與權重不變。</summary>
        public void SaveRuntimeConfig(string? targetPath = null)
        {
            lock (_sessionGate)
            {
            ThrowIfDisposed();
            string destPath = string.IsNullOrWhiteSpace(targetPath) ? ModelPath : Path.GetFullPath(targetPath!);
            VzRuntimeConfig snapshot;
            lock (_configGate)
                snapshot = _runtimeConfig.Clone();

            var weightsBytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _weightPaths)
                weightsBytes[kv.Key] = File.ReadAllBytes(kv.Value);

            string tempZip = destPath + ".tmp_" + Guid.NewGuid().ToString("N");
            try
            {
                string? dir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir!);

                using (var fs = File.Create(tempZip))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    WriteTextEntry(zip, ManifestFileName, _manifest.IsFlowPackage ? _manifestText : VzRuntimeJson.Serialize(_manifest));
                    WriteTextEntry(zip, RuntimeConfigFileName, VzRuntimeJson.Serialize(snapshot));
                    foreach (var kv in weightsBytes.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        var entry = zip.CreateEntry(WeightsFolderName + "/" + kv.Key, CompressionLevel.NoCompression);
                        using (var es = entry.Open())
                            es.Write(kv.Value, 0, kv.Value.Length);
                    }
                }

                if (File.Exists(destPath))
                    File.Delete(destPath);
                File.Move(tempZip, destPath);
            }
            finally
            {
                if (File.Exists(tempZip))
                    try { File.Delete(tempZip); } catch { }
            }
            }
        }

        /// <summary>預熱模型：逐段用黑圖跑到穩定，消除首張冷啟動延遲。iterations 若大於 0，會覆寫最少次數。</summary>
        public void Warmup(int iterations = 0)
        {
            WarmupDetailed(iterations);
        }

        /// <summary>預熱並回傳次數、總耗時與最後一次耗時。</summary>
        public VzWarmupResult WarmupDetailed(int iterations = 0)
        {
            lock (_sessionGate)
            {
            ThrowIfDisposed();
            var opt = _warmupOptions.Clone();
            if (iterations > 0)
            {
                // Open 時關閉自動預熱，不應擋住之後明確呼叫的 Warmup(n)。
                opt.Enabled = true;
                opt.MinRuns = iterations;
                opt.MaxRuns = Math.Max(opt.MaxRuns, iterations);
            }
            opt.Clamp();
            if (!opt.Enabled)
            {
                _lastWarmup = new VzWarmupResult { Skipped = true, Message = "已依設定略過預熱。" };
                return _lastWarmup;
            }

            var engine = GetEngine();
            if (engine != null)
            {
                _lastWarmup = engine.Warmup(EffectiveCpuThreads(), opt);
                System.Diagnostics.Trace.WriteLine("[VzAiStudio] " + _lastWarmup.Message);
                return _lastWarmup;
            }

            VzRuntimeConfig cfg = RuntimeConfig;
            var stage = ResolvePrimaryStage();
            int channels = stage.InputChannels > 0 ? stage.InputChannels : Math.Max(1, _manifest.InputChannels);
            int w = cfg.InputWidth > 0 ? cfg.InputWidth : Math.Max(32, _manifest.TrainInputWidth);
            int h = cfg.InputHeight > 0 ? cfg.InputHeight : Math.Max(32, _manifest.TrainInputHeight);
            var dummy = new VzCameraImage(w, h, channels == 1 ? 1 : 3, new byte[w * h * (channels == 1 ? 1 : 3)]);
            var times = new List<double>();
            var swAll = Stopwatch.StartNew();
            bool stable = false;
            for (int i = 0; i < opt.MaxRuns; i++)
            {
                var sw = Stopwatch.StartNew();
                Inspect(dummy);
                sw.Stop();
                times.Add(sw.Elapsed.TotalMilliseconds);
                if (times.Count >= opt.MinRuns && times.Count >= 2)
                {
                    double a = times[times.Count - 2], b = times[times.Count - 1];
                    double denom = Math.Max(0.001, Math.Max(a, b));
                    if (Math.Abs(a - b) / denom <= opt.StableRatio) { stable = true; break; }
                }
            }
            swAll.Stop();
            _lastWarmup = new VzWarmupResult
            {
                Ran = true,
                TotalRuns = times.Count,
                ElapsedMs = swAll.Elapsed.TotalMilliseconds,
                LastMs = times.Count == 0 ? 0 : times[times.Count - 1],
                Message = "預熱完成：次數 " + times.Count + "，總耗時 " + swAll.Elapsed.TotalMilliseconds.ToString("F1") + " ms，最後一次 " + (times.Count == 0 ? 0 : times[times.Count - 1]).ToString("F1") + " ms。",
                Stages =
                {
                    new VzWarmupStageResult
                    {
                        StageId = stage.Id, StageName = stage.Name, Width = w, Height = h, Batch = 1,
                        Runs = times.Count, ElapsedMs = swAll.Elapsed.TotalMilliseconds,
                        LastMs = times.Count == 0 ? 0 : times[times.Count - 1], Stable = stable
                    }
                }
            };
            System.Diagnostics.Trace.WriteLine("[VzAiStudio] " + _lastWarmup.Message);
            return _lastWarmup;
            }
        }

        private static VzWarmupOptions ResolveWarmup(VzRuntimeConfig config, VzWarmupOptions? overlay, VzModelOpenOptions? openOptions)
        {
            var opt = new VzWarmupOptions
            {
                Enabled = config.EnableWarmup,
                MinRuns = config.WarmupMinRuns,
                MaxRuns = config.WarmupMaxRuns,
                StableRatio = config.WarmupStableRatio
            };
            if (overlay != null)
            {
                opt.Enabled = overlay.Enabled;
                if (overlay.MinRuns > 0) opt.MinRuns = overlay.MinRuns;
                if (overlay.MaxRuns > 0) opt.MaxRuns = overlay.MaxRuns;
                if (overlay.StableRatio > 0) opt.StableRatio = overlay.StableRatio;
            }
            if (openOptions != null)
            {
                if (openOptions.EnableWarmup.HasValue) opt.Enabled = openOptions.EnableWarmup.Value;
                if (openOptions.WarmupMinRuns.HasValue) opt.MinRuns = openOptions.WarmupMinRuns.Value;
                if (openOptions.WarmupMaxRuns.HasValue) opt.MaxRuns = openOptions.WarmupMaxRuns.Value;
                if (openOptions.WarmupStableRatio.HasValue) opt.StableRatio = openOptions.WarmupStableRatio.Value;
            }
            opt.Clamp();
            return opt;
        }

        private Pipeline.VzFlowEngine CreateEngine(VzRuntimeConfig cfg, VzDeviceMode device, bool fp16)
        {
            foreach (var s in _manifest.Stages ?? new List<VzPipelineStageSpec>())
                if (s != null && string.IsNullOrWhiteSpace(s.Name)) s.Name = s.Id;
            return new Pipeline.VzFlowEngine(_manifest, cfg, _weightPaths, device, fp16, _cpuIntraThreads, _backend ?? Pipeline.VzNativeBackend.Instance);
        }

        private Pipeline.VzFlowEngine? GetEngine()
        {
            var e = _engine;
            if (e == null || _engineThreads == _cpuIntraThreads) return e;
            lock (_configGate)
            {
                _engineThreads = _cpuIntraThreads;
                return _engine = CreateEngine(_runtimeConfig, _resolvedDevice, _usedFp16);
            }
        }

        /// <summary>是否為整條流程封裝（格式版本 2）。</summary>
        public bool IsFlowPackage => _manifest.IsFlowPackage;

        /// <summary>
        /// 呼叫一次即執行完整條流程（例如 分割找個體 → 逐一裁切 → 分割找缺陷 → 判定）。
        /// 所有矩形皆為原圖座標。舊版單模組封裝會沿用 <see cref="Inspect"/>。
        /// </summary>
        /// <param name="image">相機影像。</param>
        /// <param name="options">可選擇回傳遮罩或提供取消權杖；可為 null。</param>
        public VzInspectionResult Run(VzCameraImage image, VzRunOptions? options = null)
        {
            lock (_sessionGate)
            {
            ThrowIfDisposed();
            if (image == null) throw new ArgumentNullException(nameof(image));
            options?.CancellationToken.ThrowIfCancellationRequested();
            var engine = GetEngine();
            if (engine == null) return Inspect(image);
            VzDeviceMode device; bool fp16; string status; bool keepRaw;
            lock (_configGate)
            {
                engine = _engine!;
                device = _resolvedDevice;
                fp16 = _usedFp16;
                status = _deviceStatusMessage;
                keepRaw = _runtimeConfig.KeepRawNativeJson && (options?.KeepRawNativeJson ?? true);
            }
            if (device != VzDeviceMode.Cuda)
                VzCpuShare.ApplyInferThreads();
            var r = engine.Run(image, options, EffectiveCpuThreads());
            r.ResolvedDevice = device; r.UsedFp16 = fp16; r.DeviceStatusMessage = status;
            if (!keepRaw) r.RawNativeJson = "";
            return r;
            }
        }

        /// <summary>單張影像推論。同一個實例會序列化；不同實例可並行。</summary>
        public VzInspectionResult Inspect(VzCameraImage image)
        {
            lock (_sessionGate)
            {
            ThrowIfDisposed();
            if (image == null) throw new ArgumentNullException(nameof(image));
            if (_resolvedDevice != VzDeviceMode.Cuda)
                VzCpuShare.ApplyInferThreads();
            if (_engine != null) return Run(image);
            var results = InspectBatch(new[] { image });
            return results[0];
            }
        }

        private int EffectiveCpuThreads()
        {
            if (_cpuIntraThreads > 0)
                return _cpuIntraThreads;
            return VzCpuShare.ResolveThreads(Math.Max(1, VzCpuShare.CpuModelCount), 0);
        }

        /// <summary>
        /// 同模型批次推論（Batch=N）。
        /// 例如將第一段裁出的 4 張 1024×256 灰階 ROI 一次送進原生 Batch=4 前向，
        /// 模型權重僅需載入快取一次即可連續算完 N 張，快取命中率最高。
        /// </summary>
        public VzInspectionResult[] InspectBatch(IReadOnlyList<VzCameraImage> images)
        {
            lock (_sessionGate)
            {
            ThrowIfDisposed();
            if (images == null) throw new ArgumentNullException(nameof(images));
            if (images.Count == 0) return Array.Empty<VzInspectionResult>();
            if (_engine != null)
            {
                var flowResults = new VzInspectionResult[images.Count];
                for (int i = 0; i < flowResults.Length; i++)
                    flowResults[i] = Run(images[i] ?? throw new VzRuntimeException($"批次中第 {i} 張影像為 null。"));
                return flowResults;
            }

            VzRuntimeConfig cfg;
            VzDeviceMode resolvedDevice;
            bool usedFp16;
            string statusMsg;
            lock (_configGate)
            {
                cfg = _runtimeConfig.Clone();
                resolvedDevice = _resolvedDevice;
                usedFp16 = _usedFp16;
                statusMsg = _deviceStatusMessage;
            }

            // 套用 ROI 裁切（若有啟用）
            var prepared = new VzCameraImage[images.Count];
            for (int i = 0; i < images.Count; i++)
            {
                var src = images[i] ?? throw new VzRuntimeException($"批次中第 {i} 張影像為 null。");
                prepared[i] = cfg.Roi.Enabled
                    ? src.CropRoi(cfg.Roi.X, cfg.Roi.Y, cfg.Roi.Width, cfg.Roi.Height)
                    : src;
            }

            // 檢查尺寸與通道是否一致；若不一致則逐張執行。
            int w = prepared[0].Width;
            int h = prepared[0].Height;
            int ch = prepared[0].Channels;
            bool uniform = true;
            for (int i = 1; i < prepared.Length; i++)
            {
                if (prepared[i].Width != w || prepared[i].Height != h || prepared[i].Channels != ch)
                {
                    uniform = false;
                    break;
                }
            }

            if (!uniform)
            {
                var mixed = new VzInspectionResult[prepared.Length];
                for (int i = 0; i < prepared.Length; i++)
                    mixed[i] = RunUniformBatch(new[] { prepared[i] }, cfg, resolvedDevice, usedFp16, statusMsg)[0];
                return mixed;
            }

            return RunUniformBatch(prepared, cfg, resolvedDevice, usedFp16, statusMsg);
            }
        }

        private VzInspectionResult[] RunUniformBatch(
            VzCameraImage[] batch,
            VzRuntimeConfig cfg,
            VzDeviceMode resolvedDevice,
            bool usedFp16,
            string statusMsg)
        {
            var sw = Stopwatch.StartNew();
            var stage = ResolvePrimaryStage();
            if (!_weightPaths.TryGetValue(stage.WeightsFile, out string? weightsPath) || !File.Exists(weightsPath))
                throw new VzRuntimeException($"找不到階段「{stage.Id}」的權重檔：{stage.WeightsFile}");

            if (stage.Kind != VzPipelineStageKind.Segmentation)
                return RunModuleBatch(batch, stage, weightsPath, cfg, resolvedDevice, usedFp16, statusMsg, sw);

            int n = batch.Length;
            int w = batch[0].Width;
            int h = batch[0].Height;
            int ch = batch[0].Channels;
            int numClasses = stage.Classes.Count > 0 ? stage.Classes.Count : Math.Max(1, _manifest.ClassCount);
            if (numClasses < 2) numClasses = 2;

            byte[] contiguous;
            if (n == 1)
            {
                contiguous = batch[0].Pixels;
            }
            else
            {
                int oneBytes = checked(w * h * ch);
                contiguous = new byte[checked(oneBytes * n)];
                for (int i = 0; i < n; i++)
                    Buffer.BlockCopy(batch[i].Pixels, 0, contiguous, i * oneBytes, oneBytes);
            }

            string configJson = BuildNativeConfigJson(stage, weightsPath, cfg, resolvedDevice, usedFp16, n, numClasses);
            float[]? probs = cfg.FastDecisionMode ? null : new float[checked(n * numClasses * w * h)];

            string rawJson = VzNativeBridge.InferSegmentationBatch(configJson, contiguous, n, w, h, ch, probs);
            sw.Stop();

            return ParseBatchOutput(rawJson, probs, n, w, h, numClasses, stage, cfg, resolvedDevice, usedFp16, statusMsg, sw.Elapsed.TotalMilliseconds);
        }

        private VzInspectionResult[] ParseBatchOutput(
            string rawJson,
            float[]? probs,
            int n,
            int w,
            int h,
            int numClasses,
            VzPipelineStageSpec stage,
            VzRuntimeConfig cfg,
            VzDeviceMode resolvedDevice,
            bool usedFp16,
            string statusMsg,
            double totalWallMs)
        {
            var root = string.IsNullOrWhiteSpace(rawJson) ? new JObject() : JObject.Parse(Pipeline.VzJsonSafe.Sanitize(rawJson));
            double nativeMs = root.Value<double?>("elapsedMs") ?? root.Value<double?>("totalMs") ?? totalWallMs;
            bool cacheHit = root.Value<bool?>("modelCacheHit") ?? false;
            var batchItems = root["batchResults"] as JArray;

            var results = new VzInspectionResult[n];
            int perImgFloats = numClasses * w * h;
            double perImgWallMs = totalWallMs / n;
            double perImgNativeMs = nativeMs / n;

            for (int b = 0; b < n; b++)
            {
                var defects = new List<VzDefectRegion>();
                bool isOk = true;

                if (cfg.FastDecisionMode || probs == null)
                {
                    JObject? item = (batchItems != null && b < batchItems.Count) ? batchItems[b] as JObject : root;
                    if (item != null)
                    {
                        bool? ngFlag = item.Value<bool?>("isNg");
                        bool? okFlag = item.Value<bool?>("isOk");
                        int defectPixels = item.Value<int?>("defectPixels") ?? 0;
                        if (ngFlag.HasValue) isOk = !ngFlag.Value;
                        else if (okFlag.HasValue) isOk = okFlag.Value;
                        else isOk = defectPixels < cfg.MinDefectArea;

                        if (!isOk && defectPixels > 0)
                        {
                            defects.Add(new VzDefectRegion
                            {
                                ClassId = 1,
                                ClassName = ResolveClassName(stage, 1),
                                AreaPixels = defectPixels,
                                MaxProbability = item.Value<double?>("maxProb") ?? 1.0,
                                MeanProbability = item.Value<double?>("maxProb") ?? 1.0,
                                Score = item.Value<double?>("maxProb") ?? 1.0,
                                X = item.Value<int?>("bboxX") ?? 0,
                                Y = item.Value<int?>("bboxY") ?? 0,
                                Width = item.Value<int?>("bboxW") ?? 0,
                                Height = item.Value<int?>("bboxH") ?? 0
                            });
                        }
                    }
                }
                else
                {
                    int baseOffset = b * perImgFloats;
                    float thresh = (float)cfg.ScoreThreshold;
                    bool argMax = cfg.LabelDecisionMode == VzLabelDecisionMode.ArgMax;
                    for (int c = 1; c < numClasses; c++)
                    {
                        int cOffset = baseOffset + c * w * h;
                        int area = 0;
                        float maxP = 0f;
                        double sumP = 0;
                        int minX = w, minY = h, maxX = -1, maxY = -1;
                        for (int y = 0; y < h; y++)
                        {
                            int rowOff = cOffset + y * w;
                            for (int x = 0; x < w; x++)
                            {
                                float p = probs[rowOff + x];
                                if (!PixelBelongsToClass(probs, baseOffset, numClasses, w * h, y * w + x, c, p, thresh, argMax))
                                    continue;
                                area++;
                                sumP += p;
                                if (p > maxP) maxP = p;
                                if (x < minX) minX = x;
                                if (x > maxX) maxX = x;
                                if (y < minY) minY = y;
                                if (y > maxY) maxY = y;
                            }
                        }
                        if (area >= cfg.MinDefectArea)
                        {
                            double mean = sumP / area;
                            defects.Add(new VzDefectRegion
                            {
                                ClassId = c,
                                ClassName = ResolveClassName(stage, c),
                                AreaPixels = area,
                                MaxProbability = maxP,
                                MeanProbability = mean,
                                // 分割 Score 定義為區域平均機率，與 MeanProbability 相同。
                                Score = mean,
                                X = minX,
                                Y = minY,
                                Width = maxX - minX + 1,
                                Height = maxY - minY + 1
                            });
                        }
                    }
                    isOk = defects.Count == 0;
                }

                results[b] = new VzInspectionResult
                {
                    IsOk = isOk,
                    TotalElapsedMs = perImgWallMs,
                    NativeElapsedMs = perImgNativeMs,
                    ResolvedDevice = resolvedDevice,
                    UsedFp16 = usedFp16,
                    ModelCacheHit = cacheHit,
                    DeviceStatusMessage = statusMsg,
                    Defects = defects,
                    StageTimings = new List<VzStageTiming>
                    {
                        new VzStageTiming
                        {
                            StageId = stage.Id,
                            StageName = string.IsNullOrWhiteSpace(stage.Name) ? stage.Id : stage.Name,
                            ElapsedMs = perImgNativeMs
                        }
                    },
                    RawNativeJson = cfg.KeepRawNativeJson ? rawJson : ""
                };
            }

            return results;
        }

        private string BuildNativeConfigJson(
            VzPipelineStageSpec stage,
            string weightsPath,
            VzRuntimeConfig cfg,
            VzDeviceMode resolvedDevice,
            bool usedFp16,
            int batchCount,
            int numClasses)
        {
            string backbone = string.IsNullOrWhiteSpace(stage.Backbone) ? _manifest.Backbone : stage.Backbone;
            int channels = stage.InputChannels > 0 ? stage.InputChannels : _manifest.InputChannels;
            string channelMode = channels <= 1 ? "Gray" : "Color";
            bool cuda = resolvedDevice == VzDeviceMode.Cuda;
            bool fp16 = cuda && usedFp16;
            string device = resolvedDevice == VzDeviceMode.Cuda ? "cuda" : "cpu";

            var obj = new JObject
            {
                ["weights"] = weightsPath,
                ["architecture"] = backbone,
                ["backbone"] = backbone,
                ["channelMode"] = channelMode,
                ["inferMode"] = cfg.FastDecisionMode ? "FastStart" : "HighPrecision",
                ["fastDecision"] = cfg.FastDecisionMode,
                ["scoreThreshold"] = cfg.ScoreThreshold,
                ["minDefectArea"] = cfg.MinDefectArea,
                ["numClasses"] = numClasses,
                ["inputWidth"] = cfg.InputWidth,
                ["inputHeight"] = cfg.InputHeight,
                ["batchSize"] = Math.Max(1, batchCount),
                ["useFp16"] = fp16,
                ["stableTransform"] = !cfg.FastDecisionMode,
                ["preferCuda"] = cuda,
                ["deviceMode"] = device,
                ["cpuThreads"] = EffectiveCpuThreads(),
                ["gpuIndex"] = cfg.GpuIndex
            };
            return obj.ToString(Newtonsoft.Json.Formatting.None);
        }

        private VzInspectionResult[] RunModuleBatch(
            VzCameraImage[] batch,
            VzPipelineStageSpec stage,
            string weightsPath,
            VzRuntimeConfig cfg,
            VzDeviceMode resolvedDevice,
            bool usedFp16,
            string statusMsg,
            Stopwatch sw)
        {
            var results = new VzInspectionResult[batch.Length];
            for (int i = 0; i < batch.Length; i++)
            {
                var image = batch[i];
                int channels = image.Channels == 1 || stage.InputChannels == 1 || _manifest.InputChannels == 1 ? 1 : 3;
                byte[] pixels = image.Pixels;
                if (channels == 1 && image.Channels != 1)
                    pixels = ToGray(image);
                else if (channels == 3 && image.Channels == 1)
                    pixels = GrayToRgb(image);

                string device = resolvedDevice == VzDeviceMode.Cuda ? "cuda" : "cpu";
                string channelMode = channels == 1 ? "Gray" : "Color";
                int classes = stage.Classes.Count > 0 ? stage.Classes.Count : Math.Max(1, _manifest.ClassCount);
                string configJson = "{\"weights\":\"" + weightsPath.Replace("\\", "\\\\").Replace("\"", "\\\"") +
                    "\",\"architecture\":\"" + (stage.Backbone ?? "") +
                    "\",\"channelMode\":\"" + channelMode +
                    "\",\"numClasses\":" + classes +
                    ",\"inputWidth\":" + cfg.InputWidth +
                    ",\"inputHeight\":" + cfg.InputHeight +
                    ",\"deviceMode\":\"" + device +
                    "\",\"cpuThreads\":" + EffectiveCpuThreads() +
                    ",\"scoreFloor\":0.3}";

                string raw;
                if (stage.Kind == VzPipelineStageKind.Detection)
                    raw = VzNativeBridge.InferDetection(configJson, pixels, image.Width, image.Height, channels);
                else if (stage.Kind == VzPipelineStageKind.Classification)
                {
                    var cam = new float[image.Width * image.Height];
                    raw = VzNativeBridge.InferClassification(configJson, pixels, image.Width, image.Height, channels, cam);
                }
                else if (stage.Kind == VzPipelineStageKind.Location || stage.Kind == VzPipelineStageKind.AssemblyCheck)
                    raw = VzNativeBridge.InferLocation(configJson, pixels, image.Width, image.Height, channels);
                else if (stage.Kind == VzPipelineStageKind.Ocr)
                    raw = VzNativeBridge.InferOcr(configJson, pixels, image.Width, image.Height, channels);
                else if (stage.Kind == VzPipelineStageKind.UnsupervisedSegmentation)
                {
                    var scores = new float[image.Width * image.Height];
                    raw = VzNativeBridge.InferUnsuperSeg(configJson, pixels, image.Width, image.Height, channels, scores);
                }
                else if (stage.Kind == VzPipelineStageKind.UnsupervisedAnomaly)
                {
                    var scores = new float[image.Width * image.Height];
                    raw = VzNativeBridge.InferUnsuperCls(configJson, pixels, image.Width, image.Height, channels, scores);
                }
                else
                    throw new VzRuntimeException($"不支援的產線階段種類：{stage.Kind}");

                results[i] = ParseModuleOutput(raw, stage, resolvedDevice, usedFp16, statusMsg, sw.Elapsed.TotalMilliseconds, cfg.KeepRawNativeJson);
            }

            return results;
        }

        private VzInspectionResult ParseModuleOutput(
            string rawJson,
            VzPipelineStageSpec stage,
            VzDeviceMode resolvedDevice,
            bool usedFp16,
            string statusMsg,
            double elapsedMs,
            bool keepRawNativeJson)
        {
            var root = string.IsNullOrWhiteSpace(rawJson) ? new JObject() : JObject.Parse(Pipeline.VzJsonSafe.Sanitize(rawJson));
            var defects = new List<VzDefectRegion>();
            bool isOk = true;
            if (stage.Kind == VzPipelineStageKind.Classification)
            {
                string name = root.Value<string>("className") ?? "";
                int classId = root.Value<int?>("classId") ?? 0;
                isOk = !(name.IndexOf("NG", StringComparison.OrdinalIgnoreCase) >= 0 || classId > 1);
                defects.Add(new VzDefectRegion
                {
                    ClassId = classId,
                    ClassName = string.IsNullOrWhiteSpace(name) ? (isOk ? "OK" : "NG") : name,
                    MaxProbability = root.Value<double?>("confidence") ?? 1,
                    MeanProbability = root.Value<double?>("confidence") ?? 1,
                    Score = root.Value<double?>("confidence") ?? 1
                });
            }
            else if (stage.Kind == VzPipelineStageKind.UnsupervisedAnomaly || stage.Kind == VzPipelineStageKind.UnsupervisedSegmentation)
            {
                bool ng = (root.Value<bool?>("isNg") ?? false) ||
                          string.Equals(root.Value<string>("judgment"), "NG", StringComparison.OrdinalIgnoreCase);
                isOk = !ng;
            }
            else
            {
                CollectModuleBoxes(root, defects);
                if (stage.Kind == VzPipelineStageKind.Ocr || stage.Kind == VzPipelineStageKind.Location || stage.Kind == VzPipelineStageKind.AssemblyCheck)
                    isOk = defects.Count > 0;
                else
                    isOk = defects.Count == 0;
            }

            return new VzInspectionResult
            {
                IsOk = isOk,
                TotalElapsedMs = elapsedMs,
                NativeElapsedMs = root.Value<double?>("elapsedMs") ?? elapsedMs,
                ResolvedDevice = resolvedDevice,
                UsedFp16 = usedFp16,
                DeviceStatusMessage = statusMsg,
                Defects = defects,
                RawNativeJson = keepRawNativeJson ? (rawJson ?? "") : ""
            };
        }

        /// <summary>版本 1：判斷像素是否屬於指定前景類別。</summary>
        private static bool PixelBelongsToClass(
            float[] probs,
            int baseOffset,
            int numClasses,
            int plane,
            int pixel,
            int classId,
            float classProb,
            float thresh,
            bool argMax)
        {
            if (classProb < thresh)
                return false;
            if (!argMax)
                return true;
            // argmax：此類必須是含背景在內的最高機率；平手時保留編號較小的類別。
            float best = probs[baseOffset + pixel];
            int bestC = 0;
            for (int k = 1; k < numClasses; k++)
            {
                float sv = probs[baseOffset + k * plane + pixel];
                if (sv > best)
                {
                    best = sv;
                    bestC = k;
                }
            }
            return bestC == classId;
        }

        private static void CollectModuleBoxes(JObject root, List<VzDefectRegion> defects)
        {
            foreach (var key in new[] { "boxes", "points", "keypoints", "chars" })
            {
                if (!(root[key] is JArray arr))
                    continue;
                foreach (var item in arr.OfType<JObject>())
                {
                    defects.Add(new VzDefectRegion
                    {
                        ClassId = item.Value<int?>("classId") ?? item.Value<int?>("id") ?? 1,
                        ClassName = item.Value<string>("text") ?? item.Value<string>("className") ?? "",
                        X = (int)(item.Value<double?>("x") ?? 0),
                        Y = (int)(item.Value<double?>("y") ?? 0),
                        Width = (int)(item.Value<double?>("w") ?? item.Value<double?>("width") ?? 1),
                        Height = (int)(item.Value<double?>("h") ?? item.Value<double?>("height") ?? 1),
                        MaxProbability = item.Value<double?>("score") ?? item.Value<double?>("confidence") ?? 1,
                        MeanProbability = item.Value<double?>("score") ?? item.Value<double?>("confidence") ?? 1,
                        Score = item.Value<double?>("score") ?? item.Value<double?>("confidence") ?? 1,
                        AreaPixels = Math.Max(1, (int)((item.Value<double?>("w") ?? 1) * (item.Value<double?>("h") ?? 1)))
                    });
                }
            }
        }

        private static byte[] ToGray(VzCameraImage image)
        {
            var gray = new byte[image.Width * image.Height];
            for (int i = 0, p = 0; i < gray.Length; i++, p += image.Channels)
                gray[i] = image.Pixels[p];
            return gray;
        }

        private static byte[] GrayToRgb(VzCameraImage image)
        {
            var rgb = new byte[image.Width * image.Height * 3];
            for (int i = 0; i < image.Width * image.Height; i++)
            {
                byte v = image.Pixels[i];
                rgb[i * 3] = v;
                rgb[i * 3 + 1] = v;
                rgb[i * 3 + 2] = v;
            }
            return rgb;
        }

        private VzPipelineStageSpec ResolvePrimaryStage()
        {
            var stage = _manifest.Stages.FirstOrDefault(s =>
                s.Kind != VzPipelineStageKind.Crop &&
                s.Kind != VzPipelineStageKind.CropView &&
                !string.IsNullOrWhiteSpace(s.WeightsFile));
            if (stage != null) return stage;
            return ResolvePrimarySegmentationStage();
        }

        private VzPipelineStageSpec ResolvePrimarySegmentationStage()
        {
            var seg = _manifest.Stages.FirstOrDefault(s => s.Kind == VzPipelineStageKind.Segmentation && !string.IsNullOrWhiteSpace(s.WeightsFile));
            if (seg != null) return seg;

            string firstWeight = _weightPaths.Keys.FirstOrDefault()
                ?? throw new VzRuntimeException(".vzmodel 內找不到任何模型權重檔。");
            return new VzPipelineStageSpec
            {
                Id = "stage1",
                Name = "分割推論",
                Kind = VzPipelineStageKind.Segmentation,
                WeightsFile = firstWeight,
                Backbone = _manifest.Backbone,
                InputChannels = _manifest.InputChannels,
                Classes = _manifest.Classes
            };
        }

        private string ResolveClassName(VzPipelineStageSpec stage, int classId)
        {
            var c = stage.Classes.FirstOrDefault(x => x.Id == classId)
                ?? _manifest.Classes.FirstOrDefault(x => x.Id == classId);
            return c != null && !string.IsNullOrWhiteSpace(c.Name) ? c.Name : $"類別{classId}";
        }

        private static (VzDeviceMode Resolved, bool UsedFp16, string Message) ResolveDevice(VzRuntimeConfig cfg)
        {
            if (cfg.DeviceMode == VzDeviceMode.Cpu)
            {
                string msg = cfg.EnableFp16
                    ? "強制使用 CPU（FP32，已自動停用 FP16）。"
                    : "強制使用 CPU（FP32）。";
                return (VzDeviceMode.Cpu, false, msg);
            }

            var probe = VzNativeBridge.ProbeDevice();
            bool cudaReady = probe.DllLoaded && probe.HasLibTorch && probe.CudaAvailable && probe.NvCudaPresent;

            if (cfg.DeviceMode == VzDeviceMode.Cuda)
            {
                if (!cudaReady)
                    throw new VzRuntimeException("已指定強制使用 CUDA，但本機未偵測到可用 NVIDIA GPU 或 nvcuda.dll：" + probe.Message, VzRuntimeErrorCode.CudaUnavailable);
                return (VzDeviceMode.Cuda, cfg.EnableFp16, $"使用 CUDA GPU（{probe.DeviceName}，{(cfg.EnableFp16 ? "FP16" : "FP32")}）。");
            }

            if (cudaReady)
                return (VzDeviceMode.Cuda, cfg.EnableFp16, $"自動偵測 CUDA GPU（{probe.DeviceName}，{(cfg.EnableFp16 ? "FP16" : "FP32")}）。");

            return (VzDeviceMode.Cpu, false, "未偵測到可用 CUDA 顯卡，自動回退至 CPU（FP32）執行。");
        }

        private static void ValidateReadOnlyFields(VzModelManifest manifest, VzRuntimeConfig config)
        {
            if (!string.IsNullOrWhiteSpace(config.Backbone) &&
                !string.Equals(config.Backbone, manifest.Backbone, StringComparison.OrdinalIgnoreCase))
                throw new VzReadOnlyManifestException($"禁止修改唯讀模型骨幹（manifest={manifest.Backbone}，輸入={config.Backbone}）。");

            if (config.InputChannels.HasValue && config.InputChannels.Value != manifest.InputChannels)
                throw new VzReadOnlyManifestException($"禁止修改唯讀輸入通道數（manifest={manifest.InputChannels}，輸入={config.InputChannels.Value}）。");

            if (config.ClassCount.HasValue && manifest.ClassCount > 0 && config.ClassCount.Value != manifest.ClassCount)
                throw new VzReadOnlyManifestException($"禁止修改唯讀類別數（manifest={manifest.ClassCount}，輸入={config.ClassCount.Value}）。");
        }

        private static ZipArchiveEntry? FindEntry(ZipArchive zip, string name) =>
            zip.Entries.FirstOrDefault(e => string.Equals(e.FullName.Replace('\\', '/'), name, StringComparison.OrdinalIgnoreCase));

        private static string ReadEntryText(ZipArchiveEntry entry)
        {
            using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
                return reader.ReadToEnd();
        }

        private static void WriteTextEntry(ZipArchive zip, string name, string content)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            using (var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false)))
                writer.Write(content);
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, true);
            }
            catch
            {
                // 暫存目錄清理失敗不影響主流程。
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(VzModelSession), "推論工作階段已釋放，無法再呼叫 Run、Warmup 或 UpdateRuntimeConfig。請重新呼叫 VzModelSession.Open。");
        }

        /// <summary>釋放工作階段：取消 CPU 模型登記、釋放此實例解壓權重的原生快取，並刪除暫存目錄。可重複呼叫。</summary>
        public void Dispose()
        {
            lock (_sessionGate)
            {
                if (_disposed) return;
                _disposed = true;
                VzCpuShare.UnregisterSession(_cpuShareToken, _cpuShareIsCpu);
                _cpuShareToken = 0;
                if (_gcLatencyHeld)
                {
                    VzInferGcLatency.Leave();
                    _gcLatencyHeld = false;
                }
                foreach (var path in _weightPaths.Values)
                    VzNativeBridge.ReleaseModelCache(path);
                _engine = null;
                TryDeleteDirectory(_extractDir);
            }
        }
    }
}
