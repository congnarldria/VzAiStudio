using System.Text.Json;
using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.Training;

/// <summary>母模型微調時，通道數或類別數不一致的說明與原生回報解析。</summary>
public static class PartialWeightLoad
{
    /// <summary>預訓練來源的結構摘要；讀不到時各欄為空。</summary>
    public sealed class SourceStructure
    {
        public string Architecture { get; init; } = "";
        public string Backbone { get; init; } = "";
        public double WidthMultiplier { get; init; } = 1.0;
        public string ChannelMode { get; init; } = "";
        public int NumClasses { get; init; }
        public int InputChannels => IsGray(ChannelMode) ? 1 : (string.IsNullOrWhiteSpace(ChannelMode) ? 0 : 3);
    }

    public static bool IsGray(string? channelMode) =>
        string.Equals(channelMode, "Gray", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(channelMode, "Grayscale", StringComparison.OrdinalIgnoreCase);

    /// <summary>讀取 .pt 同資料夾的 model-meta.json；分類與分割共用。</summary>
    public static SourceStructure? TryRead(string? weightsPath)
    {
        if (string.IsNullOrWhiteSpace(weightsPath)) return null;
        try
        {
            var full = Path.GetFullPath(weightsPath.Trim());
            if (!full.EndsWith(".pt", StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return null;
            var dir = Path.GetDirectoryName(full) ?? "";
            var metaPath = Path.Combine(dir, VzAiStudio.Core.Format.StudioFormat.ModelMetaFileName);
            if (!File.Exists(metaPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var r = doc.RootElement;
            return new SourceStructure
            {
                Architecture = ReadString(r, "architecture", "Architecture"),
                Backbone = ReadString(r, "backbone", "Backbone"),
                WidthMultiplier = ReadDouble(r, "widthMultiplier", "WidthMultiplier", 1.0),
                ChannelMode = ReadString(r, "channelMode", "ChannelMode"),
                NumClasses = ReadInt(r, "numClasses", "NumClasses")
            };
        }
        catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>訓練前依中繼資料產生繁中說明；結構可完全對上時回傳空字串以外的對齊說明。</summary>
    public static string DescribeMismatch(SourceStructure? source, string targetChannelMode, int targetNumClasses, string? targetArchitecture = null)
    {
        if (source is null)
            return "讀不到母模型的 model-meta.json。訓練時會盡量載入形狀相符的層，對不上的層重新初始化。";

        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(targetArchitecture) && !string.IsNullOrWhiteSpace(source.Architecture) &&
            !string.Equals(source.Architecture, targetArchitecture, StringComparison.OrdinalIgnoreCase))
            lines.Add($"架構不同：母模型為 {source.Architecture}，目前為 {targetArchitecture}。");

        int srcCh = source.InputChannels;
        int dstCh = IsGray(targetChannelMode) ? 1 : 3;
        if (srcCh > 0 && srcCh != dstCh)
            lines.Add($"輸入通道不同：母模型為 {srcCh} 通道（{source.ChannelMode}），目前為 {dstCh} 通道（{targetChannelMode}）。第一層卷積會依通道轉換，其餘對得上的層照常載入。");

        if (source.NumClasses > 0 && targetNumClasses > 0 && source.NumClasses != targetNumClasses)
            lines.Add($"類別數不同：母模型為 {source.NumClasses}（含背景），目前為 {targetNumClasses}。分類頭／分割輸出層會重新初始化，骨幹能對上的層仍會載入。");

        if (lines.Count == 0)
            return $"母模型結構可對齊（{source.Architecture}／{source.ChannelMode}／{source.NumClasses} 類）。";
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>從原生訓練回傳 JSON 取出部分載入說明。</summary>
    public static string DescribeFromNativeJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.TryGetProperty("partialLoadNote", out var note) && note.ValueKind == JsonValueKind.String)
            {
                var text = note.GetString() ?? "";
                if (r.TryGetProperty("partialLoadSkipped", out var skipped) && skipped.ValueKind == JsonValueKind.Array && skipped.GetArrayLength() > 0)
                {
                    var names = skipped.EnumerateArray().Select(x => x.GetString()).Where(s => !string.IsNullOrWhiteSpace(s)).Take(20);
                    text += Environment.NewLine + "未載入的層：" + string.Join("、", names);
                    if (skipped.GetArrayLength() > 20) text += " 等";
                }
                return text.Trim();
            }
        }
        catch (JsonException) { }
        return "";
    }

    /// <summary>把部分載入說明附加到訓練結果，並寫入 studio.log。</summary>
    public static NativeCallResult AttachToResult(NativeCallResult result, string moduleLabel)
    {
        var note = DescribeFromNativeJson(result.Json);
        if (string.IsNullOrWhiteSpace(note)) return result;
        VzAiStudio.Core.Services.StudioLogService.Default.Info(moduleLabel + "微調：" + note);
        var message = string.IsNullOrWhiteSpace(result.Message) ? note : result.Message.Trim() + Environment.NewLine + note;
        return new NativeCallResult { Success = result.Success, Json = result.Json, Message = message };
    }

    private static string ReadString(JsonElement r, string camel, string pascal)
    {
        if (r.TryGetProperty(camel, out var a) && a.ValueKind == JsonValueKind.String) return a.GetString() ?? "";
        if (r.TryGetProperty(pascal, out var b) && b.ValueKind == JsonValueKind.String) return b.GetString() ?? "";
        return "";
    }

    private static int ReadInt(JsonElement r, string camel, string pascal)
    {
        if (r.TryGetProperty(camel, out var a) && a.TryGetInt32(out var n)) return n;
        if (r.TryGetProperty(pascal, out var b) && b.TryGetInt32(out var m)) return m;
        return 0;
    }

    private static double ReadDouble(JsonElement r, string camel, string pascal, double fallback)
    {
        if (r.TryGetProperty(camel, out var a) && a.TryGetDouble(out var n)) return n;
        if (r.TryGetProperty(pascal, out var b) && b.TryGetDouble(out var m)) return m;
        return fallback;
    }
}
