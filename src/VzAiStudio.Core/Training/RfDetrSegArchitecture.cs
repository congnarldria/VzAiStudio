using VzAiStudio.Core.Detection;

namespace VzAiStudio.Core.Training;

/// <summary>RF-DETR-Seg 架構辨識、輸入尺寸與實例遮罩 JSON／RLE 解碼。</summary>
public static class RfDetrSegArchitectureHelper
{
    public static bool IsRfDetrSeg(SegmentationArchitecture architecture) =>
        architecture is >= SegmentationArchitecture.RfDetrSegNano and <= SegmentationArchitecture.RfDetrSeg2XLarge;

    public static bool IsRfDetrSeg(string? architecture) =>
        DetrWeightCatalog.SpecFor(architecture) is { IsSegmentation: true };

    public static bool IsInstanceSegmentation(SegmentationArchitecture architecture) =>
        YoloArchitectureHelper.IsYoloSeg(architecture) || IsRfDetrSeg(architecture);

    public static DetrWeightSpec? SpecFor(SegmentationArchitecture architecture) =>
        IsRfDetrSeg(architecture) ? DetrWeightCatalog.SpecFor(architecture.ToString()) : null;

    public static int DefaultInputSize(SegmentationArchitecture architecture) =>
        SpecFor(architecture)?.DefaultInputSize ?? 312;

    /// <summary>
    /// 解析 RF-DETR-Seg 權重目錄。優先使用 VZ_RFDETR_SEG_MODELS_DIR，
    /// 其次是呼叫端給的真實目錄，最後才回到產品預設目錄。
    /// </summary>
    public static string ResolveModelsDirectory(string? preferredDirectory = null)
    {
        var env = Environment.GetEnvironmentVariable("VZ_RFDETR_SEG_MODELS_DIR");
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env.Trim());
        if (!string.IsNullOrWhiteSpace(preferredDirectory))
            return Path.GetFullPath(preferredDirectory);
        return DetrWeightCatalog.DefaultDirectory();
    }

    public static bool HasOfficialInferWeights(string? directory = null)
    {
        var dir = ResolveModelsDirectory(directory);
        return File.Exists(Path.Combine(dir, "RfDetrSegNano.infer.torchscript.pt"));
    }
}

/// <summary>RF-DETR-Seg 原生 JSON 的實例遮罩解析與 RLE 編解碼。</summary>
public static class RfDetrSegMaskCodec
{
    /// <summary>將列優先二值遮罩編成以 0 起算的交替 run-length。</summary>
    public static int[] EncodeRle(ReadOnlySpan<byte> mask)
    {
        if (mask.Length == 0)
            return [];
        var runs = new List<int>();
        byte cur = 0;
        int run = 0;
        foreach (var v in mask)
        {
            byte bit = v == 0 ? (byte)0 : (byte)1;
            if (run == 0)
            {
                if (bit != 0)
                    runs.Add(0);
                cur = bit;
                run = 1;
                continue;
            }
            if (bit == cur)
            {
                run++;
            }
            else
            {
                runs.Add(run);
                cur = bit;
                run = 1;
            }
        }
        runs.Add(run);
        return runs.ToArray();
    }

    /// <summary>把交替 run-length 還原成 0／1 遮罩。</summary>
    public static byte[] DecodeRle(IReadOnlyList<int> runs, int width, int height)
    {
        int n = Math.Max(0, width) * Math.Max(0, height);
        var mask = new byte[n];
        int i = 0;
        byte bit = 0;
        foreach (var run in runs)
        {
            int len = Math.Max(0, run);
            for (int k = 0; k < len && i < n; k++, i++)
                mask[i] = bit;
            bit = bit == 0 ? (byte)1 : (byte)0;
        }
        return mask;
    }

    /// <summary>從推論 JSON 取出指定批次的實例清單。YOLO 舊格式沒有 maskRle 時仍可讀框。</summary>
    public static List<SegmentationInstanceMask> ParseInstances(string? json, int batchIndex = 0)
    {
        var list = new List<SegmentationInstanceMask>();
        if (string.IsNullOrWhiteSpace(json))
            return list;
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("instances", out var instances) ||
            instances.ValueKind != System.Text.Json.JsonValueKind.Array)
            return list;

        System.Text.Json.JsonElement batch = instances;
        if (instances.GetArrayLength() > 0 && instances[0].ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            if (batchIndex < 0 || batchIndex >= instances.GetArrayLength())
                return list;
            batch = instances[batchIndex];
        }

        foreach (var el in batch.EnumerateArray())
        {
            var item = new SegmentationInstanceMask
            {
                ClassId = el.TryGetProperty("classId", out var cid) ? cid.GetInt32() : 0,
                Score = el.TryGetProperty("score", out var sc) ? sc.GetSingle() : 0,
                X = el.TryGetProperty("x", out var x) ? x.GetSingle() : 0,
                Y = el.TryGetProperty("y", out var y) ? y.GetSingle() : 0,
                Width = el.TryGetProperty("w", out var w) ? w.GetSingle() : 0,
                Height = el.TryGetProperty("h", out var h) ? h.GetSingle() : 0,
                MaskWidth = el.TryGetProperty("maskWidth", out var mw) ? mw.GetInt32() : 0,
                MaskHeight = el.TryGetProperty("maskHeight", out var mh) ? mh.GetInt32() : 0,
                MaskArea = el.TryGetProperty("maskArea", out var ma) ? ma.GetInt32() : 0
            };
            if (el.TryGetProperty("maskRle", out var rle) && rle.ValueKind == System.Text.Json.JsonValueKind.Array &&
                item.MaskWidth > 0 && item.MaskHeight > 0)
            {
                var runs = new List<int>();
                foreach (var n in rle.EnumerateArray())
                    runs.Add(n.GetInt32());
                item.Mask = DecodeRle(runs, item.MaskWidth, item.MaskHeight);
                if (item.MaskArea <= 0)
                    item.MaskArea = item.Mask.Count(v => v != 0);
            }
            list.Add(item);
        }
        return list;
    }
}
