using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using VzAiStudio.Runtime.Pipeline;

namespace VzAiStudio.Core.IO;

/// <summary>
/// System.Text.Json 寫出非有限數的安全處理：NaN 寫 null，±Infinity 寫成最大有限值。
/// 預設行為是丟例外，整份結果都寫不出來；規則本身與產線 SDK 共用 <see cref="VzJsonSafe"/>。
/// </summary>
public static class JsonFinite
{
    /// <summary>沒有特別格式需求時使用的單行輸出選項。</summary>
    public static readonly JsonSerializerOptions Compact = new JsonSerializerOptions().WithFiniteNumbers();

    /// <summary>直接用 Utf8JsonWriter 寫座標、分數時使用；這些欄位不接受 null，NaN 以 0 代替。</summary>
    public static double OrZero(double v) => double.IsNaN(v) ? 0 : VzJsonSafe.Clamp(v);

    /// <summary>在選項加入 double／float 的安全轉換器，回傳同一個物件方便串接。</summary>
    public static JsonSerializerOptions WithFiniteNumbers(this JsonSerializerOptions options)
    {
        options.Converters.Add(new DoubleConverter());
        options.Converters.Add(new SingleConverter());
        return options;
    }

    /// <summary>JsonNode 版本：先把樹上的非有限數換掉再輸出。</summary>
    public static string ToFiniteJsonString(this JsonNode node, JsonSerializerOptions? options = null)
    {
        Replace(node);
        return node.ToJsonString(options);
    }

    private static void Replace(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var kv in obj.ToList())
                {
                    if (IsNonFinite(kv.Value, out var safe)) obj[kv.Key] = safe;
                    else Replace(kv.Value);
                }
                break;
            case JsonArray arr:
                for (int i = 0; i < arr.Count; i++)
                {
                    if (IsNonFinite(arr[i], out var safe)) arr[i] = safe;
                    else Replace(arr[i]);
                }
                break;
        }
    }

    private static bool IsNonFinite(JsonNode? node, out JsonNode? safe)
    {
        safe = null;
        if (node is not JsonValue value)
            return false;
        if (value.TryGetValue(out double d) && !double.IsFinite(d))
        {
            safe = double.IsNaN(d) ? null : JsonValue.Create(VzJsonSafe.Clamp(d));
            return true;
        }
        if (value.TryGetValue(out float f) && !float.IsFinite(f))
        {
            safe = float.IsNaN(f) ? null : JsonValue.Create(VzJsonSafe.Clamp(f));
            return true;
        }
        return false;
    }

    private sealed class DoubleConverter : JsonConverter<double>
    {
        public override bool HandleNull => true;

        public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.Null ? double.NaN : reader.GetDouble();

        public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
        {
            if (double.IsNaN(value)) writer.WriteNullValue();
            else writer.WriteNumberValue(VzJsonSafe.Clamp(value));
        }
    }

    private sealed class SingleConverter : JsonConverter<float>
    {
        public override bool HandleNull => true;

        public override float Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.Null ? float.NaN : reader.GetSingle();

        public override void Write(Utf8JsonWriter writer, float value, JsonSerializerOptions options)
        {
            if (float.IsNaN(value)) writer.WriteNullValue();
            else writer.WriteNumberValue(VzJsonSafe.Clamp(value));
        }
    }
}