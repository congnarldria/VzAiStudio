using System.Globalization;

namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 標注遮罩疊加層的透明度計算（純資料運算，不依賴 WPF）。
/// 規則：
/// 1. 填色不透明度可由使用者在 0%～100% 之間調整；0% 代表「透明（純外框）」。
/// 2. 0% 時遮罩內部完全透明，但缺陷／重點學習區／不學習區的邊界像素仍以高不透明度（約 220/255）
///    畫出類別顏色的輪廓，讓使用者看穿底圖紋理的同時仍能看清標注邊界。
/// 3. 半透明時邊界輪廓至少與填色一樣明顯（取填色 alpha 與輪廓 alpha 的較大值）。
/// 輸出為 WPF Bgra32（非預乘）排列：B、G、R、A。
/// </summary>
/// <summary>分割工作區頂部圖層顯示開關選項。</summary>
public sealed class OverlayVisibilityOptions
{
    public bool ShowDefect { get; set; } = true;
    public bool ShowIgnore { get; set; } = true;
    public bool ShowPrediction { get; set; } = true;
    public bool ShowFocus { get; set; } = true;
}

public static class AnnotationOverlayComposer
{
    /// <summary>預設填色不透明度（標準 45%，與舊版遮罩透明度預設一致）。</summary>
    public const double DefaultFillOpacity = 0.45;

    /// <summary>純外框模式下邊界輪廓的 alpha（約 86%）。</summary>
    public const byte OutlineAlpha = 220;

    /// <summary>重點學習區顏色（黃）。</summary>
    public static readonly (byte R, byte G, byte B) FocusColor = (241, 196, 0);

    /// <summary>不學習區顏色（灰）。</summary>
    public static readonly (byte R, byte G, byte B) IgnoreColor = (130, 120, 120);

    /// <summary>測試推論結果疊加色（青藍，與人工紅色缺陷遮罩明顯區分）。</summary>
    public static readonly (byte R, byte G, byte B) PredictionColor = (0, 229, 255);

    /// <summary>把不透明度限制在 0.0～1.0；NaN 或無限大時回到預設值。</summary>
    public static double ClampOpacity(double opacity)
    {
        if (double.IsNaN(opacity) || double.IsInfinity(opacity))
            return DefaultFillOpacity;
        return Math.Clamp(opacity, 0.0, 1.0);
    }

    /// <summary>把百分比（0～100）轉成 0.0～1.0 的不透明度。</summary>
    public static double FromPercent(double percent)
    {
        if (double.IsNaN(percent) || double.IsInfinity(percent))
            return DefaultFillOpacity;
        return Math.Clamp(percent, 0.0, 100.0) / 100.0;
    }

    /// <summary>不透明度轉成顯示用百分比整數。</summary>
    public static int ToPercent(double opacity) => (int)Math.Round(ClampOpacity(opacity) * 100.0);

    /// <summary>填色 alpha。</summary>
    public static byte FillAlpha(double opacity) => (byte)Math.Round(ClampOpacity(opacity) * 255.0);

    /// <summary>邊界輪廓 alpha：至少維持 OutlineAlpha，填色更濃時跟著填色。</summary>
    public static byte BoundaryAlpha(double opacity) => Math.Max(FillAlpha(opacity), OutlineAlpha);

    /// <summary>解析 #RRGGBB；失敗時回傳備援顏色。</summary>
    public static (byte R, byte G, byte B) ParseColor(string? hex, (byte R, byte G, byte B) fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return fallback;
        var value = hex.Trim();
        if (value.StartsWith('#'))
            value = value[1..];
        if (value.Length != 6 ||
            !byte.TryParse(value.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) ||
            !byte.TryParse(value.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) ||
            !byte.TryParse(value.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
            return fallback;
        return (r, g, b);
    }

    /// <summary>
    /// 取得目前畫筆實際會塗上的顏色，供筆刷游標預覽使用。
    /// 缺陷圖層使用目前繪製類別的顏色；重點學習區為黃色；不學習區為灰色。
    /// </summary>
    public static (byte R, byte G, byte B) ResolveBrushColor(LabelPalette palette, AnnotationLayerType layer)
    {
        ArgumentNullException.ThrowIfNull(palette);
        if (layer == AnnotationLayerType.FocusLearning)
            return FocusColor;
        if (layer == AnnotationLayerType.Ignore)
            return IgnoreColor;
        byte id = LabelPaletteService.ResolvePaintId(palette);
        var cls = palette.Classes.FirstOrDefault(c => c.Id == id);
        return ParseColor(cls?.Color, (0xE7, 0x4C, 0x3C));
    }

    /// <summary>
    /// 產生分割畫布的 BGRA 疊加層像素（全部圖層開啟）。
    /// </summary>
    public static byte[] ComposeBgra(MaskCanvas canvas, LabelPalette palette, double fillOpacity, byte[]? smartPreview) =>
        ComposeBgra(canvas, palette, fillOpacity, smartPreview, visibility: null, predictionMask: null);

    /// <summary>
    /// 產生分割畫布的 BGRA 疊加層像素，支援依圖層開關顯示／隱藏：
    /// 缺陷標註 → 重點學習區 → 不學習區 → 測試推論結果 → 智能標注預覽。
    /// </summary>
    public static byte[] ComposeBgra(
        MaskCanvas canvas,
        LabelPalette palette,
        double fillOpacity,
        byte[]? smartPreview,
        OverlayVisibilityOptions? visibility,
        byte[]? predictionMask = null)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(palette);
        bool showDefect = visibility?.ShowDefect ?? true;
        bool showFocus = visibility?.ShowFocus ?? true;
        bool showIgnore = visibility?.ShowIgnore ?? true;
        bool showPrediction = visibility?.ShowPrediction ?? true;

        int width = canvas.Width;
        int height = canvas.Height;
        var pixels = new byte[width * height * 4];
        byte fill = FillAlpha(fillOpacity);
        byte edge = BoundaryAlpha(fillOpacity);
        byte hatchLow = (byte)(fill / 2);
        byte predFill = (byte)Math.Min(160, Math.Max(40, (int)fill));

        var colorById = new Dictionary<byte, (byte R, byte G, byte B, bool Visible)>();
        foreach (var c in palette.Classes)
            colorById[c.Id] = (ParseColor(c.Color, (0xE7, 0x4C, 0x3C)).R, ParseColor(c.Color, (0xE7, 0x4C, 0x3C)).G, ParseColor(c.Color, (0xE7, 0x4C, 0x3C)).B, c.Visible);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = y * width + x;
                int p = i * 4;

                if (showDefect)
                {
                    ushort id = canvas.Defect[i];
                    if (id != 0 && colorById.TryGetValue((byte)id, out var color) && color.Visible)
                    {
                        bool boundary = IsDefectBoundary(canvas, x, y, id);
                        Write(pixels, p, color.R, color.G, color.B, boundary ? edge : fill);
                    }
                }

                if (showFocus && canvas.Focus[i] != 0)
                {
                    bool boundary = IsBinaryBoundary(canvas.Focus, width, height, x, y);
                    Write(pixels, p, FocusColor.R, FocusColor.G, FocusColor.B, boundary ? edge : fill);
                }

                if (showIgnore && canvas.Ignore[i] != 0)
                {
                    // 不學習區保留斜線感的交錯紋理，與缺陷色區隔；透明度跟著使用者設定。
                    bool boundary = IsBinaryBoundary(canvas.Ignore, width, height, x, y);
                    bool hatch = ((x + y) & 3) == 0;
                    byte a = boundary ? edge : (hatch ? fill : hatchLow);
                    Write(pixels, p, IgnoreColor.R, IgnoreColor.G, IgnoreColor.B, a);
                }

                if (showPrediction && predictionMask is not null && i < predictionMask.Length && predictionMask[i] != 0)
                {
                    bool boundary = IsBinaryBoundary(predictionMask, width, height, x, y);
                    Write(pixels, p, PredictionColor.R, PredictionColor.G, PredictionColor.B, boundary ? edge : predFill);
                }

                if (smartPreview is not null && i < smartPreview.Length && smartPreview[i] != 0)
                {
                    Write(pixels, p, 40, 180, 255, 140);
                }
            }
        }

        return pixels;
    }

    /// <summary>
    /// 其他模組「不學習區」疊加的填色 alpha：以舊版固定 alpha 為標準 45% 時的外觀，
    /// 依使用者不透明度等比例縮放，0% 時內部完全透明。
    /// </summary>
    public static byte ScaledIgnoreFillAlpha(double opacity, byte legacyAlpha)
    {
        double scaled = legacyAlpha * ClampOpacity(opacity) / DefaultFillOpacity;
        return (byte)Math.Clamp((int)Math.Round(scaled), 0, 255);
    }

    /// <summary>二值遮罩（例如不學習區）的某像素是否位於邊界，供純外框模式畫輪廓。</summary>
    public static bool IsMaskBoundary(byte[] mask, int width, int height, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(mask);
        if (x < 0 || y < 0 || x >= width || y >= height)
            return false;
        if (mask[y * width + x] == 0)
            return false;
        return IsBinaryBoundary(mask, width, height, x, y);
    }
    /// <summary>
    /// 來源在上（straight alpha）疊到目的像素上的標準 source-over 計算，供測試驗證半透明疊加。
    /// </summary>
    public static (byte R, byte G, byte B) BlendOver((byte R, byte G, byte B) destination, (byte R, byte G, byte B) source, byte sourceAlpha)
    {
        double a = sourceAlpha / 255.0;
        byte Mix(byte d, byte s) => (byte)Math.Round(s * a + d * (1.0 - a));
        return (Mix(destination.R, source.R), Mix(destination.G, source.G), Mix(destination.B, source.B));
    }

    private static void Write(byte[] pixels, int p, byte r, byte g, byte b, byte a)
    {
        pixels[p] = b;
        pixels[p + 1] = g;
        pixels[p + 2] = r;
        pixels[p + 3] = a;
    }

    private static bool IsDefectBoundary(MaskCanvas canvas, int x, int y, ushort id)
    {
        int w = canvas.Width, h = canvas.Height;
        if (x == 0 || y == 0 || x == w - 1 || y == h - 1)
            return true;
        return canvas.Defect[y * w + x - 1] != id
            || canvas.Defect[y * w + x + 1] != id
            || canvas.Defect[(y - 1) * w + x] != id
            || canvas.Defect[(y + 1) * w + x] != id;
    }

    private static bool IsBinaryBoundary(byte[] mask, int w, int h, int x, int y)
    {
        if (x == 0 || y == 0 || x == w - 1 || y == h - 1)
            return true;
        return mask[y * w + x - 1] == 0
            || mask[y * w + x + 1] == 0
            || mask[(y - 1) * w + x] == 0
            || mask[(y + 1) * w + x] == 0;
    }
}
