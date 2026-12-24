using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Core.Segmentation;

/// <summary>分割節點上游視圖轉換的解析結果。</summary>
public sealed class UpstreamViewResolution
{
    /// <summary>是否有直接相連的上游視圖轉換節點。</summary>
    public bool HasUpstream { get; set; }

    /// <summary>上游視圖轉換是否已按過「應用」。</summary>
    public bool Applied { get; set; }

    /// <summary>此影像在已套用快照中的視圖（只有 Applied 為 true 時才有）。</summary>
    public List<ViewItem> AppliedViews { get; } = new();

    /// <summary>繁體中文狀態說明。</summary>
    public string StatusNote { get; set; } = "";
}

/// <summary>
/// 視圖轉換 → 分割 的資料連動：分割只讀上游「已套用」的快照（LastApplied），
/// 上游存在但尚未套用時安全回退為整張圖，並給出繁體中文提示。
/// </summary>
public static class SegmentationUpstreamViews
{
    public static string? FindPrecedingViewConverter(FlowDocument flow, string segmentNodeId)
    {
        foreach (var edge in FlowGraph.Incoming(flow, segmentNodeId))
        {
            var node = FlowGraph.FindNode(flow, edge.FromNodeId);
            if (node is not null && string.Equals(node.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
                return node.Id;
        }

        return null;
    }

    public static UpstreamViewResolution Resolve(FlowDocument flow, string segmentNodeId, string imageId, Func<string, ViewConverterDocument> loadViewDocument)
    {
        var result = new UpstreamViewResolution();
        var vcId = FindPrecedingViewConverter(flow, segmentNodeId);
        if (vcId is null)
        {
            result.StatusNote = "上游沒有視圖轉換，使用整張圖。";
            return result;
        }

        result.HasUpstream = true;
        var doc = loadViewDocument(vcId);
        if (!doc.Applied)
        {
            result.StatusNote = "上游視圖轉換尚未按「應用」，分割暫時只使用整張圖；請先在視圖轉換按「應用」。";
            return result;
        }

        result.Applied = true;
        var snapshot = doc.LastApplied.FirstOrDefault(s => string.Equals(s.ImageId, imageId, StringComparison.OrdinalIgnoreCase));
        if (snapshot is null || snapshot.Views.Count == 0)
        {
            result.StatusNote = "上游視圖轉換已套用，但此影像不在已套用快照中（可能是套用後才匯入），分割暫時使用整張圖；請重新在視圖轉換按「應用」。";
            return result;
        }

        foreach (var view in snapshot.Views)
            result.AppliedViews.Add(view.Clone());
        result.StatusNote = $"已連動上游視圖轉換的已套用視圖，共 {result.AppliedViews.Count} 個。";
        return result;
    }

    /// <summary>比較遮罩記錄的幾何與目前上游視圖幾何是否不同。</summary>
    public static bool GeometryDiffers(SegmentationViewRecord record, ViewItem view)
    {
        if (!record.HasViewGeometry)
            return false;
        const double eps = 0.01;
        return Math.Abs(record.ViewCx!.Value - view.Cx) > eps
            || Math.Abs(record.ViewCy!.Value - view.Cy) > eps
            || Math.Abs(record.ViewWidth!.Value - view.Width) > eps
            || Math.Abs(record.ViewHeight!.Value - view.Height) > eps
            || Math.Abs((record.ViewAngleDeg ?? 0) - view.AngleDeg) > eps;
    }

    /// <summary>幾何的繁體中文描述。</summary>
    public static string Describe(ViewItem view) =>
        $"中心 ({view.Cx:0.#}, {view.Cy:0.#})、{view.Width:0.#}×{view.Height:0.#}、角度 {view.AngleDeg:0.##}°";

    public static string Describe(SegmentationViewRecord record) =>
        record.HasViewGeometry
            ? $"中心 ({record.ViewCx:0.#}, {record.ViewCy:0.#})、{record.ViewWidth:0.#}×{record.ViewHeight:0.#}、角度 {record.ViewAngleDeg ?? 0:0.##}°"
            : "（未記錄）";
}
