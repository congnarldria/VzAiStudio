using System.Text.Json;
using System.Text.Json.Serialization;
using VzAiStudio.Core.Decision;
using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.Deployment;

/// <summary>.vzmodel 內 JSON 的共用序列化選項。</summary>
public static class VzModelJson
{
    /// <summary>manifest 與 runtime_config 共用選項。</summary>
    public static readonly JsonSerializerOptions Options = Create();

    /// <summary>序列化。</summary>
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>反序列化。失敗時丟出繁中錯誤。</summary>
    public static T Deserialize<T>(string json, string roleName)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new VzModelException($"{roleName} 是空檔，內容已損毀。");
        try
        {
            var value = JsonSerializer.Deserialize<T>(json, Options);
            if (value is null)
                throw new VzModelException($"{roleName} 內容無效。");
            return value;
        }
        catch (VzModelException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new VzModelException($"{roleName} 解析失敗：{ex.Message}", ex);
        }
    }

    private static JsonSerializerOptions Create()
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
