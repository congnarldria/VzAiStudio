using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Tests;

public sealed class AutoTilingEngineTests
{
    [Theory]
    [InlineData(4096, 3000, 512, 512, 64, AutoSplitBoundaryMode.ShiftIn)]
    [InlineData(1000, 1000, 256, 256, 0, AutoSplitBoundaryMode.ShiftIn)]
    [InlineData(1000, 1000, 256, 256, 32, AutoSplitBoundaryMode.IncludePartial)]
    [InlineData(300, 200, 512, 512, 0, AutoSplitBoundaryMode.ShiftIn)]
    [InlineData(300, 200, 512, 512, 0, AutoSplitBoundaryMode.IncludePartial)]
    [InlineData(1024, 768, 256, 256, 0, AutoSplitBoundaryMode.IncludePartial)]
    [InlineData(1025, 769, 256, 256, 16, AutoSplitBoundaryMode.ShiftIn)]
    [InlineData(800, 600, 200, 150, 50, AutoSplitBoundaryMode.IncludePartial)]
    public void Generate_CoversValidRegion_WithoutGap(
        double imageW, double imageH, double tileW, double tileH, double overlap, AutoSplitBoundaryMode mode)
    {
        var settings = new AutoSplitSettings
        {
            TileWidth = tileW,
            TileHeight = tileH,
            Overlap = overlap,
            BoundaryMode = mode
        };
        var tiles = AutoTilingEngine.Generate(imageW, imageH, settings);
        Assert.NotEmpty(tiles);
        Assert.True(AutoTilingEngine.CoversImageWithoutGap(imageW, imageH, tiles, mode));

        if (imageW <= 64 && imageH <= 64)
            AssertPixelCoverage(imageW, imageH, tiles);
        else
            AssertSampledCoverage(imageW, imageH, tiles);
    }

    [Fact]
    public void SmallImage_PixelCoverage_IsComplete()
    {
        var settings = new AutoSplitSettings
        {
            TileWidth = 16,
            TileHeight = 16,
            Overlap = 4,
            BoundaryMode = AutoSplitBoundaryMode.ShiftIn
        };
        var tiles = AutoTilingEngine.Generate(40, 30, settings);
        AssertPixelCoverage(40, 30, tiles);
    }

    [Fact]
    public void PadHint_MarksPadding_AndKeepsFixedSize()
    {
        var settings = new AutoSplitSettings
        {
            TileWidth = 128,
            TileHeight = 128,
            Overlap = 0,
            BoundaryMode = AutoSplitBoundaryMode.PadHint
        };
        var tiles = AutoTilingEngine.Generate(300, 200, settings);
        Assert.All(tiles, t => Assert.Equal(128, t.Width));
        Assert.Contains(tiles, t => t.PadRight > 0 || t.PadBottom > 0);
    }

    [Fact]
    public void OverlapPercent_AndInvalidOverlap_AreRejectedOrConverted()
    {
        var settings = new AutoSplitSettings
        {
            TileWidth = 100,
            TileHeight = 80,
            Overlap = 25,
            OverlapUnit = AutoSplitOverlapUnit.Percent,
            BoundaryMode = AutoSplitBoundaryMode.IncludePartial
        };
        Assert.Equal(25, AutoTilingEngine.ResolveOverlap(100, settings), 6);
        var preview = AutoTilingEngine.Preview(250, 180, settings);
        Assert.True(preview.TileCount > 0);
        Assert.Contains("欄", preview.SummaryText);

        settings.Overlap = 100;
        var ex = Assert.Throws<StudioException>(() => AutoTilingEngine.Generate(250, 180, settings));
        Assert.Contains("重疊度", ex.Message);
    }

    [Fact]
    public void TileImageRoundTrip_PreservesCoordinates()
    {
        var settings = new AutoSplitSettings
        {
            TileWidth = 64,
            TileHeight = 64,
            Overlap = 8,
            BoundaryMode = AutoSplitBoundaryMode.ShiftIn
        };
        var tiles = AutoTilingEngine.Generate(200, 150, settings);
        foreach (var tile in tiles)
        {
            var image = AutoTilingEngine.TileToImage(tile, 3.5, 4.25);
            Assert.True(AutoTilingEngine.ImageToTile(tiles, image.X, image.Y, out var found, out var lx, out var ly));
            Assert.NotNull(found);
            var back = AutoTilingEngine.TileToImage(found!, lx, ly);
            Assert.Equal(image.X, back.X, 6);
            Assert.Equal(image.Y, back.Y, 6);
        }
    }

    [Fact]
    public void SkipFullyMasked_RemovesCoveredTiles()
    {
        var masks = new List<ViewMaskRegion>
        {
            ViewMaskEngine.CreateRectangle(0, 0, 40, 40, ViewMaskMode.Exclude)
        };
        var settings = new AutoSplitSettings
        {
            TileWidth = 20,
            TileHeight = 20,
            Overlap = 0,
            BoundaryMode = AutoSplitBoundaryMode.IncludePartial,
            SkipFullyMasked = true
        };
        var tiles = AutoTilingEngine.Generate(80, 80, settings, masks, invertMask: false);
        Assert.DoesNotContain(tiles, t => t.X + t.Width <= 40 && t.Y + t.Height <= 40);
        Assert.Contains(tiles, t => t.X >= 40 || t.Y >= 40);
    }

    private static void AssertPixelCoverage(double imageW, double imageH, IReadOnlyList<AutoSplitTile> tiles)
    {
        int w = (int)Math.Ceiling(imageW);
        int h = (int)Math.Ceiling(imageH);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double px = Math.Min(imageW - 1e-6, x + 0.5);
                double py = Math.Min(imageH - 1e-6, y + 0.5);
                Assert.True(
                    tiles.Any(t => px >= t.X - 1e-6 && py >= t.Y - 1e-6 && px <= t.X + t.Width + 1e-6 && py <= t.Y + t.Height + 1e-6),
                    $"像素 ({px},{py}) 未被任何切塊覆蓋");
            }
        }
    }

    private static void AssertSampledCoverage(double imageW, double imageH, IReadOnlyList<AutoSplitTile> tiles)
    {
        for (int i = 0; i <= 20; i++)
        {
            for (int j = 0; j <= 20; j++)
            {
                double px = imageW * i / 20.0;
                double py = imageH * j / 20.0;
                px = Math.Min(imageW - 1e-6, Math.Max(0, px == imageW ? imageW - 1e-6 : px));
                py = Math.Min(imageH - 1e-6, Math.Max(0, py == imageH ? imageH - 1e-6 : py));
                Assert.True(
                    tiles.Any(t => px >= t.X - 1e-6 && py >= t.Y - 1e-6 && px <= t.X + t.Width + 1e-6 && py <= t.Y + t.Height + 1e-6),
                    $"抽樣點 ({px},{py}) 未被覆蓋");
            }
        }
    }
}
