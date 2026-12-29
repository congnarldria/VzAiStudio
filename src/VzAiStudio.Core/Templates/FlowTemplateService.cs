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
            "既有圖片、圖庫清單與標註檔不會刪除。"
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

    public FlowTemplateApplyResult Apply(OpenProjectState project, FlowTemplateDocument template, bool backupExisting)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(template);
        FlowTemplateSerializer.Normalize(template);

        string? backupPath = null;
        try
        {
            if (backupExisting)
                backupPath = BackupProjectStructure(project);

            var remapped = RemapIds(template);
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
                ApplyNode(project, node, settings ?? new FlowTemplateNodeSettings { TypeId = node.TypeId });
            }

            ProjectWarmupStore.Save(project.RootPath, remapped.Warmup);
            var warnings = CollectExternalWeightHints(remapped, checkDisk: true)
                .Select(h => h.Message)
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .Distinct()
                .ToList();

            var message = $"已套用模板「{template.Name}」。";
            if (!string.IsNullOrWhiteSpace(backupPath))
                message += " 已自動備份到：" + backupPath;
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

    private void ApplyNode(OpenProjectState project, FlowNodeRecord node, FlowTemplateNodeSettings settings)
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
                WriteSegmentPalette(project, node.Id, settings.SegmentLabels);
                break;
            case "classify":
                var clsTrain = settings.ClassifyTrain ?? new ClassificationTrainConfig();
                clsTrain.PretrainedModelPath = null;
                clsTrain.Clamp();
                _session.ClassificationTraining.SaveTrain(project.RootPath, node.Id, clsTrain);
                var clsInfer = settings.ClassifyInfer ?? new ClassificationInferConfig();
                clsInfer.Clamp();
                _session.ClassificationTraining.SaveInfer(project.RootPath, node.Id, clsInfer);
                WriteClassifyPalette(project, node.Id, settings.ClassifyLabels);
                break;
            case "detection":
                var detTrain = settings.DetectTrain ?? new DetectionTrainConfig();
                detTrain.PretrainedModelPath = null;
                detTrain.Clamp();
                _session.DetectionTraining.SaveTrain(project.RootPath, node.Id, detTrain);
                var detInfer = settings.DetectInfer ?? new DetectionInferConfig();
                detInfer.Clamp();
                _session.DetectionTraining.SaveThresholds(project.RootPath, node.Id, detInfer);
                WriteDetectPalette(project, node.Id, settings.DetectLabels);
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

    private static FlowTemplateDocument RemapIds(FlowTemplateDocument template)
    {
        var clone = template.Clone();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in clone.Flow.Nodes)
        {
            var next = Guid.NewGuid().ToString("N");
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
        CopyDirIfExists(Path.Combine(project.RootPath, StudioFormat.LabelsFolderName), Path.Combine(dest, StudioFormat.LabelsFolderName));
        _session.Logs.Info("套用模板前已備份工程結構：" + dest);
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

    private void WriteSegmentPalette(OpenProjectState project, string nodeId, List<LabelClass>? labels)
    {
        var doc = _session.Segmentations.LoadOrCreate(project, nodeId);
        if (labels is { Count: > 0 })
        {
            doc.Palette.Classes = labels.Select(c => c.Clone()).ToList();
            doc.Palette.DefaultLabelId = doc.Palette.Classes[0].Id;
            doc.Palette.SelectedLabelId = doc.Palette.DefaultLabelId;
        }

        // 只改類別名稱與顏色，既有影像標註紀錄全部保留。
        _session.Segmentations.SaveDocument(project.RootPath, doc);
    }

    private void WriteClassifyPalette(OpenProjectState project, string nodeId, List<ClassificationLabelClass>? labels)
    {
        var doc = _session.Classifications.LoadOrCreate(project, nodeId);
        if (labels is { Count: > 0 })
        {
            doc.Palette.Classes = labels.Select(c => new ClassificationLabelClass { Id = c.Id, Name = c.Name, Color = c.Color, Visible = c.Visible }).ToList();
            doc.Palette.DefaultLabelId = doc.Palette.Classes[0].Id;
            doc.Palette.SelectedLabelId = doc.Palette.DefaultLabelId;
        }

        _session.Classifications.SaveDocument(project.RootPath, doc);
    }

    private void WriteDetectPalette(OpenProjectState project, string nodeId, List<DetectionLabelClass>? labels)
    {
        var doc = _session.Detections.LoadOrCreate(project, nodeId);
        if (labels is { Count: > 0 })
        {
            doc.Palette.Classes = labels.Select(c => new DetectionLabelClass { Id = c.Id, Name = c.Name, Color = c.Color, Visible = c.Visible }).ToList();
            doc.Palette.DefaultLabelId = doc.Palette.Classes[0].Id;
            doc.Palette.SelectedLabelId = doc.Palette.DefaultLabelId;
        }

        _session.Detections.SaveDocument(project.RootPath, doc);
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
