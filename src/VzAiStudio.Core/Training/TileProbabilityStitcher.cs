using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Core.Training;

/// <summary>
/// 把切塊機率圖以重疊羽化加權融合回原圖尺寸（TileToImage），避免邊界接縫。
/// </summary>
public static class TileProbabilityStitcher
{
    public sealed class TilePrediction
    {
        public AutoSplitTile Tile { get; set; } = new();
        public ProbabilityMap Map { get; set; } = new();
    }

    public static ProbabilityMap Stitch(
        int imageWidth,
        int imageHeight,
        int numClasses,
        IReadOnlyList<TilePrediction> tiles)
    {
        if (imageWidth <= 0 || imageHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(imageWidth), "原圖尺寸無效。");
        if (numClasses <= 0)
            throw new ArgumentOutOfRangeException(nameof(numClasses));

        var acc = new float[numClasses * imageWidth * imageHeight];
        var weight = new float[imageWidth * imageHeight];

        foreach (var item in tiles)
        {
            var tile = item.Tile;
            var map = item.Map;
            int tw = Math.Max(1, (int)Math.Round(tile.Width));
            int th = Math.Max(1, (int)Math.Round(tile.Height));
            int x0 = (int)Math.Round(tile.X);
            int y0 = (int)Math.Round(tile.Y);

            for (int ly = 0; ly < th; ly++)
            {
                int iy = y0 + ly;
                if ((uint)iy >= (uint)imageHeight)
                    continue;
                for (int lx = 0; lx < tw; lx++)
                {
                    int ix = x0 + lx;
                    if ((uint)ix >= (uint)imageWidth)
                        continue;

                    float w = FeatherWeight(lx, ly, tw, th);
                    int pi = iy * imageWidth + ix;
                    weight[pi] += w;

                    int sx = Math.Clamp(lx * map.Width / tw, 0, Math.Max(0, map.Width - 1));
                    int sy = Math.Clamp(ly * map.Height / th, 0, Math.Max(0, map.Height - 1));
                    for (int c = 0; c < numClasses; c++)
                    {
                        float score = 0;
                        if (map.NumClasses > c && map.Width > 0 && map.Height > 0)
                            score = map.At(c, sx, sy);
                        acc[(c * imageHeight + iy) * imageWidth + ix] += score * w;
                    }
                }
            }
        }

        var output = new ProbabilityMap
        {
            Width = imageWidth,
            Height = imageHeight,
            NumClasses = numClasses,
            Scores = new float[numClasses * imageWidth * imageHeight]
        };

        for (int y = 0; y < imageHeight; y++)
        {
            for (int x = 0; x < imageWidth; x++)
            {
                int pi = y * imageWidth + x;
                float w = weight[pi];
                for (int c = 0; c < numClasses; c++)
                {
                    float v = w <= 1e-8f ? 0 : acc[(c * imageHeight + y) * imageWidth + x] / w;
                    output.Scores[(c * imageHeight + y) * imageWidth + x] = v;
                }
            }
        }

        return output;
    }

    /// <summary>靠近切塊邊緣的權重較低，重疊區因此平滑過渡。</summary>
    public static float FeatherWeight(int x, int y, int width, int height)
    {
        if (width <= 1 || height <= 1)
            return 1f;
        float dx = Math.Min(x + 0.5f, width - x - 0.5f) / (width * 0.5f);
        float dy = Math.Min(y + 0.5f, height - y - 0.5f) / (height * 0.5f);
        float w = Math.Clamp(Math.Min(dx, dy), 0.05f, 1f);
        return w;
    }
}
