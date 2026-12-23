using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Services;

/// <summary>綜合判定文件讀寫、參與節點同步、刪節點封存與執行。</summary>
public sealed class JudgmentService
{
    public const string TypeId = ToolRegistry.IntegrationTypeId;

    private readonly JudgmentScriptEngine _scripts = new();

    public static string JudgmentsDir(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.JudgmentsFolderName);

    public static string DocumentPath(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "綜合判定節點識別碼");
        return PathGuard.ResolveInside(JudgmentsDir(projectRoot), safeId + StudioFormat.JudgmentFileSuffix, "綜合判定檔名");
    }

    public static string DeletedArchivePath(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "綜合判定節點識別碼");
        var dir = Path.Combine(ProjectLayout.TempDir(projectRoot), StudioFormat.DeletedJudgmentsFolderName);
        return PathGuard.ResolveInside(dir, safeId + StudioFormat.JudgmentFileSuffix, "已刪除綜合判定檔名");
    }

    public JudgmentDocument LoadOrCreate(OpenProjectState project, string nodeId)
    {
        RequireIntegrationNode(project, nodeId);
        Directory.CreateDirectory(JudgmentsDir(project.RootPath));
        var path = DocumentPath(project.RootPath, nodeId);
        JudgmentDocument doc;
        if (File.Exists(path))
        {
            doc = JsonFileStore.Read<JudgmentDocument>(path, "綜合判定檔");
            Validate(doc, path);
        }
        else
        {
            doc = JudgmentDocument.CreateDefault(nodeId);
        }

        SyncParticipants(project, doc);
        JudgmentEvaluator.EnsureDefaults(doc);
        Save(project.RootPath, doc);
        return doc;
    }

    public void Save(string projectRoot, JudgmentDocument document)
    {
        Validate(document, DocumentPath(projectRoot, document.NodeId));
        JudgmentEvaluator.EnsureInputParticipates(document);
        Directory.CreateDirectory(JudgmentsDir(projectRoot));
        JsonFileStore.Write(DocumentPath(projectRoot, document.NodeId), document);
    }

    public void SyncParticipants(OpenProjectState project, JudgmentDocument document)
    {
        var incoming = FlowGraph.Incoming(project.Flow, document.NodeId)
            .Select(e => e.FromNodeId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var input = FlowGraph.FindInputNode(project.Flow);
        if (input is not null)
            incoming.Add(input.Id);

        var existing = document.Participants.ToDictionary(p => p.NodeId, StringComparer.OrdinalIgnoreCase);
        var next = new List<JudgmentParticipant>();
        foreach (var node in project.Flow.Nodes.Where(n => incoming.Contains(n.Id)))
        {
            existing.TryGetValue(node.Id, out var old);
            bool isInput = string.Equals(node.TypeId, ToolRegistry.InputTypeId, StringComparison.OrdinalIgnoreCase);
            next.Add(new JudgmentParticipant
            {
                NodeId = node.Id,
                DisplayName = node.DisplayName,
                TypeId = node.TypeId,
                IsInputLocked = isInput,
                Participates = isInput || (old?.Participates ?? true)
            });
        }

        document.Participants = next;
        JudgmentEvaluator.EnsureInputParticipates(document);
    }

    public void SetMode(JudgmentDocument document, JudgmentMode mode)
    {
        document.Mode = mode;
    }

    public string GenerateScriptFromUi(JudgmentDocument document)
    {
        var script = JudgmentCSharpGenerator.Generate(document);
        document.ScriptSource = script;
        return script;
    }

    public JudgmentEvaluationResult Evaluate(
        OpenProjectState project,
        JudgmentDocument document,
        string imageId,
        JudgmentImage image,
        JudgmentFunctionLibraryDocument? library = null)
    {
        SyncParticipants(project, document);
        var participating = document.Participants.Where(p => p.Participates).Select(p => p.NodeId);
        var sample = JudgmentSampleBuilder.Build(project, project.Flow, imageId, image, participating);

        if (document.Mode == JudgmentMode.CSharpScript)
        {
            var script = _scripts.CompileAndRun(document.ScriptSource, sample, library);
            var color = document.Classes.FirstOrDefault(c => string.Equals(c.Name, script.FinalClass, StringComparison.OrdinalIgnoreCase))?.Color
                        ?? "#7D8798";
            var result = new JudgmentEvaluationResult
            {
                Success = script.Success,
                FinalClass = script.Success ? script.FinalClass : (document.Classes.FirstOrDefault(c => c.IsFallback)?.Name ?? "OK"),
                FinalColor = script.Success ? color : "#7D8798",
                Message = script.Message,
                ModeUsed = "CSharpScript"
            };
            document.LastFinalClass = result.FinalClass;
            document.LastFinalColor = result.FinalColor;
            return result;
        }

        var ui = JudgmentEvaluator.Evaluate(document, sample);
        document.LastFinalClass = ui.FinalClass;
        document.LastFinalColor = ui.FinalColor;
        return ui;
    }

    public JudgmentSample BuildSample(OpenProjectState project, JudgmentDocument document, string imageId, JudgmentImage image)
    {
        SyncParticipants(project, document);
        var participating = document.Participants.Where(p => p.Participates).Select(p => p.NodeId);
        return JudgmentSampleBuilder.Build(project, project.Flow, imageId, image, participating);
    }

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
        Directory.CreateDirectory(JudgmentsDir(projectRoot));
        var dest = DocumentPath(projectRoot, nodeId);
        if (File.Exists(dest))
            File.Delete(dest);
        File.Move(archive, dest);
    }

    public void SyncWithFlow(OpenProjectState project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var live = project.Flow.Nodes
            .Where(n => string.Equals(n.TypeId, TypeId, StringComparison.OrdinalIgnoreCase))
            .Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var dir = JudgmentsDir(project.RootPath);
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.GetFiles(dir, "*" + StudioFormat.JudgmentFileSuffix))
            {
                var name = Path.GetFileName(file);
                if (name.Equals(StudioFormat.JudgmentFunctionSnapshotFileName, StringComparison.OrdinalIgnoreCase))
                    continue;
                var nodeId = name[..^StudioFormat.JudgmentFileSuffix.Length];
                if (!live.Contains(nodeId))
                    ArchiveDeletedNode(project.RootPath, nodeId);
            }
        }

        foreach (var nodeId in live)
            RestoreDeletedNode(project.RootPath, nodeId);
    }

    public static void Validate(JudgmentDocument document, string path)
    {
        if (!string.Equals(document.Format, StudioFormat.JudgmentFormatId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException($"綜合判定檔格式不符：{path}");
        document.NodeId = SegmentationService.ValidateId(document.NodeId, "綜合判定節點識別碼");
        document.Classes ??= new List<JudgmentClassRule>();
        document.Participants ??= new List<JudgmentParticipant>();
        document.ScriptSource ??= JudgmentDocument.DefaultScript;
        foreach (var cls in document.Classes)
        {
            cls.Conditions ??= new List<JudgmentCondition>();
            cls.Name ??= "未命名";
            cls.Color ??= "#E74C3C";
        }
    }

    private static void RequireIntegrationNode(OpenProjectState project, string nodeId)
    {
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        if (node is null || !string.Equals(node.TypeId, TypeId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException("找不到綜合判定節點。");
    }
}
