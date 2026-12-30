using System.Text;
using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.IO;

/// <summary>
/// 安全原子寫入：先寫同目錄暫存檔，再覆蓋替換目標檔，降低寫到一半損毀的風險。
/// </summary>
public static class AtomicFileWriter
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    [ThreadStatic] private static List<(string Path, byte[] Bytes)>? _deferred;

    /// <summary>
    /// 執行 <paramref name="save"/>，但不寫磁碟，而是把這條執行緒上的原子寫入內容收集起來。
    /// 供自動儲存在 UI 執行緒更新記憶體文件並取得快照，之後再交給背景寫入。
    /// </summary>
    public static List<(string Path, byte[] Bytes)> Capture(Action save)
    {
        var previous = _deferred;
        var list = new List<(string Path, byte[] Bytes)>();
        _deferred = list;
        try { save(); }
        finally { _deferred = previous; }
        return list;
    }

    public static void WriteAllText(string destinationPath, string contents)
    {
        ArgumentNullException.ThrowIfNull(destinationPath);
        ArgumentNullException.ThrowIfNull(contents);
        if (_deferred is not null) { _deferred.Add((destinationPath, Utf8NoBom.GetBytes(contents))); return; }

        var fullPath = PathGuard.NormalizeRoot(destinationPath, "寫入目標");
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory))
            throw new StudioException($"無法判斷寫入目錄：{destinationPath}");

        Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var bytes = Utf8NoBom.GetBytes(contents);
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            ReplaceOrMove(tempPath, fullPath);
        }
        catch (StudioException)
        {
            TryDelete(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            throw new StudioException($"寫入檔案失敗：{destinationPath}\n{ex.Message}", ex);
        }
    }

    /// <summary>以原子替換寫入二進位內容，供遮罩 RLE 檔使用。</summary>
    public static void WriteAllBytes(string destinationPath, byte[] contents)
    {
        ArgumentNullException.ThrowIfNull(destinationPath);
        ArgumentNullException.ThrowIfNull(contents);
        if (_deferred is not null) { _deferred.Add((destinationPath, (byte[])contents.Clone())); return; }

        var fullPath = PathGuard.NormalizeRoot(destinationPath, "寫入目標");
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory))
            throw new StudioException($"無法判斷寫入目錄：{destinationPath}");

        Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(contents, 0, contents.Length);
                stream.Flush(flushToDisk: true);
            }

            ReplaceOrMove(tempPath, fullPath);
        }
        catch (StudioException)
        {
            TryDelete(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            throw new StudioException($"寫入檔案失敗：{destinationPath}\n{ex.Message}", ex);
        }
    }

    public static void CopyFileAtomic(string sourcePath, string destinationPath)
    {
        if (!File.Exists(sourcePath))
            throw new StudioException($"找不到來源檔案：{sourcePath}");

        var fullDest = PathGuard.NormalizeRoot(destinationPath, "複製目標");
        var directory = Path.GetDirectoryName(fullDest);
        if (string.IsNullOrWhiteSpace(directory))
            throw new StudioException($"無法判斷複製目標目錄：{destinationPath}");

        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullDest)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(sourcePath, tempPath, overwrite: false);
            ReplaceOrMove(tempPath, fullDest);
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            TryDelete(tempPath);
            throw new StudioException($"複製檔案失敗：{sourcePath} → {destinationPath}\n{ex.Message}", ex);
        }
    }

    private static void ReplaceOrMove(string tempPath, string destinationPath)
    {
        if (File.Exists(destinationPath))
        {
            // File.Replace 在 Windows 與 Linux 皆可原子替換既有檔案。
            File.Replace(tempPath, destinationPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(tempPath, destinationPath);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 清理暫存失敗不應掩蓋原始錯誤。
        }
    }
}
