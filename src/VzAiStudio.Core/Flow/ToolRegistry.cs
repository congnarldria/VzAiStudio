namespace VzAiStudio.Core.Flow;

/// <summary>
/// 統一工具／功能註冊表。所有選單、工具目錄與流程節點類型都只從這裡產生。
/// 收錄 3 個結構節點、23 個演算法／工具節點，以及 2 項不可作為獨立節點的附屬能力。
/// </summary>
public static class ToolRegistry
{
    public const string InputTypeId = "input";
    public const string ViewConverterTypeId = "view-converter";
    public const string IntegrationTypeId = "integration";
    public const string RegionCalcTypeId = "region-calc";
    public const string ImagePreprocessTypeId = "image-preprocess";
    public const string BlobAnalysisTypeId = "blob-analysis";
    public const string MeasurementTypeId = "measurement";
    public const string BarcodeTypeId = "barcode";
    public const string CameraCalibrationTypeId = "camera-calibration";
    public const string CustomRegionTypeId = "custom-region";
    public const string SmartLabelTypeId = "smart-label";
    public const string AiAgentTypeId = "ai-agent";

    private static readonly IReadOnlyList<ToolDescriptor> AllItems = Build();
    private static readonly Dictionary<string, ToolDescriptor> ByTypeId =
        AllItems.ToDictionary(i => i.TypeId, StringComparer.OrdinalIgnoreCase);

    /// <summary>全部註冊項目（含附屬能力）。</summary>
    public static IReadOnlyList<ToolDescriptor> All => AllItems;

    /// <summary>可加入流程圖的節點類型。</summary>
    public static IReadOnlyList<ToolDescriptor> FlowNodeTypes =>
        AllItems.Where(i => i.Role == ToolItemRole.FlowNode).ToList();

    /// <summary>附屬能力，只供目錄誠實呈現。</summary>
    public static IReadOnlyList<ToolDescriptor> AttachedCapabilities =>
        AllItems.Where(i => i.Role == ToolItemRole.AttachedCapability).ToList();

    public static bool TryGet(string? typeId, out ToolDescriptor descriptor)
    {
        if (string.IsNullOrWhiteSpace(typeId))
        {
            descriptor = null!;
            return false;
        }

        return ByTypeId.TryGetValue(typeId.Trim(), out descriptor!);
    }

    public static ToolDescriptor GetRequired(string typeId)
    {
        if (!TryGet(typeId, out var descriptor))
            throw new Exceptions.StudioException($"未知的節點類型：{typeId}");
        return descriptor;
    }

    public static bool IsFlowNodeType(string? typeId) =>
        TryGet(typeId, out var d) && d.Role == ToolItemRole.FlowNode;

    public static bool RequiresPrecedingViewConverter(string? typeId) =>
        TryGet(typeId, out var d) && d.RequiresPrecedingViewConverter;

    public static string GetCategoryDisplayName(ToolCategory category) => category switch
    {
        ToolCategory.Structure => "結構節點",
        ToolCategory.Core31 => "3.1 核心模組",
        ToolCategory.ElLightweight => "EL 輕量工具",
        ToolCategory.TraditionalPreprocess => "傳統與前處理",
        ToolCategory.LargeModelCustom => "大模型與自訂",
        ToolCategory.AttachedCapability => "附屬能力",
        _ => "未分類"
    };

    public static string GetVersionSourceDisplayName(ToolVersionSource source) => source switch
    {
        ToolVersionSource.V31 => "3.1",
        ToolVersionSource.V32 => "3.2",
        ToolVersionSource.V33 => "3.3",
        ToolVersionSource.V34 => "3.4",
        ToolVersionSource.Sdk => "SDK",
        _ => "未知"
    };

    public static string GetOutputKindDisplayName(FlowOutputKind kind) => kind switch
    {
        FlowOutputKind.Region => "區域",
        FlowOutputKind.Box => "框",
        FlowOutputKind.Point => "點",
        FlowOutputKind.Character => "字元",
        FlowOutputKind.Classification => "分類",
        FlowOutputKind.Image => "影像",
        FlowOutputKind.Numeric => "數值",
        FlowOutputKind.Judgment => "判定",
        FlowOutputKind.Mixed => "混合",
        _ => "無"
    };

    public static string GetTrainingKindDisplayName(FlowTrainingKind kind) => kind switch
    {
        FlowTrainingKind.DeepLearning => "深度學習",
        FlowTrainingKind.LightweightModeling => "輕量建模",
        FlowTrainingKind.TrainingFree => "免訓練工具",
        _ => "無訓練"
    };

    /// <summary>
    /// 強制前置視圖轉換器的節點類別說明，供文件、測試與節點面板共用。
    /// </summary>
    public static string ViewConverterRuleSummary =>
        "強制前置視圖轉換器：全部 23 個演算法與工具節點（含影像預處理、區域計算／區域建模、斑點、測量、讀碼、相機標定、自訂區域）。" +
        "不強制前置視圖轉換器：輸入、視圖轉換本身、綜合判定。" +
        "綜合判定可匯總多條分支，且輸入節點固定參與。區域計算可在已有前置視圖轉換器後再匯總其他上游。";

    private static IReadOnlyList<ToolDescriptor> Build()
    {
        var items = new List<ToolDescriptor>
        {
            Structure(InputTypeId, "輸入", "流程唯一入口，提供影像與基礎資料。不可刪除、不可停用、不可有入邊，可向外分支連到多個下游。",
                "IconFlowInput", FlowOutputKind.Image, FlowPortArity.None, FlowPortArity.Multiple,
                isSingletonInput: true, canDelete: false, canBypass: false, plannedStage: 4,
                plannedStageText: "第 4 階段（流程節點外殼）"),

            Structure(ViewConverterTypeId, "視圖轉換", "將影像或上一節點結果轉換成下游視圖。每個演算法節點前面都必須有視圖轉換器，不能跳過。第 5 階段已完成畫框、過濾、遮罩、套用與分割自動切分。",
                "IconFlowView", FlowOutputKind.Image, FlowPortArity.Single, FlowPortArity.Multiple,
                isSingletonInput: false, canDelete: true, canBypass: true, plannedStage: 5,
                plannedStageText: "第 5 階段（視圖轉換器畫框、過濾、遮罩、套用）",
                algorithmImplemented: true),

            Structure(IntegrationTypeId, "綜合判定", "可加在流程任意位置匯總多條分支。輸入節點固定參與且不可取消。第 11 階段已完成條件 UI、C# 腳本、判定函數庫、AI Agent 與圖形化編輯。",
                "IconFlowIntegration", FlowOutputKind.Judgment, FlowPortArity.Multiple, FlowPortArity.Multiple,
                isSingletonInput: false, canDelete: true, canBypass: true, plannedStage: 11,
                plannedStageText: "第 11 階段（綜合判定條件 UI、C# 腳本與 AI Agent）",
                version: ToolVersionSource.V31,
                algorithmImplemented: true),

            Algorithm("segment", "分割", ToolCategory.Core31, ToolVersionSource.V31,
                "像素級缺陷分割。第 6 階段已完成標注；第 7 階段已完成訓練、推理、閾值、評估與曲線。",
                "IconFlowSegment", FlowOutputKind.Region, FlowTrainingKind.DeepLearning, true, 7,
                "第 7 階段（分割訓練、推理與評估）",
                algorithmImplemented: true),

            Algorithm("unsuper-segment", "非監督分割", ToolCategory.Core31, ToolVersionSource.V31,
                "只用 OK 圖訓練的非監督分割。測試集才標缺陷以計算檢出。第 10 階段已完成訓練、推理、閾值、得分分布圖與評估。",
                "IconFlowUnsuperSegment", FlowOutputKind.Region, FlowTrainingKind.DeepLearning, true, 10,
                "第 10 階段（非監督與 EL 系列、得分分布圖）",
                algorithmImplemented: true),

            Algorithm("detection", "檢測", ToolCategory.Core31, ToolVersionSource.V31,
                "目標檢測。第 8 階段已完成自由框／標準框、簡單／中等／複雜網路、高精度、資料劃分與中斷續訓。",
                "IconFlowDetection", FlowOutputKind.Box, FlowTrainingKind.DeepLearning, true, 8,
                "第 8 階段（檢測、分類）",
                algorithmImplemented: true),

            Algorithm("location", "定位", ToolCategory.Core31, ToolVersionSource.V31,
                "關鍵點與姿態定位。第 9 階段已完成精確點、快速定位、節點模板 2D 姿態、訓練推理與評估。",
                "IconFlowLocation", FlowOutputKind.Point, FlowTrainingKind.DeepLearning, true, 9,
                "第 9 階段（定位、幾何匹配、裝配、OCR）",
                algorithmImplemented: true),

            Algorithm("ocr", "字元識別", ToolCategory.Core31, ToolVersionSource.V31,
                "字元框、字串、極性與模板。第 9 階段已完成快速標注、字串／節點模板、校正、正則篩選與訓練推理。",
                "IconFlowOcr", FlowOutputKind.Character, FlowTrainingKind.DeepLearning, true, 9,
                "第 9 階段（定位、幾何匹配、裝配、OCR）",
                algorithmImplemented: true),

            Algorithm("classify", "分類", ToolCategory.Core31, ToolVersionSource.V31,
                "整張或整個視圖一個類別。第 8 階段已完成點標籤、樣本分佈、快速／高精度／精細分類、CAM 熱力圖與中斷續訓。",
                "IconFlowClassify", FlowOutputKind.Classification, FlowTrainingKind.DeepLearning, true, 8,
                "第 8 階段（檢測、分類）",
                algorithmImplemented: true),

            Algorithm("unsuper-classify", "非監督分類", ToolCategory.Core31, ToolVersionSource.V31,
                "只學 OK 圖，輸出整張 OK／NG。第 10 階段已完成 NG 閾值、缺陷半徑、得分分布圖與中斷續訓。",
                "IconFlowUnsuperClassify", FlowOutputKind.Classification, FlowTrainingKind.DeepLearning, true, 10,
                "第 10 階段（非監督與 EL 系列、得分分布圖）",
                algorithmImplemented: true),

            Algorithm("assembly-check", "裝配檢查", ToolCategory.Core31, ToolVersionSource.V31,
                "點位與布局數量檢查。第 9 階段已完成布局模板多區多類計數與 True／False 判定。",
                "IconFlowAssembly", FlowOutputKind.Point, FlowTrainingKind.DeepLearning, true, 9,
                "第 9 階段（定位、幾何匹配、裝配、OCR）",
                algorithmImplemented: true),

            Algorithm("el-unsuper-segment", "EL 非監督分割", ToolCategory.ElLightweight, ToolVersionSource.V33,
                "5～10 張 OK 圖、數分鐘建模的輕量非監督分割。第 10 階段已完成代表樣本、精細度、配準誤差與得分分布圖。無顯卡、無 LibTorch 可秒跑。",
                "IconFlowElUnsuperSegment", FlowOutputKind.Region, FlowTrainingKind.LightweightModeling, true, 10,
                "第 10 階段（非監督與 EL 系列、得分分布圖）",
                algorithmImplemented: true),

            Algorithm("geometry-match", "幾何匹配", ToolCategory.TraditionalPreprocess, ToolVersionSource.V33,
                "傳統邊緣匹配。輸出位置、角度、縮放與分數。不使用深度學習訓練曲線。無 LibTorch、無顯卡也可執行。",
                "IconFlowGeometry", FlowOutputKind.Mixed, FlowTrainingKind.TrainingFree, false, 9,
                "第 9 階段（定位、幾何匹配、裝配、OCR）",
                algorithmImplemented: true),

            Algorithm("el-classify", "EL 分類", ToolCategory.ElLightweight, ToolVersionSource.Sdk,
                "少量樣本的輕量分類。第 10 階段已完成旋轉增廣、閾值 0 自動推薦與每類統計。無顯卡、無 LibTorch 可秒跑。",
                "IconFlowElClassify", FlowOutputKind.Classification, FlowTrainingKind.LightweightModeling, true, 10,
                "第 10 階段（非監督與 EL 系列、得分分布圖）",
                algorithmImplemented: true),

            Algorithm("el-unsuper-classify", "EL 非監督分類", ToolCategory.ElLightweight, ToolVersionSource.Sdk,
                "少量 OK 圖的輕量整圖判定。第 10 階段已完成全域＋局部原型距離、得分分布圖與自動建議 NG 閾值。無顯卡、無 LibTorch 可秒跑。",
                "IconFlowElUnsuperClassify", FlowOutputKind.Classification, FlowTrainingKind.LightweightModeling, true, 10,
                "第 10 階段（非監督與 EL 系列、得分分布圖）",
                algorithmImplemented: true),

            Algorithm("el-anomaly-classify", "EL 異常分類", ToolCategory.ElLightweight, ToolVersionSource.V34,
                "少量 OK 圖訓練，輸出 OK／NG 與正常結果得分。第 10 階段已完成分塊空間網格結構特徵，可抓局部錯料。無顯卡、無 LibTorch 可秒跑。",
                "IconFlowElAnomaly", FlowOutputKind.Classification, FlowTrainingKind.LightweightModeling, true, 10,
                "第 10 階段（非監督與 EL 系列、得分分布圖）",
                algorithmImplemented: true),

            Algorithm("el-ocr", "EL 字元識別", ToolCategory.ElLightweight, ToolVersionSource.Sdk,
                "少量樣本的輕量字元識別。第 9 階段已完成方向梯度原型、極性、旋轉增廣與閾值 0 自動推薦。",
                "IconFlowElOcr", FlowOutputKind.Character, FlowTrainingKind.LightweightModeling, true, 9,
                "第 9 階段（定位、幾何匹配、裝配、OCR）",
                algorithmImplemented: true),

            Algorithm("el-assembly-check", "EL 裝配檢查", ToolCategory.ElLightweight, ToolVersionSource.Sdk,
                "約 5 張代表標注、約 10 秒建模的輕量裝配檢查。第 9 階段已完成同類同大、視圖數量規則與閾值 0 自動推薦。",
                "IconFlowElAssembly", FlowOutputKind.Point, FlowTrainingKind.LightweightModeling, true, 9,
                "第 9 階段（定位、幾何匹配、裝配、OCR）",
                algorithmImplemented: true),

            Algorithm("vlm-detection", "VLM 檢測", ToolCategory.LargeModelCustom, ToolVersionSource.V34,
                "面向複雜、長尾、換型的檢測。可接本機 OpenAI-compatible VLM 端點，或訓練本機輕量視覺提示微調模型（LibTorch，非大型 Qwen/VLM 權重）。第 13 階段已完成標注、推理、過濾、評估、中斷續訓與繼承上次模型。不接外部廠商雲端。",
                "IconFlowVlm", FlowOutputKind.Box, FlowTrainingKind.DeepLearning, true, 13,
                "第 13 階段（VLM 檢測）",
                algorithmImplemented: true),

            Algorithm(RegionCalcTypeId, "區域計算／區域建模", ToolCategory.TraditionalPreprocess, ToolVersionSource.V33,
                "把上游多個工具的區域做交集、聯集、差集、對稱差集與特徵篩選。可匯總多條分支，但仍須先有前置視圖轉換器。第 12 階段已完成。",
                "IconFlowRegion", FlowOutputKind.Region, FlowTrainingKind.TrainingFree, false, 12,
                "第 12 階段（區域計算、預處理、斑點、測量、讀碼、標定、自訂區域）",
                inputArity: FlowPortArity.Multiple,
                algorithmImplemented: true),

            Algorithm(ImagePreprocessTypeId, "影像預處理", ToolCategory.TraditionalPreprocess, ToolVersionSource.Sdk,
                "可排序、可開關的亮度、對比、濾波、二值化步驟鏈，輸出仍是影像。第 12 階段已完成。",
                "IconFlowPreprocess", FlowOutputKind.Image, FlowTrainingKind.TrainingFree, false, 12,
                "第 12 階段（區域計算、預處理、斑點、測量、讀碼、標定、自訂區域）",
                algorithmImplemented: true),

            Algorithm(BlobAnalysisTypeId, "斑點分析", ToolCategory.TraditionalPreprocess, ToolVersionSource.Sdk,
                "二值化、形態學、連通與特徵篩選，輸出區域。可改寫 C# 腳本。第 12 階段已完成。不使用深度學習訓練曲線。",
                "IconFlowBlob", FlowOutputKind.Region, FlowTrainingKind.TrainingFree, false, 12,
                "第 12 階段（區域計算、預處理、斑點、測量、讀碼、標定、自訂區域）",
                algorithmImplemented: true),

            Algorithm(MeasurementTypeId, "測量", ToolCategory.TraditionalPreprocess, ToolVersionSource.Sdk,
                "找線、找圓、卡尺、凹凸點。可寫條件腳本，可開異常抑制。第 12 階段已完成。",
                "IconFlowMeasure", FlowOutputKind.Numeric, FlowTrainingKind.TrainingFree, false, 12,
                "第 12 階段（區域計算、預處理、斑點、測量、讀碼、標定、自訂區域）",
                algorithmImplemented: true),

            Algorithm(BarcodeTypeId, "讀碼", ToolCategory.TraditionalPreprocess, ToolVersionSource.Sdk,
                "一維碼、二維碼，含 DataMatrix。第 12 階段已完成，使用純 .NET 的 ZXing.Net。",
                "IconFlowBarcode", FlowOutputKind.Character, FlowTrainingKind.TrainingFree, false, 12,
                "第 12 階段（區域計算、預處理、斑點、測量、讀碼、標定、自訂區域）",
                algorithmImplemented: true),

            Algorithm(CameraCalibrationTypeId, "相機標定", ToolCategory.TraditionalPreprocess, ToolVersionSource.Sdk,
                "像素座標轉物理座標，並做畸變與姿態校正，輸出校正後的圖。第 12 階段已完成。",
                "IconFlowCalib", FlowOutputKind.Image, FlowTrainingKind.TrainingFree, false, 12,
                "第 12 階段（區域計算、預處理、斑點、測量、讀碼、標定、自訂區域）",
                algorithmImplemented: true),

            Algorithm(CustomRegionTypeId, "自訂區域", ToolCategory.LargeModelCustom, ToolVersionSource.Sdk,
                "使用者以 C# 腳本撰寫 Train／Infer 區域檢測。C/C++ 插件只記錄 ABI 規格與路徑，不自動載入未驗證 DLL。第 12 階段已完成。不套用深度學習訓練曲線。",
                "IconFlowCustom", FlowOutputKind.Region, FlowTrainingKind.TrainingFree, false, 12,
                "第 12 階段（區域計算、預處理、斑點、測量、讀碼、標定、自訂區域）",
                algorithmImplemented: true),

            Attached(SmartLabelTypeId, "智能標注", ToolVersionSource.V33,
                "標注輔助：分割與檢測模組已提供純影像演算法智能標注。目前不依賴訓練模型。不可作為獨立流程節點。",
                "IconFlowSmartLabel", 6, "第 6 階段（分割標注工具，含智能標注）",
                algorithmImplemented: true),

            Attached(AiAgentTypeId, "AI Agent", ToolVersionSource.V34,
                "綜合判定輔助：用中文描述判定或計算需求，產生條件或腳本。沒有可用模型時，圖形化編輯仍要能單獨使用。第 11 階段已完成離線中文規則產生器與可選本機端點。不可作為獨立流程節點。",
                "IconFlowAgent", 11, "第 11 階段（綜合判定條件 UI、C# 腳本與 AI Agent）",
                algorithmImplemented: true)
        };

        return items;
    }

    private static ToolDescriptor Structure(
        string typeId,
        string displayName,
        string description,
        string iconKey,
        FlowOutputKind outputKind,
        FlowPortArity inputArity,
        FlowPortArity outputArity,
        bool isSingletonInput,
        bool canDelete,
        bool canBypass,
        int plannedStage,
        string plannedStageText,
        ToolVersionSource version = ToolVersionSource.V31,
        bool algorithmImplemented = false) => new()
    {
        TypeId = typeId,
        DisplayName = displayName,
        Category = ToolCategory.Structure,
        Role = ToolItemRole.FlowNode,
        VersionSource = version,
        Description = description,
        IconKey = iconKey,
        OutputKind = outputKind,
        TrainingKind = FlowTrainingKind.None,
        SupportsTrainingCurve = false,
        RequiresPrecedingViewConverter = false,
        InputArity = inputArity,
        OutputArity = outputArity,
        IsSingletonInput = isSingletonInput,
        CanDelete = canDelete,
        CanBypass = canBypass,
        PlannedStage = plannedStage,
        PlannedStageText = plannedStageText,
        AlgorithmImplemented = algorithmImplemented,
        ShellReady = true
    };

    private static ToolDescriptor Algorithm(
        string typeId,
        string displayName,
        ToolCategory category,
        ToolVersionSource version,
        string description,
        string iconKey,
        FlowOutputKind outputKind,
        FlowTrainingKind trainingKind,
        bool supportsTrainingCurve,
        int plannedStage,
        string plannedStageText,
        FlowPortArity inputArity = FlowPortArity.Single,
        bool algorithmImplemented = false) => new()
    {
        TypeId = typeId,
        DisplayName = displayName,
        Category = category,
        Role = ToolItemRole.FlowNode,
        VersionSource = version,
        Description = description,
        IconKey = iconKey,
        OutputKind = outputKind,
        TrainingKind = trainingKind,
        SupportsTrainingCurve = supportsTrainingCurve,
        RequiresPrecedingViewConverter = true,
        InputArity = inputArity,
        OutputArity = FlowPortArity.Multiple,
        IsSingletonInput = false,
        CanDelete = true,
        CanBypass = true,
        PlannedStage = plannedStage,
        PlannedStageText = plannedStageText,
        AlgorithmImplemented = algorithmImplemented,
        ShellReady = true
    };

    private static ToolDescriptor Attached(
        string typeId,
        string displayName,
        ToolVersionSource version,
        string description,
        string iconKey,
        int plannedStage,
        string plannedStageText,
        bool algorithmImplemented = false) => new()
    {
        TypeId = typeId,
        DisplayName = displayName,
        Category = ToolCategory.AttachedCapability,
        Role = ToolItemRole.AttachedCapability,
        VersionSource = version,
        Description = description,
        IconKey = iconKey,
        OutputKind = FlowOutputKind.None,
        TrainingKind = FlowTrainingKind.None,
        SupportsTrainingCurve = false,
        RequiresPrecedingViewConverter = false,
        InputArity = FlowPortArity.None,
        OutputArity = FlowPortArity.None,
        IsSingletonInput = false,
        CanDelete = false,
        CanBypass = false,
        PlannedStage = plannedStage,
        PlannedStageText = plannedStageText,
        AlgorithmImplemented = algorithmImplemented,
        ShellReady = algorithmImplemented
    };
}
