namespace VzAiStudio.Core.Gallery;

/// <summary>
/// 磁碟縮圖快取。檔名由 <see cref="ThumbnailCacheKey"/> 雜湊而來，第二次開啟專案時不必再解碼原圖。
/// </summary>
public sealed class DiskThumbnailCache
{
    public const string Magic = "VZTH";
    public const int FormatVersion = 1;

    private readonly string _directory;
    private readonly object _gate = new();

    public DiskThumbnailCache(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = directory;
        Directory.CreateDirectory(_directory);
    }

    public string DirectoryPath => _directory;

    public static string DefaultDirectory() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VzAiStudio",
            "cache",
            "thumbs");

    public string PathFor(ThumbnailCacheKey key) =>
        Path.Combine(_directory, key.ToFileName());

    public bool TryRead(ThumbnailCacheKey key, out CachedThumbnail thumbnail)
    {
        thumbnail = null!;
        var path = PathFor(key);
        if (!File.Exists(path))
            return false;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(stream);
            var magic = new string(reader.ReadChars(4));
            if (!string.Equals(magic, Magic, StringComparison.Ordinal))
                return false;
            int version = reader.ReadInt32();
            if (version != FormatVersion)
                return false;

            int origW = reader.ReadInt32();
            int origH = reader.ReadInt32();
            int thumbW = reader.ReadInt32();
            int thumbH = reader.ReadInt32();
            byte format = reader.ReadByte();
            string formatName = reader.ReadString();
            int bpp = reader.ReadInt32();
            double dpiX = reader.ReadDouble();
            double dpiY = reader.ReadDouble();
            int payload = reader.ReadInt32();
            if (origW <= 0 || origH <= 0 || thumbW <= 0 || thumbH <= 0 || payload <= 0)
                return false;
            if (format is not (CachedThumbnail.FormatGray8 or CachedThumbnail.FormatBgra32))
                return false;

            int expected = thumbW * thumbH * (format == CachedThumbnail.FormatGray8 ? 1 : 4);
            if (payload != expected)
                return false;

            var pixels = reader.ReadBytes(payload);
            if (pixels.Length != payload)
                return false;

            thumbnail = new CachedThumbnail
            {
                OriginalWidth = origW,
                OriginalHeight = origH,
                ThumbWidth = thumbW,
                ThumbHeight = thumbH,
                PixelFormat = format,
                Pixels = pixels,
                PixelFormatName = formatName,
                BitsPerPixel = bpp,
                DpiX = dpiX,
                DpiY = dpiY
            };
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Write(ThumbnailCacheKey key, CachedThumbnail thumbnail)
    {
        ArgumentNullException.ThrowIfNull(thumbnail);
        Directory.CreateDirectory(_directory);
        var path = PathFor(key);
        var temp = path + ".tmp";

        lock (_gate)
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Magic.ToCharArray());
                writer.Write(FormatVersion);
                writer.Write(thumbnail.OriginalWidth);
                writer.Write(thumbnail.OriginalHeight);
                writer.Write(thumbnail.ThumbWidth);
                writer.Write(thumbnail.ThumbHeight);
                writer.Write(thumbnail.PixelFormat);
                writer.Write(thumbnail.PixelFormatName ?? "--");
                writer.Write(thumbnail.BitsPerPixel);
                writer.Write(thumbnail.DpiX);
                writer.Write(thumbnail.DpiY);
                writer.Write(thumbnail.Pixels.Length);
                writer.Write(thumbnail.Pixels);
            }

            File.Copy(temp, path, overwrite: true);
            try { File.Delete(temp); } catch { /* 暫存檔刪除失敗不影響已寫入的快取 */ }
        }
    }

    /// <summary>刪除整個縮圖快取目錄內的檔案，不碰原圖。</summary>
    public int Clear()
    {
        if (!Directory.Exists(_directory))
            return 0;

        int deleted = 0;
        foreach (var file in Directory.EnumerateFiles(_directory, "*.vzth*"))
        {
            try
            {
                File.Delete(file);
                deleted++;
            }
            catch
            {
                // 個別檔案刪除失敗時繼續清其餘檔。
            }
        }

        return deleted;
    }
}
