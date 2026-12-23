using VzAiStudio.Core.Flow;

namespace VzAiStudio.Tests;

public sealed class ToolRegistryTests
{
    [Fact]
    public void Registry_ContainsThreeStructureNodesTwentyThreeToolsAndTwoAttachedCapabilities()
    {
        Assert.Equal(28, ToolRegistry.All.Count);
        Assert.Equal(26, ToolRegistry.FlowNodeTypes.Count);
        Assert.Equal(2, ToolRegistry.AttachedCapabilities.Count);

        Assert.Equal(3, ToolRegistry.FlowNodeTypes.Count(t => t.Category == ToolCategory.Structure));
        Assert.Equal(23, ToolRegistry.FlowNodeTypes.Count(t => t.Category != ToolCategory.Structure));
        Assert.Contains(ToolRegistry.All, t => t.TypeId == ToolRegistry.SmartLabelTypeId);
        Assert.Contains(ToolRegistry.All, t => t.TypeId == ToolRegistry.AiAgentTypeId);
    }

    [Fact]
    public void Registry_HasUniqueTypeIdsAndNonEmptyChineseNames()
    {
        var ids = ToolRegistry.All.Select(t => t.TypeId).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (var item in ToolRegistry.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(item.TypeId));
            Assert.False(string.IsNullOrWhiteSpace(item.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(item.Description));
            Assert.False(string.IsNullOrWhiteSpace(item.IconKey));
            Assert.False(string.IsNullOrWhiteSpace(item.PlannedStageText));
            Assert.InRange(item.PlannedStage, 4, 15);
            if (item.TypeId == ToolRegistry.ViewConverterTypeId ||
                item.TypeId == "segment" ||
                item.TypeId == "detection" ||
                item.TypeId == "classify" ||
                item.TypeId == "location" ||
                item.TypeId == "ocr" ||
                item.TypeId == "assembly-check" ||
                item.TypeId == "geometry-match" ||
                item.TypeId == "el-ocr" ||
                item.TypeId == "el-assembly-check" ||
                item.TypeId == "unsuper-segment" ||
                item.TypeId == "unsuper-classify" ||
                item.TypeId == "el-unsuper-segment" ||
                item.TypeId == "el-classify" ||
                item.TypeId == "el-unsuper-classify" ||
                item.TypeId == "el-anomaly-classify" ||
                item.TypeId == ToolRegistry.IntegrationTypeId ||
                item.TypeId == ToolRegistry.AiAgentTypeId ||
                item.TypeId == ToolRegistry.SmartLabelTypeId ||
                item.TypeId == ToolRegistry.RegionCalcTypeId ||
                item.TypeId == ToolRegistry.ImagePreprocessTypeId ||
                item.TypeId == ToolRegistry.BlobAnalysisTypeId ||
                item.TypeId == ToolRegistry.MeasurementTypeId ||
                item.TypeId == ToolRegistry.BarcodeTypeId ||
                item.TypeId == ToolRegistry.CameraCalibrationTypeId ||
                item.TypeId == ToolRegistry.CustomRegionTypeId ||
                item.TypeId == "vlm-detection")
                Assert.True(item.AlgorithmImplemented);
            else
                Assert.False(item.AlgorithmImplemented);
        }
    }

    [Fact]
    public void Registry_MarksViewConverterRulesAndTrainingKinds()
    {
        Assert.False(ToolRegistry.GetRequired(ToolRegistry.InputTypeId).RequiresPrecedingViewConverter);
        Assert.False(ToolRegistry.GetRequired(ToolRegistry.ViewConverterTypeId).RequiresPrecedingViewConverter);
        Assert.False(ToolRegistry.GetRequired(ToolRegistry.IntegrationTypeId).RequiresPrecedingViewConverter);

        foreach (var tool in ToolRegistry.FlowNodeTypes.Where(t => t.Category != ToolCategory.Structure))
            Assert.True(tool.RequiresPrecedingViewConverter, tool.DisplayName);

        Assert.True(ToolRegistry.GetRequired("segment").SupportsTrainingCurve);
        Assert.Equal(FlowTrainingKind.DeepLearning, ToolRegistry.GetRequired("segment").TrainingKind);
        Assert.False(ToolRegistry.GetRequired("geometry-match").SupportsTrainingCurve);
        Assert.Equal(FlowTrainingKind.TrainingFree, ToolRegistry.GetRequired("geometry-match").TrainingKind);
        Assert.Equal(FlowTrainingKind.LightweightModeling, ToolRegistry.GetRequired("el-classify").TrainingKind);
        Assert.Equal(FlowPortArity.Multiple, ToolRegistry.GetRequired(ToolRegistry.RegionCalcTypeId).InputArity);
        Assert.Equal(ToolItemRole.AttachedCapability, ToolRegistry.GetRequired(ToolRegistry.SmartLabelTypeId).Role);
        Assert.True(ToolRegistry.GetRequired(ToolRegistry.SmartLabelTypeId).ShellReady);
        Assert.True(ToolRegistry.GetRequired("segment").AlgorithmImplemented);
        Assert.Contains("綜合判定", ToolRegistry.ViewConverterRuleSummary);
    }

    [Fact]
    public void Registry_Core31AndLatestToolsAreAllPresent()
    {
        string[] required =
        [
            "輸入", "視圖轉換", "綜合判定",
            "分割", "非監督分割", "檢測", "定位", "字元識別", "分類", "非監督分類", "裝配檢查",
            "EL 非監督分割", "幾何匹配", "EL 分類", "EL 非監督分類", "EL 異常分類", "EL 字元識別", "EL 裝配檢查",
            "VLM 檢測", "區域計算／區域建模", "影像預處理", "斑點分析", "測量", "讀碼", "相機標定", "自訂區域",
            "智能標注", "AI Agent"
        ];

        var names = ToolRegistry.All.Select(t => t.DisplayName).ToHashSet(StringComparer.Ordinal);
        foreach (var name in required)
            Assert.Contains(name, names);
    }
}
