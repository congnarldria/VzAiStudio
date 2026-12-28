using VzAiStudio.Core.Pipeline;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Tests;

/// <summary>上游分割遮罩裁切、旋轉轉正與座標反算精度。</summary>
public sealed class SegmentationCropViewTests
{
    [Fact]
    public void AxisAlignedCrop_DefaultNoRotation_CopiesPixelsWithoutInterpolation()
    {
        var image = RgbImageBuffer.CreateSolid(40, 30, 10, 20, 30);
        image.FillRect(8, 6, 12, 8, 200, 10, 10);
        var mask = new byte[40 * 30];
        FillMaskRect(mask, 40, 8, 6, 12, 8, 1);

        var service = new SegmentationCropViewService();
        var views = service.BuildCropViews(image, mask, new SegmentationCropOptions
        {
            ClassId = 1,
            ClassName = "工件",
            ClassNames = { [1] = "工件" },
            Padding = 2,
            EnableRotationDeskew = false
        });

        var view = Assert.Single(views);
        Assert.False(view.RotationDeskewApplied);
        Assert.True(view.Transform.AxisAligned);
        Assert.Equal(0, view.Transform.AngleDeg);
        Assert.Equal(6, view.Transform.OriginX);
        Assert.Equal(4, view.Transform.OriginY);
        Assert.Equal(16, view.Width);
        Assert.Equal(12, view.Height);

        view.Image.GetPixel(4, 4, out byte r, out byte g, out byte b);
        Assert.Equal(200, r);
        Assert.Equal(10, g);
        Assert.Equal(10, b);

        var mapped = view.Transform.MapCropToOriginal(4, 4);
        Assert.Equal(10, mapped.X, 6);
        Assert.Equal(8, mapped.Y, 6);
        var back = view.Transform.MapOriginalToCrop(mapped.X, mapped.Y);
        Assert.Equal(4, back.X, 6);
        Assert.Equal(4, back.Y, 6);
    }

    [Fact]
    public void MultiComponent_AndLargestOnly_AreSupported()
    {
        var image = RgbImageBuffer.CreateSolid(32, 24, 0, 0, 0);
        var mask = new byte[32 * 24];
        FillMaskRect(mask, 32, 2, 2, 4, 4, 1);
        FillMaskRect(mask, 32, 20, 10, 8, 6, 1);
        var service = new SegmentationCropViewService();

        var all = service.BuildCropViews(image, mask, new SegmentationCropOptions
        {
            ClassId = 1,
            ComponentMode = CropComponentMode.AllComponents
        });
        Assert.Equal(2, all.Count);

        var largest = service.BuildCropViews(image, mask, new SegmentationCropOptions
        {
            ClassId = 1,
            ComponentMode = CropComponentMode.LargestComponent
        });
        var only = Assert.Single(largest);
        Assert.Equal(48, only.ComponentArea);
    }

    [Fact]
    public void RotationDeskew_MinAreaRect_AndInverseMapping_RoundTripWithinTolerance()
    {
        const int w = 80;
        const int h = 80;
        var image = RgbImageBuffer.CreateSolid(w, h, 15, 15, 15);
        var mask = new byte[w * h];
        DrawRotatedBar(image, mask, cx: 40, cy: 40, length: 28, thickness: 8, angleDeg: 30);

        var service = new SegmentationCropViewService();
        var views = service.BuildCropViews(image, mask, new SegmentationCropOptions
        {
            ClassId = 1,
            EnableRotationDeskew = true,
            Padding = 1
        });
        var view = Assert.Single(views);
        Assert.True(view.RotationDeskewApplied);
        Assert.False(view.Transform.AxisAligned);
        Assert.True(view.Width >= view.Height);

        // 小圖中心應接近工件中心。
        var center = view.Transform.MapCropToOriginal((view.Width - 1) / 2.0, (view.Height - 1) / 2.0);
        Assert.InRange(center.X, 37, 43);
        Assert.InRange(center.Y, 37, 43);

        var cropPt = new CropPoint(view.Width * 0.25, view.Height * 0.5);
        var original = view.Transform.MapCropToOriginal(cropPt.X, cropPt.Y);
        var roundTrip = view.Transform.MapOriginalToCrop(original.X, original.Y);
        Assert.InRange(roundTrip.X, cropPt.X - 0.05, cropPt.X + 0.05);
        Assert.InRange(roundTrip.Y, cropPt.Y - 0.05, cropPt.Y + 0.05);

        var defectMask = new byte[view.Width * view.Height];
        int dx = view.Width / 2;
        int dy = view.Height / 2;
        for (int yy = dy - 1; yy <= dy + 1; yy++)
        for (int xx = dx - 1; xx <= dx + 1; xx++)
        {
            if ((uint)xx < (uint)view.Width && (uint)yy < (uint)view.Height)
                defectMask[yy * view.Width + xx] = 2;
        }
        var mappedMask = service.MapMaskToOriginal(view, defectMask, view.Width, view.Height);
        int hit = Array.FindIndex(mappedMask, v => v == 2);
        Assert.True(hit >= 0);
        int ox = hit % w;
        int oy = hit / w;
        Assert.InRange(ox, 36, 44);
        Assert.InRange(oy, 36, 44);

        var defect = new CropDefectSample
        {
            ClassId = 2,
            ClassName = "刮痕",
            Score = 0.88,
            Box = new CropBox(dx - 1, dy - 1, 3, 3),
            Center = new CropPoint(dx, dy),
            Contour =
            [
                new CropPoint(dx - 1, dy - 1),
                new CropPoint(dx + 1, dy - 1),
                new CropPoint(dx + 1, dy + 1),
                new CropPoint(dx - 1, dy + 1)
            ],
            Mask = defectMask,
            MaskWidth = view.Width,
            MaskHeight = view.Height
        };
        var mapped = service.MapDefectToOriginal(view, defect);
        Assert.InRange(mapped.Center.X, 36, 44);
        Assert.InRange(mapped.Center.Y, 36, 44);
        Assert.Equal(4, mapped.Contour.Count);
        Assert.True(mapped.Area >= 1);
        Assert.True(mapped.Box.Width > 0 && mapped.Box.Height > 0);
    }

    [Fact]
    public void InverseMapping_AxisAligned_PolygonBoxAndCenter_AreExact()
    {
        var image = RgbImageBuffer.CreateSolid(20, 20, 1, 2, 3);
        var mask = new byte[20 * 20];
        FillMaskRect(mask, 20, 5, 4, 6, 5, 1);
        var service = new SegmentationCropViewService();
        var view = Assert.Single(service.BuildCropViews(image, mask, new SegmentationCropOptions { ClassId = 1 }));

        var defect = new CropDefectSample
        {
            ClassId = 2,
            ClassName = "缺陷",
            Box = new CropBox(1, 1, 2, 2),
            Center = new CropPoint(2, 2),
            Contour = [new CropPoint(1, 1), new CropPoint(3, 1), new CropPoint(3, 3), new CropPoint(1, 3)]
        };
        var mapped = service.MapDefectToOriginal(view, defect);
        Assert.Equal(6, mapped.Box.X, 6);
        Assert.Equal(5, mapped.Box.Y, 6);
        Assert.Equal(7, mapped.Center.X, 6);
        Assert.Equal(6, mapped.Center.Y, 6);
        Assert.Equal(6, mapped.Contour[0].X, 6);
        Assert.Equal(5, mapped.Contour[0].Y, 6);
    }

    private static void FillMaskRect(byte[] mask, int width, int x, int y, int w, int h, byte classId)
    {
        for (int yy = y; yy < y + h; yy++)
        for (int xx = x; xx < x + w; xx++)
            mask[yy * width + xx] = classId;
    }

    private static void DrawRotatedBar(
        RgbImageBuffer image,
        byte[] mask,
        double cx,
        double cy,
        double length,
        double thickness,
        double angleDeg)
    {
        double rad = angleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                double dx = (x + 0.5) - cx;
                double dy = (y + 0.5) - cy;
                double lx = dx * cos + dy * sin;
                double ly = -dx * sin + dy * cos;
                if (Math.Abs(lx) <= length / 2.0 && Math.Abs(ly) <= thickness / 2.0)
                {
                    image.FillRect(x, y, 1, 1, 220, 180, 40);
                    mask[y * image.Width + x] = 1;
                }
            }
        }
    }
}
