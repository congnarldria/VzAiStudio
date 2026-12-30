using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 標注筆透明顏色／透明度：不透明度鉗制、0% 純外框輪廓、半透明與實色疊加、類別顏色組合、偏好設定持久化。
/// </summary>
public sealed class AnnotationBrushOpacityTests
{
    private static LabelPalette Palette(string color = "#E74C3C")
    {
        var palette = LabelPaletteService.CreateDefault();
        palette.Classes[0].Color = color;
        return palette;
    }

    private static (byte B, byte G, byte R, byte A) Pixel(byte[] bgra, int width, int x, int y)
    {
        int p = (y * width + x) * 4;
        return (bgra[p], bgra[p + 1], bgra[p + 2], bgra[p + 3]);
    }

    /// <summary>建立 9×9 畫布，中央 5×5（x,y 在 2～6）塗上類別 1。</summary>
    private static MaskCanvas SquareCanvas()
    {
        var canvas = new MaskCanvas(9, 9);
        for (int y = 2; y <= 6; y++)
            for (int x = 2; x <= 6; x++)
                canvas.Defect[canvas.Index(x, y)] = 1;
        return canvas;
    }

    [Theory]
    [InlineData(-1.0, 0.0)]
    [InlineData(-0.2, 0.0)]
    [InlineData(0.0, 0.0)]
    [InlineData(0.25, 0.25)]
    [InlineData(0.45, 0.45)]
    [InlineData(1.0, 1.0)]
    [InlineData(1.5, 1.0)]
    [InlineData(double.NaN, 0.45)]
    public void Opacity_IsClampedToZeroOne(double input, double expected)
    {
        Assert.Equal(expected, AnnotationOverlayComposer.ClampOpacity(input), 6);
    }

    [Theory]
    [InlineData(-10, 0.0)]
    [InlineData(0, 0.0)]
    [InlineData(25, 0.25)]
    [InlineData(45, 0.45)]
    [InlineData(75, 0.75)]
    [InlineData(100, 1.0)]
    [InlineData(150, 1.0)]
    public void Percent_IsClampedAndConverted(double percent, double expected)
    {
        Assert.Equal(expected, AnnotationOverlayComposer.FromPercent(percent), 6);
    }

    [Fact]
    public void PercentText_RoundsToIntegerPercent()
    {
        Assert.Equal(0, AnnotationOverlayComposer.ToPercent(0));
        Assert.Equal(45, AnnotationOverlayComposer.ToPercent(0.45));
        Assert.Equal(100, AnnotationOverlayComposer.ToPercent(1));
        Assert.Equal(100, AnnotationOverlayComposer.ToPercent(3));
    }

    [Fact]
    public void ZeroOpacity_InteriorIsTransparent_ButBoundaryOutlineRemainsVisible()
    {
        var canvas = SquareCanvas();
        var pixels = AnnotationOverlayComposer.ComposeBgra(canvas, Palette(), 0.0, null);

        // 內部填色 alpha 為 0（完全透明，可看穿底圖）。
        Assert.Equal(0, Pixel(pixels, 9, 4, 4).A);
        Assert.Equal(0, Pixel(pixels, 9, 3, 3).A);

        // 邊界輪廓仍保有清楚的類別顏色（紅色 #E74C3C）與高 alpha。
        var edge = Pixel(pixels, 9, 2, 4);
        Assert.Equal(AnnotationOverlayComposer.OutlineAlpha, edge.A);
        Assert.True(edge.A >= 200);
        Assert.Equal(0xE7, edge.R);
        Assert.Equal(0x4C, edge.G);
        Assert.Equal(0x3C, edge.B);
        Assert.Equal(AnnotationOverlayComposer.OutlineAlpha, Pixel(pixels, 9, 4, 2).A);
        Assert.Equal(AnnotationOverlayComposer.OutlineAlpha, Pixel(pixels, 9, 6, 6).A);

        // 遮罩外的背景完全透明。
        Assert.Equal(0, Pixel(pixels, 9, 0, 0).A);
    }

    [Fact]
    public void ZeroOpacity_SinglePixelDefect_IsStillVisibleAsOutline()
    {
        var canvas = new MaskCanvas(5, 5);
        canvas.Defect[canvas.Index(2, 2)] = 1;
        var pixels = AnnotationOverlayComposer.ComposeBgra(canvas, Palette(), 0.0, null);
        Assert.Equal(AnnotationOverlayComposer.OutlineAlpha, Pixel(pixels, 5, 2, 2).A);
    }

    [Fact]
    public void ZeroOpacity_FocusAndIgnoreLayers_KeepOutline()
    {
        var canvas = new MaskCanvas(9, 9);
        for (int y = 2; y <= 6; y++)
        {
            for (int x = 2; x <= 6; x++)
            {
                canvas.Focus[canvas.Index(x, y)] = 1;
                canvas.Ignore[canvas.Index(x, y)] = 1;
            }
        }

        var focusOnly = new MaskCanvas(9, 9);
        for (int y = 2; y <= 6; y++)
            for (int x = 2; x <= 6; x++)
                focusOnly.Focus[focusOnly.Index(x, y)] = 1;
        var focusPixels = AnnotationOverlayComposer.ComposeBgra(focusOnly, Palette(), 0.0, null);
        Assert.Equal(0, Pixel(focusPixels, 9, 4, 4).A);
        Assert.Equal(AnnotationOverlayComposer.OutlineAlpha, Pixel(focusPixels, 9, 2, 4).A);

        var ignoreOnly = new MaskCanvas(9, 9);
        for (int y = 2; y <= 6; y++)
            for (int x = 2; x <= 6; x++)
                ignoreOnly.Ignore[ignoreOnly.Index(x, y)] = 1;
        var ignorePixels = AnnotationOverlayComposer.ComposeBgra(ignoreOnly, Palette(), 0.0, null);
        Assert.Equal(0, Pixel(ignorePixels, 9, 4, 4).A);
        Assert.Equal(AnnotationOverlayComposer.OutlineAlpha, Pixel(ignorePixels, 9, 2, 4).A);
    }

    [Theory]
    [InlineData(0.25, 64)]
    [InlineData(0.45, 115)]
    [InlineData(0.75, 191)]
    [InlineData(1.0, 255)]
    public void SemiTransparentAndSolid_FillAlphaMatchesOpacity(double opacity, int expectedAlpha)
    {
        var canvas = SquareCanvas();
        var pixels = AnnotationOverlayComposer.ComposeBgra(canvas, Palette(), opacity, null);
        var interior = Pixel(pixels, 9, 4, 4);
        Assert.Equal(expectedAlpha, interior.A);
        Assert.Equal(0xE7, interior.R);

        // 邊界至少與填色一樣明顯。
        Assert.True(Pixel(pixels, 9, 2, 4).A >= interior.A);
    }

    [Fact]
    public void BlendOver_ComputesSourceOverCorrectly()
    {
        // 50% 紅色疊在白色上 ≈ 粉紅。
        var half = AnnotationOverlayComposer.BlendOver((255, 255, 255), (255, 0, 0), 128);
        Assert.Equal(255, half.R);
        Assert.InRange(half.G, 126, 128);
        Assert.InRange(half.B, 126, 128);

        // alpha 0：完全保留底圖；alpha 255：完全是標注色。
        Assert.Equal(((10, 20, 30)), AnnotationOverlayComposer.BlendOver((10, 20, 30), (200, 100, 50), 0));
        Assert.Equal(((200, 100, 50)), AnnotationOverlayComposer.BlendOver((10, 20, 30), (200, 100, 50), 255));

        // 0% 純外框的內部像素疊加後等於原底圖。
        var canvas = SquareCanvas();
        var pixels = AnnotationOverlayComposer.ComposeBgra(canvas, Palette(), 0.0, null);
        var interior = Pixel(pixels, 9, 4, 4);
        var blended = AnnotationOverlayComposer.BlendOver((90, 90, 95), (interior.R, interior.G, interior.B), interior.A);
        Assert.Equal(((byte)90, (byte)90, (byte)95), blended);
    }

    [Fact]
    public void ClassColorChange_CombinesWithOpacity()
    {
        var canvas = SquareCanvas();
        var red = AnnotationOverlayComposer.ComposeBgra(canvas, Palette("#E74C3C"), 0.45, null);
        var cyan = AnnotationOverlayComposer.ComposeBgra(canvas, Palette("#00FFFF"), 0.45, null);
        var cyanZero = AnnotationOverlayComposer.ComposeBgra(canvas, Palette("#00FFFF"), 0.0, null);

        Assert.Equal(0xE7, Pixel(red, 9, 4, 4).R);
        Assert.Equal(0x00, Pixel(cyan, 9, 4, 4).R);
        Assert.Equal(0xFF, Pixel(cyan, 9, 4, 4).G);
        Assert.Equal(0xFF, Pixel(cyan, 9, 4, 4).B);
        Assert.Equal(Pixel(red, 9, 4, 4).A, Pixel(cyan, 9, 4, 4).A);

        // 換色後 0% 純外框的輪廓也使用新顏色。
        var edge = Pixel(cyanZero, 9, 2, 4);
        Assert.Equal(0x00, edge.R);
        Assert.Equal(0xFF, edge.G);
        Assert.Equal(AnnotationOverlayComposer.OutlineAlpha, edge.A);
    }

    [Fact]
    public void HiddenClass_IsNotDrawn()
    {
        var palette = Palette();
        palette.Classes[0].Visible = false;
        var pixels = AnnotationOverlayComposer.ComposeBgra(SquareCanvas(), palette, 0.45, null);
        Assert.Equal(0, Pixel(pixels, 9, 4, 4).A);
        Assert.Equal(0, Pixel(pixels, 9, 2, 4).A);
    }

    [Fact]
    public void BrushCursorColor_FollowsSelectedClassAndLayer()
    {
        var palette = LabelPaletteService.CreateDefault();
        var second = LabelPaletteService.Add(palette, "壓傷", "#00FFFF");
        palette.UseDefaultLabel = false;
        palette.SelectedLabelId = second.Id;

        var defect = AnnotationOverlayComposer.ResolveBrushColor(palette, AnnotationLayerType.Defect);
        Assert.Equal(((byte)0x00, (byte)0xFF, (byte)0xFF), defect);
        Assert.Equal(AnnotationOverlayComposer.FocusColor, AnnotationOverlayComposer.ResolveBrushColor(palette, AnnotationLayerType.FocusLearning));
        Assert.Equal(AnnotationOverlayComposer.IgnoreColor, AnnotationOverlayComposer.ResolveBrushColor(palette, AnnotationLayerType.Ignore));

        palette.UseDefaultLabel = true;
        palette.DefaultLabelId = 1;
        Assert.Equal(((byte)0x2E, (byte)0xCC, (byte)0x71), AnnotationOverlayComposer.ResolveBrushColor(palette, AnnotationLayerType.Defect));
    }

    [Fact]
    public void IgnoreOverlayOfOtherModules_ScalesWithOpacity()
    {
        Assert.Equal(0, AnnotationOverlayComposer.ScaledIgnoreFillAlpha(0, 140));
        Assert.Equal(140, AnnotationOverlayComposer.ScaledIgnoreFillAlpha(0.45, 140));
        Assert.Equal(90, AnnotationOverlayComposer.ScaledIgnoreFillAlpha(0.45, 90));
        Assert.Equal(255, AnnotationOverlayComposer.ScaledIgnoreFillAlpha(1.0, 140));

        var mask = new byte[9 * 9];
        for (int y = 2; y <= 6; y++)
            for (int x = 2; x <= 6; x++)
                mask[y * 9 + x] = 1;
        Assert.True(AnnotationOverlayComposer.IsMaskBoundary(mask, 9, 9, 2, 4));
        Assert.False(AnnotationOverlayComposer.IsMaskBoundary(mask, 9, 9, 4, 4));
        Assert.False(AnnotationOverlayComposer.IsMaskBoundary(mask, 9, 9, 0, 0));
    }

    [Fact]
    public void Preferences_DefaultIsStandardSemiTransparent()
    {
        using var tmp = new TempWorkspace();
        var pref = tmp.Session.Preferences.LoadPreferences();
        Assert.Equal(0.45, pref.AnnotationFillOpacity, 6);
    }

    [Fact]
    public void Preferences_SaveAndLoadOpacity()
    {
        using var tmp = new TempWorkspace();
        var pref = tmp.Session.Preferences.LoadPreferences();
        pref.AnnotationFillOpacity = 0.0;
        tmp.Session.Preferences.SavePreferences(pref);
        Assert.Equal(0.0, tmp.Session.Preferences.LoadPreferences().AnnotationFillOpacity, 6);

        pref.AnnotationFillOpacity = 0.75;
        tmp.Session.Preferences.SavePreferences(pref);
        Assert.Equal(0.75, new StudioPreferencesService(tmp.SettingsDir).LoadPreferences().AnnotationFillOpacity, 6);

        // 超出範圍的值在儲存時被鉗制。
        pref.AnnotationFillOpacity = 4;
        tmp.Session.Preferences.SavePreferences(pref);
        Assert.Equal(1.0, tmp.Session.Preferences.LoadPreferences().AnnotationFillOpacity, 6);
    }

    [Fact]
    public void Preferences_OldFileWithoutOpacityField_UsesDefault()
    {
        using var tmp = new TempWorkspace();
        var path = Path.Combine(tmp.SettingsDir, StudioPreferencesService.PreferencesFileName);
        File.WriteAllText(path, """
            {
              "format": "vzpref",
              "formatVersion": 1,
              "themeName": "深色工業",
              "defaultDeviceMode": "Cpu",
              "showAutoSaveVersionHint": false,
              "defaultWorkspaceFolder": "",
              "defaultProjectFolder": "",
              "logLevel": "警告"
            }
            """);
        var pref = tmp.Session.Preferences.LoadPreferences();
        Assert.Equal(0.45, pref.AnnotationFillOpacity, 6);
        Assert.Equal("警告", pref.LogLevel);
        Assert.False(pref.ShowAutoSaveVersionHint);

        // 之後儲存其他偏好時，透明度欄位會一起寫入且維持預設。
        tmp.Session.Preferences.SavePreferences(pref);
        Assert.Contains("annotationFillOpacity", File.ReadAllText(path));
    }
}
