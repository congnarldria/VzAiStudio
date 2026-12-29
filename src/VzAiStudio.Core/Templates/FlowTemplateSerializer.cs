using System.Text.Json;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.Templates;

/// <summary>流程模板 JSON 讀寫與舊版 schema 升級。</summary>
public static class FlowTemplateSerializer
{
    public static string Serialize(FlowTemplateDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Normalize(document);
        document.Format = StudioFormat.FlowTemplateFormatId;
        document.SchemaVersion = FlowTemplateSchema.CurrentVersion;
        return JsonSerializer.Serialize(document, JsonFileStore.Options);
    }

    public static FlowTemplateDocument Deserialize(string json, string roleName = "流程模板")
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new StudioException($"{roleName}是空檔，內容已損毀。");

        FlowTemplateDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<FlowTemplateDocument>(json, JsonFileStore.Options);
        }
        catch (JsonException ex)
        {
            throw new StudioException($"{roleName} JSON 已損毀，無法解析。\n{ex.Message}", ex);
        }

        if (document is null)
            throw new StudioException($"{roleName}內容無效。");

        UpgradeAndNormalize(document, roleName);
        return document;
    }

    public static FlowTemplateDocument ReadFile(string path)
    {
        if (!File.Exists(path))
            throw new StudioException($"找不到流程模板：{path}");
        string json;
        try { json = File.ReadAllText(path); }
        catch (Exception ex) { throw new StudioException($"無法讀取流程模板：{path}\n{ex.Message}", ex); }
        return Deserialize(json, "流程模板");
    }

    public static void WriteFile(string path, FlowTemplateDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var json = Serialize(document);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        var temp = path + ".tmp";
        File.WriteAllText(temp, json);
        File.Copy(temp, path, overwrite: true);
        File.Delete(temp);
    }

    public static FlowTemplateDocument Clone(FlowTemplateDocument document) =>
        Deserialize(Serialize(document));

    /// <summary>把參數物件序列化後再讀回，供往返比對。</summary>
    public static string CanonicalJson(FlowTemplateDocument document) => Serialize(Clone(document));

    public static void UpgradeAndNormalize(FlowTemplateDocument document, string roleName)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!string.IsNullOrWhiteSpace(document.Format) &&
            !string.Equals(document.Format, StudioFormat.FlowTemplateFormatId, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(document.Format, "vztemplate", StringComparison.OrdinalIgnoreCase))
        {
            throw new StudioException($"{roleName}格式不符：{document.Format}");
        }

        if (document.SchemaVersion > FlowTemplateSchema.CurrentVersion)
            throw new StudioException($"{roleName}的 schema 版本 {document.SchemaVersion} 高於目前程式可讀的 {FlowTemplateSchema.CurrentVersion}。");

        // schema 0 或缺少版本欄位：補上預設預熱、節點字典與流程格式。
        if (document.SchemaVersion < FlowTemplateSchema.CurrentVersion)
            document.SchemaVersion = FlowTemplateSchema.CurrentVersion;

        Normalize(document);
    }

    public static void Normalize(FlowTemplateDocument document)
    {
        document.Format = StudioFormat.FlowTemplateFormatId;
        document.Id = string.IsNullOrWhiteSpace(document.Id) ? Guid.NewGuid().ToString("N") : document.Id.Trim();
        document.Name = string.IsNullOrWhiteSpace(document.Name) ? "未命名模板" : document.Name.Trim();
        document.Description ??= "";
        document.Flow ??= FlowGraph.CreateDefault();
        FlowGraph.Normalize(document.Flow);
        document.Nodes ??= new Dictionary<string, FlowTemplateNodeSettings>(StringComparer.OrdinalIgnoreCase);
        document.Warmup ??= new FlowTemplateWarmupSettings();
        document.Warmup.Clamp();
        document.ExternalWeights ??= new List<FlowTemplateExternalWeightHint>();
        if (document.CreatedUtc == default)
            document.CreatedUtc = DateTimeOffset.UtcNow;
        if (document.ModifiedUtc == default)
            document.ModifiedUtc = document.CreatedUtc;

        foreach (var node in document.Flow.Nodes)
        {
            if (!document.Nodes.TryGetValue(node.Id, out var settings) || settings is null)
            {
                document.Nodes[node.Id] = new FlowTemplateNodeSettings { TypeId = node.TypeId };
                continue;
            }

            settings.TypeId = string.IsNullOrWhiteSpace(settings.TypeId) ? node.TypeId : settings.TypeId;
            settings.SegmentTrain?.Clamp();
            settings.SegmentInfer?.Clamp();
            settings.ClassifyTrain?.Clamp();
            settings.ClassifyInfer?.Clamp();
            settings.DetectTrain?.Clamp();
            settings.DetectInfer?.Clamp();
            settings.UnsuperSegTrain?.Clamp();
            settings.UnsuperSegInfer?.Clamp();
            settings.View ??= node.TypeId == ToolRegistry.ViewConverterTypeId ? new FlowTemplateViewSettings() : null;
        }
    }
}
