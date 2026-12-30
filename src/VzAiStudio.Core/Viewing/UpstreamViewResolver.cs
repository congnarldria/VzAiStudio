using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Viewing;

/// <summary>
/// 下游模組（檢測、分類、定位、OCR、VLM）可選擇或執行的一個視圖目標。
/// View 為 null 時代表整張原圖（ViewId = "full"）。
/// </summary>
public sealed class ModuleViewTarget
{
    public string ViewId { get; set; } = ViewClipBuilder.FullViewId;
    public string DisplayText { get; set; } = "整張圖";
    public ViewItem? View { get; set; }
    public bool IsFallbackFull { get; set; }
    /// <summary>動態裁切時在該視圖轉換中的個體序號；其他情況為 -1。</summary>
    public int InstanceSlot { get; set; } = -1;
}

/// <summary>
/// 統一解析任意下游模組節點的上游「視圖轉換」已套用視圖。
/// 若沒有上游視圖轉換節點、尚未按「應用」、或該影像不在已套用快照中，皆安全回退為整張原圖（full）。
/// </summary>
public static class UpstreamViewResolver
{
    /// <summary>
    /// 尋找節點的上游視圖轉換節點：先查直接相連的入邊，若無再沿流程向上追溯最近的上游視圖轉換。
    /// </summary>
    public static string? FindUpstreamViewConverter(FlowDocument flow, string nodeId)
    {
        // 優先找直接入邊，與分割模組行為一致。
        var direct = SegmentationUpstreamViews.FindPrecedingViewConverter(flow, nodeId);
        if (direct is not null)
            return direct;

        // 若中間經過前處理或校正節點，沿入邊 BFS 找最近的上游視圖轉換。
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { nodeId };
        var queue = new Queue<string>();
        foreach (var edge in FlowGraph.Incoming(flow, nodeId))
        {
            if (visited.Add(edge.FromNodeId))
                queue.Enqueue(edge.FromNodeId);
        }

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            var node = FlowGraph.FindNode(flow, cur);
            if (node is not null && string.Equals(node.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
                return node.Id;

            foreach (var edge in FlowGraph.Incoming(flow, cur))
            {
                if (visited.Add(edge.FromNodeId))
                    queue.Enqueue(edge.FromNodeId);
            }
        }

        return null;
    }

    /// <summary>解析指定節點與影像的上游視圖轉換已套用狀態。</summary>
    public static UpstreamViewResolution Resolve(
        FlowDocument flow,
        string nodeId,
        string imageId,
        Func<string, ViewConverterDocument> loadViewDocument)
    {
        var result = new UpstreamViewResolution();
        var vcId = FindUpstreamViewConverter(flow, nodeId);
        if (vcId is null)
        {
            result.StatusNote = "上游沒有視圖轉換，使用整張圖。";
            return result;
        }

        result.HasUpstream = true;
        var doc = loadViewDocument(vcId);
        if (!doc.Applied)
        {
            result.StatusNote = "上游視圖轉換尚未按「應用」，目前暫時使用整張圖；請先在視圖轉換按「應用」。";
            return result;
        }

        result.Applied = true;
        var snapshot = doc.LastApplied.FirstOrDefault(s => string.Equals(s.ImageId, imageId, StringComparison.OrdinalIgnoreCase));
        if (snapshot is null || snapshot.Views.Count == 0)
        {
            result.StatusNote = "上游視圖轉換已套用，但此影像不在已套用快照中（可能是套用後才匯入），目前暫時使用整張圖；請重新在視圖轉換按「應用」。";
            return result;
        }

        foreach (var view in snapshot.Views)
            result.AppliedViews.Add(view.Clone());
        result.StatusNote = $"已連動上游視圖轉換的已套用視圖，共 {result.AppliedViews.Count} 個。";
        return result;
    }

    /// <summary>
    /// 建立視窗下拉選單使用的視圖選項（含「整張圖」、所有上游已套用視圖、以及已存有舊標注但不在目前套用清單中的視圖），
    /// 並回傳預設應選中的視圖（有已套用視圖時選第一個已套用視圖，否則選整張圖）。
    /// </summary>
    public static (List<ModuleViewTarget> Choices, ModuleViewTarget Preferred, UpstreamViewResolution Resolution) BuildViewChoices(
        FlowDocument flow,
        string nodeId,
        string imageId,
        Func<string, ViewConverterDocument> loadViewDocument,
        IEnumerable<string>? storedViewIdsWithContent = null)
    {
        var choices = new List<ModuleViewTarget>
        {
            new()
            {
                ViewId = ViewClipBuilder.FullViewId,
                DisplayText = "整張圖",
                View = null,
                IsFallbackFull = true
            }
        };

        var resolution = Resolve(flow, nodeId, imageId, loadViewDocument);
        int i = 1;
        foreach (var view in resolution.AppliedViews)
        {
            var (outW, outH) = ViewImageCropper.GetOutputSize(view);
            choices.Add(new ModuleViewTarget
            {
                ViewId = view.ViewId,
                DisplayText = $"已套用視圖 {i++}（{outW}×{outH}）",
                View = view,
                IsFallbackFull = false
            });
        }

        if (storedViewIdsWithContent is not null)
        {
            foreach (var storedId in storedViewIdsWithContent)
            {
                if (string.IsNullOrWhiteSpace(storedId) ||
                    string.Equals(storedId, ViewClipBuilder.FullViewId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (choices.Any(c => string.Equals(c.ViewId, storedId, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var shortId = storedId[..Math.Min(8, storedId.Length)];
                choices.Add(new ModuleViewTarget
                {
                    ViewId = storedId,
                    DisplayText = $"舊視圖 {shortId}（已不在套用清單，含標注）",
                    View = null,
                    IsFallbackFull = false
                });
            }
        }

        var preferred = resolution.AppliedViews.Count > 0
            ? choices.First(c => string.Equals(c.ViewId, resolution.AppliedViews[0].ViewId, StringComparison.OrdinalIgnoreCase))
            : choices[0];

        return (choices, preferred, resolution);
    }

    /// <summary>
    /// 供訓練取樣、推論與 SDK 流程管線使用：
    /// 有上游已套用視圖時回傳所有已套用視圖目標；否則安全回退為單一整張圖（full）。
    /// </summary>
    public static List<ModuleViewTarget> ResolveExecutionTargets(
        FlowDocument flow,
        string nodeId,
        string imageId,
        Func<string, ViewConverterDocument> loadViewDocument)
    {
        var resolution = Resolve(flow, nodeId, imageId, loadViewDocument);
        if (resolution.Applied && resolution.AppliedViews.Count > 0)
        {
            var targets = new List<ModuleViewTarget>(resolution.AppliedViews.Count);
            int i = 1;
            foreach (var view in resolution.AppliedViews)
            {
                var (outW, outH) = ViewImageCropper.GetOutputSize(view);
                targets.Add(new ModuleViewTarget
                {
                    ViewId = view.ViewId,
                    DisplayText = $"已套用視圖 {i++}（{outW}×{outH}）",
                    View = view,
                    IsFallbackFull = false
                });
            }

            return targets;
        }

        return
        [
            new ModuleViewTarget
            {
                ViewId = ViewClipBuilder.FullViewId,
                DisplayText = "整張圖",
                View = null,
                IsFallbackFull = true
            }
        ];
    }

    /// <summary>
    /// 產生供原生訓練暫存檔使用的唯一樣本識別碼：整張圖維持原 imageId，具名視圖附加 viewId 避免多視圖覆蓋。
    /// </summary>
    public static string MakeSampleId(string imageId, string viewId) =>
        string.Equals(viewId, ViewClipBuilder.FullViewId, StringComparison.OrdinalIgnoreCase)
            ? imageId
            : $"{imageId}__{viewId}";
}
