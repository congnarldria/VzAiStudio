using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 流程圖檔 flow.vzflow.json 的讀寫。舊專案沒有此檔時自動建立只含輸入節點的預設流程。
/// </summary>
public sealed class FlowService
{
    public FlowDocument LoadOrCreate(string projectRoot)
    {
        var path = ProjectLayout.FlowPath(projectRoot);
        if (!File.Exists(path))
        {
            var created = FlowGraph.CreateDefault();
            Save(projectRoot, created);
            return created;
        }

        var document = JsonFileStore.Read<FlowDocument>(path, "流程圖檔");
        ValidateFormat(document, path);
        FlowGraph.Normalize(document);
        return document;
    }

    public FlowDocument PeekOrDefault(string projectRoot)
    {
        var path = ProjectLayout.FlowPath(projectRoot);
        if (!File.Exists(path))
            return FlowGraph.CreateDefault();

        var document = JsonFileStore.Read<FlowDocument>(path, "流程圖檔");
        ValidateFormat(document, path);
        FlowGraph.Normalize(document);
        return document;
    }

    public void Save(string projectRoot, FlowDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        FlowGraph.Normalize(document);
        document.Format = StudioFormat.FlowFormatId;
        document.FormatVersion = StudioFormat.CurrentFormatVersion;
        JsonFileStore.Write(ProjectLayout.FlowPath(projectRoot), document);
    }

    public static void ValidateFormat(FlowDocument document, string path)
    {
        if (!string.Equals(document.Format, StudioFormat.FlowFormatId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException($"流程圖檔格式不符：{path}");
        document.Nodes ??= new List<FlowNodeRecord>();
        document.Edges ??= new List<FlowEdgeRecord>();
    }
}
