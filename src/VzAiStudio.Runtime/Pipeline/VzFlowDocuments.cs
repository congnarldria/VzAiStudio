namespace VzAiStudio.Runtime.Pipeline
{
    /// <summary>視圖轉換階段的裁切方式。</summary>
    public enum VzCropMode
    {
        /// <summary>不裁切，原樣沿用輸入。</summary>
        PassThrough = 0,
        /// <summary>固定位置裁切。</summary>
        Fixed = 1,
        /// <summary>依上游每個連通區塊動態裁切。</summary>
        Components = 2
    }

    /// <summary>AI 階段輸出在結果中的角色。</summary>
    public enum VzStageRole
    {
        /// <summary>缺陷，放進 Defects。</summary>
        Defect = 0,
        /// <summary>個體（例如螺絲），放進 Instances。</summary>
        Instance = 1
    }

    /// <summary>整條流程的最終判定方式。</summary>
    public enum VzDecisionMode
    {
        /// <summary>有任何缺陷即 NG。</summary>
        AnyDefect = 0,
        /// <summary>依綜合判定規則。</summary>
        Judgment = 1
    }

    /// <summary>
    /// 內嵌在 manifest／runtime_config 中的一段 JSON（模型專屬設定或判定規則）。
    /// 物件本身不可變，修改時請換成新的實例。
    /// </summary>
    public sealed class VzJsonBlock
    {
        public VzJsonBlock(string json) { Json = string.IsNullOrWhiteSpace(json) ? "null" : json; }

        /// <summary>原始 JSON 文字。</summary>
        public string Json { get; }

        public override string ToString() => Json;
    }

    /// <summary>整條流程摘要（唯讀）。</summary>
    public sealed class VzFlowSpec
    {
        public string ProjectName { get; set; } = "";
        public string InputNodeId { get; set; } = "";
        public string InputNodeName { get; set; } = "";
        /// <summary>流程末端階段識別碼；多於一個代表有分支。</summary>
        public List<string> Endpoints { get; set; } = new List<string>();
        public VzDecisionMode DecisionMode { get; set; } = VzDecisionMode.AnyDefect;

        public VzFlowSpec Clone()
        {
            var c = (VzFlowSpec)MemberwiseClone();
            c.Endpoints = new List<string>(Endpoints ?? new List<string>());
            return c;
        }
    }

    /// <summary>模型以重疊切片訓練時的切片設定（唯讀）。</summary>
    public sealed class VzTilingSpec
    {
        public int TileWidth { get; set; } = 256;
        public int TileHeight { get; set; } = 256;
        public int TileOverlap { get; set; } = 64;
        public VzTilingSpec Clone() => (VzTilingSpec)MemberwiseClone();
    }

    /// <summary>固定視圖（座標相對於輸入視圖，角度為順時針度數）。</summary>
    public sealed class VzFixedView
    {
        public double CenterX { get; set; }
        public double CenterY { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public double AngleDeg { get; set; }
        public VzFixedView Clone() => (VzFixedView)MemberwiseClone();
    }

    /// <summary>視圖轉換的結構設定（唯讀）。</summary>
    public sealed class VzCropSpec
    {
        public VzCropMode Mode { get; set; } = VzCropMode.PassThrough;
        /// <summary>只裁切這些上游類別；空白代表全部前景類別。</summary>
        public List<int> ClassIds { get; set; } = new List<int>();
        public List<VzFixedView> FixedViews { get; set; } = new List<VzFixedView>();

        public VzCropSpec Clone() => new VzCropSpec
        {
            Mode = Mode,
            ClassIds = new List<int>(ClassIds ?? new List<int>()),
            FixedViews = (FixedViews ?? new List<VzFixedView>()).Select(v => v.Clone()).ToList()
        };
    }

    /// <summary>裝配檢查的一項數量期望。</summary>
    public sealed class VzLayoutExpectation
    {
        public string RegionName { get; set; } = "";
        public int ClassId { get; set; }
        public int ExpectedCount { get; set; }
        public double X0 { get; set; }
        public double Y0 { get; set; }
        public double X1 { get; set; }
        public double Y1 { get; set; }
        public VzLayoutExpectation Clone() => (VzLayoutExpectation)MemberwiseClone();
    }

    /// <summary>流程階段的唯讀結構細節。</summary>
    public sealed class VzFlowStageSpec
    {
        /// <summary>工作站中的模組類型，例如 segment、view-converter、integration。</summary>
        public string TypeId { get; set; } = "";
        /// <summary>提供輸入視圖的階段；空白代表原圖。</summary>
        public string InputStageId { get; set; } = "";
        public VzStageRole Role { get; set; } = VzStageRole.Defect;

        /// <summary>網路架構，例如 SmallDefect。</summary>
        public string Architecture { get; set; } = "";
        public double WidthMultiplier { get; set; } = 1.0;
        /// <summary>網路輸出類別數（分割含背景）。</summary>
        public int ClassCount { get; set; }
        public int TrainInputWidth { get; set; }
        public int TrainInputHeight { get; set; }
        public string InferMode { get; set; } = "FastStart";
        public bool StableTransform { get; set; }
        /// <summary>訓練時使用的色彩前處理。</summary>
        public string ColorPreprocess { get; set; } = "StandardRgb";
        public VzTilingSpec? Tiling { get; set; }
        /// <summary>送給模型的影像通道：1 或 3；0 表示沿用輸入影像的通道數。</summary>
        public int ImageChannels { get; set; }
        /// <summary>原樣傳給原生引擎的 channelMode。</summary>
        public string ChannelMode { get; set; } = "";

        /// <summary>非分割模組送給原生引擎的結構參數。</summary>
        public VzJsonBlock? NativeConfig { get; set; }
        /// <summary>weights/ 內的附屬檔，例如非監督分類的特徵中心。</summary>
        public string AuxiliaryFile { get; set; } = "";
        /// <summary>裝配檢查布局；非 null 但為空代表有模板而無期望項。</summary>
        public List<VzLayoutExpectation>? LayoutExpectations { get; set; }

        public VzCropSpec? Crop { get; set; }

        public VzFlowStageSpec Clone()
        {
            var c = (VzFlowStageSpec)MemberwiseClone();
            c.Tiling = Tiling?.Clone();
            c.LayoutExpectations = LayoutExpectations?.Select(l => l.Clone()).ToList();
            c.Crop = Crop?.Clone();
            return c;
        }
    }

    /// <summary>
    /// 單一流程階段的可調參數。與該階段種類無關的欄位為 null。
    /// </summary>
    public sealed class VzFlowStageConfig
    {
        public string StageId { get; set; } = "";
        public string StageName { get; set; } = "";

        // ── AI 階段 ──
        public int? InputWidth { get; set; }
        public int? InputHeight { get; set; }
        /// <summary>同尺寸裁切圖一次送入模型的張數上限。</summary>
        public int? BatchSize { get; set; }
        /// <summary>分割像素閾值。</summary>
        public double? PixelThreshold { get; set; }
        /// <summary>分割區域平均分數閾值。</summary>
        public double? RegionThreshold { get; set; }
        /// <summary>分割最小區域面積（像素）。</summary>
        public int? MinArea { get; set; }
        /// <summary>
        /// 分割判定方式。null 表示維持版本 2 預設 argmax。
        /// 設成 <see cref="VzLabelDecisionMode.ClassProbabilityThreshold"/> 時，前景類別機率達到像素門檻即可成立。
        /// </summary>
        public VzLabelDecisionMode? LabelDecisionMode { get; set; }
        /// <summary>檢測／定位／OCR 的信心閾值，或非監督分類的 NG 閾值。</summary>
        public double? ConfidenceThreshold { get; set; }
        /// <summary>其餘後處理設定（形態學、各類別特徵閾值等），格式同工作站。</summary>
        public VzJsonBlock? Advanced { get; set; }

        // ── 視圖轉換 ──
        /// <summary>四邊外擴餘量（像素）。</summary>
        public int? CropPadding { get; set; }
        /// <summary>是否把個體旋轉轉正後再裁切，預設 false。</summary>
        public bool? EnableRotationDeskew { get; set; }
        /// <summary>小於此面積的區塊不裁切。</summary>
        public int? MinComponentArea { get; set; }
        public bool? LargestComponentOnly { get; set; }
        /// <summary>最多裁切幾個區塊；0 表示不限。</summary>
        public int? MaxComponents { get; set; }
        /// <summary>固定裁切寬高（以個體中心對齊）；0 表示依外框大小。</summary>
        public int? FixedCropWidth { get; set; }
        public int? FixedCropHeight { get; set; }

        // ── 綜合判定 ──
        /// <summary>綜合判定規則（類別、條件、AND／OR、各項篩選），格式同工作站。</summary>
        public VzJsonBlock? JudgmentRules { get; set; }

        public VzFlowStageConfig Clone() => (VzFlowStageConfig)MemberwiseClone();

        public void Clamp()
        {
            if (InputWidth.HasValue) InputWidth = Math.Max(32, Math.Min(8192, InputWidth.Value));
            if (InputHeight.HasValue) InputHeight = Math.Max(32, Math.Min(8192, InputHeight.Value));
            if (BatchSize.HasValue) BatchSize = Math.Max(1, Math.Min(32, BatchSize.Value));
            if (PixelThreshold.HasValue) PixelThreshold = NonNegative(PixelThreshold.Value);
            if (RegionThreshold.HasValue) RegionThreshold = NonNegative(RegionThreshold.Value);
            if (ConfidenceThreshold.HasValue) ConfidenceThreshold = NonNegative(ConfidenceThreshold.Value);
            if (MinArea.HasValue) MinArea = Math.Max(0, MinArea.Value);
            if (CropPadding.HasValue) CropPadding = Math.Max(0, Math.Min(4096, CropPadding.Value));
            if (MinComponentArea.HasValue) MinComponentArea = Math.Max(1, MinComponentArea.Value);
            if (MaxComponents.HasValue) MaxComponents = Math.Max(0, MaxComponents.Value);
            if (FixedCropWidth.HasValue) FixedCropWidth = Math.Max(0, Math.Min(8192, FixedCropWidth.Value));
            if (FixedCropHeight.HasValue) FixedCropHeight = Math.Max(0, Math.Min(8192, FixedCropHeight.Value));
        }

        private static double NonNegative(double v) => double.IsNaN(v) || v < 0 ? 0 : v;
    }
}
