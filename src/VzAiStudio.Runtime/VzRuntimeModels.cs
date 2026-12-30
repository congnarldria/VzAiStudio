using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Serialization;

namespace VzAiStudio.Runtime
{
    /// <summary>
    /// 分割像素判定方式。
    /// ArgMax：先取機率最高的類別，最高者若是背景或未達像素門檻則視為背景。格式版本 2 預設。
    /// ClassProbabilityThreshold：前景類別只要自身機率達到門檻就算該類，不必贏過背景。格式版本 1 預設。
    /// 例如前景最高 0.41、背景 0.63 時，ArgMax 找不到個體，類別機率門檻在門檻 ≤ 0.41 時仍會出框。
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum VzLabelDecisionMode
    {
        /// <summary>argmax：每個像素取機率最高的類別，再套像素／分數門檻。</summary>
        ArgMax = 0,
        /// <summary>類別機率門檻：前景類別機率達到門檻即成立。</summary>
        ClassProbabilityThreshold = 1
    }

    /// <summary>推論裝置選擇模式。</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum VzDeviceMode
    {
        /// <summary>自動偵測：有 CUDA 用 GPU，無顯卡自動回退 CPU（FP32）。</summary>
        Auto = 0,
        /// <summary>強制使用 CUDA GPU。</summary>
        Cuda = 1,
        /// <summary>強制使用 CPU（FP32）。</summary>
        Cpu = 2
    }

    /// <summary>.vzmodel 流程階段類型。</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum VzPipelineStageKind
    {
        Segmentation = 0,
        Crop = 1,
        /// <summary>與 Core 清單相容的裁切階段名稱。</summary>
        CropView = 1,
        Detection = 2,
        Classification = 3,
        Location = 4,
        Ocr = 5,
        AssemblyCheck = 6,
        UnsupervisedAnomaly = 7,
        UnsupervisedSegmentation = 8,
        /// <summary>綜合判定（格式版本 2）。</summary>
        Judgment = 9
    }

    /// <summary>產線 SDK 錯誤代碼。既有例外型別不變，只補上可程式判斷的代碼。</summary>
    public enum VzRuntimeErrorCode
    {
        /// <summary>未分類錯誤。</summary>
        Unknown = 0,
        /// <summary>找不到 .vzmodel 或路徑空白。</summary>
        ModelNotFound = 1,
        /// <summary>封裝缺檔、格式不符或 JSON 損壞。</summary>
        InvalidPackage = 2,
        /// <summary>強制 CUDA 但本機沒有可用 GPU 或 nvcuda.dll。</summary>
        CudaUnavailable = 3,
        /// <summary>影像尺寸、通道、stride 或緩衝長度無效。</summary>
        InvalidImage = 4,
        /// <summary>工作階段已釋放。</summary>
        Disposed = 5,
        /// <summary>原生引擎或 LibTorch 失敗。</summary>
        NativeFailure = 6,
        /// <summary>嘗試修改 manifest 唯讀結構。</summary>
        ReadOnlyManifest = 7,
        /// <summary>找不到指定階段的可調參數。</summary>
        StageNotFound = 8
    }

    /// <summary>推論執行期一般錯誤。</summary>
    public class VzRuntimeException : InvalidOperationException
    {
        /// <summary>錯誤代碼。舊呼叫端只讀 Message 也不受影響。</summary>
        public VzRuntimeErrorCode Code { get; }

        public VzRuntimeException(string message) : this(message, VzRuntimeErrorCode.Unknown) { }
        public VzRuntimeException(string message, Exception innerException) : this(message, VzRuntimeErrorCode.Unknown, innerException) { }
        public VzRuntimeException(string message, VzRuntimeErrorCode code) : base(message)
        {
            Code = code;
        }
        public VzRuntimeException(string message, VzRuntimeErrorCode code, Exception innerException) : base(message, innerException)
        {
            Code = code;
        }
    }

    /// <summary>嘗試修改 .vzmodel 唯讀結構參數時擲出。</summary>
    public sealed class VzReadOnlyManifestException : VzRuntimeException
    {
        public VzReadOnlyManifestException(string message) : base(message, VzRuntimeErrorCode.ReadOnlyManifest) { }
    }

    /// <summary>類別規格。</summary>
    public sealed class VzModelClassSpec
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    /// <summary>訓練正規化常數（唯讀）。</summary>
    public sealed class VzNormalizationConstants
    {
        public double[] Mean { get; set; } = new[] { 0.485, 0.456, 0.406 };
        public double[] Std { get; set; } = new[] { 0.229, 0.224, 0.225 };

        public VzNormalizationConstants Clone() => new VzNormalizationConstants
        {
            Mean = (double[])(Mean ?? new[] { 0.485, 0.456, 0.406 }).Clone(),
            Std = (double[])(Std ?? new[] { 0.229, 0.224, 0.225 }).Clone()
        };
    }

    /// <summary>流程階段定義。</summary>
    public sealed class VzPipelineStageSpec
    {
        public string Id { get; set; } = "";
        public VzPipelineStageKind Kind { get; set; } = VzPipelineStageKind.Segmentation;
        public string Name { get; set; } = "";
        public string WeightsFile { get; set; } = "";
        public string Backbone { get; set; } = "";
        public int InputChannels { get; set; }
        public List<VzModelClassSpec> Classes { get; set; } = new List<VzModelClassSpec>();
        public string CropClassName { get; set; } = "";
        public int? CropClassId { get; set; }
        public string SourceStageId { get; set; } = "";

        /// <summary>格式版本 2 的流程階段細節（唯讀）；舊版封裝為 null。</summary>
        public Pipeline.VzFlowStageSpec? Flow { get; set; }

        public VzPipelineStageSpec Clone() => new VzPipelineStageSpec
        {
            Id = Id,
            Kind = Kind,
            Name = Name,
            WeightsFile = WeightsFile,
            Backbone = Backbone,
            InputChannels = InputChannels,
            Classes = Classes.Select(c => new VzModelClassSpec { Id = c.Id, Name = c.Name }).ToList(),
            CropClassName = CropClassName,
            CropClassId = CropClassId,
            SourceStageId = SourceStageId,
            Flow = Flow?.Clone()
        };
    }

    /// <summary>.vzmodel 內的 manifest.json（唯讀結構規格）。</summary>
    public sealed class VzModelManifest
    {
        public const string FormatId = "vzmodel-pack";
        /// <summary>舊版（單模組）格式版本。</summary>
        public const int CurrentFormatVersion = 1;
        /// <summary>整條流程格式版本。</summary>
        public const int FlowFormatVersion = 2;
        /// <summary>此 SDK 能讀取的最高格式版本。</summary>
        public const int MaxSupportedFormatVersion = FlowFormatVersion;

        public string Format { get; set; } = FormatId;
        public int FormatVersion { get; set; } = CurrentFormatVersion;
        public string Product { get; set; } = "VzAiStudio";
        public string CompatibilityNote { get; set; } = "VzAiStudio 自有 .vzmodel 封裝格式，與第三方 .vfmodel 不相容。";
        public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
        public string Backbone { get; set; } = "StandardUNet";
        public int InputChannels { get; set; } = 3;
        public List<VzModelClassSpec> Classes { get; set; } = new List<VzModelClassSpec>();
        public int ClassCount { get; set; }
        public VzNormalizationConstants Normalization { get; set; } = new VzNormalizationConstants();
        public int TrainInputWidth { get; set; } = 256;
        public int TrainInputHeight { get; set; } = 256;
        public List<VzPipelineStageSpec> Stages { get; set; } = new List<VzPipelineStageSpec>();

        /// <summary>整條流程的摘要資訊（格式版本 2）。</summary>
        public Pipeline.VzFlowSpec? Flow { get; set; }

        /// <summary>訓練資料來源與授權；舊封裝沒有此欄位。</summary>
        public VzTrainingProvenance? TrainingData { get; set; }

        /// <summary>是否為整條流程封裝。</summary>
        [JsonIgnore]
        public bool IsFlowPackage => FormatVersion >= FlowFormatVersion;

        public VzModelManifest Clone() => new VzModelManifest
        {
            Format = Format,
            FormatVersion = FormatVersion,
            Product = Product,
            CompatibilityNote = CompatibilityNote,
            CreatedUtc = CreatedUtc,
            Backbone = Backbone,
            InputChannels = InputChannels,
            Classes = Classes.Select(c => new VzModelClassSpec { Id = c.Id, Name = c.Name }).ToList(),
            ClassCount = ClassCount,
            Normalization = (Normalization ?? new VzNormalizationConstants()).Clone(),
            TrainInputWidth = TrainInputWidth,
            TrainInputHeight = TrainInputHeight,
            Stages = Stages.Select(s => s.Clone()).ToList(),
            TrainingData = TrainingData?.Clone(),
                Flow = Flow?.Clone()
        };
    }

    /// <summary>ROI 範圍。寬或高為 0 表示使用整張影像。</summary>
    public sealed class VzRoiRect
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }

        [JsonIgnore]
        public bool Enabled => Width > 0 && Height > 0;

        public VzRoiRect Clone() => new VzRoiRect { X = X, Y = Y, Width = Width, Height = Height };
    }

    /// <summary>預熱用的一個裁切尺寸。</summary>
    public sealed class VzWarmupCropSize
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public VzWarmupCropSize Clone() => new VzWarmupCropSize { Width = Width, Height = Height };
    }

    /// <summary>.vzmodel 內的 runtime_config.json（產線可調參數）。</summary>
    public sealed class VzRuntimeConfig
    {
        public VzDeviceMode DeviceMode { get; set; } = VzDeviceMode.Auto;
        public int GpuIndex { get; set; }
        public bool EnableFp16 { get; set; }

        /// <summary>CPU 執行緒模式：auto（實體核心÷CPU 模型數）或 fixed（固定 N）。預設 auto。</summary>
        public string CpuThreadMode { get; set; } = "auto";

        /// <summary>固定模式下的 CPU 執行緒數。自動模式忽略此值。</summary>
        public int CpuThreads { get; set; }
        public bool FastDecisionMode { get; set; }
        public int BatchSize { get; set; } = 1;
        public int InputWidth { get; set; } = 256;
        public int InputHeight { get; set; } = 256;
        public int SplitW { get; set; } = 1;
        public int SplitH { get; set; } = 1;
        public int TileOverlap { get; set; }
        public VzRoiRect Roi { get; set; } = new VzRoiRect();
        public int MorphologyRadius { get; set; }
        public bool MorphologyErodeFirst { get; set; } = true;
        public bool FillHoles { get; set; }
        public bool EnableRotationDeskew { get; set; }
        public int CropPadding { get; set; }
        public bool CropLargestComponentOnly { get; set; }

        /// <summary>前景缺陷分數門檻（預設 0.5）。</summary>
        public double ScoreThreshold { get; set; } = 0.5;

        /// <summary>最小缺陷面積（像素，預設 1）。</summary>
        public int MinDefectArea { get; set; } = 1;

        /// <summary>
        /// 格式版本 1 的分割判定方式。預設 <see cref="VzLabelDecisionMode.ClassProbabilityThreshold"/>，維持舊版只看類別機率門檻的行為。
        /// 版本 2 請改各階段 <see cref="Pipeline.VzFlowStageConfig.LabelDecisionMode"/>。
        /// </summary>
        public VzLabelDecisionMode LabelDecisionMode { get; set; } = VzLabelDecisionMode.ClassProbabilityThreshold;

        /// <summary>
        /// 是否在結果中保留各階段原生 JSON。預設 true。產線若要省記憶體可設 false，此時 <see cref="VzInspectionResult.RawNativeJson"/> 為空字串。
        /// </summary>
        public bool KeepRawNativeJson { get; set; } = true;

        /// <summary>若在 runtime_config.json 中出現且與 manifest 不符，將拒絕載入以保護唯讀結構。</summary>
        public string? Backbone { get; set; }
        public int? InputChannels { get; set; }
        public int? ClassCount { get; set; }
        public VzNormalizationConstants? Normalization { get; set; }

        /// <summary>
        /// 整條流程（格式版本 2）各階段的可調參數。裝置、FP16、ROI 以外的全域參數不作用於版本 2，請改這裡。
        /// </summary>
        public List<Pipeline.VzFlowStageConfig>? StageConfigs { get; set; }

        /// <summary>版本 2：裁切來源階段找不到任何個體時判 NG（只在沒有綜合判定規則時生效）。</summary>
        public bool? NgWhenNoInstance { get; set; }

        /// <summary>開啟模型時是否預熱。預設 true。CPU 與 GPU 都適用。</summary>
        public bool EnableWarmup { get; set; } = true;

        /// <summary>每一種代表性輸入至少預熱次數。預設 3。</summary>
        public int WarmupMinRuns { get; set; } = 3;

        /// <summary>每一種代表性輸入最多預熱次數。預設 5。</summary>
        public int WarmupMaxRuns { get; set; } = 5;

        /// <summary>連續兩次耗時相對差小於此比例即視為穩定。預設 0.15。</summary>
        public double WarmupStableRatio { get; set; } = 0.15;

        /// <summary>
        /// 裁切後把長寬補到此倍數再推論，輸出再裁回原尺寸。0 表示不補。
        /// 預設 0：原生推論本來就會把輸入縮放到訓練尺寸，補邊若發生在縮放前會改變內容比例。
        /// </summary>
        public int CropPadMultiple { get; set; }

        /// <summary>額外要預熱的裁切尺寸。裁切尺寸每張都可能不同，無法窮舉。</summary>
        public List<VzWarmupCropSize>? WarmupCropSizes { get; set; }

        /// <summary>取得指定階段的可調參數；可用階段識別碼或顯示名稱。</summary>
        public Pipeline.VzFlowStageConfig GetStageConfig(string stageIdOrName)
        {
            var found = (StageConfigs ?? new List<Pipeline.VzFlowStageConfig>()).FirstOrDefault(s =>
                string.Equals(s.StageId, stageIdOrName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.StageName, stageIdOrName, StringComparison.OrdinalIgnoreCase));
            return found ?? throw new VzRuntimeException($"找不到階段「{stageIdOrName}」的可調參數。", VzRuntimeErrorCode.StageNotFound);
        }

        /// <summary>保留本 SDK 不認得的欄位，回存時不遺失。</summary>
        [JsonExtensionData]
        private IDictionary<string, Newtonsoft.Json.Linq.JToken>? Extra { get; set; }

        public VzRuntimeConfig Clone() => new VzRuntimeConfig
        {
            DeviceMode = DeviceMode,
            GpuIndex = GpuIndex,
            EnableFp16 = EnableFp16,
            CpuThreadMode = CpuThreadMode,
            CpuThreads = CpuThreads,
            FastDecisionMode = FastDecisionMode,
            BatchSize = BatchSize,
            InputWidth = InputWidth,
            InputHeight = InputHeight,
            SplitW = SplitW,
            SplitH = SplitH,
            TileOverlap = TileOverlap,
            Roi = (Roi ?? new VzRoiRect()).Clone(),
            MorphologyRadius = MorphologyRadius,
            MorphologyErodeFirst = MorphologyErodeFirst,
            FillHoles = FillHoles,
            EnableRotationDeskew = EnableRotationDeskew,
            CropPadding = CropPadding,
            CropLargestComponentOnly = CropLargestComponentOnly,
            ScoreThreshold = ScoreThreshold,
            MinDefectArea = MinDefectArea,
            LabelDecisionMode = LabelDecisionMode,
            KeepRawNativeJson = KeepRawNativeJson,
            Backbone = Backbone,
            InputChannels = InputChannels,
            ClassCount = ClassCount,
            Normalization = Normalization?.Clone(),
            StageConfigs = StageConfigs?.Select(s => s.Clone()).ToList(),
            NgWhenNoInstance = NgWhenNoInstance,
            EnableWarmup = EnableWarmup,
            WarmupMinRuns = WarmupMinRuns,
            WarmupMaxRuns = WarmupMaxRuns,
            WarmupStableRatio = WarmupStableRatio,
            CropPadMultiple = CropPadMultiple,
            WarmupCropSizes = WarmupCropSizes?.Select(s => s.Clone()).ToList(),
            Extra = Extra == null ? null : new Dictionary<string, Newtonsoft.Json.Linq.JToken>(Extra)
        };

        public void Clamp()
        {
            BatchSize = Math.Max(1, Math.Min(64, BatchSize));
            InputWidth = Math.Max(8, Math.Min(8192, InputWidth));
            InputHeight = Math.Max(8, Math.Min(8192, InputHeight));
            SplitW = Math.Max(1, Math.Min(64, SplitW));
            SplitH = Math.Max(1, Math.Min(64, SplitH));
            TileOverlap = Math.Max(0, TileOverlap);
            MorphologyRadius = Math.Max(0, Math.Min(64, MorphologyRadius));
            CropPadding = Math.Max(0, CropPadding);
            GpuIndex = Math.Max(0, GpuIndex);
            CpuThreadMode = string.Equals(CpuThreadMode, "fixed", StringComparison.OrdinalIgnoreCase) ? "fixed" : "auto";
            CpuThreads = CpuThreads < 0 ? 0 : Math.Min(CpuThreads, 256);
            ScoreThreshold = Math.Max(0.01, Math.Min(0.99, ScoreThreshold));
            MinDefectArea = Math.Max(1, MinDefectArea);
            WarmupMinRuns = Math.Max(1, Math.Min(32, WarmupMinRuns));
            WarmupMaxRuns = Math.Max(WarmupMinRuns, Math.Min(64, WarmupMaxRuns));
            if (WarmupStableRatio < 0.01) WarmupStableRatio = 0.01;
            if (WarmupStableRatio > 1.0) WarmupStableRatio = 1.0;
            CropPadMultiple = Math.Max(0, Math.Min(256, CropPadMultiple));
            if (Roi == null) Roi = new VzRoiRect();
            if (StageConfigs != null)
                foreach (var s in StageConfigs) s?.Clamp();
        }
    }

    /// <summary>單一缺陷區域。</summary>
    public sealed class VzDefectRegion
    {
        public int ClassId { get; set; }
        public string ClassName { get; set; } = "";
        public int AreaPixels { get; set; }
        public double MaxProbability { get; set; }
        public double MeanProbability { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }

        /// <summary>所屬個體索引（<see cref="VzInstanceResult.Index"/>）；不屬於任何個體時為 -1。</summary>
        public int InstanceIndex { get; set; } = -1;

        /// <summary>產生此缺陷的階段識別碼。</summary>
        public string StageId { get; set; } = "";

        /// <summary>
        /// 分數（0～1）。分割區域的定義是該區域前景像素的平均機率，與 <see cref="MeanProbability"/> 相同。
        /// 版本 1 與版本 2 都填這個值；舊版版本 1 曾漏填而一直是 0。
        /// </summary>
        public double Score { get; set; }

        /// <summary>面積（原圖像素數），同 <see cref="AreaPixels"/>。</summary>
        public int Area => AreaPixels;

        /// <summary>原圖座標的軸對齊外框。</summary>
        public VzRect Rect => new VzRect(X, Y, Width, Height);

        /// <summary>缺陷遮罩；只有 <see cref="VzRunOptions.ReturnMasks"/> 為 true 時才有值。</summary>
        [JsonIgnore]
        public VzMask? Mask { get; set; }
    }

    /// <summary>單一階段耗時。</summary>
    public sealed class VzStageTiming
    {
        public string StageId { get; set; } = "";
        public string StageName { get; set; } = "";
        public double ElapsedMs { get; set; }
        /// <summary>階段種類（格式版本 2）。</summary>
        public string StageKind { get; set; } = "";
        /// <summary>此階段處理的視圖數量（格式版本 2）。</summary>
        public int ViewCount { get; set; }
        /// <summary>前處理耗時（取圖、色彩轉換、縮放準備）。</summary>
        public double PreprocessMs { get; set; }
        /// <summary>模型推論耗時。</summary>
        public double InferMs { get; set; }
        /// <summary>後處理耗時（閾值、連通元件、座標映回）。</summary>
        public double PostprocessMs { get; set; }
    }

    /// <summary>單張影像推論結果。</summary>
    public sealed class VzInspectionResult
    {
        public bool IsOk { get; set; } = true;
        public string Decision => IsOk ? "OK" : "NG";
        public double TotalElapsedMs { get; set; }
        public double NativeElapsedMs { get; set; }
        public VzDeviceMode ResolvedDevice { get; set; } = VzDeviceMode.Cpu;
        public bool UsedFp16 { get; set; }
        public bool ModelCacheHit { get; set; }
        public string DeviceStatusMessage { get; set; } = "";
        public List<VzDefectRegion> Defects { get; set; } = new List<VzDefectRegion>();
        public List<VzStageTiming> StageTimings { get; set; } = new List<VzStageTiming>();
        /// <summary>
        /// 原生引擎回傳的 JSON。版本 1 是該次推論的原文；版本 2 是依階段名稱區分的物件，值為該階段各視圖的原生 JSON 陣列。
        /// <see cref="VzRuntimeConfig.KeepRawNativeJson"/> 或 <see cref="VzRunOptions.KeepRawNativeJson"/> 為 false 時為空字串。
        /// </summary>
        public string RawNativeJson { get; set; } = "";

        /// <summary>綜合判定輸出的類別名稱（可為自訂名稱）；沒有規則時同 <see cref="Decision"/>。</summary>
        public string DecisionClass
        {
            get => string.IsNullOrEmpty(_decisionClass) ? Decision : _decisionClass;
            set => _decisionClass = value;
        }
        private string _decisionClass = "";

        /// <summary>判定依據的繁中說明。</summary>
        public string DecisionMessage { get; set; } = "";

        /// <summary>第一段分割找出的個體清單。</summary>
        public List<VzInstanceResult> Instances { get; set; } = new List<VzInstanceResult>();

        /// <summary>流程中分類模組的結果。</summary>
        public List<VzClassResult> Classifications { get; set; } = new List<VzClassResult>();
    }

    /// <summary>原生裝置探測結果。</summary>
    public sealed class VzNativeProbeResult
    {
        public bool DllLoaded { get; set; }
        public bool HasLibTorch { get; set; }
        public bool CudaAvailable { get; set; }
        public bool NvCudaPresent { get; set; }
        public bool LibTorchHasCuda { get; set; }
        public int DeviceCount { get; set; }
        public string DeviceName { get; set; } = "";
        public string TorchVersion { get; set; } = "";
        public double VramTotalMb { get; set; }
        public double VramFreeMb { get; set; }
        public string ResolvedDevice { get; set; } = "cpu";
        public string Message { get; set; } = "";
    }

    /// <summary>.vzmodel JSON 序列化工具（與 VzAiStudio.Core 100% 相容）。</summary>
    internal static class VzRuntimeJson
    {
        internal static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            Converters = { new VzJsonBlockConverter(), new StringEnumConverter(), new Pipeline.VzFiniteNumberConverter() },
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Ignore,
            MissingMemberHandling = MissingMemberHandling.Ignore
        };

        private sealed class VzJsonBlockConverter : JsonConverter<Pipeline.VzJsonBlock>
        {
            public override void WriteJson(JsonWriter writer, Pipeline.VzJsonBlock? value, JsonSerializer serializer)
            {
                if (value == null) { writer.WriteNull(); return; }
                ParseBlock(value.Json).WriteTo(writer);
            }

            public override Pipeline.VzJsonBlock? ReadJson(JsonReader reader, Type objectType, Pipeline.VzJsonBlock? existingValue, bool hasExistingValue, JsonSerializer serializer)
            {
                if (reader.TokenType == JsonToken.Null) return null;
                var previous = reader.DateParseHandling;
                reader.DateParseHandling = DateParseHandling.None;
                try { return new Pipeline.VzJsonBlock(Newtonsoft.Json.Linq.JToken.ReadFrom(reader).ToString(Formatting.None)); }
                finally { reader.DateParseHandling = previous; }
            }
        }

        private static Newtonsoft.Json.Linq.JToken ParseBlock(string json)
        {
            using (var r = new JsonTextReader(new System.IO.StringReader(json)) { DateParseHandling = DateParseHandling.None })
                return Newtonsoft.Json.Linq.JToken.ReadFrom(r);
        }

        /// <summary>讀寫與 Core 共用的後處理／判定物件。</summary>
        internal static readonly JsonSerializerSettings SharedSettings = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            Converters = { new StringEnumConverter(), new Pipeline.VzFiniteNumberConverter() },
            NullValueHandling = NullValueHandling.Ignore,
            MissingMemberHandling = MissingMemberHandling.Ignore,
            ObjectCreationHandling = ObjectCreationHandling.Replace
        };

        internal static string Serialize<T>(T value) => JsonConvert.SerializeObject(value, Settings);

        internal static T Deserialize<T>(string json, string roleName)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new VzRuntimeException($"{roleName} 為空白檔案，內容已損毀。");
            try
            {
                var obj = JsonConvert.DeserializeObject<T>(json, Settings);
                if (obj == null)
                    throw new VzRuntimeException($"{roleName} 解析結果為空。");
                return obj;
            }
            catch (VzRuntimeException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new VzRuntimeException($"{roleName} JSON 解析失敗：{ex.Message}", ex);
            }
        }
    }
}
