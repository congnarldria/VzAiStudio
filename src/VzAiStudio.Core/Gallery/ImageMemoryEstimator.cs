using VzAiStudio.Core.Imaging;

namespace VzAiStudio.Core.Gallery;

/// <summary>一批影像解碼後的記憶體估算。只讀檔頭，不把整張圖載入。</summary>
public sealed record ImageMemoryEstimate(
    int KnownCount,
    int UnknownCount,
    long DecodedBytes,
    int ColorCount,
    int GrayCount)
{
    public int TotalCount => KnownCount + UnknownCount;
    public bool IsMixed => ColorCount > 0 && GrayCount > 0;
}

/// <summary>
/// 以檔頭的實際像素格式估算解碼占用：stride × 高。
/// 灰階每像素 1 位元組，彩色 3 位元組，只有原圖帶 alpha 才用 4 位元組。
/// 格式讀不到時，以每像素 4 位元組作保守上限。
/// </summary>
public static class ImageMemoryEstimator
{
    public const int FallbackBytesPerPixel = 4;

    public static int Stride(int width, int channels) => Math.Max(0, width) * Math.Max(0, channels);

    public static long EstimateDecodedBytes(int width, int height, int channels)
    {
        if (width <= 0 || height <= 0 || channels <= 0)
            return 0;
        return (long)Stride(width, channels) * height;
    }

    /// <summary>格式未知時的保守估算。</summary>
    public static long EstimateUnknownBytes(int width, int height) =>
        EstimateDecodedBytes(width, height, FallbackBytesPerPixel);

    public static ImageMemoryEstimate EstimateFiles(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        int known = 0;
        int unknown = 0;
        int color = 0;
        int gray = 0;
        long bytes = 0;
        foreach (var path in paths)
        {
            if (ImageHeaderReader.TryRead(path, out var header) && header.Width > 0 && header.Height > 0)
            {
                if (header.FormatKnown)
                {
                    known++;
                    bytes += header.DecodedBytes;
                    if (header.IsGrayscale) gray++;
                    else if (header.IsColor) color++;
                }
                else
                {
                    unknown++;
                    bytes += EstimateUnknownBytes(header.Width, header.Height);
                }
            }
            else
            {
                unknown++;
            }
        }

        return new ImageMemoryEstimate(known, unknown, bytes, color, gray);
    }

    /// <summary>在剩餘預算內，依給定順序最多能再預載幾張。</summary>
    public static int CountThatFit(IEnumerable<long> decodedBytesInOrder, long remainingBudgetBytes)
    {
        ArgumentNullException.ThrowIfNull(decodedBytesInOrder);
        if (remainingBudgetBytes <= 0)
            return 0;

        int count = 0;
        long used = 0;
        foreach (var bytes in decodedBytesInOrder)
        {
            long need = Math.Max(0, bytes);
            if (used + need > remainingBudgetBytes)
                break;
            used += need;
            count++;
        }

        return count;
    }

    public static string FormatGb(long bytes)
    {
        double gb = bytes / (1024d * 1024d * 1024d);
        return gb.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>記憶體不夠載入整批時，給使用者看的說明。警告一律以 ⚠ 開頭。</summary>
    public static string BuildInsufficientMessage(long neededBytes, long availableBytes, int preloadCount) =>
        $"⚠ 記憶體不足：預計需要 {FormatGb(neededBytes)} GB，可用 {FormatGb(availableBytes)} GB，將只預載 {preloadCount} 張，其餘換圖時從硬碟讀取";

    public static string BuildMixedFormatMessage(int colorCount, int grayCount) =>
        $"⚠ 影像格式混合：彩色 {colorCount} 張、灰階 {grayCount} 張";

    public const string MixedFormatTooltip =
        "⚠ 這個專案同時有彩色與灰階影像。快取會依每張原圖分開保存，不會在背後把彩圖轉成灰階。訓練時雖然可以把彩圖轉成灰階，但會丟掉顏色資訊（例如紅鏽），不建議這樣做。建議同一料號使用同一種相機格式取像，或改訓練彩色模型；灰階影像複製成三通道不會損失資訊。";
}
