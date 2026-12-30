using VzAiStudio.Core.IO;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// P0-3 監督分割高解析切片（Tiling）設定。預設關閉，舊專案與舊 model-meta.json 行為完全不變。
/// </summary>
public sealed class SegmentationTileSettings
{
    /// <summary>切片尺寸下限。</summary>
    public const int MinTileSize = 64;
    /// <summary>切片尺寸上限。</summary>
    public const int MaxTileSize = 1024;

    /// <summary>是否啟用高解析切片訓練與羽化融合推論。</summary>
    public bool EnableTiling { get; set; }

    /// <summary>切片寬度（64～1024，預設 256）。</summary>
    public int TileWidth { get; set; } = 256;

    /// <summary>切片高度（64～1024，預設 256）。</summary>
    public int TileHeight { get; set; } = 256;

    /// <summary>相鄰切片重疊像素（預設 64，會自動夾限為小於切片寬高一半）。</summary>
    public int TileOverlap { get; set; } = 64;

    /// <summary>
    /// 訓練時前景切片的目標佔比（0～1，預設 0.5）。
    /// 0 代表不節流背景切片；數值越大，保留的純背景切片越少，但至少保留部分背景切片以降低誤報。
    /// </summary>
    public double ForegroundTileRatio { get; set; } = 0.5;

    /// <summary>把所有數值夾限到合理範圍，並確保重疊小於切片寬高的一半，避免格網步距過小或無窮迴圈。</summary>
    public void Clamp()
    {
        TileWidth = Math.Clamp(TileWidth, MinTileSize, MaxTileSize);
        TileHeight = Math.Clamp(TileHeight, MinTileSize, MaxTileSize);
        int maxOverlap = Math.Max(0, Math.Min(TileWidth, TileHeight) / 2 - 1);
        TileOverlap = Math.Clamp(TileOverlap, 0, maxOverlap);
        if (double.IsNaN(ForegroundTileRatio) || double.IsInfinity(ForegroundTileRatio))
            ForegroundTileRatio = 0.5;
        ForegroundTileRatio = Math.Clamp(ForegroundTileRatio, 0, 1);
    }

    public SegmentationTileSettings Clone() => new()
    {
        EnableTiling = EnableTiling,
        TileWidth = TileWidth,
        TileHeight = TileHeight,
        TileOverlap = TileOverlap,
        ForegroundTileRatio = ForegroundTileRatio
    };
}

/// <summary>切片在原圖上的整數座標。</summary>
public readonly record struct SegmentationTileRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
}

/// <summary>訓練切片挑選結果統計。</summary>
public sealed class SegmentationTileSelection
{
    public List<SegmentationTileRect> Tiles { get; init; } = new();
    public int ForegroundTileCount { get; init; }
    public int BackgroundTileCount { get; init; }
    public int DroppedBackgroundTileCount { get; init; }
}

/// <summary>
/// P0-3 切片引擎：格網產生、訓練切片前景過採樣、2D 餘弦羽化權重融合拼接。
/// 全程純 CPU，包在原生 vz_train_segmentation／vz_infer_segmentation 之外，不改動原生 C ABI。
/// </summary>
public static class SegmentationTileEngine
{
    /// <summary>專案設定檔名（存放於 models/&lt;nodeId&gt;/tiling-config.json）。</summary>
    public const string ProjectSettingsFileName = "tiling-config.json";

    /// <summary>羽化權重在切片外緣的最小正值，確保任何被覆蓋的像素權重都大於 0。</summary>
    private const float MinEdgeWeight = 0.01f;

    /// <summary>產生單一軸向的切片起點：等步距前進，最後一塊貼齊末端，確保完整覆蓋。</summary>
    private static List<int> AxisStarts(int imageSize, int tileSize, int overlap)
    {
        var starts = new List<int>();
        if (imageSize <= tileSize)
        {
            starts.Add(0);
            return starts;
        }

        int stride = Math.Max(1, tileSize - overlap);
        int last = imageSize - tileSize;
        for (int s = 0; s < last; s += stride)
            starts.Add(s);
        starts.Add(last);
        return starts;
    }

    /// <summary>
    /// 對任意尺寸原圖產生完整覆蓋的切片格網。原圖小於切片時退回單張整圖；右緣／下緣貼齊不漏像素。
    /// </summary>
    public static List<SegmentationTileRect> GenerateGrid(int imageWidth, int imageHeight, SegmentationTileSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (imageWidth <= 0 || imageHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(imageWidth), "原圖尺寸無效。");
        var s = settings.Clone();
        s.Clamp();

        int tw = Math.Min(s.TileWidth, imageWidth);
        int th = Math.Min(s.TileHeight, imageHeight);
        var xs = AxisStarts(imageWidth, s.TileWidth, s.TileOverlap);
        var ys = AxisStarts(imageHeight, s.TileHeight, s.TileOverlap);
        var tiles = new List<SegmentationTileRect>(xs.Count * ys.Count);
        foreach (int y in ys)
            foreach (int x in xs)
                tiles.Add(new SegmentationTileRect(x, y, tw, th));
        return tiles;
    }

    /// <summary>判斷切片內是否含有效前景標注（忽略區內的標注不算前景）。</summary>
    public static bool ContainsForeground(SegmentationTrainSample sample, SegmentationTileRect tile)
    {
        int pixels = sample.Width * sample.Height;
        if (sample.Label is null || sample.Label.Length < pixels)
            return false;
        bool hasIgnore = sample.Ignore is { Length: > 0 } && sample.Ignore.Length >= pixels;
        for (int y = tile.Y; y < tile.Bottom && y < sample.Height; y++)
        {
            for (int x = tile.X; x < tile.Right && x < sample.Width; x++)
            {
                int i = y * sample.Width + x;
                if (sample.Label[i] == 0)
                    continue;
                if (hasIgnore && sample.Ignore![i] != 0)
                    continue;
                return true;
            }
        }

        return false;
    }

    /// <summary>從候選索引中均勻挑出 count 個（決定性，確保同設定可重現）。</summary>
    private static List<int> PickEvenly(IReadOnlyList<int> candidates, int count)
    {
        var picked = new List<int>();
        if (count <= 0 || candidates.Count == 0)
            return picked;
        if (count >= candidates.Count)
        {
            picked.AddRange(candidates);
            return picked;
        }

        var used = new HashSet<int>();
        for (int k = 0; k < count; k++)
        {
            int idx = (int)Math.Floor((k + 0.5) * candidates.Count / count);
            idx = Math.Clamp(idx, 0, candidates.Count - 1);
            while (used.Contains(idx) && idx + 1 < candidates.Count) idx++;
            while (used.Contains(idx) && idx - 1 >= 0) idx--;
            if (used.Add(idx))
                picked.Add(candidates[idx]);
        }

        picked.Sort();
        return picked;
    }

    /// <summary>
    /// 訓練切片挑選：所有含前景的切片一律保留；純背景切片依 ForegroundTileRatio 節流，
    /// 但只要存在背景切片就至少保留一張，避免模型沒看過正常背景而誤報。
    /// </summary>
    public static SegmentationTileSelection SelectTrainingTiles(SegmentationTrainSample sample, SegmentationTileSettings settings)
    {
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(settings);
        var s = settings.Clone();
        s.Clamp();
        var grid = GenerateGrid(sample.Width, sample.Height, s);
        var fg = new List<int>();
        var bg = new List<int>();
        for (int i = 0; i < grid.Count; i++)
        {
            if (ContainsForeground(sample, grid[i])) fg.Add(i);
            else bg.Add(i);
        }

        double ratio = s.ForegroundTileRatio;
        int keepBg;
        if (ratio <= 0)
        {
            keepBg = bg.Count;
        }
        else if (fg.Count > 0)
        {
            // 目標：前景 / (前景 + 背景) ≈ ratio → 背景 ≈ 前景 × (1 - ratio) / ratio。
            double target = fg.Count * (1 - ratio) / Math.Max(ratio, 1e-6);
            keepBg = (int)Math.Round(target, MidpointRounding.AwayFromZero);
        }
        else
        {
            // 整張 OK 圖：保留 (1 - ratio) 比例的背景切片，至少一張。
            keepBg = (int)Math.Ceiling(bg.Count * (1 - ratio));
        }

        if (bg.Count > 0)
            keepBg = Math.Clamp(keepBg, 1, bg.Count);
        else
            keepBg = 0;

        var keep = new List<int>(fg);
        keep.AddRange(PickEvenly(bg, keepBg));
        keep.Sort();
        return new SegmentationTileSelection
        {
            Tiles = keep.Select(i => grid[i]).ToList(),
            ForegroundTileCount = fg.Count,
            BackgroundTileCount = keepBg,
            DroppedBackgroundTileCount = bg.Count - keepBg
        };
    }

    private static T[] CropPlane<T>(T[]? src, int width, int height, SegmentationTileRect tile, int stride)
    {
        if (src is null || src.Length < width * height * stride)
            return [];
        var dst = new T[tile.Width * tile.Height * stride];
        for (int y = 0; y < tile.Height; y++)
        {
            int srcOffset = ((tile.Y + y) * width + tile.X) * stride;
            Array.Copy(src, srcOffset, dst, y * tile.Width * stride, tile.Width * stride);
        }

        return dst;
    }

    /// <summary>裁出單一切片的訓練樣本，保留影像、標注、重點學習、不學習與對比參考圖。</summary>
    public static SegmentationTrainSample CropSample(SegmentationTrainSample sample, SegmentationTileRect tile, string imageId)
    {
        int ch = Math.Max(1, sample.Channels);
        return new SegmentationTrainSample
        {
            ImageId = imageId,
            Width = tile.Width,
            Height = tile.Height,
            Channels = sample.Channels,
            Image = CropPlane(sample.Image, sample.Width, sample.Height, tile, ch),
            Label = CropPlane(sample.Label, sample.Width, sample.Height, tile, 1),
            Focus = CropPlane(sample.Focus, sample.Width, sample.Height, tile, 1),
            Ignore = CropPlane(sample.Ignore, sample.Width, sample.Height, tile, 1),
            ReferenceImage = sample.ReferenceImage is { Length: > 0 }
                ? CropPlane(sample.ReferenceImage, sample.Width, sample.Height, tile, ch)
                : sample.ReferenceImage
        };
    }

    /// <summary>裁出推論用的 RGB 切片。</summary>
    public static byte[] CropImage(byte[] image, int width, int height, int channels, SegmentationTileRect tile)
    {
        int ch = Math.Max(1, channels);
        if (image.Length < width * height * ch)
            throw new ArgumentException("影像緩衝長度不足。", nameof(image));
        return CropPlane(image, width, height, tile, ch);
    }

    /// <summary>
    /// 把訓練樣本切成切片樣本。applyForegroundSampling 為 true 時（訓練集）做前景過採樣；
    /// 驗證集保留全部切片，讓驗證指標涵蓋整張影像。
    /// </summary>
    public static List<SegmentationTrainSample> TileSamples(
        IReadOnlyList<SegmentationTrainSample> samples,
        SegmentationTileSettings settings,
        bool applyForegroundSampling)
    {
        var output = new List<SegmentationTrainSample>();
        foreach (var sample in samples)
        {
            var tiles = applyForegroundSampling
                ? SelectTrainingTiles(sample, settings).Tiles
                : GenerateGrid(sample.Width, sample.Height, settings);
            string baseId = string.IsNullOrWhiteSpace(sample.ImageId) ? "img" : sample.ImageId;
            for (int i = 0; i < tiles.Count; i++)
                output.Add(CropSample(sample, tiles[i], $"{baseId}_tile{i}"));
        }

        return output;
    }

    /// <summary>單軸羽化權重：切片中央為 1，往邊緣以餘弦平滑下降到正的最小值。</summary>
    private static float AxisFeather(int i, int length, int featherRadius)
    {
        if (length <= 1)
            return 1f;
        float dist = Math.Min(i + 0.5f, length - i - 0.5f);
        float radius = Math.Max(1f, Math.Min(featherRadius, length * 0.5f));
        float t = Math.Clamp(dist / radius, 0f, 1f);
        float raised = 0.5f - 0.5f * MathF.Cos(MathF.PI * t);
        return MinEdgeWeight + (1f - MinEdgeWeight) * raised;
    }

    /// <summary>建立切片的 2D 羽化權重（兩軸餘弦權重相乘）。</summary>
    public static float[] BuildFeatherWeights(int tileWidth, int tileHeight, int overlap)
    {
        var wx = new float[tileWidth];
        var wy = new float[tileHeight];
        for (int x = 0; x < tileWidth; x++) wx[x] = AxisFeather(x, tileWidth, overlap);
        for (int y = 0; y < tileHeight; y++) wy[y] = AxisFeather(y, tileHeight, overlap);
        var w = new float[tileWidth * tileHeight];
        for (int y = 0; y < tileHeight; y++)
            for (int x = 0; x < tileWidth; x++)
                w[y * tileWidth + x] = wx[x] * wy[y];
        return w;
    }

    /// <summary>
    /// 把各切片的機率圖以 2D 餘弦羽化權重加權累加，再除以總權重，拼回原圖尺寸的機率圖。
    /// 切片機率圖尺寸與切片不同時以雙線性取樣對齊。
    /// </summary>
    public static ProbabilityMap Stitch(
        int imageWidth,
        int imageHeight,
        int numClasses,
        IReadOnlyList<(SegmentationTileRect Tile, ProbabilityMap Map)> tiles,
        int overlap)
    {
        if (imageWidth <= 0 || imageHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(imageWidth), "原圖尺寸無效。");
        if (numClasses <= 0)
            throw new ArgumentOutOfRangeException(nameof(numClasses));
        ArgumentNullException.ThrowIfNull(tiles);

        int plane = imageWidth * imageHeight;
        var acc = new float[numClasses * plane];
        var weight = new float[plane];

        foreach (var (tile, map) in tiles)
        {
            if (map is null || map.Width <= 0 || map.Height <= 0)
                continue;
            var feather = BuildFeatherWeights(tile.Width, tile.Height, overlap);
            bool sameSize = map.Width == tile.Width && map.Height == tile.Height;
            for (int ly = 0; ly < tile.Height; ly++)
            {
                int iy = tile.Y + ly;
                if ((uint)iy >= (uint)imageHeight)
                    continue;
                for (int lx = 0; lx < tile.Width; lx++)
                {
                    int ix = tile.X + lx;
                    if ((uint)ix >= (uint)imageWidth)
                        continue;
                    float w = feather[ly * tile.Width + lx];
                    int pi = iy * imageWidth + ix;
                    weight[pi] += w;
                    for (int c = 0; c < numClasses; c++)
                    {
                        float score = 0f;
                        if (c < map.NumClasses && map.Scores.Length >= map.NumClasses * map.Width * map.Height)
                            score = sameSize ? map.At(c, lx, ly) : SampleBilinear(map, c, lx, ly, tile.Width, tile.Height);
                        acc[c * plane + pi] += score * w;
                    }
                }
            }
        }

        var output = new ProbabilityMap
        {
            Width = imageWidth,
            Height = imageHeight,
            NumClasses = numClasses,
            Scores = new float[numClasses * plane]
        };
        for (int pi = 0; pi < plane; pi++)
        {
            float w = weight[pi];
            for (int c = 0; c < numClasses; c++)
                output.Scores[c * plane + pi] = w <= 1e-8f ? 0f : acc[c * plane + pi] / w;
        }

        return output;
    }

    private static float SampleBilinear(ProbabilityMap map, int c, int lx, int ly, int tileWidth, int tileHeight)
    {
        double sx = (lx + 0.5) * map.Width / tileWidth - 0.5;
        double sy = (ly + 0.5) * map.Height / tileHeight - 0.5;
        int x0 = (int)Math.Floor(sx), y0 = (int)Math.Floor(sy);
        double fx = sx - x0, fy = sy - y0;
        int x1 = Math.Clamp(x0 + 1, 0, map.Width - 1), y1 = Math.Clamp(y0 + 1, 0, map.Height - 1);
        x0 = Math.Clamp(x0, 0, map.Width - 1);
        y0 = Math.Clamp(y0, 0, map.Height - 1);
        double v00 = map.At(c, x0, y0), v10 = map.At(c, x1, y0), v01 = map.At(c, x0, y1), v11 = map.At(c, x1, y1);
        return (float)((v00 * (1 - fx) + v10 * fx) * (1 - fy) + (v01 * (1 - fx) + v11 * fx) * fy);
    }

    /// <summary>讀取專案切片設定；沒有設定檔時回傳 null。</summary>
#if !VZ_SHARED_RUNTIME // 以下只在工作站使用，產線 SDK 不編入
    public static SegmentationTileSettings? TryLoadProjectSettings(string nodeDir)
    {
        var path = Path.Combine(nodeDir, ProjectSettingsFileName);
        if (!File.Exists(path))
            return null;
        var s = JsonFileStore.TryRead<SegmentationTileSettings>(path, "切片設定檔", out _);
        s?.Clamp();
        return s;
    }

    /// <summary>把切片設定寫入專案設定檔。</summary>
    public static void SaveProjectSettings(string nodeDir, SegmentationTileSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var copy = settings.Clone();
        copy.Clamp();
        Directory.CreateDirectory(nodeDir);
        JsonFileStore.Write(Path.Combine(nodeDir, ProjectSettingsFileName), copy);
    }
#endif
}
