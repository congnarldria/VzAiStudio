using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Core.Flow;

/// <summary>節點角色的判斷與顯示文字，工作站各畫面、工程 SDK 與 .vzmodel 匯出共用。</summary>
public static class FlowNodeRoles
{
    public static bool Supports(string? typeId) => typeId is "segment" or "unsuper-segment" or "detection";

    public static string DisplayName(FlowNodeRole? role) => role switch
    {
        FlowNodeRole.LocateTarget => "定位目標",
        FlowNodeRole.Defect => "找缺陷",
        _ => "自動"
    };

    /// <summary>此節點實際是否為「定位目標」。自動模式下，下游視圖轉換依它動態裁切時視為定位目標。</summary>
    public static bool IsLocateTarget(OpenProjectState project, string nodeId)
    {
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        return node is not null && IsLocateTarget(project.RootPath, project.Flow, node);
    }

    public static bool IsLocateTarget(string projectRoot, FlowDocument flow, FlowNodeRecord node)
    {
        if (!Supports(node.TypeId)) return false;
        if (node.Role is { } role) return role == FlowNodeRole.LocateTarget;
        try { return FindFeedingCrop(projectRoot, flow, node.Id) is not null; }
        catch (Exceptions.StudioException) { return false; } // 視圖檔損毀時由視圖功能回報，這裡不中斷顯示。
    }

    /// <summary>找出直接接在此節點之後、以它為來源做動態裁切的視圖轉換。</summary>
    public static (string Id, ViewConverterDocument Doc)? FindFeedingCrop(string projectRoot, FlowDocument flow, string nodeId)
    {
        foreach (var e in FlowGraph.Outgoing(flow, nodeId))
        {
            var vc = FlowGraph.FindNode(flow, e.ToNodeId);
            if (vc is null || vc.TypeId != ToolRegistry.ViewConverterTypeId) continue;
            if (!string.Equals(DynamicCropResolver.FindSource(flow, vc.Id)?.Id, nodeId, StringComparison.OrdinalIgnoreCase)) continue;
            var doc = new ViewConverterService().PeekOrDefault(projectRoot, vc.Id);
            if (DynamicCropResolver.IsActive(projectRoot, flow, vc.Id, doc)) return (vc.Id, doc);
        }
        return null;
    }

    /// <summary>計算定位目標的個數；下游有動態裁切時套用相同的類別、面積與數量篩選。</summary>
    public static int CountTargets(OpenProjectState project, string nodeId, IEnumerable<(int ClassId, int Area)> regions)
    {
        var all = regions.ToList();
        var crop = FindFeedingCrop(project.RootPath, project.Flow, nodeId);
        return crop is { } c ? DynamicCropResolver.CountAccepted(c.Doc, all) : all.Count;
    }

    /// <summary>定位目標節點的結果文字。</summary>
    public static string DescribeTargets(int count) => count > 0 ? $"找到 {count} 個個體" : "找不到個體";

    /// <summary>依角色回傳這張影像是否通過。</summary>
    public static bool IsPass(bool locateTarget, int count) => locateTarget ? count > 0 : count == 0;

    public static string DescribeResult(bool locateTarget, int count) =>
        locateTarget ? DescribeTargets(count) : count > 0 ? "NG" : "OK";
}
