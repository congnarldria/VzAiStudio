using System.Text.Json;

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

    /// <summary>本輪內完成比例（0～1）。</summary>
    public double EpochFraction => IsBatch && Batches > 0 ? Math.Clamp((double)Batch / Batches, 0, 1) : 1;

    public static NativeTrainProgress Parse(int epoch, int total, double loss, double recall, double precision, string? json)
    {
        bool isBatch = false;
        int batch = 0, batches = 0;
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String &&
                    string.Equals(kind.GetString(), "batch", StringComparison.Ordinal))
                {
                    isBatch = true;
                    if (root.TryGetProperty("batch", out var b) && b.ValueKind == JsonValueKind.Number) batch = b.GetInt32();
                    if (root.TryGetProperty("batches", out var n) && n.ValueKind == JsonValueKind.Number) batches = n.GetInt32();
                }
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
            Batches = batches
        };
    }
}
