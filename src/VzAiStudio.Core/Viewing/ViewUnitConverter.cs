using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Viewing;

/// <summary>
/// 像素與比例換算。影像寬高必須大於 0，避免除以零或產生 NaN。
/// </summary>
public static class ViewUnitConverter
{
    public static void EnsureImageSize(double imageWidth, double imageHeight)
    {
        ViewGeometry.EnsureFinite(imageWidth, "影像寬");
        ViewGeometry.EnsureFinite(imageHeight, "影像高");
        if (imageWidth <= 0 || imageHeight <= 0)
            throw new StudioException("影像寬高必須大於 0，無法進行像素與比例換算。");
    }

    public static double PixelToPercentX(double pixels, double imageWidth)
    {
        EnsureImageSize(imageWidth, imageWidth);
        ViewGeometry.EnsureFinite(pixels, "像素值");
        return pixels / imageWidth * 100.0;
    }

    public static double PixelToPercentY(double pixels, double imageHeight)
    {
        EnsureImageSize(imageHeight, imageHeight);
        ViewGeometry.EnsureFinite(pixels, "像素值");
        return pixels / imageHeight * 100.0;
    }

    public static double PercentToPixelX(double percent, double imageWidth)
    {
        EnsureImageSize(imageWidth, imageWidth);
        ViewGeometry.EnsureFinite(percent, "比例值");
        return percent / 100.0 * imageWidth;
    }

    public static double PercentToPixelY(double percent, double imageHeight)
    {
        EnsureImageSize(imageHeight, imageHeight);
        ViewGeometry.EnsureFinite(percent, "比例值");
        return percent / 100.0 * imageHeight;
    }

    public static double ToDisplay(double pixelValue, ViewCoordUnit unit, double imageSpan)
    {
        if (unit == ViewCoordUnit.Pixel)
        {
            ViewGeometry.EnsureFinite(pixelValue, "像素值");
            return pixelValue;
        }

        return PixelToPercentX(pixelValue, imageSpan);
    }

    public static double ToPixel(double displayValue, ViewCoordUnit unit, double imageSpan)
    {
        if (unit == ViewCoordUnit.Pixel)
        {
            ViewGeometry.EnsureFinite(displayValue, "像素值");
            return displayValue;
        }

        return PercentToPixelX(displayValue, imageSpan);
    }

    /// <summary>切換單位時把顯示值換算到目標單位，結果必須是有限數。</summary>
    public static double ConvertDisplay(double displayValue, ViewCoordUnit from, ViewCoordUnit to, double imageSpan)
    {
        if (from == to)
        {
            ViewGeometry.EnsureFinite(displayValue, "顯示值");
            return displayValue;
        }

        var pixels = ToPixel(displayValue, from, imageSpan);
        var converted = ToDisplay(pixels, to, imageSpan);
        ViewGeometry.EnsureFinite(converted, "換算結果");
        return converted;
    }
}
