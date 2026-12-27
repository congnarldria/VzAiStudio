using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Training;

using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 視圖轉換器文件讀寫。每個 ViewConverter 節點對應 views/{nodeId}.vzview.json。
/// 舊專案沒有 views/ 時不報錯，載入時自動產生預設整張圖視圖。
/// </summary>
public sealed class ViewConverterService
{
    public static string ViewsDir(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.ViewsFolderName);

    public static string DocumentPath(string projectRoot, string nodeId)
    {
        var safeId = ValidateNodeId(nodeId);
        return PathGuard.ResolveInside(ViewsDir(projectRoot), safeId + StudioFormat.ViewFileSuffix, "視圖轉換器節點識別碼");
    }

    public static string DeletedArchivePath(string projectRoot, string nodeId)
    {
        var safeId = ValidateNodeId(nodeId);
        var dir = Path.Combine(ProjectLayout.TempDir(projectRoot), StudioFormat.DeletedViewsFolderName);
        return PathGuard.ResolveInside(dir, safeId + StudioFormat.ViewFileSuffix, "已刪除視圖轉換器節點識別碼");
    }

    public static string ValidateNodeId(string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            throw new StudioException("視圖轉換器節點識別碼不可為空白。");
        var trimmed = nodeId.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains(':'))
        {
            throw new StudioException($"視圖轉換器節點識別碼無效，已拒絕路徑穿越：{nodeId}");
        }

        NameRules.ValidatePathSegment(trimmed, "視圖轉換器節點識別碼");
        return trimmed;
    }

    public ViewConverterDocument LoadOrCreate(OpenProjectState project, string nodeId)
    {
        ArgumentNullException.ThrowIfNull(project);
        RequireViewConverterNode(project, nodeId);
        Directory.CreateDirectory(ViewsDir(project.RootPath));
        var path = DocumentPath(project.RootPath, nodeId);
        ViewConverterDocument document;
        if (!File.Exists(path))
        {
            document = CreateEmpty(nodeId);
        }
        else
        {
            document = JsonFileStore.Read<ViewConverterDocument>(path, "視圖轉換器檔");
            ValidateFormat(document, path);
        }

        ViewConverterEditorState.Normalize(document);
        EnsureDefaultViews(project, document);
        Save(project.RootPath, document);
        return document;
    }

    public ViewConverterDocument PeekOrDefault(string projectRoot, string nodeId)
    {
        var path = DocumentPath(projectRoot, nodeId);
        if (!File.Exists(path))
            return CreateEmpty(nodeId);
        var document = JsonFileStore.Read<ViewConverterDocument>(path, "視圖轉換器檔");
        ValidateFormat(document, path);
        ViewConverterEditorState.Normalize(document);
        return document;
    }

    public void Save(string projectRoot, ViewConverterDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        ValidateFormat(document, DocumentPath(projectRoot, document.NodeId));
        ViewConverterEditorState.Normalize(document);
        document.Format = StudioFormat.ViewFormatId;
        document.FormatVersion = StudioFormat.CurrentFormatVersion;
        Directory.CreateDirectory(ViewsDir(projectRoot));
        JsonFileStore.Write(DocumentPath(projectRoot, document.NodeId), document);
    }

    public static ViewConverterDocument CreateEmpty(string nodeId) => new()
    {
        Format = StudioFormat.ViewFormatId,
        FormatVersion = StudioFormat.CurrentFormatVersion,
        NodeId = ValidateNodeId(nodeId)
    };

    public static void ValidateFormat(ViewConverterDocument document, string path)
    {
        if (!string.Equals(document.Format, StudioFormat.ViewFormatId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException($"視圖轉換器檔格式不符：{path}");
        document.NodeId = ValidateNodeId(document.NodeId);
    }

    /// <summary>刪除節點時把文件移到 temp/deleted-views，Undo 時可還原。</summary>
    public void ArchiveDeletedNode(string projectRoot, string nodeId)
    {
        var source = DocumentPath(projectRoot, nodeId);
        if (!File.Exists(source))
            return;
        var dest = DeletedArchivePath(projectRoot, nodeId);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (File.Exists(dest))
            File.Delete(dest);
        File.Move(source, dest);
    }

    public void RestoreDeletedNode(string projectRoot, string nodeId)
    {
        var archive = DeletedArchivePath(projectRoot, nodeId);
        if (!File.Exists(archive))
            return;
        Directory.CreateDirectory(ViewsDir(projectRoot));
        var dest = DocumentPath(projectRoot, nodeId);
        if (File.Exists(dest))
            File.Delete(dest);
        File.Move(archive, dest);
    }

    /// <summary>依目前流程圖同步視圖檔：消失的節點封存，重新出現的節點還原。</summary>
    public void SyncWithFlow(OpenProjectState project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var live = project.Flow.Nodes
            .Where(n => string.Equals(n.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
            .Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var viewsDir = ViewsDir(project.RootPath);
        if (Directory.Exists(viewsDir))
        {
            foreach (var file in Directory.GetFiles(viewsDir, "*" + StudioFormat.ViewFileSuffix))
            {
                var name = Path.GetFileName(file);
                var nodeId = name[..^StudioFormat.ViewFileSuffix.Length];
                if (!live.Contains(nodeId))
                    ArchiveDeletedNode(project.RootPath, nodeId);
            }
        }

        foreach (var nodeId in live)
            RestoreDeletedNode(project.RootPath, nodeId);
    }

    public int RemoveViewTagFromAllDocuments(string projectRoot, string tagId)
    {
        int affected = 0;
        var viewsDir = ViewsDir(projectRoot);
        if (!Directory.Exists(viewsDir))
            return 0;

        foreach (var file in Directory.GetFiles(viewsDir, "*" + StudioFormat.ViewFileSuffix))
        {
            var document = JsonFileStore.Read<ViewConverterDocument>(file, "視圖轉換器檔");
            ViewConverterEditorState.Normalize(document);
            bool dirty = false;
            foreach (var image in document.Images.Values)
            {
                foreach (var view in image.Views)
                {
                    int removed = view.ViewTagIds.RemoveAll(id => string.Equals(id, tagId, StringComparison.OrdinalIgnoreCase));
                    if (removed > 0)
                    {
                        affected++;
                        dirty = true;
                    }
                }
            }

            if (dirty)
                JsonFileStore.Write(file, document);
        }

        return affected;
    }

    public IReadOnlyList<string> ListDirectDownstreamTypeIds(FlowDocument flow, string viewConverterNodeId)
    {
        return FlowGraph.Outgoing(flow, viewConverterNodeId)
            .Select(e => FlowGraph.FindNode(flow, e.ToNodeId)?.TypeId)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Cast<string>()
            .ToList();
    }

    public bool HasClassifyLikeDownstream(FlowDocument flow, string viewConverterNodeId) =>
        ListDirectDownstreamTypeIds(flow, viewConverterNodeId).Any(ClassifyDownstream.IsClassifyLike);

    private static void EnsureDefaultViews(OpenProjectState project, ViewConverterDocument document)
    {
        foreach (var image in project.Catalog.Images)
        {
            double width = image.Width > 0 ? image.Width : ViewGeometry.MinViewSize;
            double height = image.Height > 0 ? image.Height : ViewGeometry.MinViewSize;
            if (!document.Images.TryGetValue(image.Id, out var state))
            {
                state = new ImageViewState { ImageId = image.Id };
                document.Images[image.Id] = state;
            }

            state.Views ??= [];
            if (state.Views.Count == 0)
            {
                var groupId = Guid.NewGuid().ToString("N");
                state.Views.Add(new ViewItem
                {
                    ViewId = Guid.NewGuid().ToString("N"),
                    TransformGroupId = groupId,
                    Cx = width / 2.0,
                    Cy = height / 2.0,
                    Width = width,
                    Height = height,
                    Source = ViewSourceKind.Default
                });
                document.TransformGroups[groupId] = new ViewTransformParams
                {
                    Width = width,
                    Height = height
                };
            }
        }
    }

    /// <summary>
    /// 依上游幾何匹配（geometry-match）或定位（location）結果，為指定影像即時產生轉正對齊視圖。
    /// </summary>
    public LocationAlignmentResolution GenerateAlignedViewsForImage(
        OpenProjectState project,
        string viewConverterNodeId,
        ViewConverterDocument document,
        string imageId,
        RgbImageBuffer? decoded,
        GeometricMatchService geomService,
        LocationTrainingService locationTraining,
        NativeSegmentationBridge native)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(document);
        RequireViewConverterNode(project, viewConverterNodeId);

        var tempDoc = document.Clone();
        tempDoc.LocationAlign.Enabled = true;
        return LocationAlignmentResolver.Resolve(
            project, viewConverterNodeId, tempDoc, imageId, imageId, decoded,
            geomService, locationTraining, native, allowRealtimeUpstreamMatch: true);
    }

    private static void RequireViewConverterNode(OpenProjectState project, string nodeId)
    {
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        if (node is null)
            throw new StudioException("找不到指定的視圖轉換器節點。");
        if (!string.Equals(node.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException("只有視圖轉換器節點可以開啟視圖轉換器。");
    }
}
