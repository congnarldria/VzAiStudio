using System.Security.Cryptography;
using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.IO;

/// <summary>
/// 以 SHA-256 計算檔案內容雜湊，供匯入去重與版本 blob 使用。
/// </summary>
public static class FileHash
{
    public static string ComputeSha256(string filePath)
    {
        if (!File.Exists(filePath))
            throw new StudioException($"找不到要計算雜湊的檔案：{filePath}");

        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw new StudioException($"計算檔案雜湊失敗：{filePath}\n{ex.Message}", ex);
        }
    }
}
