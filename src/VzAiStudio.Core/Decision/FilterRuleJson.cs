using VzAiStudio.Core.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Decision;

/// <summary>
/// 規則樹的 System.Text.Json 序列化／反序列化。列舉以字串保存，方便產線人員閱讀。
/// </summary>
public static class FilterRuleJson
{
    /// <summary>規則樹專用 JSON 選項。</summary>
    public static readonly JsonSerializerOptions Options = CreateOptions();

    /// <summary>序列化規則樹。</summary>
    public static string Serialize(FilterRuleNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        node.Validate();
        return JsonSerializer.Serialize(node, Options);
    }

    /// <summary>反序列化規則樹。內容無效時丟出繁體中文錯誤。</summary>
    public static FilterRuleNode Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new StudioException("規則樹 JSON 不可空白。");

        try
        {
            var node = JsonSerializer.Deserialize<FilterRuleNode>(json, Options);
            if (node is null)
                throw new StudioException("規則樹 JSON 內容無效。");
            node.Validate();
            return node;
        }
        catch (StudioException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new StudioException("規則樹 JSON 反序列化失敗：" + ex.Message, ex);
        }
    }

    /// <summary>嘗試反序列化；失敗時回傳 false 與繁中錯誤，不丟例外。</summary>
    public static bool TryDeserialize(string json, out FilterRuleNode? node, out string error)
    {
        try
        {
            node = Deserialize(json);
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            node = null;
            error = ex.Message;
            return false;
        }
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        options.Converters.Add(new FilterRuleOperatorConverter());
        options.Converters.Add(new JsonStringEnumConverter());
        return options.WithFiniteNumbers();
    }
}

/// <summary>
/// 運算子同時接受 Equal／GreaterThan 等名稱，以及 ==、!=、&gt;、&gt;=、&lt;、&lt;=、Between、In。
/// </summary>
public sealed class FilterRuleOperatorConverter : JsonConverter<FilterRuleOperator>
{
    /// <inheritdoc />
    public override FilterRuleOperator Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int numeric))
        {
            if (Enum.IsDefined(typeof(FilterRuleOperator), numeric))
                return (FilterRuleOperator)numeric;
            throw new JsonException($"無法辨識的比較運算子數值：{numeric}。");
        }

        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException("比較運算子必須是字串或數值。");

        string text = reader.GetString() ?? "";
        return Parse(text);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, FilterRuleOperator value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(FilterRuleCondition.OperatorToSymbol(value));
    }

    /// <summary>解析運算子文字。</summary>
    public static FilterRuleOperator Parse(string text)
    {
        string key = (text ?? "").Trim();
        return key switch
        {
            "==" or "Equal" or "Eq" or "eq" => FilterRuleOperator.Equal,
            "!=" or "<>" or "NotEqual" or "Neq" or "neq" => FilterRuleOperator.NotEqual,
            ">" or "GreaterThan" or "Gt" or "gt" => FilterRuleOperator.GreaterThan,
            ">=" or "GreaterOrEqual" or "Gte" or "gte" => FilterRuleOperator.GreaterOrEqual,
            "<" or "LessThan" or "Lt" or "lt" => FilterRuleOperator.LessThan,
            "<=" or "LessOrEqual" or "Lte" or "lte" => FilterRuleOperator.LessOrEqual,
            "Between" or "between" => FilterRuleOperator.Between,
            "In" or "in" => FilterRuleOperator.In,
            _ => throw new JsonException($"無法辨識的比較運算子：{text}。")
        };
    }
}
