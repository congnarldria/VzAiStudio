using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Core.Templates;

/// <summary>
/// 從工程擷取模板、套用模板、產生預覽與外部權重提示。
/// 套用時只覆寫流程與參數，不刪除既有圖片與標註。
/// </summary>
public sealed class FlowTemplateService
{
    private readonly StudioSession _session;
    private readonly FlowTemplateStore _store;

    public FlowTemplateService(StudioSession session, FlowTemplateStore? store = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _store = store ?? new FlowTemplateStore(session.UserSettingsDirectory);
    }

    public FlowTemplateStore Store => _store;

    public FlowTemplateDocument Capture(OpenProjectState project, string name, string? description)
    {
        ArgumentNullException.ThrowIfNull(project);
        var now = DateTimeOffset.UtcNow;
        var doc = new FlowTemplateDocument
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = NameRules.ValidateDisplayName(name, "模板"),
            Description = description?.Trim() ?? "",
            BuiltIn = false,
            CreatedUtc = now,
            ModifiedUtc = now,
            Flow = FlowGraph.Clone(project.Flow),
            Warmup = ProjectWarmupStore.LoadOrDefault(project.RootPath)
        };

        foreach (var node in doc.Flow.Nodes)
            doc.Nodes[node.Id] = CaptureNode(project, node);

        doc.ExternalWeights = CollectExternalWeightHints(doc, checkDisk: false);
        FlowTemplateSerializer.Normalize(doc);
        StripForbiddenPayload(doc);
        return doc;
    }

    public FlowTemplateOverwritePreview DescribeOverwrite(OpenProjectState? project, FlowTemplateDocument template)
    {
        ArgumentNullException.ThrowIfNull(template);
        var items = new List<string>
        {
            "流程節點與連線會改成模板內容。",
            "各節點的訓練參數、推論參數、類別名稱與顏色、視圖轉換與綜合判定規則會改成模板內容。",
            "工程預熱設定會改成模板內容。",
            "既有圖片、圖庫清單與標註檔不會刪除。",
            "若模板改了類別，預設保留既有類別與遮罩索引，只新增模板有的類別；也可先確認對應表。",
            "被移出流程的節點，其標註會留在套用前備份，不會刪除。"
        };

        if (project is null)
        {
            return new FlowTemplateOverwritePreview
            {
                IsExistingProject = false,
                Items = items,
                Summary = "將建立新流程並寫入模板參數。模板不含圖片、標註、遮罩或已訓練權重。"
            };
        }

        var nodeNames = project.Flow.Nodes.Select(n => n.DisplayName).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        if (nodeNames.Count > 0)
            items.Insert(0, "目前流程節點：" + string.Join("、", nodeNames) + "。");

        int images = project.Catalog.Images.Count;
        items.Add($"目前圖庫有 {images} 張影像，套用後仍會保留。");

        return new FlowTemplateOverwritePreview
        {
            IsExistingProject = true,
            Items = items,
            Summary = "套用模板會覆蓋目前工程的流程與參數，並先自動備份。既有圖片和標註不會被刪除。模板本身不含任何圖片。"
        };
    }

    public FlowTemplateApplyResult Apply(OpenProjectState project, FlowTemplateDocument template, bool backupExisting) =>
        Apply(project, template, new FlowTemplateApplyOptions { BackupExisting = backupExisting });

    public FlowTemplateApplyResult Apply(OpenProjectState project, FlowTemplateDocument template, FlowTemplateApplyOptions options)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(options);
        FlowTemplateSerializer.Normalize(template);

        string? backupPath = null;
        try
        {
            var conflicts = DescribeClassConflicts(project, template);
            if (options.ClassPolicy == FlowTemplateClassPolicy.ApplyConfirmedMapping)
            {
                foreach (var conflict in conflicts)
                {
                    if (!options.ConfirmedMappings.TryGetValue(conflict.NodeId, out var mapping) || mapping.Count == 0)
                    {
                        return new FlowTemplateApplyResult
                        {
                            Success = false,
                            Message = "類別有變更，但尚未確認「" + conflict.NodeDisplayName + "」的對應表，已取消套用。"
                        };
                    }
                }
            }

            if (options.BackupExisting)
                backupPath = BackupProjectStructure(project);

            var remapped = RemapIds(template, project.Flow);
            project.Flow = remapped.Flow;
            // 只寫回流程檔。不可走 SaveActiveProjectFlow，否則 SyncWithFlow 會把舊節點的標註目錄封存移走。
            _session.Flows.Save(project.RootPath, project.Flow);
            if (_session.ActiveProject is not null &&
                string.Equals(_session.ActiveProject.RootPath, project.RootPath, StringComparison.OrdinalIgnoreCase))
            {
                _session.ActiveProject.Flow = project.Flow;
            }

            foreach (var node in project.Flow.Nodes)
            {
                remapped.Nodes.TryGetValue(node.Id, out var settings);
                ApplyNode(project, node, settings ?? new FlowTemplateNodeSettings { TypeId = node.TypeId }, options);
            }

            ProjectWarmupStore.Save(project.RootPath, remapped.Warmup);
            var warnings = CollectExternalWeightHints(remapped, checkDisk: true)
                .Select(h => h.Message)
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .Distinct()
                .ToList();

            var message = $"已套用模板「{template.Name}」。";
            if (!string.IsNullOrWhiteSpace(backupPath))
            {
                message += " 已自動備份到：" + backupPath + "。可用「還原上次套用」回到套用前。";
                RememberLastBackup(project.RootPath, backupPath);
            }
            if (warnings.Count > 0)
                message += " " + string.Join(" ", warnings);

            _session.Logs.Info("套用流程模板：" + template.Name + "（" + template.Id + "）到工程 " + project.Document.Name +
                               (backupPath is null ? "" : "，備份 " + backupPath));
            return new FlowTemplateApplyResult
            {
                Success = true,
                Message = message,
                BackupPath = backupPath,
                ExternalWeightWarnings = warnings
            };
        }
        catch (Exception ex)
        {
            _session.Logs.Error("流程模板", "套用模板失敗：\n" + ex, ex);
            return new FlowTemplateApplyResult
            {
                Success = false,
                Message = "套用模板失敗：" + ex.Message,
                BackupPath = backupPath
            };
        }
    }

    public string BuildPreviewText(FlowTemplateDocument template)
    {
        ArgumentNullException.ThrowIfNull(template);
        FlowTemplateSerializer.Normalize(template);
        var sb = new StringBuilder();
        sb.AppendLine(template.Name);
        if (!string.IsNullOrWhiteSpace(template.Description))
            sb.AppendLine(template.Description);
        sb.AppendLine(template.BuiltIn ? "來源：內建模板" : "來源：自訂模板");
        sb.AppendLine("模板不含圖片、標註、遮罩或已訓練權重。");
        sb.AppendLine();
        sb.AppendLine("流程：");
        sb.AppendLine(BuildFlowChart(template));
        sb.AppendLine();
        sb.AppendLine("主要參數：");
        foreach (var node in OrderedNodes(template.Flow))
        {
            template.Nodes.TryGetValue(node.Id, out var settings);
            sb.AppendLine("· " + node.DisplayName + "（" + node.TypeId + "）");
            foreach (var line in DescribeNode(node, settings))
                sb.AppendLine("    " + line);
        }

        sb.AppendLine("· 預熱：" + (template.Warmup.Enabled ? "開啟" : "關閉") +
                      $"，次數 {template.Warmup.MinRuns}～{template.Warmup.MaxRuns}，穩定比例 {template.Warmup.StableRatio:0.##}");
        foreach (var hint in template.ExternalWeights)
            sb.AppendLine("· 外部權重：" + hint.Message);
        return sb.ToString().TrimEnd();
    }

    public IReadOnlyList<string> MissingExternalWeightMessages(FlowTemplateDocument template) =>
        CollectExternalWeightHints(template, checkDisk: true).Select(h => h.Message).ToList();

    private FlowTemplateNodeSettings CaptureNode(OpenProjectState project, FlowNodeRecord node)
    {
        var settings = new FlowTemplateNodeSettings { TypeId = node.TypeId };
        switch (node.TypeId)
        {
            case "segment":
                settings.SegmentTrain = LoadSegmentTrain(project.RootPath, node.Id);
                settings.SegmentInfer = _session.Training.LoadThresholdsOrDefault(project.RootPath, node.Id);
                settings.SegmentLabels = _session.Segmentations.PeekOrDefault(project.RootPath, node.Id).Palette.Classes
                    .Select(c => c.Clone()).ToList();
                break;
            case "classify":
                settings.ClassifyTrain = _session.ClassificationTraining.LoadTrainOrDefault(project.RootPath, node.Id);
                settings.ClassifyInfer = _session.ClassificationTraining.LoadInferOrDefault(project.RootPath, node.Id);
                settings.ClassifyLabels = LoadClassifyLabels(project, node.Id);
                break;
            case "detection":
                settings.DetectTrain = _session.DetectionTraining.LoadTrainOrDefault(project.RootPath, node.Id);
                settings.DetectInfer = _session.DetectionTraining.LoadThresholdsOrDefault(project.RootPath, node.Id);
                settings.DetectLabels = LoadDetectLabels(project, node.Id);
                break;
            case "unsuper-segment":
                settings.UnsuperSegTrain = _session.UnsuperSegTraining.LoadTrainConfigOrDefault(project.RootPath, node.Id);
                settings.UnsuperSegInfer = _session.UnsuperSegTraining.LoadInferOrDefault(project.RootPath, node.Id);
                break;
            case ToolRegistry.ViewConverterTypeId:
                settings.View = FlowTemplateViewSettings.FromDocument(_session.ViewConverters.PeekOrDefault(project.RootPath, node.Id));
                break;
            case ToolRegistry.IntegrationTypeId:
                var judgePath = JudgmentService.DocumentPath(project.RootPath, node.Id);
                settings.Judgment = File.Exists(judgePath)
                    ? JsonFileStore.Read<JudgmentDocument>(judgePath, "綜合判定檔").Clone()
                    : JudgmentDocument.CreateDefault(node.Id);
                settings.Judgment.NodeId = node.Id;
                break;
        }

        return settings;
    }

    public IReadOnlyList<FlowTemplateClassConflict> DescribeClassConflicts(OpenProjectState project, FlowTemplateDocument template)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(template);
        FlowTemplateSerializer.Normalize(template);
        var remapped = RemapIds(template, project.Flow);
        var conflicts = new List<FlowTemplateClassConflict>();
        foreach (var node in remapped.Flow.Nodes)
        {
            remapped.Nodes.TryGetValue(node.Id, out var settings);
            if (settings is null)
                continue;
            if (node.TypeId == "segment" && HasSegmentAnnotations(project.RootPath, node.Id))
            {
                var existing = _session.Segmentations.PeekOrDefault(project.RootPath, node.Id).Palette.Classes;
                if (FlowTemplateClassGuard.SegmentPaletteDiffers(existing, settings.SegmentLabels))
                {
                    conflicts.Add(new FlowTemplateClassConflict
                    {
                        NodeId = node.Id,
                        NodeDisplayName = node.DisplayName,
                        TypeId = node.TypeId,
                        ExistingClasses = existing.Select(c => c.Id + ":" + c.Name).ToList(),
                        TemplateClasses = (settings.SegmentLabels ?? []).Select(c => c.Id + ":" + c.Name).ToList(),
                        SuggestedMapping = FlowTemplateClassGuard.SuggestSegmentMapping(existing, settings.SegmentLabels)
                    });
                }
            }
            else if (node.TypeId == "classify" && HasClassifyAnnotations(project, node.Id))
            {
                var existing = LoadClassifyLabels(project, node.Id);
                if (FlowTemplateClassGuard.ClassifyPaletteDiffers(existing, settings.ClassifyLabels))
                {
                    conflicts.Add(MakeConflict(node, existing.Select(c => (c.Id, c.Name)), (settings.ClassifyLabels ?? []).Select(c => (c.Id, c.Name))));
                }
            }
            else if (node.TypeId == "detection" && HasDetectAnnotations(project, node.Id))
            {
                var existing = LoadDetectLabels(project, node.Id);
                if (FlowTemplateClassGuard.DetectPaletteDiffers(existing, settings.DetectLabels))
                {
                    conflicts.Add(MakeConflict(node, existing.Select(c => (c.Id, c.Name)), (settings.DetectLabels ?? []).Select(c => (c.Id, c.Name))));
                }
            }
        }

        return conflicts;
    }

    public string? LastBackupPath(string projectRoot)
    {
        var pointer = LastBackupPointerPath(projectRoot);
        if (!File.Exists(pointer))
            return null;
        var path = File.ReadAllText(pointer).Trim();
        return Directory.Exists(path) ? path : null;
    }

    public FlowTemplateRestoreResult RestoreLastBackup(OpenProjectState project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var backup = LastBackupPath(project.RootPath);
        if (string.IsNullOrWhiteSpace(backup))
        {
            return new FlowTemplateRestoreResult { Success = false, Message = "找不到可還原的套用前備份。" };
        }

        try
        {
            RestoreDirOrFile(Path.Combine(backup, StudioFormat.FlowFileName), Path.Combine(project.RootPath, StudioFormat.FlowFileName));
            RestoreDirOrFile(Path.Combine(backup, StudioFormat.WarmupFileName), ProjectWarmupStore.PathFor(project.RootPath));
            ReplaceDir(Path.Combine(backup, StudioFormat.ViewsFolderName), Path.Combine(project.RootPath, StudioFormat.ViewsFolderName));
            ReplaceDir(Path.Combine(backup, StudioFormat.ModelsFolderName), Path.Combine(project.RootPath, StudioFormat.ModelsFolderName));
            ReplaceDir(Path.Combine(backup, StudioFormat.JudgmentsFolderName), Path.Combine(project.RootPath, StudioFormat.JudgmentsFolderName));
            ReplaceDir(Path.Combine(backup, StudioFormat.LabelsFolderName), Path.Combine(project.RootPath, StudioFormat.LabelsFolderName));
            project.Flow = _session.Flows.LoadOrCreate(project.RootPath);
            if (_session.ActiveProject is not null &&
                string.Equals(_session.ActiveProject.RootPath, project.RootPath, StringComparison.OrdinalIgnoreCase))
            {
                _session.ActiveProject.Flow = project.Flow;
            }

            _session.Logs.Info("已還原流程模板套用前的備份：" + backup);
            return new FlowTemplateRestoreResult
            {
                Success = true,
                BackupPath = backup,
                Message = "已還原到套用模板前的流程與標註。圖片沒有被改動。"
            };
        }
        catch (Exception ex)
        {
            _session.Logs.Error("流程模板", "還原套用前備份失敗：\n" + ex, ex);
            return new FlowTemplateRestoreResult { Success = false, Message = "還原失敗：" + ex.Message, BackupPath = backup };
        }
    }

    private void ApplyNode(OpenProjectState project, FlowNodeRecord node, FlowTemplateNodeSettings settings, FlowTemplateApplyOptions options)
    {
        switch (node.TypeId)
        {
            case "segment":
                var train = settings.SegmentTrain ?? new SegmentationTrainConfig();
                train.PretrainedModelPath = null;
                train.Clamp();
                SaveSegmentTrain(project.RootPath, node.Id, train);
                var infer = settings.SegmentInfer ?? new SegmentationInferConfig();
                infer.Clamp();
                _session.Training.SaveThresholds(project.RootPath, node.Id, infer);
                node.LabelDecisionMode = infer.LabelDecisionMode;
                WriteSegmentPalette(project, node.Id, settings.SegmentLabels, options);
                break;
            case "classify":
                var clsTrain = settings.ClassifyTrain ?? new ClassificationTrainConfig();
                clsTrain.PretrainedModelPath = null;
                clsTrain.Clamp();
                _session.ClassificationTraining.SaveTrain(project.RootPath, node.Id, clsTrain);
                var clsInfer = settings.ClassifyInfer ?? new ClassificationInferConfig();
                clsInfer.Clamp();
                _session.ClassificationTraining.SaveInfer(project.RootPath, node.Id, clsInfer);
                WriteClassifyPalette(project, node.Id, settings.ClassifyLabels, options);
                break;
            case "detection":
                var detTrain = settings.DetectTrain ?? new DetectionTrainConfig();
                detTrain.PretrainedModelPath = null;
                detTrain.Clamp();
                _session.DetectionTraining.SaveTrain(project.RootPath, node.Id, detTrain);
                var detInfer = settings.DetectInfer ?? new DetectionInferConfig();
                detInfer.Clamp();
                _session.DetectionTraining.SaveThresholds(project.RootPath, node.Id, detInfer);
                WriteDetectPalette(project, node.Id, settings.DetectLabels, options);
                break;
            case "unsuper-segment":
                var usTrain = settings.UnsuperSegTrain ?? new UnsupervisedSegTrainConfig();
                usTrain.PretrainedModelPath = null;
                if (usTrain.EfficientAd is not null)
                    usTrain.EfficientAd.TeacherWeightsPath = null;
                usTrain.Clamp();
                _session.UnsuperSegTraining.SaveTrainConfig(project.RootPath, node.Id, usTrain);
                var usInfer = settings.UnsuperSegInfer ?? new UnsupervisedSegInferConfig();
                usInfer.Clamp();
                _session.UnsuperSegTraining.SaveInfer(project.RootPath, node.Id, usInfer);
                _session.UnsuperSegs.LoadOrCreate(project, node.Id);
                break;
            case ToolRegistry.ViewConverterTypeId:
                var view = _session.ViewConverters.LoadOrCreate(project, node.Id);
                (settings.View ?? new FlowTemplateViewSettings()).ApplyTo(view);
                view.NodeId = node.Id;
                _session.ViewConverters.Save(project.RootPath, view);
                break;
            case ToolRegistry.IntegrationTypeId:
                var judge = (settings.Judgment ?? JudgmentDocument.CreateDefault(node.Id)).Clone();
                judge.NodeId = node.Id;
                RemapJudgmentNodeIds(judge, project.Flow);
                _session.Judgments.Save(project.RootPath, judge);
                _session.Judgments.LoadOrCreate(project, node.Id);
                break;
        }
    }

    private static FlowTemplateDocument RemapIds(FlowTemplateDocument template, FlowDocument? existing = null)
    {
        var clone = template.Clone();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in clone.Flow.Nodes)
        {
            var matched = MatchExistingNode(existing, node, used);
            var next = matched ?? Guid.NewGuid().ToString("N");
            used.Add(next);
            map[node.Id] = next;
            node.Id = next;
        }

        foreach (var edge in clone.Flow.Edges)
        {
            edge.Id = Guid.NewGuid().ToString("N");
            if (map.TryGetValue(edge.FromNodeId, out var from))
                edge.FromNodeId = from;
            if (map.TryGetValue(edge.ToNodeId, out var to))
                edge.ToNodeId = to;
        }

        var nodes = new Dictionary<string, FlowTemplateNodeSettings>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in clone.Nodes)
        {
            if (!map.TryGetValue(pair.Key, out var next))
                continue;
            if (pair.Value.Judgment is not null)
            {
                pair.Value.Judgment.NodeId = next;
                foreach (var condition in pair.Value.Judgment.Classes.SelectMany(c => c.Conditions))
                {
                    if (map.TryGetValue(condition.ModuleNodeId, out var mapped))
                        condition.ModuleNodeId = mapped;
                }

                foreach (var participant in pair.Value.Judgment.Participants)
                {
                    if (map.TryGetValue(participant.NodeId, out var mappedParticipant))
                        participant.NodeId = mappedParticipant;
                }
            }

            nodes[next] = pair.Value;
        }

        clone.Flow = FlowGraph.Clone(clone.Flow);
        clone.Nodes = nodes;
        FlowGraph.Normalize(clone.Flow);
        return clone;
    }

    private static void RemapJudgmentNodeIds(JudgmentDocument judge, FlowDocument flow)
    {
        var names = flow.Nodes.ToDictionary(n => n.DisplayName, n => n.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var condition in judge.Classes.SelectMany(c => c.Conditions))
        {
            if (FlowGraph.FindNode(flow, condition.ModuleNodeId) is not null)
                continue;
            if (!string.IsNullOrWhiteSpace(condition.ModuleDisplayName) &&
                names.TryGetValue(condition.ModuleDisplayName, out var id))
                condition.ModuleNodeId = id;
        }
    }

    private string BackupProjectStructure(OpenProjectState project)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var dest = Path.Combine(project.RootPath, "temp", "template-backup-" + stamp);
        Directory.CreateDirectory(dest);
        CopyIfExists(Path.Combine(project.RootPath, StudioFormat.FlowFileName), Path.Combine(dest, StudioFormat.FlowFileName));
        CopyIfExists(ProjectWarmupStore.PathFor(project.RootPath), Path.Combine(dest, StudioFormat.WarmupFileName));
        CopyDirIfExists(Path.Combine(project.RootPath, StudioFormat.ViewsFolderName), Path.Combine(dest, StudioFormat.ViewsFolderName));
        CopyDirIfExists(Path.Combine(project.RootPath, StudioFormat.ModelsFolderName), Path.Combine(dest, StudioFormat.ModelsFolderName));
        CopyDirIfExists(Path.Combine(project.RootPath, StudioFormat.JudgmentsFolderName), Path.Combine(dest, StudioFormat.JudgmentsFolderName));
        var unsavedLabels = Path.Combine(project.RootPath, "temp", "template-unsaved-snapshot", StudioFormat.LabelsFolderName);
        if (Directory.Exists(unsavedLabels))
            CopyDirIfExists(unsavedLabels, Path.Combine(dest, StudioFormat.LabelsFolderName));
        else
            CopyDirIfExists(Path.Combine(project.RootPath, StudioFormat.LabelsFolderName), Path.Combine(dest, StudioFormat.LabelsFolderName));
        _session.Logs.Info("套用模板前已備份工程結構與當下標註：" + dest);
        try
        {
            var snap = Path.Combine(project.RootPath, "temp", "template-unsaved-snapshot");
            if (Directory.Exists(snap))
                Directory.Delete(snap, true);
        }
        catch
        {
            // 暫存快照清不掉不影響備份結果。
        }

        return dest;
    }

    private static void CopyIfExists(string source, string dest)
    {
        if (File.Exists(source))
            File.Copy(source, dest, overwrite: true);
    }

    private static void CopyDirIfExists(string source, string dest)
    {
        if (!Directory.Exists(source))
            return;
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(dest, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static SegmentationTrainConfig LoadSegmentTrain(string projectRoot, string nodeId)
    {
        var path = Path.Combine(SegmentationTrainingService.NodeDir(projectRoot, nodeId), StudioFormat.TrainUiConfigFileName);
        if (!File.Exists(path))
            return new SegmentationTrainConfig();
        var cfg = JsonFileStore.Read<SegmentationTrainConfig>(path, "訓練參數");
        cfg.Clamp();
        return cfg;
    }

    private static void SaveSegmentTrain(string projectRoot, string nodeId, SegmentationTrainConfig config)
    {
        SegmentationTrainingService.NodeDir(projectRoot, nodeId);
        Directory.CreateDirectory(SegmentationTrainingService.NodeDir(projectRoot, nodeId));
        JsonFileStore.Write(Path.Combine(SegmentationTrainingService.NodeDir(projectRoot, nodeId), StudioFormat.TrainUiConfigFileName), config);
    }

    private List<ClassificationLabelClass> LoadClassifyLabels(OpenProjectState project, string nodeId)
    {
        try
        {
            return _session.Classifications.LoadOrCreate(project, nodeId).Palette.Classes
                .Select(c => new ClassificationLabelClass { Id = c.Id, Name = c.Name, Color = c.Color, Visible = c.Visible })
                .ToList();
        }
        catch
        {
            return ClassificationPaletteService.CreateDefault().Classes;
        }
    }

    private List<DetectionLabelClass> LoadDetectLabels(OpenProjectState project, string nodeId)
    {
        try
        {
            return _session.Detections.LoadOrCreate(project, nodeId).Palette.Classes
                .Select(c => new DetectionLabelClass { Id = c.Id, Name = c.Name, Color = c.Color, Visible = c.Visible })
                .ToList();
        }
        catch
        {
            return DetectionPaletteService.CreateDefault().Classes;
        }
    }

    private void WriteSegmentPalette(OpenProjectState project, string nodeId, List<LabelClass>? labels, FlowTemplateApplyOptions options)
    {
        var doc = _session.Segmentations.LoadOrCreate(project, nodeId);
        bool hasAnnotations = HasSegmentAnnotations(project.RootPath, nodeId);
        if (labels is { Count: > 0 })
        {
            if (hasAnnotations && options.ClassPolicy == FlowTemplateClassPolicy.KeepExistingAndAddMissing &&
                FlowTemplateClassGuard.SegmentPaletteDiffers(doc.Palette.Classes, labels))
            {
                doc.Palette.Classes = FlowTemplateClassGuard.MergeSegmentKeepExisting(doc.Palette.Classes, labels);
            }
            else if (hasAnnotations && options.ClassPolicy == FlowTemplateClassPolicy.ApplyConfirmedMapping &&
                     options.ConfirmedMappings.TryGetValue(nodeId, out var mapping))
            {
                RemapSegmentMasks(project, doc, mapping);
                doc.Palette.Classes = labels.Select(c => c.Clone()).ToList();
                _session.Logs.Info("套用模板時已依確認對應表改寫分割遮罩類別索引：" + nodeId);
            }
            else if (!hasAnnotations || !FlowTemplateClassGuard.SegmentPaletteDiffers(doc.Palette.Classes, labels))
            {
                doc.Palette.Classes = labels.Select(c => c.Clone()).ToList();
            }
            else
            {
                doc.Palette.Classes = FlowTemplateClassGuard.MergeSegmentKeepExisting(doc.Palette.Classes, labels);
            }

            doc.Palette.DefaultLabelId = doc.Palette.Classes[0].Id;
            doc.Palette.SelectedLabelId = doc.Palette.DefaultLabelId;
        }

        // 只改類別名稱與顏色，既有影像標註紀錄全部保留。
        _session.Segmentations.SaveDocument(project.RootPath, doc);
    }

    private void WriteClassifyPalette(OpenProjectState project, string nodeId, List<ClassificationLabelClass>? labels, FlowTemplateApplyOptions options)
    {
        var doc = _session.Classifications.LoadOrCreate(project, nodeId);
        bool hasAnnotations = doc.Images.Count > 0;
        if (labels is { Count: > 0 })
        {
            if (hasAnnotations && FlowTemplateClassGuard.ClassifyPaletteDiffers(doc.Palette.Classes, labels) &&
                options.ClassPolicy != FlowTemplateClassPolicy.ApplyConfirmedMapping)
            {
                doc.Palette.Classes = FlowTemplateClassGuard.MergeClassifyKeepExisting(doc.Palette.Classes, labels);
            }
            else if (hasAnnotations && options.ClassPolicy == FlowTemplateClassPolicy.ApplyConfirmedMapping &&
                     options.ConfirmedMappings.TryGetValue(nodeId, out var mapping))
            {
                RemapClassifyAnnotations(doc, mapping);
                doc.Palette.Classes = labels.Select(c => new ClassificationLabelClass { Id = c.Id, Name = c.Name, Color = c.Color, Visible = c.Visible }).ToList();
                _session.Logs.Info("套用模板時已依確認對應表改寫分類標註類別：" + nodeId);
            }
            else
            {
                doc.Palette.Classes = labels.Select(c => new ClassificationLabelClass { Id = c.Id, Name = c.Name, Color = c.Color, Visible = c.Visible }).ToList();
            }

            doc.Palette.DefaultLabelId = doc.Palette.Classes[0].Id;
            doc.Palette.SelectedLabelId = doc.Palette.DefaultLabelId;
        }

        _session.Classifications.SaveDocument(project.RootPath, doc);
    }

    private void WriteDetectPalette(OpenProjectState project, string nodeId, List<DetectionLabelClass>? labels, FlowTemplateApplyOptions options)
    {
        var doc = _session.Detections.LoadOrCreate(project, nodeId);
        bool hasAnnotations = doc.Images.Count > 0;
        if (labels is { Count: > 0 })
        {
            if (hasAnnotations && FlowTemplateClassGuard.DetectPaletteDiffers(doc.Palette.Classes, labels) &&
                options.ClassPolicy != FlowTemplateClassPolicy.ApplyConfirmedMapping)
            {
                doc.Palette.Classes = FlowTemplateClassGuard.MergeDetectKeepExisting(doc.Palette.Classes, labels);
            }
            else if (hasAnnotations && options.ClassPolicy == FlowTemplateClassPolicy.ApplyConfirmedMapping &&
                     options.ConfirmedMappings.TryGetValue(nodeId, out var mapping))
            {
                RemapDetectAnnotations(project, doc, mapping);
                doc.Palette.Classes = labels.Select(c => new DetectionLabelClass { Id = c.Id, Name = c.Name, Color = c.Color, Visible = c.Visible }).ToList();
                _session.Logs.Info("套用模板時已依確認對應表改寫檢測框類別：" + nodeId);
            }
            else
            {
                doc.Palette.Classes = labels.Select(c => new DetectionLabelClass { Id = c.Id, Name = c.Name, Color = c.Color, Visible = c.Visible }).ToList();
            }

            doc.Palette.DefaultLabelId = doc.Palette.Classes[0].Id;
            doc.Palette.SelectedLabelId = doc.Palette.DefaultLabelId;
        }

        _session.Detections.SaveDocument(project.RootPath, doc);
    }

    private static byte MapClassId(byte oldId, IReadOnlyList<FlowTemplateClassMapEntry> mapping)
    {
        foreach (var entry in mapping)
        {
            if (entry.OldId == oldId)
                return entry.NewId;
        }

        return 0;
    }

    private static void RemapClassifyAnnotations(ClassificationAnnotationDocument doc, List<FlowTemplateClassMapEntry> mapping)
    {
        foreach (var image in doc.Images.Values)
        {
            image.ClassId = MapClassId(image.ClassId, mapping);
            if (image.ClassId == 0)
                image.Status = ClassificationImageStatus.Unlabeled;
            foreach (var view in image.Views.Values)
            {
                view.ClassId = MapClassId(view.ClassId, mapping);
                if (view.ClassId == 0)
                    view.Status = ClassificationImageStatus.Unlabeled;
            }
        }
    }

    private void RemapDetectAnnotations(OpenProjectState project, DetectionAnnotationDocument doc, List<FlowTemplateClassMapEntry> mapping)
    {
        foreach (var image in doc.Images.Values)
        {
            foreach (var view in image.Views.Values)
            {
                int width = view.Width > 0 ? view.Width : 1;
                int height = view.Height > 0 ? view.Height : 1;
                var boxes = _session.Detections.LoadBoxes(project.RootPath, doc.NodeId, image.ImageId, view.ViewId);
                if (boxes.Count == 0)
                    boxes = view.Boxes.Select(b => b.Clone()).ToList();
                foreach (var box in boxes)
                    box.ClassId = MapClassId(box.ClassId, mapping);
                boxes.RemoveAll(b => b.ClassId == 0);
                var ignore = _session.Detections.LoadIgnore(project.RootPath, doc.NodeId, image.ImageId, view.ViewId, width, height);
                _session.Detections.SaveView(project.RootPath, doc, image.ImageId, view.ViewId, width, height, boxes, ignore);
            }
        }
    }

    private void RemapSegmentMasks(OpenProjectState project, SegmentationAnnotationDocument doc, List<FlowTemplateClassMapEntry> mapping)
    {
        foreach (var image in doc.Images.Values)
        {
            foreach (var view in image.Views.Values)
            {
                int width = view.Width > 0 ? view.Width : 1;
                int height = view.Height > 0 ? view.Height : 1;
                var canvas = _session.Segmentations.LoadCanvas(project.RootPath, doc.NodeId, image.ImageId, view.ViewId, width, height);
                FlowTemplateClassGuard.RemapDefectMask(canvas.Defect, mapping);
                _session.Segmentations.SaveCanvas(project.RootPath, doc, image.ImageId, view.ViewId, canvas);
            }
        }
    }

    private static bool HasSegmentAnnotations(string projectRoot, string nodeId)
    {
        var dir = SegmentationService.NodeDir(projectRoot, nodeId);
        if (!Directory.Exists(dir))
            return false;
        var masks = Path.Combine(dir, "masks");
        if (Directory.Exists(masks) && Directory.GetFiles(masks, "*", SearchOption.AllDirectories).Length > 0)
            return true;
        var path = SegmentationService.DocumentPath(projectRoot, nodeId);
        if (!File.Exists(path))
            return false;
        try
        {
            var doc = JsonFileStore.Read<SegmentationAnnotationDocument>(path, "分割標注檔");
            return doc.Images.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private bool HasClassifyAnnotations(OpenProjectState project, string nodeId)
    {
        try { return _session.Classifications.LoadOrCreate(project, nodeId).Images.Count > 0; }
        catch { return false; }
    }

    private bool HasDetectAnnotations(OpenProjectState project, string nodeId)
    {
        try { return _session.Detections.LoadOrCreate(project, nodeId).Images.Count > 0; }
        catch { return false; }
    }

    private static FlowTemplateClassConflict MakeConflict(
        FlowNodeRecord node,
        IEnumerable<(byte Id, string Name)> existing,
        IEnumerable<(byte Id, string Name)> template)
    {
        var existingList = existing.ToList();
        var templateList = template.ToList();
        return new FlowTemplateClassConflict
        {
            NodeId = node.Id,
            NodeDisplayName = node.DisplayName,
            TypeId = node.TypeId,
            ExistingClasses = existingList.Select(c => c.Id + ":" + c.Name).ToList(),
            TemplateClasses = templateList.Select(c => c.Id + ":" + c.Name).ToList(),
            SuggestedMapping = existingList.Select(old =>
            {
                var hit = templateList.FirstOrDefault(t => string.Equals(t.Name, old.Name, StringComparison.OrdinalIgnoreCase));
                return new FlowTemplateClassMapEntry
                {
                    OldId = old.Id,
                    OldName = old.Name,
                    NewId = hit.Id,
                    NewName = string.IsNullOrWhiteSpace(hit.Name) ? "背景" : hit.Name
                };
            }).ToList()
        };
    }

    private static string? MatchExistingNode(FlowDocument? existing, FlowNodeRecord templateNode, HashSet<string> used)
    {
        if (existing is null)
            return null;

        var byName = existing.Nodes.FirstOrDefault(n =>
            !used.Contains(n.Id) &&
            string.Equals(n.TypeId, templateNode.TypeId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(n.DisplayName, templateNode.DisplayName, StringComparison.OrdinalIgnoreCase));
        if (byName is not null)
            return byName.Id;

        if (templateNode.Role is { } role)
        {
            var byRole = existing.Nodes.FirstOrDefault(n =>
                !used.Contains(n.Id) &&
                string.Equals(n.TypeId, templateNode.TypeId, StringComparison.OrdinalIgnoreCase) &&
                n.Role == role);
            if (byRole is not null)
                return byRole.Id;
        }

        var sameTypeExisting = existing.Nodes.Where(n =>
            !used.Contains(n.Id) &&
            string.Equals(n.TypeId, templateNode.TypeId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (sameTypeExisting.Count == 1)
            return sameTypeExisting[0].Id;

        return null;
    }

    private static string LastBackupPointerPath(string projectRoot) =>
        Path.Combine(projectRoot, "temp", "template-last-backup.txt");

    private static void RememberLastBackup(string projectRoot, string backupPath)
    {
        Directory.CreateDirectory(Path.Combine(projectRoot, "temp"));
        File.WriteAllText(LastBackupPointerPath(projectRoot), backupPath);
    }

    private static void RestoreDirOrFile(string source, string dest)
    {
        if (!File.Exists(source))
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.Copy(source, dest, overwrite: true);
    }

    private static void ReplaceDir(string source, string dest)
    {
        if (Directory.Exists(dest))
            Directory.Delete(dest, recursive: true);
        if (Directory.Exists(source))
            CopyDirIfExists(source, dest);
    }

    private static void StripForbiddenPayload(FlowTemplateDocument doc)
    {
        foreach (var settings in doc.Nodes.Values)
        {
            if (settings.SegmentTrain is not null)
                settings.SegmentTrain.PretrainedModelPath = null;
            if (settings.ClassifyTrain is not null)
                settings.ClassifyTrain.PretrainedModelPath = null;
            if (settings.DetectTrain is not null)
                settings.DetectTrain.PretrainedModelPath = null;
            if (settings.UnsuperSegTrain is not null)
            {
                settings.UnsuperSegTrain.PretrainedModelPath = null;
                if (settings.UnsuperSegTrain.EfficientAd is not null)
                    settings.UnsuperSegTrain.EfficientAd.TeacherWeightsPath = null;
                if (settings.UnsuperSegTrain.PatchCore is not null)
                    settings.UnsuperSegTrain.PatchCore.BackboneWeightsPath = null;
            }
        }
    }

    private static List<FlowTemplateExternalWeightHint> CollectExternalWeightHints(FlowTemplateDocument doc, bool checkDisk)
    {
        var hints = new List<FlowTemplateExternalWeightHint>();
        foreach (var node in doc.Flow.Nodes)
        {
            if (!doc.Nodes.TryGetValue(node.Id, out var settings) || settings is null)
                continue;

            if (settings.UnsuperSegTrain?.ModelMode == UnsupervisedSegModelMode.EfficientAd)
            {
                var cfg = settings.UnsuperSegTrain.EfficientAd ?? new EfficientAdConfig();
                bool missing = !checkDisk || EfficientAdSupport.FindTeacher(cfg) is null;
                if (missing)
                {
                    hints.Add(new FlowTemplateExternalWeightHint
                    {
                        Kind = "efficientad",
                        NodeDisplayName = node.DisplayName,
                        Message = checkDisk
                            ? EfficientAdSupport.MissingTeacherMessage(cfg)
                            : "EfficientAD 需要外部 teacher 權重。"
                    });
                }
            }

            if (settings.DetectTrain is not null)
            {
                var status = YoloWeightCatalog.Probe(settings.DetectTrain.Architecture);
                if (YoloWeightCatalog.SpecFor(settings.DetectTrain.Architecture) is not null && (!checkDisk || !status.Ready))
                {
                    hints.Add(new FlowTemplateExternalWeightHint
                    {
                        Kind = "yolo11",
                        NodeDisplayName = node.DisplayName,
                        Message = checkDisk ? status.Message : "YOLO11 需要外部官方權重與 TorchScript。"
                    });
                }
            }
        }

        return hints;
    }

    private static IEnumerable<FlowNodeRecord> OrderedNodes(FlowDocument flow)
    {
        var (ok, order, _) = FlowGraph.TopologicalSort(flow);
        if (!ok)
            return flow.Nodes;
        return order.Select(id => FlowGraph.FindNode(flow, id)!).Where(n => n is not null);
    }

    private static string BuildFlowChart(FlowTemplateDocument template)
    {
        var parts = new List<string>();
        foreach (var node in OrderedNodes(template.Flow))
        {
            if (string.Equals(node.TypeId, ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase))
                continue;
            parts.Add(node.DisplayName);
        }

        var judge = template.Flow.Nodes.FirstOrDefault(n => n.TypeId == ToolRegistry.IntegrationTypeId);
        if (judge is not null)
            parts.Add(judge.DisplayName);
        return string.Join(" → ", parts);
    }

    private static IEnumerable<string> DescribeNode(FlowNodeRecord node, FlowTemplateNodeSettings? settings)
    {
        if (settings?.SegmentTrain is { } st)
        {
            yield return $"通道：{(st.ChannelMode == ChannelMode.Grayscale ? "灰階 1ch" : "彩色 RGB")}，架構 {st.Architecture}，輸入 {st.CustomInputWidth ?? 0}×{st.CustomInputHeight ?? 0}（0 表示依精度等級）";
            yield return $"訓練：epoch {st.Epochs}，學習率 {st.LearningRate}，batch {st.BatchSize}，loss {st.LossMode}，類別權重 {SegmentationClassWeightModeHelper.ToWireName(st.ClassWeightMode)}";
            yield return $"裝置：訓練 {st.DeviceMode}／推論 {settings.SegmentInfer?.DeviceMode}，CPU 執行緒 {st.CpuThreads}，像素門檻 {settings.SegmentInfer?.PixelThreshold}，判定 {settings.SegmentInfer?.LabelDecisionMode}";
            if (settings.SegmentLabels is { Count: > 0 })
                yield return "類別：" + string.Join("、", settings.SegmentLabels.Select(c => c.Name + " " + c.Color));
        }

        if (settings?.ClassifyTrain is { } ct)
        {
            yield return $"通道：{(ct.ChannelMode == ChannelMode.Grayscale ? "灰階 1ch" : "彩色 RGB")}，架構 {ct.Architecture}，輸入 {ct.InputWidth}×{ct.InputHeight}";
            yield return $"訓練：epoch {ct.Epochs}，batch {ct.BatchSize}，裝置 {ct.DeviceMode}，CPU 執行緒 {ct.CpuThreads}";
        }

        if (settings?.DetectTrain is { } dt)
        {
            yield return $"通道：{(dt.ChannelMode == ChannelMode.Grayscale ? "灰階 1ch" : "彩色 RGB")}，架構 {dt.Architecture}，最長邊 {dt.MaxSide}";
            yield return $"訓練：epoch {dt.Epochs}，batch {dt.BatchSize}，裝置 {dt.DeviceMode}，CPU 執行緒 {dt.CpuThreads}，分數門檻 {settings.DetectInfer?.ConfidenceThreshold}";
        }

        if (settings?.UnsuperSegTrain is { } ut)
        {
            yield return $"模式 {ut.ModelMode}，通道 {(ut.ChannelMode == ChannelMode.Grayscale ? "灰階 1ch" : "彩色 RGB")}，epoch {ut.Epochs}，batch {ut.BatchSize}";
            if (ut.EfficientAd is { } ead)
                yield return $"EfficientAD：尺寸 {ead.ModelSize}，輸入 {(ead.InputWidth <= 0 ? 256 : ead.InputWidth)}×{(ead.InputHeight <= 0 ? 256 : ead.InputHeight)}";
            yield return $"推論：裝置 {settings.UnsuperSegInfer?.DeviceMode}，像素門檻 {settings.UnsuperSegInfer?.PixelThreshold}，CPU 執行緒 {settings.UnsuperSegInfer?.CpuThreads}";
        }

        if (settings?.View is { } view)
        {
            var crop = view.DynamicCrop ?? new ViewDynamicCropSettings();
            yield return $"動態裁切：{(crop.Enabled == true ? "開啟" : crop.Enabled == false ? "關閉" : "自動")}，旋轉 {(crop.EnableRotation ? "開啟" : "關閉")}，外擴 {crop.Padding}";
        }

        if (settings?.Judgment is { } judge)
        {
            yield return "判定模式：" + judge.Mode + "，類別 " + string.Join("、", judge.Classes.Select(c => c.Name));
        }

        if (node.Role is { } role)
            yield return "節點角色：" + (role == FlowNodeRole.LocateTarget ? "定位目標" : "找缺陷");
    }
}
