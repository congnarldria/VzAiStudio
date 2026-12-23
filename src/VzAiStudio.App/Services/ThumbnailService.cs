using System.IO;
using System.Windows.Media.Imaging;

namespace VzAiStudio.App.Services;

/// <summary>
/// 背景非同步產生圖庫低解析度縮圖，避免阻塞 UI 並避免鎖檔。
/// </summary>
public sealed class ThumbnailService
{
    public const int DefaultDecodeWidth = 160;

    public Task<ThumbnailResult> GenerateAsync(string filePath, int decodePixelWidth = DefaultDecodeWidth, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

            // 先讀取原圖中繼資料（寬高與格式）
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.DelayCreation,
                BitmapCacheOption.None);

            int origW = 0;
            int origH = 0;
            string fmtName = "--";
            int bpp = 0;
            double dpiX = 96;
            double dpiY = 96;

            if (decoder.Frames.Count > 0)
            {
                var f0 = decoder.Frames[0];
                origW = f0.PixelWidth;
                origH = f0.PixelHeight;
                fmtName = f0.Format.ToString();
                bpp = f0.Format.BitsPerPixel;
                dpiX = f0.DpiX;
                dpiY = f0.DpiY;
            }

            // 重新從串流解碼縮圖並立即載入記憶體
            stream.Position = 0;
            var thumb = new BitmapImage();
            thumb.BeginInit();
            thumb.CacheOption = BitmapCacheOption.OnLoad;
            thumb.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            thumb.DecodePixelWidth = decodePixelWidth;
            thumb.StreamSource = stream;
            thumb.EndInit();
            thumb.Freeze();

            return new ThumbnailResult(thumb, origW, origH, fmtName, bpp, dpiX, dpiY);
        }, cancellationToken);
    }
}

public sealed record ThumbnailResult(
    BitmapSource Thumbnail,
    int PixelWidth,
    int PixelHeight,
    string PixelFormatName,
    int BitsPerPixel,
    double DpiX,
    double DpiY);
