using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Viewing;

/// <summary>
/// 腐蝕／膨脹：正值外擴、負值內縮。內縮後寬高必須大於 0，否則夾到最小尺寸。
/// </summary>
public static class ViewErodeDilate
{
    public static double ClampAmount(double width, double height, double amount, ViewCoordUnit unit, double imageWidth, double imageHeight)
    {
        ViewGeometry.EnsureFinite(width, "寬");
        ViewGeometry.EnsureFinite(height, "高");
        ViewGeometry.EnsureFinite(amount, "腐蝕膨脹");
        if (width <= 0 || height <= 0)
            throw new StudioException("視圖寬高必須大於 0，無法套用腐蝕膨脹。");

        var amountPx = unit == ViewCoordUnit.Percent
            ? ViewUnitConverter.PercentToPixelX(amount, Math.Max(imageWidth, ViewGeometry.MinViewSize))
            : amount;

        // 內縮後有效寬高至少保留 MinViewSize。
        var minAmount = -Math.Min(width, height) / 2.0 + ViewGeometry.MinViewSize / 2.0;
        if (amountPx < minAmount)
            amountPx = minAmount;

        return unit == ViewCoordUnit.Percent
            ? ViewUnitConverter.PixelToPercentX(amountPx, Math.Max(imageWidth, ViewGeometry.MinViewSize))
            : amountPx;
    }

    public static (double Width, double Height, bool Clamped) Apply(double width, double height, double amountPx)
    {
        ViewGeometry.EnsureFinite(width, "寬");
        ViewGeometry.EnsureFinite(height, "高");
        ViewGeometry.EnsureFinite(amountPx, "腐蝕膨脹");
        if (width <= 0 || height <= 0)
            throw new StudioException("視圖寬高必須大於 0，無法套用腐蝕膨脹。");

        var nextW = width + 2.0 * amountPx;
        var nextH = height + 2.0 * amountPx;
        bool clamped = false;
        if (nextW < ViewGeometry.MinViewSize)
        {
            nextW = ViewGeometry.MinViewSize;
            clamped = true;
        }

        if (nextH < ViewGeometry.MinViewSize)
        {
            nextH = ViewGeometry.MinViewSize;
            clamped = true;
        }

        return (nextW, nextH, clamped);
    }

    public static void ApplyToView(ViewItem view, double amountPx)
    {
        ArgumentNullException.ThrowIfNull(view);
        var minAmount = -Math.Min(view.Width, view.Height) / 2.0 + ViewGeometry.MinViewSize / 2.0;
        view.ErodeDilate = Math.Max(amountPx, minAmount);
        var (w, h, _) = Apply(view.Width, view.Height, view.ErodeDilate);
        if (w < ViewGeometry.MinViewSize || h < ViewGeometry.MinViewSize)
            throw new StudioException("腐蝕後視圖寬高必須大於 0。");
    }
}
