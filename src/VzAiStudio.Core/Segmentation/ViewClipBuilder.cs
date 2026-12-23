using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 依視圖轉換器的旋轉矩形建立標注有效範圍。整圖模式不裁切。
/// </summary>
public static class ViewClipBuilder
{
    public const string FullViewId = "full";

    public static MaskClip FromView(int imageWidth, int imageHeight, ViewItem? view)
    {
        if (view is null)
            return MaskClip.Full(imageWidth, imageHeight);

        var allowed = new bool[imageWidth * imageHeight];
        var box = ViewGeometry.GetAxisAlignedBounds(view);
        int x0 = Math.Clamp((int)Math.Floor(box.MinX), 0, imageWidth - 1);
        int y0 = Math.Clamp((int)Math.Floor(box.MinY), 0, imageHeight - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(box.MaxX), 0, imageWidth - 1);
        int y1 = Math.Clamp((int)Math.Ceiling(box.MaxY), 0, imageHeight - 1);
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                if (ViewGeometry.ContainsPoint(view, x + 0.5, y + 0.5))
                    allowed[y * imageWidth + x] = true;
            }
        }

        return new MaskClip(imageWidth, imageHeight, allowed);
    }
}
