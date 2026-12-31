using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.AutoLabeling;

/// <summary>有 SAM 權重時，用框提示把雲端缺陷框轉成遮罩。</summary>
public interface ICloudBoxMaskRefiner
{
    bool TryBuildMask(
        RgbImageBuffer image,
        IReadOnlyList<CloudDefectBox> boxes,
        CancellationToken ct,
        out byte[] mask,
        out string note);
}

/// <summary>沒有 SAM 時，在每個缺陷框內自動像素標記疑似異常區，框外保持背景。</summary>
public static class CloudBoxMaskBuilder
{
    public static byte[] BuildFeatureMaskInsideBoxes(RgbImageBuffer image, IReadOnlyList<CloudDefectBox> boxes)
    {
        ArgumentNullException.ThrowIfNull(image);
        int n = image.Width * image.Height;
        var mask = new byte[n];
        if (boxes is null || boxes.Count == 0)
            return mask;

        var feature = SegmentationPreLabelService.GenerateFeatureIrregularDraft("cloud", "default", image);
        foreach (var box in boxes)
        {
            int x0 = Math.Clamp(box.X, 0, image.Width);
            int y0 = Math.Clamp(box.Y, 0, image.Height);
            int x1 = Math.Clamp(box.X + box.Width, 0, image.Width);
            int y1 = Math.Clamp(box.Y + box.Height, 0, image.Height);
            for (int y = y0; y < y1; y++)
            {
                int row = y * image.Width;
                for (int x = x0; x < x1; x++)
                {
                    int i = row + x;
                    if (feature.Mask[i] != 0)
                        mask[i] = 1;
                }
            }
        }

        return mask;
    }

    public static int CountForeground(byte[] mask)
    {
        int fg = 0;
        foreach (var v in mask)
        {
            if (v != 0)
                fg++;
        }

        return fg;
    }
}
