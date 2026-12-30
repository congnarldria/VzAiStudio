using System.Text.Json;
using System.Text.Json.Serialization;
using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.IO;

/// <summary>
/// JSON 讀寫。寫入一律走原子替換；讀取失敗時回報清楚的繁中錯誤。
/// </summary>
public static class JsonFileStore
{
    public static readonly JsonSerializerOptions Options = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    }.WithFiniteNumbers();

    public static T Read<T>(string path, string roleName)
    {
        if (!File.Exists(path))
            throw new StudioException($"找不到{roleName}：{path}");

        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            throw new StudioException($"無法讀取{roleName}：{path}\n{ex.Message}", ex);
        }

        if (string.IsNullOrWhiteSpace(json))
            throw new StudioException($"{roleName}是空檔，內容已損毀：{path}");

        try
        {
            var value = JsonSerializer.Deserialize<T>(json, Options);
            if (value is null)
                throw new StudioException($"{roleName}內容無效：{path}");
            return value;
        }
        catch (StudioException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw new StudioException($"{roleName} JSON 已損毀，無法解析：{path}\n{ex.Message}", ex);
        }
    }

    public static T? TryRead<T>(string path, string roleName, out string? error) where T : class
    {
        error = null;
        if (!File.Exists(path))
        {
            error = $"找不到{roleName}：{path}";
            return null;
        }

        try
        {
            return Read<T>(path, roleName);
        }
        catch (StudioException ex)
        {
            error = ex.Message;
            return null;
        }
    }

    public static void Write<T>(string path, T value)
    {
        var json = JsonSerializer.Serialize(value, Options);
        AtomicFileWriter.WriteAllText(path, json + Environment.NewLine);
    }
}
