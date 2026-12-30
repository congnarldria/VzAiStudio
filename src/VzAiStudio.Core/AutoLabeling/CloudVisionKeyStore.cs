using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace VzAiStudio.Core.AutoLabeling;

/// <summary>
/// 雲端視覺 API 金鑰：以 Windows DPAPI（CurrentUser）加密，存在 %LOCALAPPDATA%\VzAiStudio\。
/// 不寫入工程檔、不寫入 ai-gateway-settings.json，也不寫入 studio.log。
/// </summary>
[SupportedOSPlatform("windows")]
public static class CloudVisionKeyStore
{
    public const string FileName = "cloud-vision-api-key.dpapi";

    public static string DefaultDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VzAiStudio");

    public static string DefaultPath(string? directory = null) =>
        Path.Combine(string.IsNullOrWhiteSpace(directory) ? DefaultDirectory() : directory, FileName);

    public static bool HasKey(string? directory = null)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(TryLoad(directory));
        }
        catch
        {
            return false;
        }
    }

    public static string? TryLoad(string? directory = null)
    {
        var path = DefaultPath(directory);
        if (!File.Exists(path))
            return null;
        try
        {
            var protectedBytes = File.ReadAllBytes(path);
            if (protectedBytes.Length == 0)
                return null;
            var plain = ProtectedData.Unprotect(protectedBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
            var key = Encoding.UTF8.GetString(plain).Trim();
            CryptographicOperations.ZeroMemory(plain);
            return string.IsNullOrWhiteSpace(key) ? null : key;
        }
        catch
        {
            return null;
        }
    }

    public static void Save(string apiKey, string? directory = null)
    {
        var key = (apiKey ?? "").Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            Clear(directory);
            return;
        }

        var dir = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory() : directory;
        Directory.CreateDirectory(dir);
        var plain = Encoding.UTF8.GetBytes(key);
        try
        {
            var protectedBytes = ProtectedData.Protect(plain, optionalEntropy: null, DataProtectionScope.CurrentUser);
            var path = DefaultPath(dir);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, protectedBytes);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static void Clear(string? directory = null)
    {
        var path = DefaultPath(directory);
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 清除失敗時不把金鑰內容寫進任何紀錄。
        }
    }

    /// <summary>把訊息裡可能出現的金鑰與 Bearer 權杖換成固定字樣，避免寫進日誌。</summary>
    public static string Redact(string? message, string? apiKey = null)
    {
        var text = message ?? "";
        if (!string.IsNullOrEmpty(apiKey) && apiKey.Length >= 4)
            text = text.Replace(apiKey, "[已隱藏金鑰]", StringComparison.Ordinal);
        text = System.Text.RegularExpressions.Regex.Replace(
            text,
            @"Bearer\s+\S+",
            "Bearer [已隱藏]",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return text;
    }
}
