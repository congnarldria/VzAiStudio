using System.Security.Cryptography;
using System.Text;
using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>
/// 雲端影像本機硬碟快取。內容標示為快取而非正本，有容量上限，可在設定清除。
/// </summary>
public sealed class CloudImageDiskCache
{
    public const string MarkerFileName = "這是快取非正本.txt";
    public const long DefaultCapacityBytes = 2L * 1024 * 1024 * 1024;

    private readonly string _root;
    private readonly object _gate = new();
    private long _capacityBytes;

    public CloudImageDiskCache(string rootDirectory, long capacityBytes = DefaultCapacityBytes)
    {
        _root = rootDirectory;
        _capacityBytes = capacityBytes > 0 ? capacityBytes : DefaultCapacityBytes;
        Directory.CreateDirectory(_root);
        EnsureMarker();
    }

    public string RootDirectory => _root;
    public long CapacityBytes
    {
        get { lock (_gate) return _capacityBytes; }
        set { lock (_gate) _capacityBytes = value > 0 ? value : DefaultCapacityBytes; }
    }

    public string PathFor(string address)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address.Trim()))).ToLowerInvariant();
        var ext = ".bin";
        if (ImageAddressParser.TryParse(address, out var parsed, out _))
        {
            var e = Path.GetExtension(parsed.FileName);
            if (!string.IsNullOrWhiteSpace(e) && e.Length <= 8)
                ext = e;
        }

        return Path.Combine(_root, hash[..2], hash + ext);
    }

    public bool TryGet(string address, out string cachePath)
    {
        cachePath = PathFor(address);
        return File.Exists(cachePath);
    }

    public string Store(string address, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var path = PathFor(address);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFileWriter.WriteAllBytes(path, bytes);
        File.SetLastAccessTimeUtc(path, DateTime.UtcNow);
        EnforceCapacity();
        return path;
    }

    public long CurrentBytes()
    {
        if (!Directory.Exists(_root))
            return 0;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            if (string.Equals(Path.GetFileName(file), MarkerFileName, StringComparison.OrdinalIgnoreCase))
                continue;
            try { total += new FileInfo(file).Length; } catch { /* 略過 */ }
        }

        return total;
    }

    public int Clear()
    {
        int deleted = 0;
        if (!Directory.Exists(_root))
            return 0;
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            if (string.Equals(Path.GetFileName(file), MarkerFileName, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                File.Delete(file);
                deleted++;
            }
            catch
            {
                // 清除失敗的檔案略過，不影響其餘快取。
            }
        }

        EnsureMarker();
        return deleted;
    }

    private void EnforceCapacity()
    {
        lock (_gate)
        {
            var files = Directory.Exists(_root)
                ? Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
                    .Where(f => !string.Equals(Path.GetFileName(f), MarkerFileName, StringComparison.OrdinalIgnoreCase))
                    .Select(f => new FileInfo(f))
                    .OrderBy(f => f.LastAccessTimeUtc)
                    .ToList()
                : [];
            long total = files.Sum(f => f.Length);
            foreach (var file in files)
            {
                if (total <= _capacityBytes)
                    break;
                try
                {
                    long len = file.Length;
                    file.Delete();
                    total -= len;
                }
                catch
                {
                    // 刪除失敗則略過該檔。
                }
            }
        }
    }

    private void EnsureMarker()
    {
        var marker = Path.Combine(_root, MarkerFileName);
        if (!File.Exists(marker))
        {
            File.WriteAllText(marker,
                "此資料夾是雲端影像的本機快取，不是正本。可在偏好設定清除。刪除後會在下次讀取時重新下載。" + Environment.NewLine,
                Encoding.UTF8);
        }
    }
}
