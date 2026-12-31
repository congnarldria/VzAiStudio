using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VzAiStudio.Runtime.Shared.Anomaly;
using VzAiStudio.Runtime.Shared.Detection;
using VzAiStudio.Runtime.Shared.Judgment;
using VzAiStudio.Runtime.Shared.Segmentation;
using VzAiStudio.Runtime.Shared.Training;
using VzAiStudio.Runtime.Shared.Viewing;
using Frame = VzAiStudio.Runtime.Pipeline.VzImageOps.Frame;

namespace VzAiStudio.Runtime.Pipeline
{
    /// <summary>一份不可變的流程執行計畫。每次更新可調參數就重建一份，執行中的推論不受影響，也不需要任何跨模型鎖。</summary>
    internal sealed partial class VzFlowEngine
    {
        private sealed class Stage
        {
            public VzPipelineStageSpec Spec = null!;
            public VzFlowStageSpec Flow = null!;
            public VzFlowStageConfig Config = null!;
            public string NativeJson = "{}";
            public int Classes;
            public int Batch = 1;
            public SegmentationInferConfig? Seg;
            public SegmentationColorPreprocessMode Preprocess;
            public SegmentationTileSettings? Tiling;
            public DetectionInferConfig? Det;
            public UnsupervisedSegInferConfig? USeg;
            public JudgmentDocument? Rules;
            
            public bool NeedJudgment;
            public bool NeedStats;
            public double NgThreshold = 0.5;
            public readonly Dictionary<int, string> Names = new Dictionary<int, string>();
            public string Name(int id) => Names.TryGetValue(id, out var n) ? n : "類別" + id;
        }

        private sealed class View
        {
            public VzViewTransform T = null!;
            public int Instance = -1;
            public Frame? F;
        }

        private sealed class Found
        {
            public VzComponent C = null!;
            // 視圖內的浮點外框（左上角）。
            public double X, Y, W, H, Long, Short, Score, MaxScore, Angle;
            public string Name = "";
            public VzInstanceResult? Instance;
        }

        private sealed class StageOut
        {
            public List<View> Views = new List<View>();
            public List<List<Found>> Found = new List<List<Found>>();
        }

        private sealed class Ctx
        {
            public Frame Image = null!;
            public VzInspectionResult R = new VzInspectionResult();
            public Dictionary<string, StageOut> Out = new Dictionary<string, StageOut>(StringComparer.OrdinalIgnoreCase);
            public List<JudgmentNodeResult> Nodes = new List<JudgmentNodeResult>();
            /// <summary>各下游階段負責檢查的個體。</summary>
            public Dictionary<string, List<int>> Scoped = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            public List<string> Reasons = new List<string>();
            public CancellationToken Token;
            public bool Masks;
            public bool KeepRaw = true;
            public int DefectCount;
            public bool AnyCall, AllCached = true;
            public double PreprocessMs, InferMs, PostprocessMs;
            public Dictionary<string, List<string>> RawByStage = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            public List<byte[]> RentedBytes = new List<byte[]>();
            public List<float[]> RentedFloats = new List<float[]>();

            public byte[] RentBytes(int length)
            {
                var buf = VzInferBufferPool.RentBytes(length);
                RentedBytes.Add(buf);
                return buf;
            }

            public float[] RentFloats(int length)
            {
                var buf = VzInferBufferPool.RentFloats(length);
                RentedFloats.Add(buf);
                return buf;
            }

            public void TrackBytes(byte[]? buf, byte[]? keep)
            {
                if (buf == null || buf.Length == 0) return;
                if (keep != null && ReferenceEquals(buf, keep)) return;
                if (!RentedBytes.Contains(buf))
                    RentedBytes.Add(buf);
            }

            public void ReleaseBuffers()
            {
                for (int i = 0; i < RentedBytes.Count; i++)
                    VzInferBufferPool.ReturnBytes(RentedBytes[i]);
                for (int i = 0; i < RentedFloats.Count; i++)
                    VzInferBufferPool.ReturnFloats(RentedFloats[i]);
                RentedBytes.Clear();
                RentedFloats.Clear();
            }
        }

        private readonly List<Stage> _stages = new List<Stage>();
        private readonly VzModelManifest _manifest;
        private readonly VzRuntimeConfig _config;
        private readonly IVzInferenceBackend _backend;
        private readonly bool _serial;
        private readonly bool _judging;

        public VzFlowEngine(VzModelManifest manifest, VzRuntimeConfig config, IReadOnlyDictionary<string, string> files,
            VzDeviceMode device, bool fp16, int cpuThreads, IVzInferenceBackend backend)
        {
            _manifest = manifest;
            _config = config.Clone();
            _backend = backend;
            bool cuda = device == VzDeviceMode.Cuda;
            fp16 = cuda && fp16;
            _serial = !cuda && cpuThreads == 1;

            var configs = new Dictionary<string, VzFlowStageConfig>(StringComparer.OrdinalIgnoreCase);
            foreach (var sc in _config.StageConfigs ?? new List<VzFlowStageConfig>())
            {
                if (sc == null || string.IsNullOrWhiteSpace(sc.StageId))
                    throw new VzRuntimeException("stageConfigs 中有缺少 stageId 的項目。");
                if (configs.ContainsKey(sc.StageId))
                    throw new VzReadOnlyManifestException($"可調參數中階段「{sc.StageId}」重複。");
                sc.Clamp();
                configs[sc.StageId] = sc;
            }

            bool needStats = false;
            var seen = new Dictionary<string, Stage>(StringComparer.OrdinalIgnoreCase);
            foreach (var spec in manifest.Stages ?? new List<VzPipelineStageSpec>())
            {
                var flow = spec.Flow ?? throw new VzRuntimeException($"階段「{spec.Id}」缺少流程設定（flow）。");
                if (string.IsNullOrWhiteSpace(spec.Id) || seen.ContainsKey(spec.Id))
                    throw new VzRuntimeException($"流程階段識別碼空白或重複：「{spec.Id}」。");
                var st = new Stage { Spec = spec, Flow = flow };
                st.Config = configs.TryGetValue(spec.Id, out var sc) ? sc : new VzFlowStageConfig { StageId = spec.Id, StageName = spec.Name };
                foreach (var c in spec.Classes ?? new List<VzModelClassSpec>())
                    st.Names[c.Id] = c.Name ?? "";

                if (spec.Kind == VzPipelineStageKind.Judgment)
                {
                    if (manifest.Flow?.DecisionMode == VzDecisionMode.Judgment)
                    {
                        st.Rules = Parse<JudgmentDocument>(st.Config.JudgmentRules, spec) ?? new JudgmentDocument();
                        if (st.Rules.Mode == JudgmentMode.CSharpScript)
                            throw new VzRuntimeException($"綜合判定「{spec.Name}」使用 C# 腳本模式，產線 SDK 不支援，請改用條件規則。");
                        st.Rules.Classes ??= new List<JudgmentClassRule>();
                        foreach (var cls in st.Rules.Classes) cls.Conditions ??= new List<JudgmentCondition>();
                        JudgmentEvaluator.EnsureDefaults(st.Rules);
                        JudgmentEvaluator.EnsureInputParticipates(st.Rules);
                        foreach (var k in st.Rules.Classes.SelectMany(r => r.Conditions))
                        {
                            if (k == null || k.Area == null || k.LongSide == null || k.ShortSide == null || k.Count == null || k.Angle == null || k.Score == null
                                || k.Gray == null || k.Contrast == null || k.RelativeGray == null || k.Roundness == null || k.PositionRegions == null || k.ClusterCount == null)
                                throw new VzRuntimeException($"綜合判定「{spec.Name}」有條件欄位為 null。");
                            if (k.Gray.Enabled || k.Contrast.Enabled || k.RelativeGray.Enabled || k.Roundness.Enabled || k.PositionEnabled) needStats = true;
                        }
                        _judging = true;
                    }
                    seen[spec.Id] = st;
                    _stages.Add(st);
                    continue;
                }

                if (!string.IsNullOrEmpty(flow.InputStageId))
                {
                    if (!seen.TryGetValue(flow.InputStageId, out var up) || up.Spec.Kind == VzPipelineStageKind.Judgment)
                        throw new VzRuntimeException($"階段「{spec.Name}」的輸入「{flow.InputStageId}」不存在或順序錯誤。");
                    if (spec.Kind == VzPipelineStageKind.Crop && flow.Crop?.Mode == VzCropMode.Components)
                    {
                        if (!ProducesComponents(up.Spec.Kind))
                            throw new VzRuntimeException($"「{spec.Name}」無法依上游「{up.Spec.Name}」的結果動態裁切。");
                        
                    }
                }
                else if (spec.Kind == VzPipelineStageKind.Crop && flow.Crop?.Mode == VzCropMode.Components)
                    throw new VzRuntimeException($"動態裁切「{spec.Name}」沒有指定上游階段。");
                seen[spec.Id] = st;
                _stages.Add(st);

                if (spec.Kind == VzPipelineStageKind.Crop)
                {
                    if (flow.Crop?.Mode == VzCropMode.Fixed && (flow.Crop.FixedViews == null || flow.Crop.FixedViews.Count == 0))
                        throw new VzRuntimeException($"固定裁切「{spec.Name}」沒有任何視圖。");
                    continue;
                }

                if (string.IsNullOrEmpty(spec.WeightsFile) || !files.TryGetValue(spec.WeightsFile, out var weights))
                    throw new VzRuntimeException($"找不到階段「{spec.Name}」的權重檔：{spec.WeightsFile}");
                Configure(st, weights, files, cuda, fp16);
            }
            foreach (var id in configs.Keys)
                if (!seen.ContainsKey(id))
                    throw new VzReadOnlyManifestException($"流程中沒有階段「{id}」，階段結構為唯讀，不可新增或更名。");
            if (!_stages.Any(s => IsModel(s.Spec.Kind)))
                throw new VzRuntimeException(".vzmodel 流程中沒有任何 AI 模型階段。");
            foreach (var s in _stages) { s.NeedJudgment = _judging; s.NeedStats = needStats; }
        }

        internal static bool IsModel(VzPipelineStageKind k) => k != VzPipelineStageKind.Crop && k != VzPipelineStageKind.Judgment;

        public static bool ProducesComponents(VzPipelineStageKind k) =>
            k == VzPipelineStageKind.Segmentation || k == VzPipelineStageKind.UnsupervisedSegmentation ||
            k == VzPipelineStageKind.Detection || k == VzPipelineStageKind.Location;

        private static T? Parse<T>(VzJsonBlock? block, VzPipelineStageSpec spec) where T : class
        {
            if (block == null || block.Json == "null") return null;
            try { return JsonConvert.DeserializeObject<T>(block.Json, VzRuntimeJson.SharedSettings); }
            catch (JsonException ex) { throw new VzRuntimeException($"階段「{spec.Name}」的參數格式錯誤：{ex.Message}", ex); }
        }

        private void Configure(Stage st, string weights, IReadOnlyDictionary<string, string> files, bool cuda, bool fp16)
        {
            var f = st.Flow; var c = st.Config;
            var j = Parse<JObject>(f.NativeConfig, st.Spec) ?? new JObject();
            j["weights"] = weights;
            j["inputWidth"] = c.InputWidth ?? (f.TrainInputWidth > 0 ? f.TrainInputWidth : (int)VzJ.Num(j, "inputWidth", 256));
            j["inputHeight"] = c.InputHeight ?? (f.TrainInputHeight > 0 ? f.TrainInputHeight : (int)VzJ.Num(j, "inputHeight", 256));
            j["deviceMode"] = cuda ? "cuda" : "cpu";
            st.Classes = f.ClassCount > 0 ? f.ClassCount : Math.Max(2, st.Names.Count + 1);
            st.Batch = c.BatchSize ?? 8;
            string mode = string.IsNullOrWhiteSpace(f.InferMode) ? "FastStart" : f.InferMode;

            switch (st.Spec.Kind)
            {
                case VzPipelineStageKind.Segmentation:
                    if (string.Equals(f.Architecture, "Contrast", StringComparison.OrdinalIgnoreCase))
                        throw new VzRuntimeException($"階段「{st.Spec.Name}」是對比模型，需要雙圖參考，無法在此執行。");
                    st.Classes = Math.Max(2, Math.Min(255, st.Classes));
                    st.Seg = Parse<SegmentationInferConfig>(c.Advanced, st.Spec) ?? new SegmentationInferConfig();
                    st.Seg.FeatureThresholds ??= new List<ClassFeatureThreshold>();
                    st.Seg.AutoSplit ??= new AutoSplitSettings();
                    if (c.PixelThreshold.HasValue) st.Seg.PixelThreshold = c.PixelThreshold.Value;
                    if (c.RegionThreshold.HasValue) st.Seg.RegionThreshold = c.RegionThreshold.Value;
                    if (c.MinArea.HasValue) st.Seg.MinArea = c.MinArea.Value;
                    st.Seg.ShowFilteredRegions = false;
                    st.Seg.FastDecisionMode = false;
                    if (c.LabelDecisionMode.HasValue)
                        st.Seg.LabelDecisionMode = c.LabelDecisionMode.Value == VzLabelDecisionMode.ClassProbabilityThreshold
                            ? SegmentationLabelDecisionMode.ClassProbabilityThreshold
                            : SegmentationLabelDecisionMode.ArgMax;
                    st.Seg.Clamp();
                    Enum.TryParse(f.ColorPreprocess, true, out st.Preprocess);
                    st.Preprocess = SegmentationColorPreprocess.Normalize(st.Preprocess);
                    if (f.Tiling != null)
                    {
                        st.Tiling = new SegmentationTileSettings { EnableTiling = true, TileWidth = f.Tiling.TileWidth, TileHeight = f.Tiling.TileHeight, TileOverlap = f.Tiling.TileOverlap };
                        st.Tiling.Clamp();
                    }
                    if (j["architecture"] == null) j["architecture"] = string.IsNullOrWhiteSpace(f.Architecture) ? st.Spec.Backbone : f.Architecture;
                    if (j["backbone"] == null) j["backbone"] = st.Spec.Backbone ?? "";
                    if (j["widthMultiplier"] == null) j["widthMultiplier"] = f.WidthMultiplier;
                    if (j["channelMode"] == null) j["channelMode"] = !string.IsNullOrEmpty(f.ChannelMode) ? f.ChannelMode : st.Spec.InputChannels == 1 ? "Gray" : "Color";
                    j["inferMode"] = mode;
                    j["numClasses"] = st.Classes;
                    j["batchSize"] = mode == "FastStart" ? 1 : Math.Max(st.Seg.BatchSize, 4);
                    j["useFp16"] = fp16;
                    j["precisionMode"] = fp16 ? "fp16" : "fp32";
                    j["fastDecision"] = false;
                    j["pixelThreshold"] = st.Seg.PixelThreshold;
                    j["minDefectArea"] = Math.Max(1, st.Seg.MinDefectArea);
                    j["stableTransform"] = f.StableTransform || mode == "UltraFastHighPrecision";
                    j["preferCuda"] = cuda;
                    j["gpuIndex"] = _config.GpuIndex;
                    break;
                case VzPipelineStageKind.Detection:
                    st.Det = Parse<DetectionInferConfig>(c.Advanced, st.Spec) ?? new DetectionInferConfig();
                    st.Det.ClassThresholds ??= new List<DetectionClassThreshold>();
                    if (c.ConfidenceThreshold.HasValue) st.Det.ConfidenceThreshold = c.ConfidenceThreshold.Value;
                    st.Det.Clamp();
                    j["useFp16"] = fp16;
                    break;
                case VzPipelineStageKind.Classification:
                    j["useFp16"] = fp16;
                    break;
                case VzPipelineStageKind.UnsupervisedSegmentation:
                    st.USeg = Parse<UnsupervisedSegInferConfig>(c.Advanced, st.Spec) ?? new UnsupervisedSegInferConfig();
                    if (c.PixelThreshold.HasValue) st.USeg.PixelThreshold = c.PixelThreshold.Value;
                    if (c.RegionThreshold.HasValue) st.USeg.RegionThreshold = c.RegionThreshold.Value;
                    if (c.MinArea.HasValue) st.USeg.FeatureMinArea = c.MinArea.Value;
                    st.USeg.Clamp();
                    break;
                case VzPipelineStageKind.UnsupervisedAnomaly:
                    if (c.ConfidenceThreshold.HasValue) j["ngThreshold"] = c.ConfidenceThreshold.Value;
                    st.NgThreshold = VzJ.Num(j, "ngThreshold", 0.5);
                    j["centerPath"] = !string.IsNullOrEmpty(f.AuxiliaryFile) && files.TryGetValue(f.AuxiliaryFile, out var aux)
                        ? aux : Path.Combine(Path.GetDirectoryName(weights) ?? "", "missing-latent-center.json");
                    break;
                default:
                    if (c.ConfidenceThreshold.HasValue) j["scoreFloor"] = c.ConfidenceThreshold.Value;
                    break;
            }
            // cpuThreads 在執行時依實例當下設定替換。
            j.Remove("cpuThreads");
            j["cpuThreads"] = "__vz_cpu__";
            st.NativeJson = j.ToString(Formatting.None);
        }

        public VzInspectionResult Run(VzCameraImage image, VzRunOptions? options, int cpuThreads)
        {
            var total = Stopwatch.StartNew();
            bool keepRaw = _config.KeepRawNativeJson && (options?.KeepRawNativeJson ?? true);
            var ctx = new Ctx { Image = VzImageOps.FromImage(image), Masks = options?.ReturnMasks ?? false, KeepRaw = keepRaw, Token = options?.CancellationToken ?? default };
            try
            {
            ctx.Token.ThrowIfCancellationRequested();

            int W = ctx.Image.Width, H = ctx.Image.Height;
            var rootT = VzViewTransform.Identity(W, H);
            var roi = _config.Roi;
            if (roi != null && roi.Enabled)
            {
                int x0 = Math.Max(0, roi.X), y0 = Math.Max(0, roi.Y);
                int x1 = (int)Math.Min(W, (long)roi.X + roi.Width), y1 = (int)Math.Min(H, (long)roi.Y + roi.Height);
                if (x1 <= x0 || y1 <= y0) throw new VzRuntimeException("ROI 完全落在影像之外。");
                rootT = rootT.Translate(x0, y0, x1 - x0, y1 - y0);
            }
            var rootViews = new List<View> { new View { T = rootT } };
            ctx.Nodes.Add(new JudgmentNodeResult { NodeId = string.IsNullOrEmpty(_manifest.Flow?.InputNodeId) ? "input" : _manifest.Flow!.InputNodeId, DisplayName = _manifest.Flow?.InputNodeName ?? "", TypeId = "input" });
            string cpu = cpuThreads.ToString(System.Globalization.CultureInfo.InvariantCulture);
            SegmentationColorPreprocess.SingleThreaded = _serial;
            JudgmentEvaluationResult? verdict = null;

            foreach (var st in _stages)
            {
                ctx.Token.ThrowIfCancellationRequested();
                var sw = Stopwatch.StartNew();
                ctx.PreprocessMs = ctx.InferMs = ctx.PostprocessMs = 0;
                int viewCount;
                if (st.Spec.Kind == VzPipelineStageKind.Judgment)
                {
                    viewCount = 1;
                    if (st.Rules != null)
                    {
                        // 與工作站 JudgmentService 一致：只納入直接接到此綜合判定且參與的節點。
                        IEnumerable<JudgmentNodeResult> nodes = ctx.Nodes;
                        if (st.Rules.Participants.Count > 0)
                        {
                            var allow = new HashSet<string>(st.Rules.Participants.Where(p => p.Participates || p.TypeId == "input").Select(p => p.NodeId), StringComparer.OrdinalIgnoreCase);
                            nodes = ctx.Nodes.Where(n => allow.Contains(n.NodeId));
                        }
                        var sample = new JudgmentSample("run", new JudgmentImage { Width = W, Height = H, GrayPixels = ctx.Image.Gray() }, nodes);
                        sample.NgWhenNoInstance = _config.NgWhenNoInstance != false;
                        var used = new SortedSet<int>();
                        foreach (var n in nodes)
                            if (ctx.Scoped.TryGetValue(n.NodeId, out var mine)) { sample.HasInstanceFlow = true; used.UnionWith(mine); }
                        foreach (int k in used)
                        {
                            var inst = ctx.R.Instances[k];
                            sample.Instances.Add(new JudgmentInstance
                            {
                                Index = k, SourceNodeId = inst.StageId, Score = inst.Score,
                                X = inst.Rect.X, Y = inst.Rect.Y, Width = inst.Rect.Width, Height = inst.Rect.Height,
                                CropX = inst.CropRect.X, CropY = inst.CropRect.Y, CropWidth = inst.CropRect.Width, CropHeight = inst.CropRect.Height
                            });
                        }
                        var v = JudgmentEvaluator.Evaluate(st.Rules, sample);
                        foreach (var one in v.Instances)
                        {
                            var inst = ctx.R.Instances[one.Index];
                            // 多個綜合判定時，不合格優先。
                            if (!inst.Judged || (inst.IsOk && !one.IsOk)) { inst.IsOk = one.IsOk; inst.DecisionClass = one.FinalClass; inst.Judged = true; }
                        }
                        // 多個綜合判定時，任何一個 NG 即為 NG。
                        if (verdict == null || (IsOkClass(verdict.FinalClass ?? "") && !IsOkClass(v.FinalClass ?? ""))) verdict = v;
                    }
                }
                else
                {
                    StageOut? up = string.IsNullOrEmpty(st.Flow.InputStageId) ? null : ctx.Out[st.Flow.InputStageId];
                    var input = up?.Views ?? rootViews;
                    var output = new StageOut();
                    ctx.Out[st.Spec.Id] = output;
                    if (st.Spec.Kind == VzPipelineStageKind.Crop)
                    {
                        RunCrop(st, up, input, output, ctx);
                        viewCount = output.Views.Count;
                    }
                    else
                    {
                        output.Views = input;
                        viewCount = input.Count;
                        var extractSw = Stopwatch.StartNew();
                        foreach (var v in input) v.F ??= VzImageOps.Extract(ctx.Image, v.T, ctx.RentBytes);
                        ctx.PreprocessMs += extractSw.Elapsed.TotalMilliseconds;
                        RunModel(st, output, st.NativeJson.Replace("\"cpuThreads\":\"__vz_cpu__\"", "\"cpuThreads\":" + cpu), ctx);
                    }
                }
                double elapsed = sw.Elapsed.TotalMilliseconds;
                if (st.Spec.Kind == VzPipelineStageKind.Crop)
                    ctx.PostprocessMs = elapsed;
                else if (st.Spec.Kind == VzPipelineStageKind.Judgment)
                    ctx.PostprocessMs = elapsed;
                ctx.R.StageTimings.Add(new VzStageTiming
                {
                    StageId = st.Spec.Id, StageName = st.Spec.Name, StageKind = st.Spec.Kind == VzPipelineStageKind.Crop ? "Crop" : st.Spec.Kind.ToString(),
                    ViewCount = viewCount, ElapsedMs = elapsed,
                    PreprocessMs = ctx.PreprocessMs, InferMs = ctx.InferMs, PostprocessMs = ctx.PostprocessMs
                });
            }
            ctx.Token.ThrowIfCancellationRequested();

            foreach (var one in ctx.R.Instances)
            {
                if (one.Judged) continue;
                var ngClass = ctx.R.Classifications.FirstOrDefault(c => c.IsNg && c.InstanceIndex == one.Index);
                one.IsOk = one.DefectCount == 0 && ngClass == null;
                one.DecisionClass = one.IsOk ? "OK" : "NG";
            }
            for (int k = ctx.R.Instances.Count - 1; k >= 0; k--)
            {
                var one = ctx.R.Instances[k];
                if (one.IsOk || one.ParentIndex < 0) continue;
                var parent = ctx.R.Instances[one.ParentIndex];
                if (parent.IsOk) { parent.IsOk = false; parent.DecisionClass = one.DecisionClass; }
            }

            if (verdict != null)
            {
                ctx.R.IsOk = IsOkClass(verdict.FinalClass ?? "");
                ctx.R.DecisionClass = verdict.FinalClass ?? "";
                ctx.R.DecisionMessage = verdict.Message;
            }
            else
            {
                if (ctx.DefectCount > 0) ctx.Reasons.Insert(0, $"檢出 {ctx.DefectCount} 個缺陷。");
                ctx.R.IsOk = ctx.Reasons.Count == 0;
                ctx.R.DecisionMessage = ctx.R.IsOk ? "未檢出缺陷。" : string.Join(" ", ctx.Reasons);
            }
            ctx.R.ModelCacheHit = ctx.AnyCall && ctx.AllCached;
            ctx.R.TotalElapsedMs = total.Elapsed.TotalMilliseconds;
            if (ctx.KeepRaw)
            {
                var raw = new JObject();
                foreach (var kv in ctx.RawByStage)
                    raw[kv.Key] = new JArray(kv.Value);
                ctx.R.RawNativeJson = raw.ToString(Formatting.None);
            }
            else
                ctx.R.RawNativeJson = "";
            return ctx.R;
            }
            finally
            {
                ctx.ReleaseBuffers();
            }
        }

        /// <summary>找出決定此階段個體歸屬的動態裁切階段。</summary>
        private Stage? CropOf(Stage st)
        {
            string? id = st.Flow.InputStageId;
            while (!string.IsNullOrEmpty(id))
            {
                var up = _stages.FirstOrDefault(s => string.Equals(s.Spec.Id, id, StringComparison.OrdinalIgnoreCase));
                if (up == null) return null;
                if (up.Spec.Kind == VzPipelineStageKind.Crop && up.Flow.Crop?.Mode == VzCropMode.Components)
                {
                    var src = _stages.FirstOrDefault(s => string.Equals(s.Spec.Id, up.Flow.InputStageId, StringComparison.OrdinalIgnoreCase));
                    if (src != null && src.Flow.Role == VzStageRole.Instance) return up;
                }
                id = up.Flow.InputStageId;
            }
            return null;
        }

        private static bool IsOkClass(string name) =>
            name.StartsWith("OK", StringComparison.OrdinalIgnoreCase) || name == "良品" || name == "合格";

        private static bool IsNgClass(string name) =>
            name.StartsWith("NG", StringComparison.OrdinalIgnoreCase) || name.IndexOf("不良", StringComparison.Ordinal) >= 0;

        private void RunCrop(Stage st, StageOut? up, List<View> input, StageOut output, Ctx ctx)
        {
            var crop = st.Flow.Crop ?? new VzCropSpec();
            if (crop.Mode == VzCropMode.PassThrough) { output.Views = input; return; }
            if (crop.Mode == VzCropMode.Fixed)
            {
                foreach (var v in input)
                    foreach (var f in crop.FixedViews)
                        output.Views.Add(new View { T = VzCropPlanner.Make(v.T, f.CenterX, f.CenterY, f.Width, f.Height, f.AngleDeg).Transform, Instance = v.Instance });
                return;
            }
            var kept = new HashSet<VzInstanceResult>();
            for (int i = 0; i < input.Count; i++)
            {
                var found = up!.Found[i];
                foreach (var plan in VzCropPlanner.Plan(input[i].T, found.Select(f => f.C).ToList(), crop, st.Config))
                {
                    var inst = found[plan.ComponentIndex].Instance;
                    if (inst != null)
                    {
                        kept.Add(inst);
                        inst.CropRect = plan.Transform.MapRect(0, 0, plan.Width, plan.Height, ctx.Image.Width, ctx.Image.Height);
                        inst.AngleDeg = plan.Transform.AngleDeg;
                    }
                    output.Views.Add(new View { T = plan.Transform, Instance = inst?.Index ?? input[i].Instance });
                }
            }
            // 工作站個體清單只含通過動態裁切最小面積的區塊。SDK 先前在 seg1 就把全部連通元件列入 Instances，
            // 面積低於 MinComponentArea 的雜點會讓 SDK 比工作站多一個體。
            DropUncroppedInstances(st, kept, ctx, output);
            if (_config.NgWhenNoInstance != false && input.Count > 0 && output.Views.Count == 0)
                ctx.Reasons.Add($"「{st.Spec.Name}」沒有可裁切的個體。");
        }

        /// <summary>拿掉未通過本次動態裁切的上游個體，並重編索引，讓工作站與 SDK 的個體清單一致。</summary>
        private static void DropUncroppedInstances(Stage cropStage, HashSet<VzInstanceResult> kept, Ctx ctx, StageOut output)
        {
            string srcId = cropStage.Flow.InputStageId ?? "";
            if (ctx.R.Instances.Count == 0 || string.IsNullOrEmpty(srcId))
                return;

            var next = new List<VzInstanceResult>();
            var remap = new Dictionary<int, int>();
            foreach (var inst in ctx.R.Instances)
            {
                bool drop = string.Equals(inst.StageId, srcId, System.StringComparison.OrdinalIgnoreCase) && !kept.Contains(inst);
                if (drop)
                    continue;
                remap[inst.Index] = next.Count;
                inst.Index = next.Count;
                next.Add(inst);
            }
            if (next.Count == ctx.R.Instances.Count)
                return;

            ctx.R.Instances.Clear();
            ctx.R.Instances.AddRange(next);
            foreach (var inst in ctx.R.Instances)
            {
                if (inst.ParentIndex >= 0)
                    inst.ParentIndex = remap.TryGetValue(inst.ParentIndex, out int parent) ? parent : -1;
            }
            foreach (var stageOut in ctx.Out.Values)
            {
                foreach (var view in stageOut.Views)
                {
                    if (view.Instance >= 0)
                        view.Instance = remap.TryGetValue(view.Instance, out int mapped) ? mapped : -1;
                }
                foreach (var found in stageOut.Found)
                {
                    foreach (var item in found)
                    {
                        if (item.Instance != null && !kept.Contains(item.Instance) &&
                            string.Equals(item.Instance.StageId, srcId, System.StringComparison.OrdinalIgnoreCase))
                            item.Instance = null;
                    }
                }
            }
            // output 在 RunCrop 之前已放進 ctx.Out，上面的迴圈已經重編過，這裡不可再編一次。
        }
    }
}
