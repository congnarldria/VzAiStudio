using System.Text.Json;
using VzAiStudio.Runtime.Pipeline;

namespace VzAiStudio.Core.Training;

/// <summary>
/// 原生訓練進度回呼的詳細內容。原生端在每個 batch 結束時以 json 的 kind=batch 回報批次進度，
/// 每輪結束時回報該輪曲線點（kind 省略或為 epoch）。
/// </summary>
public sealed class NativeTrainProgress
{
    public int Epoch { get; init; }
    public int TotalEpochs { get; init; }
    public double Loss { get; init; }
    public double Recall { get; init; }
    public double Precision { get; init; }
    /// <summary>是否為批次級進度（非整輪結束）。</summary>
    public bool IsBatch { get; init; }
    /// <summary>本輪已完成的批次數。</summary>
    public int Batch { get; init; }
    /// <summary>本輪總批次數。</summary>
    public int Batches { get; init; }
    /// <summary>學習率；原生 JSON 沒有此欄時為 null。</summary>
    public double? LearningRate { get; init; }
    /// <summary>驗證 Dice；沒有驗證集時為 null。</summary>
    public double? ValDice { get; init; }
    /// <summary>分類準確率；非分類任務時為 null。</summary>
    public double? Accuracy { get; init; }
    /// <summary>本輪耗時（毫秒）；原生沒回報時為 null。</summary>
    public double? ElapsedMs { get; init; }
    /// <summary>PatchCore 等階段名稱。</summary>
    public string Stage { get; init; } = "";
    /// <summary>本輪各類別 IoU（含背景）；沒有回報時為空。</summary>
    public double[] ClassIoU { get; init; } = [];
    /// <summary>本輪各類別平均交叉熵；沒有回報時為空。</summary>
    public double[] ClassLoss { get; init; } = [];
    /// <summary>本輪實際使用的類別權重；沒有回報時為空。</summary>
    public double[] ClassWeights { get; init; } = [];
    /// <summary>原生回呼的原始 JSON，供曲線讀取無法計算原因。</summary>
    public string Json { get; init; } = "";

    /// <summary>本輪內完成比例（0～1）。</summary>
    public double EpochFraction => IsBatch && Batches > 0 ? Math.Clamp((double)Batch / Batches, 0, 1) : 1;

    public static NativeTrainProgress Parse(int epoch, int total, double loss, double recall, double precision, string? json)
    {
        bool isBatch = false;
        int batch = 0, batches = 0;
        double? learningRate = null, valDice = null, accuracy = null, elapsedMs = null;
        string stage = "";
        double[] classIoU = [];
        double[] classLoss = [];
        double[] classWeights = [];
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using var doc = JsonDocument.Parse(VzJsonSafe.Sanitize(json, "null"));
                var root = doc.RootElement;
                if (root.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String &&
                    string.Equals(kind.GetString(), "batch", StringComparison.Ordinal))
                {
                    isBatch = true;
                    if (root.TryGetProperty("batch", out var b) && b.ValueKind == JsonValueKind.Number) batch = b.GetInt32();
                    if (root.TryGetProperty("batches", out var n) && n.ValueKind == JsonValueKind.Number) batches = n.GetInt32();
                }

                learningRate = ReadNumber(root, "learningRate");
                valDice = ReadNumber(root, "valDice") ?? ReadNumber(root, "dice");
                accuracy = ReadNumber(root, "accuracy");
                elapsedMs = ReadNumber(root, "elapsedMs");
                if (root.TryGetProperty("stage", out var stageEl) && stageEl.ValueKind == JsonValueKind.String)
                    stage = stageEl.GetString() ?? "";
                classIoU = ReadNumberArray(root, "classIoU");
                classLoss = ReadNumberArray(root, "classLoss");
                classWeights = ReadNumberArray(root, "classWeights");
            }
            catch (JsonException)
            {
                // 解析失敗時視為整輪進度，不影響訓練。
            }
        }

        return new NativeTrainProgress
        {
            Epoch = epoch,
            TotalEpochs = total,
            Loss = loss,
            Recall = recall,
            Precision = precision,
            IsBatch = isBatch,
            Batch = batch,
            Batches = batches,
            LearningRate = learningRate,
            ValDice = valDice,
            Accuracy = accuracy,
            ElapsedMs = elapsedMs,
            Stage = stage,
            ClassIoU = classIoU,
            ClassLoss = classLoss,
            ClassWeights = classWeights,
            Json = json ?? ""
        };
    }

    private static double? ReadNumber(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetDouble() : null;

    private static double[] ReadNumberArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<double>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number)
                list.Add(item.GetDouble());
        }
        return list.ToArray();
    }
}
