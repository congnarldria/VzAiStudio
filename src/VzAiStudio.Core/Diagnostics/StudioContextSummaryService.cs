using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Diagnostics;

/// <summary>
/// 圖庫影像內容與流程節點內容的唯讀摘要。
/// 全部從專案實際檔案（catalog、split.json、labels、models、judgments）讀取，不產生假資料。
/// </summary>
public static class StudioContextSummaryService
{
    private static readonly HashSet<string> TrainableTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "segment", "detection", "classify", "location", "assembly-check", "ocr",
        "unsuper-segment", "unsuper-classify", "vlm-detection"
    };

    public static bool IsTrainableNode(string? typeId) =>
        !string.IsNullOrWhiteSpace(typeId) && TrainableTypes.Contains(typeId);

    /// <summary>模型檔所在目錄：models\節點ID。</summary>
    public static string ModelNodeDir(string projectRoot, string nodeId) =>
        Path.Combine(projectRoot, StudioFormat.ModelsFolderName, nodeId);

    /// <summary>標注檔所在目錄：labels\節點ID。</summary>
    public static string LabelNodeDir(string projectRoot, string nodeId) =>
        Path.Combine(projectRoot, StudioFormat.LabelsFolderName, nodeId);

    public static DatasetSplitSnapshot LoadSplit(string projectRoot, string nodeId)
    {
        var path = Path.Combine(ModelNodeDir(projectRoot, nodeId), StudioFormat.SplitFileName);
        var snapshot = new DatasetSplitSnapshot { Path = path, Exists = File.Exists(path) };
        if (!snapshot.Exists)
            return snapshot;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            snapshot.TrainImageIds = ReadIds(doc.RootElement, "trainImageIds");
            snapshot.TestImageIds = ReadIds(doc.RootElement, "testImageIds");
            if (doc.RootElement.TryGetProperty("trainRatio", out var ratio) && ratio.ValueKind == JsonValueKind.Number)
                snapshot.TrainRatio = ratio.GetDouble();
        }
        catch (Exception ex)
        {
            snapshot.Error = "讀取資料劃分失敗：" + ex.Message;
        }

        return snapshot;
    }

    private static List<string> ReadIds(JsonElement root, string name)
    {
        var list = new List<string>();
        if (root.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var id = item.GetString();
                    if (!string.IsNullOrWhiteSpace(id))
                        list.Add(id);
                }
            }
        }

        return list;
    }

    /// <summary>把指定影像設為訓練集或測試集，直接改寫該節點的 split.json。</summary>
    public static string AssignSplit(string projectRoot, string nodeId, IReadOnlyList<string> imageIds, bool toTrain)
    {
        var dir = ModelNodeDir(projectRoot, nodeId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, StudioFormat.SplitFileName);
        Training.DatasetSplitDocument split;
        if (File.Exists(path))
        {
            split = IO.JsonFileStore.Read<Training.DatasetSplitDocument>(path, "資料劃分檔");
            split.TrainImageIds ??= [];
            split.TestImageIds ??= [];
            split.RecommendedImageIds ??= [];
        }
        else
        {
            split = new Training.DatasetSplitDocument { NodeId = nodeId };
        }

        int changed = 0;
        foreach (var id in imageIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (toTrain)
            {
                split.TestImageIds.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
                if (!split.TrainImageIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    split.TrainImageIds.Add(id);
                    changed++;
                }
            }
            else
            {
                split.TrainImageIds.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
                if (!split.TestImageIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    split.TestImageIds.Add(id);
                    changed++;
                }
            }
        }

        split.NodeId = nodeId;
        split.TrainCount = split.TrainImageIds.Count;
        split.Format = StudioFormat.SplitFormatId;
        IO.JsonFileStore.Write(path, split);
        var target = toTrain ? "訓練集" : "測試集";
        return $"已將 {imageIds.Count} 張影像設為「{target}」（新加入 {changed} 張）。目前訓練集 {split.TrainImageIds.Count} 張、測試集 {split.TestImageIds.Count} 張。";
    }

    /// <summary>以指定訓練集比例重新劃分（依圖庫順序），並寫回 split.json。</summary>
    public static string ApplyTrainRatio(string projectRoot, string nodeId, IReadOnlyList<string> orderedImageIds, double trainRatio)
    {
        var split = Training.DatasetSplitService.SplitByRatio(orderedImageIds, trainRatio, nodeId);
        split.NodeId = nodeId;
        split.Format = StudioFormat.SplitFormatId;
        var dir = ModelNodeDir(projectRoot, nodeId);
        Directory.CreateDirectory(dir);
        IO.JsonFileStore.Write(Path.Combine(dir, StudioFormat.SplitFileName), split);
        return $"已依訓練比例 {trainRatio:P0} 重新劃分：訓練集 {split.TrainImageIds.Count} 張、測試集 {split.TestImageIds.Count} 張。";
    }

    /// <summary>依勾選清單覆寫訓練集；未勾選者歸入測試集。</summary>
    public static string SaveCheckedTrainSet(string projectRoot, string nodeId, IReadOnlyList<string> allImageIds, IReadOnlyCollection<string> checkedTrainIds)
    {
        var train = new HashSet<string>(checkedTrainIds, StringComparer.OrdinalIgnoreCase);
        var split = LoadSplitDocument(projectRoot, nodeId);
        split.TrainImageIds = allImageIds.Where(train.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        split.TestImageIds = allImageIds.Where(id => !train.Contains(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        split.TrainCount = split.TrainImageIds.Count;
        split.NodeId = nodeId;
        split.Format = StudioFormat.SplitFormatId;
        var dir = ModelNodeDir(projectRoot, nodeId);
        Directory.CreateDirectory(dir);
        IO.JsonFileStore.Write(Path.Combine(dir, StudioFormat.SplitFileName), split);
        return $"已保存訓練集勾選：訓練集 {split.TrainImageIds.Count} 張、測試集 {split.TestImageIds.Count} 張。";
    }

    private static Training.DatasetSplitDocument LoadSplitDocument(string projectRoot, string nodeId)
    {
        var path = Path.Combine(ModelNodeDir(projectRoot, nodeId), StudioFormat.SplitFileName);
        if (!File.Exists(path))
            return new Training.DatasetSplitDocument { NodeId = nodeId };
        var doc = IO.JsonFileStore.Read<Training.DatasetSplitDocument>(path, "資料劃分檔");
        doc.TrainImageIds ??= [];
        doc.TestImageIds ??= [];
        doc.RecommendedImageIds ??= [];
        return doc;
    }

    public static string DescribeImage(
        OpenProjectState project,
        ProjectImageRecord record,
        string fullPath,
        string? currentNodeId,
        string? pixelFormatHint = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"檔名：{record.FileName}");
        sb.AppendLine($"完整路徑：{fullPath}");
        sb.AppendLine($"影像識別碼：{record.Id}");

        int width = record.Width;
        int height = record.Height;
        string channels = "無法讀取";
        string format = string.IsNullOrWhiteSpace(pixelFormatHint) || pixelFormatHint == "--" ? "未知" : pixelFormatHint;
        if (File.Exists(fullPath))
        {
            try
            {
                var decoded = StudioImageCodec.DecodeFile(fullPath);
                if (decoded.Width > 0) width = decoded.Width;
                if (decoded.Height > 0) height = decoded.Height;
                channels = decoded.Channels.ToString();
                if (format == "未知")
                    format = decoded.Channels == 1 ? "灰階（1 通道）" : decoded.Channels == 3 ? "彩色（3 通道）" : $"{decoded.Channels} 通道";
            }
            catch (Exception ex)
            {
                channels = "無法解碼：" + ex.Message;
            }
        }
        else
        {
            channels = "缺檔";
        }

        sb.AppendLine($"解析度：{(width > 0 && height > 0 ? $"{width} × {height}" : "尚未讀取")}");
        sb.AppendLine($"通道數：{channels}");
        sb.AppendLine($"像素格式：{format}");
        long size = record.FileSizeBytes;
        if (File.Exists(fullPath))
        {
            try { size = new FileInfo(fullPath).Length; } catch { /* 保留清單記錄的大小 */ }
        }
        sb.AppendLine($"檔案大小：{FormatSize(size)}（{size} 位元組）");
        sb.AppendLine($"缺檔：{(record.IsMissing || !File.Exists(fullPath) ? "是" : "否")}");

        sb.AppendLine();
        sb.AppendLine("所屬訓練集／測試集：");
        var trainable = project.Flow.Nodes.Where(n => IsTrainableNode(n.TypeId)).ToList();
        if (trainable.Count == 0)
        {
            sb.AppendLine("  （流程中沒有可劃分資料的訓練節點）");
        }
        else
        {
            foreach (var node in trainable)
            {
                var split = LoadSplit(project.RootPath, node.Id);
                string membership;
                if (!split.Exists)
                    membership = "尚未建立資料劃分";
                else if (split.TrainImageIds.Contains(record.Id, StringComparer.OrdinalIgnoreCase))
                    membership = "訓練集";
                else if (split.TestImageIds.Contains(record.Id, StringComparer.OrdinalIgnoreCase))
                    membership = "測試集";
                else
                    membership = "未劃分";
                if (!string.IsNullOrWhiteSpace(split.Error))
                    membership = split.Error;
                sb.AppendLine($"  {node.DisplayName}（{node.Id}）：{membership}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("目前節點標注狀態：");
        var current = FlowGraph.FindNode(project.Flow, currentNodeId);
        var labelNodes = project.Flow.Nodes.Where(n => n.TypeId is not ToolRegistry.InputTypeId and not ToolRegistry.ViewConverterTypeId and not ToolRegistry.IntegrationTypeId).ToList();
        if (current is not null && labelNodes.Any(n => string.Equals(n.Id, current.Id, StringComparison.OrdinalIgnoreCase)))
            sb.AppendLine("  " + DescribeAnnotation(project.RootPath, current, record.Id));
        else if (labelNodes.Count == 0)
            sb.AppendLine("  （流程中沒有標注節點）");
        else
        {
            foreach (var node in labelNodes)
                sb.AppendLine("  " + DescribeAnnotation(project.RootPath, node, record.Id));
        }

        sb.AppendLine();
        sb.AppendLine("綜合判定結果：" + FormatJudgment(record.JudgmentStatus));
        foreach (var judge in project.Flow.Nodes.Where(n => string.Equals(n.TypeId, ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase)))
        {
            var path = Path.Combine(project.RootPath, StudioFormat.JudgmentsFolderName, judge.Id + StudioFormat.JudgmentFileSuffix);
            sb.AppendLine($"  判定節點：{judge.DisplayName}（{judge.Id}），判定檔{(File.Exists(path) ? "存在" : "尚未建立")}");
        }

        return sb.ToString().TrimEnd();
    }

    private static string FormatJudgment(JudgmentStatus status) => status switch
    {
        JudgmentStatus.Ok => "OK",
        JudgmentStatus.Ng => "NG",
        _ => "未判定"
    };

    private static string DescribeAnnotation(string projectRoot, FlowNodeRecord node, string imageId)
    {
        var dir = LabelNodeDir(projectRoot, node.Id);
        if (!Directory.Exists(dir))
            return $"{node.DisplayName}（{node.Id}）：尚無標注資料";

        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    continue;
                if (!doc.RootElement.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Object)
                    continue;
                if (images.TryGetProperty(imageId, out var image))
                {
                    var status = image.TryGetProperty("status", out var st) ? st.ToString() : "";
                    return $"{node.DisplayName}（{node.Id}）：{TranslateAnnotationStatus(status)}";
                }
            }
            catch
            {
                // 單一標注文件讀取失敗時改看其他檔案或遮罩目錄。
            }
        }

        var maskDir = Path.Combine(dir, "masks", imageId);
        if (Directory.Exists(maskDir) && Directory.EnumerateFiles(maskDir).Any())
            return $"{node.DisplayName}（{node.Id}）：已有標注遮罩檔";
        var boxDir = Path.Combine(dir, "boxes", imageId);
        if (Directory.Exists(boxDir) && Directory.EnumerateFiles(boxDir).Any())
            return $"{node.DisplayName}（{node.Id}）：已有檢測框標注";
        return $"{node.DisplayName}（{node.Id}）：未標注";
    }

    private static string TranslateAnnotationStatus(string status) => status switch
    {
        "Ng" => "已標注（NG）",
        "Ok" => "已標注（OK）",
        "Labeled" => "已標注",
        "Unlabeled" or "" => "未標注",
        _ => status
    };

    public static string DescribeNode(OpenProjectState project, FlowDocument flow, string nodeId)
    {
        var node = FlowGraph.FindNode(flow, nodeId);
        if (node is null)
            return "找不到節點：" + nodeId;

        var typeName = ToolRegistry.TryGet(node.TypeId, out var descriptor) ? descriptor.DisplayName : node.TypeId;
        var sb = new StringBuilder();
        sb.AppendLine($"顯示名稱：{node.DisplayName}");
        sb.AppendLine($"節點 ID：{node.Id}");
        sb.AppendLine($"節點類型：{typeName}（{node.TypeId}）");
        sb.AppendLine($"啟用狀態：{(node.Enabled ? "啟用" : "停用（Bypass）")}");
        if (!string.IsNullOrWhiteSpace(node.Notes))
            sb.AppendLine($"備註：{node.Notes}");

        var upstream = FlowGraph.Incoming(flow, node.Id)
            .Select(e => FlowGraph.FindNode(flow, e.FromNodeId))
            .Where(n => n is not null)
            .Select(n => $"{n!.DisplayName}（{n.Id}）")
            .ToList();
        var downstream = FlowGraph.Outgoing(flow, node.Id)
            .Select(e => FlowGraph.FindNode(flow, e.ToNodeId))
            .Where(n => n is not null)
            .Select(n => $"{n!.DisplayName}（{n.Id}）")
            .ToList();
        sb.AppendLine("上游節點：" + (upstream.Count == 0 ? "（無）" : string.Join("、", upstream)));
        sb.AppendLine("下游節點：" + (downstream.Count == 0 ? "（無）" : string.Join("、", downstream)));

        var modelDir = ModelNodeDir(project.RootPath, node.Id);
        sb.AppendLine();
        sb.AppendLine($"模型目錄：{modelDir}");
        if (Directory.Exists(modelDir))
        {
            var models = Directory.EnumerateFiles(modelDir)
                .Where(f => f.EndsWith(".pt", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(f).Equals(StudioFormat.ModelMetaFileName, StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetFileName)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList();
            sb.AppendLine("模型檔案：" + (models.Count == 0 ? "（無）" : string.Join("、", models)));
        }
        else
        {
            sb.AppendLine("模型檔案：（尚無模型目錄）");
        }

        var labelDir = LabelNodeDir(project.RootPath, node.Id);
        sb.AppendLine($"標注目錄：{labelDir}");
        if (Directory.Exists(labelDir))
        {
            int annotated = CountAnnotatedImages(labelDir);
            sb.AppendLine($"已標注影像數：{annotated}");
        }
        else
        {
            sb.AppendLine("已標注影像數：0（尚無標注目錄）");
        }

        if (string.Equals(node.TypeId, ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase))
        {
            var judge = Path.Combine(project.RootPath, StudioFormat.JudgmentsFolderName, node.Id + StudioFormat.JudgmentFileSuffix);
            sb.AppendLine($"判定檔：{(File.Exists(judge) ? judge : "尚未建立")}");
        }

        if (IsTrainableNode(node.TypeId))
        {
            var split = LoadSplit(project.RootPath, node.Id);
            sb.AppendLine();
            if (!split.Exists)
                sb.AppendLine("訓練集：尚未建立資料劃分");
            else if (!string.IsNullOrWhiteSpace(split.Error))
                sb.AppendLine(split.Error);
            else
            {
                sb.AppendLine($"訓練集：{split.TrainImageIds.Count} 張");
                sb.AppendLine($"測試集：{split.TestImageIds.Count} 張");
                sb.AppendLine($"訓練比例設定：{split.TrainRatio:P1}");
            }
        }

        sb.AppendLine($"圖庫影像總數：{project.Catalog.Images.Count}");
        return sb.ToString().TrimEnd();
    }

    private static int CountAnnotatedImages(string labelDir)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(labelDir, "*.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("images", out var images) &&
                    images.ValueKind == JsonValueKind.Object)
                {
                    foreach (var image in images.EnumerateObject())
                    {
                        var status = image.Value.ValueKind == JsonValueKind.Object && image.Value.TryGetProperty("status", out var st)
                            ? st.ToString()
                            : "";
                        if (!string.Equals(status, "Unlabeled", StringComparison.OrdinalIgnoreCase))
                            ids.Add(image.Name);
                    }
                }
            }
            catch
            {
                // 略過無法解析的文件。
            }
        }

        foreach (var sub in new[] { "masks", "boxes" })
        {
            var dir = Path.Combine(labelDir, sub);
            if (!Directory.Exists(dir))
                continue;
            foreach (var child in Directory.EnumerateDirectories(dir))
            {
                if (Directory.EnumerateFiles(child).Any())
                    ids.Add(Path.GetFileName(child));
            }
        }

        return ids.Count;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.##} KB";
        return $"{bytes / (1024.0 * 1024.0):0.##} MB";
    }
}

public sealed class DatasetSplitSnapshot
{
    public string Path { get; set; } = "";
    public bool Exists { get; set; }
    public string? Error { get; set; }
    public double TrainRatio { get; set; }
    public List<string> TrainImageIds { get; set; } = new();
    public List<string> TestImageIds { get; set; } = new();
}
