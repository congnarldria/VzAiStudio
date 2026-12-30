using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Flow;

/// <summary>限定節點可使用哪些圖庫影像。有填的條件必須同時符合；全部留空表示明確使用整個圖庫。</summary>
public sealed class FlowNodeImageScope
{
    /// <summary>只使用帶有這個圖像標籤的影像。</summary>
    public string? TagId { get; set; }
    public string? TagName { get; set; }
    /// <summary>只使用檔名以此開頭的影像；<see cref="ExcludePrefix"/> 為 true 時改為排除。</summary>
    public string? FileNamePrefix { get; set; }
    public bool ExcludePrefix { get; set; }
    /// <summary>只使用清單內的影像。</summary>
    public List<string>? ImageIds { get; set; }

    public FlowNodeImageScope Clone()
    {
        var c = (FlowNodeImageScope)MemberwiseClone();
        c.ImageIds = ImageIds?.ToList();
        return c;
    }
}

/// <summary>解析每個節點實際使用的影像。</summary>
public static class FlowNodeImageScopes
{
    public static bool Supports(string? typeId) =>
        typeId is "segment" or "detection" or "classify" or "location" or "ocr" or "vlm-detection" or "view-converter";

    public static string Describe(FlowNodeImageScope? s)
    {
        if (s is null) return "跟隨上游";
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(s.TagId)) parts.Add($"標籤「{s.TagName ?? s.TagId}」");
        if (!string.IsNullOrEmpty(s.FileNamePrefix)) parts.Add($"{(s.ExcludePrefix ? "排除" : "只用")}檔名開頭為「{s.FileNamePrefix}」");
        if (s.ImageIds is not null) parts.Add($"指定的 {s.ImageIds.Count} 張");
        return parts.Count == 0 ? "整個圖庫" : string.Join("、", parts);
    }

    /// <summary>節點自己或最近的上游所設定的範圍；都沒設定時回傳 null。</summary>
    public static FlowNodeImageScope? Effective(FlowDocument flow, string nodeId)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        queue.Enqueue(nodeId);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!seen.Add(id)) continue;
            if (FlowGraph.FindNode(flow, id)?.ImageScope is { } scope) return scope;
            foreach (var e in FlowGraph.Incoming(flow, id)) queue.Enqueue(e.FromNodeId);
        }
        return null;
    }

    public static bool AnyDefined(FlowDocument? flow) => flow?.Nodes?.Any(n => n.ImageScope is not null) == true;

    private static Func<ProjectImageRecord, bool> Matcher(FlowNodeImageScope s)
    {
        var ids = s.ImageIds?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return img =>
            (ids is null || ids.Contains(img.Id))
            && (string.IsNullOrEmpty(s.TagId) || (img.TagIds?.Contains(s.TagId, StringComparer.OrdinalIgnoreCase) ?? false))
            && (string.IsNullOrEmpty(s.FileNamePrefix) || (img.FileName ?? "").StartsWith(s.FileNamePrefix, StringComparison.OrdinalIgnoreCase) != s.ExcludePrefix);
    }

    /// <summary>此節點使用的影像。沒有設定任何範圍時直接回傳原圖庫清單。</summary>
    public static List<ProjectImageRecord> ImagesFor(OpenProjectState project, string nodeId)
    {
        var all = project.Catalog.Images;
        if (!AnyDefined(project.Flow) || Effective(project.Flow, nodeId) is not { } s) return all;
        return all.Where(Matcher(s)).ToList();
    }

    public static bool Includes(OpenProjectState project, string nodeId, string imageId)
    {
        if (!AnyDefined(project.Flow) || Effective(project.Flow, nodeId) is not { } s) return true;
        var img = project.Catalog.Images.FirstOrDefault(i => string.Equals(i.Id, imageId, StringComparison.OrdinalIgnoreCase));
        return img is not null && Matcher(s)(img);
    }

    /// <summary>篩掉不在此節點範圍內的影像 id。</summary>
    public static List<string> Filter(OpenProjectState project, string nodeId, IReadOnlyList<string> ids)
    {
        if (!AnyDefined(project.Flow) || Effective(project.Flow, nodeId) is null) return ids.ToList();
        var ok = ImagesFor(project, nodeId).Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ids.Where(ok.Contains).ToList();
    }

    /// <summary>綜合判定使用直接上游各節點影像的聯集；沒有上游時回傳 null（全部）。</summary>
    public static HashSet<string>? ImagesForJudgment(OpenProjectState project, string judgeId)
    {
        var ups = FlowGraph.Incoming(project.Flow, judgeId).Select(e => FlowGraph.FindNode(project.Flow, e.FromNodeId))
            .Where(n => n is not null && n.TypeId != ToolRegistry.InputTypeId).Select(n => n!.Id).ToList();
        if (ups.Count == 0) return null;
        return ups.SelectMany(id => ImagesFor(project, id)).Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>讀出此節點目前資料劃分內的影像 id；沒有劃分時回傳空清單。</summary>
    public static List<string> SplitImageIds(string root, string nodeId)
    {
        var path = SegmentationTrainingService.SplitPath(root, nodeId);
        if (!File.Exists(path)) return [];
        try
        {
            var split = JsonFileStore.Read<DatasetSplitDocument>(path, "資料劃分");
            return (split.TrainImageIds ?? []).Concat(split.TestImageIds ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exceptions.StudioException) { return []; }
    }
}
