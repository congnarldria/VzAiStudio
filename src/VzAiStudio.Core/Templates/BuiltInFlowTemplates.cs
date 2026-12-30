using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Core.Templates;

/// <summary>
/// 內建流程模板。參數沿用程式現有預設值。
/// 產品規則要求每個演算法節點前面都要有視圖轉換器，因此內建模板會自動補上這一段。
/// </summary>
public static class BuiltInFlowTemplates
{
    public const string SingleSegmentId = "builtin-single-segment";
    public const string TwoStageGrayScrewId = "builtin-two-stage-gray-screw";
    public const string TwoStageColorRustId = "builtin-two-stage-color-rust";
    public const string ClassifyId = "builtin-classify";
    public const string EfficientAdId = "builtin-efficientad";
    public const string Yolo11Id = "builtin-yolo11";

    public static IReadOnlyList<FlowTemplateDocument> All() =>
    [
        SingleSegment(),
        TwoStageGrayScrew(),
        TwoStageColorRust(),
        Classify(),
        EfficientAd(),
        Yolo11Detect()
    ];

    public static bool IsBuiltInId(string? id) =>
        All().Any(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

    public static FlowTemplateDocument? Find(string? id) =>
        All().FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

    public static FlowTemplateDocument SingleSegment()
    {
        var b = new Builder(SingleSegmentId, "單段分割",
            "適用於整圖就能看到缺陷、不需先定位工件的場合。流程：輸入 → 視圖轉換 → 分割（缺陷）→ 綜合判定。灰階或彩色皆可，預設彩色、SmallDefect、20 epoch。");
        var input = b.AddInput();
        var vc = b.AddView(input, "視圖轉換", dynamicCrop: false);
        var seg = b.AddSegment(vc, "缺陷分割", FlowNodeRole.Defect, ChannelMode.Color, "缺陷", SegmentationClassWeightMode.Legacy);
        b.AddJudgment(seg, "綜合判定", "缺陷分割");
        return b.Build();
    }

    public static FlowTemplateDocument TwoStageGrayScrew()
    {
        var b = new Builder(TwoStageGrayScrewId, "兩段式灰階螺絲牙傷",
            "適用於灰階工業相機拍攝的螺絲端面。先分割螺絲／端面做定位，再依上游動態裁切（不旋轉）後分割牙傷。輸入與兩段分割皆為灰階 1 通道。");
        var input = b.AddInput();
        var vc1 = b.AddView(input, "視圖轉換", dynamicCrop: false);
        var locate = b.AddSegment(vc1, "螺絲／端面定位", FlowNodeRole.LocateTarget, ChannelMode.Grayscale, "螺絲", SegmentationClassWeightMode.Legacy);
        var vc2 = b.AddView(locate, "動態裁切", dynamicCrop: true, padding: 8, enableRotation: false);
        var defect = b.AddSegment(vc2, "牙傷分割", FlowNodeRole.Defect, ChannelMode.Grayscale, "牙傷", SegmentationClassWeightMode.Legacy);
        b.AddJudgment(defect, "綜合判定", "牙傷分割");
        return b.Build();
    }

    public static FlowTemplateDocument TwoStageColorRust()
    {
        var b = new Builder(TwoStageColorRustId, "兩段式彩色紅鏽／鏽水",
            "適用於彩色影像上的紅鏽或鏽水。結構與兩段式螺絲相同，但輸入與分割使用 RGB；第二段類別為紅鏽，類別權重使用 median_frequency，避免大面積背景壓過小缺陷。");
        var input = b.AddInput();
        var vc1 = b.AddView(input, "視圖轉換", dynamicCrop: false);
        var locate = b.AddSegment(vc1, "工件定位", FlowNodeRole.LocateTarget, ChannelMode.Color, "工件", SegmentationClassWeightMode.Legacy);
        var vc2 = b.AddView(locate, "動態裁切", dynamicCrop: true, padding: 8, enableRotation: false);
        var defect = b.AddSegment(vc2, "紅鏽分割", FlowNodeRole.Defect, ChannelMode.Color, "紅鏽", SegmentationClassWeightMode.MedianFrequency);
        b.AddJudgment(defect, "綜合判定", "紅鏽分割");
        return b.Build();
    }

    public static FlowTemplateDocument Classify()
    {
        var b = new Builder(ClassifyId, "分類",
            "適用於整圖 OK／NG 或少數類別的影像分類。流程：輸入 → 視圖轉換 → 分類 → 綜合判定。預設 Fast 架構、128×128、20 epoch、batch 32。");
        var input = b.AddInput();
        var vc = b.AddView(input, "視圖轉換", dynamicCrop: false);
        var cls = b.AddClassify(vc, "分類");
        b.AddJudgment(cls, "綜合判定", "分類");
        return b.Build();
    }

    public static FlowTemplateDocument EfficientAd()
    {
        var b = new Builder(EfficientAdId, "非監督異常偵測（EfficientAD）",
            "只用 OK 圖訓練。流程：輸入 → 視圖轉換 → EfficientAD → 綜合判定。預設 EfficientAD-S、輸入 256×256。訓練前需要外部 teacher 權重 teacher_small.vzead，套用時若找不到會提示放置路徑。");
        var input = b.AddInput();
        var vc = b.AddView(input, "視圖轉換", dynamicCrop: false);
        var node = b.AddEfficientAd(vc, "EfficientAD");
        b.AddJudgment(node, "綜合判定", "EfficientAD");
        b.Hint("efficientad", "EfficientAD",
            "此模板使用 EfficientAD，訓練需要外部 teacher 權重 teacher_small.vzead。請放到 %LOCALAPPDATA%\\VzAiStudio\\models\\efficientad\\，或在工作台指定權重。找不到時仍可套用流程與參數，但無法開始訓練。");
        return b.Build();
    }

    public static FlowTemplateDocument Yolo11Detect()
    {
        var b = new Builder(Yolo11Id, "物件偵測（YOLO11）",
            "適用於以框標出物件的檢測。流程：輸入 → 視圖轉換 → YOLO11n 偵測 → 綜合判定。訓練需要外部 YOLO11n 官方權重與轉出的 TorchScript，套用時若找不到會提示放置路徑。");
        var input = b.AddInput();
        var vc = b.AddView(input, "視圖轉換", dynamicCrop: false);
        var det = b.AddYolo(vc, "YOLO11 偵測");
        b.AddJudgment(det, "綜合判定", "YOLO11 偵測");
        b.Hint("yolo11", "YOLO11 偵測",
            "此模板使用 YOLO11n，訓練需要外部權重 yolo11n.pt 以及轉換後的 TorchScript。請放到 %LOCALAPPDATA%\\VzAiStudio\\models\\yolo\\。找不到時仍可套用流程與參數，但無法開始訓練。");
        return b.Build();
    }

    private sealed class Builder
    {
        private readonly FlowTemplateDocument _doc;
        private readonly string _prefix;
        private int _seq;
        private int _x = (int)FlowLayoutMetrics.OriginX;
        private readonly int _y = (int)FlowLayoutMetrics.OriginY;

        public Builder(string id, string name, string description)
        {
            var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            _prefix = id;
            _doc = new FlowTemplateDocument
            {
                Id = id,
                Name = name,
                Description = description,
                BuiltIn = true,
                CreatedUtc = now,
                ModifiedUtc = now,
                Flow = new FlowDocument { Format = "vzflow", FormatVersion = 1 },
                Warmup = new FlowTemplateWarmupSettings()
            };
        }

        public string AddInput()
        {
            var id = NextId("input");
            _doc.Flow.Nodes.Add(Node(id, ToolRegistry.InputTypeId, "輸入"));
            _doc.Nodes[id] = new FlowTemplateNodeSettings { TypeId = ToolRegistry.InputTypeId };
            return id;
        }

        public string AddView(string from, string name, bool dynamicCrop, int padding = 0, bool enableRotation = false)
        {
            var id = NextId("view");
            _doc.Flow.Nodes.Add(Node(id, ToolRegistry.ViewConverterTypeId, name));
            Connect(from, id);
            var view = new FlowTemplateViewSettings
            {
                DynamicCrop = new ViewDynamicCropSettings
                {
                    Enabled = dynamicCrop,
                    Padding = padding,
                    EnableRotation = enableRotation,
                    MinComponentArea = 1
                },
                LocationAlign = new ViewLocationAlignSettings { Enabled = false, CompensateRotation = enableRotation }
            };
            _doc.Nodes[id] = new FlowTemplateNodeSettings { TypeId = ToolRegistry.ViewConverterTypeId, View = view };
            return id;
        }

        public string AddSegment(string from, string name, FlowNodeRole role, ChannelMode channel, string className, SegmentationClassWeightMode weightMode)
        {
            var id = NextId("seg");
            var node = Node(id, "segment", name);
            node.Role = role;
            node.LabelDecisionMode = SegmentationLabelDecisionMode.ArgMax;
            _doc.Flow.Nodes.Add(node);
            Connect(from, id);
            var train = new SegmentationTrainConfig
            {
                ChannelMode = channel,
                ClassWeightMode = weightMode,
                ClassNames = ["背景", className],
                DeviceMode = ComputeDeviceMode.Auto,
                CpuThreads = 0
            };
            train.Clamp();
            var infer = new SegmentationInferConfig
            {
                DeviceMode = ComputeDeviceMode.Auto,
                CpuThreads = 0,
                PixelThreshold = 0.5,
                LabelDecisionMode = SegmentationLabelDecisionMode.ArgMax
            };
            infer.Clamp();
            _doc.Nodes[id] = new FlowTemplateNodeSettings
            {
                TypeId = "segment",
                SegmentTrain = train,
                SegmentInfer = infer,
                SegmentLabels =
                [
                    new LabelClass { Id = 1, Name = className, Color = LabelPaletteService.DefaultDefectColor, Visible = true }
                ]
            };
            return id;
        }

        public string AddClassify(string from, string name)
        {
            var id = NextId("cls");
            _doc.Flow.Nodes.Add(Node(id, "classify", name));
            Connect(from, id);
            var train = new ClassificationTrainConfig { ChannelMode = ChannelMode.Color, DeviceMode = ComputeDeviceMode.Auto };
            train.Clamp();
            var infer = new ClassificationInferConfig { DeviceMode = ComputeDeviceMode.Auto };
            infer.Clamp();
            var palette = ClassificationPaletteService.CreateDefault();
            _doc.Nodes[id] = new FlowTemplateNodeSettings
            {
                TypeId = "classify",
                ClassifyTrain = train,
                ClassifyInfer = infer,
                ClassifyLabels = palette.Classes.Select(c => new ClassificationLabelClass { Id = c.Id, Name = c.Name, Color = c.Color, Visible = c.Visible }).ToList()
            };
            return id;
        }

        public string AddEfficientAd(string from, string name)
        {
            var id = NextId("ead");
            _doc.Flow.Nodes.Add(Node(id, "unsuper-segment", name));
            Connect(from, id);
            var train = new UnsupervisedSegTrainConfig
            {
                ModelMode = UnsupervisedSegModelMode.EfficientAd,
                ChannelMode = ChannelMode.Color,
                DeviceMode = ComputeDeviceMode.Auto,
                EfficientAd = new EfficientAdConfig { ModelSize = EfficientAdConfig.Small, InputWidth = 256, InputHeight = 256 }
            };
            train.Clamp();
            var infer = new UnsupervisedSegInferConfig { DeviceMode = ComputeDeviceMode.Auto, PixelThreshold = 0.5 };
            infer.Clamp();
            _doc.Nodes[id] = new FlowTemplateNodeSettings
            {
                TypeId = "unsuper-segment",
                UnsuperSegTrain = train,
                UnsuperSegInfer = infer
            };
            return id;
        }

        public string AddYolo(string from, string name)
        {
            var id = NextId("det");
            _doc.Flow.Nodes.Add(Node(id, "detection", name));
            Connect(from, id);
            var train = new DetectionTrainConfig
            {
                Architecture = DetectionArchitecture.Yolo11n,
                ChannelMode = ChannelMode.Color,
                DeviceMode = ComputeDeviceMode.Auto
            };
            train.Clamp();
            var infer = new DetectionInferConfig { DeviceMode = ComputeDeviceMode.Auto };
            infer.Clamp();
            var palette = DetectionPaletteService.CreateDefault();
            palette.Classes[0].Name = "物件";
            palette.Classes[0].Color = LabelPaletteService.DefaultDefectColor;
            _doc.Nodes[id] = new FlowTemplateNodeSettings
            {
                TypeId = "detection",
                DetectTrain = train,
                DetectInfer = infer,
                DetectLabels = palette.Classes.Select(c => new DetectionLabelClass { Id = c.Id, Name = c.Name, Color = c.Color, Visible = c.Visible }).ToList()
            };
            return id;
        }

        public string AddJudgment(string from, string name, string moduleDisplayName)
        {
            var id = NextId("judge");
            _doc.Flow.Nodes.Add(Node(id, ToolRegistry.IntegrationTypeId, name));
            Connect(from, id);
            var input = FlowGraph.FindInputNode(_doc.Flow)!;
            Connect(input.Id, id);
            var judge = JudgmentDocument.CreateDefault(id);
            judge.Classes[0].Conditions =
            [
                new JudgmentCondition
                {
                    ModuleNodeId = from,
                    ModuleDisplayName = moduleDisplayName,
                    Count = new JudgmentNumericRange { Enabled = true, Op = JudgmentCompareOp.GreaterOrEqual, Min = 1 }
                }
            ];
            _doc.Nodes[id] = new FlowTemplateNodeSettings { TypeId = ToolRegistry.IntegrationTypeId, Judgment = judge };
            return id;
        }

        public void Hint(string kind, string nodeName, string message) =>
            _doc.ExternalWeights.Add(new FlowTemplateExternalWeightHint { Kind = kind, NodeDisplayName = nodeName, Message = message });

        public FlowTemplateDocument Build()
        {
            FlowLayoutEngine.ApplyLeftToRight(_doc.Flow);
            FlowTemplateSerializer.Normalize(_doc);
            return _doc;
        }

        private FlowNodeRecord Node(string id, string typeId, string name) => new()
        {
            Id = id,
            TypeId = typeId,
            DisplayName = name,
            Enabled = true,
            X = _x,
            Y = _y
        };

        private void Connect(string from, string to)
        {
            _doc.Flow.Edges.Add(new FlowEdgeRecord
            {
                Id = _prefix + "-e" + (++_seq).ToString("00"),
                FromNodeId = from,
                ToNodeId = to
            });
            _x += (int)(FlowLayoutMetrics.NodeWidth + FlowLayoutMetrics.LayerGapX);
        }

        private string NextId(string prefix) => _prefix + "-" + prefix + "-" + (++_seq).ToString("00");
    }
}
