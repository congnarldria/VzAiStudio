namespace VzAiStudio.Core.Training;

/// <summary>
/// 精度等級推薦。短邊縮放為 256 × 等級，長邊等比例。
/// </summary>
public static class PrecisionLevelRecommender
{
    public const int BaseShortSide = 256;

    /// <summary>依影像短邊自動推薦 1～20 的精度等級。</summary>
    public static int RecommendLevel(IEnumerable<(int Width, int Height)> sizes)
    {
        var shorts = sizes
            .Where(s => s.Width > 0 && s.Height > 0)
            .Select(s => Math.Min(s.Width, s.Height))
            .OrderBy(v => v)
            .ToList();
        if (shorts.Count == 0)
            return 1;

        int median = shorts[shorts.Count / 2];
        int level = (int)Math.Round(median / (double)BaseShortSide);
        return Math.Clamp(level, 1, 20);
    }

    /// <summary>計算實際網路輸入寬高。</summary>
    public static (int Width, int Height) ResolveInputSize(
        SegmentationTrainConfig config,
        int imageWidth,
        int imageHeight)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Clamp();
        if (config.CustomInputWidth is > 0 && config.CustomInputHeight is > 0)
            return (config.CustomInputWidth.Value, config.CustomInputHeight.Value);

        int level = config.PrecisionMode == PrecisionLevelMode.Manual
            ? config.PrecisionLevel
            : RecommendLevel([(imageWidth, imageHeight)]);
        level = Math.Clamp(level, 1, 20);
        int shortTarget = BaseShortSide * level;
        if (imageWidth <= 0 || imageHeight <= 0)
            return (shortTarget, shortTarget);

        if (imageWidth <= imageHeight)
        {
            int w = shortTarget;
            int h = Math.Max(1, (int)Math.Round(imageHeight * (shortTarget / (double)imageWidth)));
            return (w, h);
        }
        else
        {
            int h = shortTarget;
            int w = Math.Max(1, (int)Math.Round(imageWidth * (shortTarget / (double)imageHeight)));
            return (w, h);
        }
    }
}
