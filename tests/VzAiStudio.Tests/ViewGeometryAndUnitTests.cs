using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Tests;

public sealed class ViewGeometryAndUnitTests
{
    [Fact]
    public void PixelPercentRoundTrip_DoesNotProduceNaN()
    {
        Assert.Equal(50, ViewUnitConverter.PixelToPercentX(200, 400), 6);
        Assert.Equal(200, ViewUnitConverter.PercentToPixelX(50, 400), 6);
        Assert.Equal(25, ViewUnitConverter.ConvertDisplay(100, ViewCoordUnit.Pixel, ViewCoordUnit.Percent, 400), 6);
        Assert.Equal(100, ViewUnitConverter.ConvertDisplay(25, ViewCoordUnit.Percent, ViewCoordUnit.Pixel, 400), 6);

        var zero = Assert.Throws<StudioException>(() => ViewUnitConverter.PixelToPercentX(10, 0));
        Assert.Contains("大於 0", zero.Message);
        var nan = Assert.Throws<StudioException>(() => ViewUnitConverter.ToPixel(double.NaN, ViewCoordUnit.Pixel, 100));
        Assert.Contains("有效數值", nan.Message);
    }

    [Fact]
    public void RotatedRect_CornersHitTestAndHandles()
    {
        var view = new ViewItem { Cx = 50, Cy = 40, Width = 20, Height = 10, AngleDeg = 0 };
        var corners = ViewGeometry.GetCorners(view);
        Assert.Equal(4, corners.Length);
        Assert.Equal(40, corners[0].X, 6);
        Assert.Equal(35, corners[0].Y, 6);

        Assert.True(ViewGeometry.ContainsPoint(view, 50, 40));
        Assert.False(ViewGeometry.ContainsPoint(view, 10, 10));

        view.AngleDeg = 90;
        Assert.True(ViewGeometry.ContainsPoint(view, 50, 48));
        Assert.False(ViewGeometry.ContainsPoint(view, 62, 40));

        var handles = ViewGeometry.GetHandles(view);
        Assert.True(handles.ContainsKey(ViewHandleKind.Rotate));
        var large = new ViewItem { Cx = 80, Cy = 80, Width = 60, Height = 40, AngleDeg = 0 };
        Assert.Equal(ViewHandleKind.Move, ViewGeometry.HitHandle(large, 80, 80));
    }

    [Fact]
    public void HandleDrag_ResizeAndRotate()
    {
        var view = new ViewItem { Cx = 50, Cy = 50, Width = 20, Height = 20, AngleDeg = 0 };
        ViewGeometry.ApplyHandleDrag(view, ViewHandleKind.Move, 50, 50, 60, 55);
        Assert.Equal(60, view.Cx, 6);
        Assert.Equal(55, view.Cy, 6);

        ViewGeometry.ApplyHandleDrag(view, ViewHandleKind.EdgeE, 70, 55, 80, 55);
        Assert.True(view.Width > 20);

        var before = view.AngleDeg;
        ViewGeometry.ApplyHandleDrag(view, ViewHandleKind.Rotate, view.Cx, view.Cy - 20, view.Cx + 20, view.Cy);
        Assert.NotEqual(before, view.AngleDeg);
    }

    [Fact]
    public void ErodeDilate_ClampsWhenShrinkWouldReachZero()
    {
        var (w, h, clamped) = ViewErodeDilate.Apply(10, 8, -10);
        Assert.True(clamped);
        Assert.True(w >= ViewGeometry.MinViewSize);
        Assert.True(h >= ViewGeometry.MinViewSize);

        var view = new ViewItem { Width = 20, Height = 20 };
        ViewErodeDilate.ApplyToView(view, -100);
        var (ew, eh) = ViewGeometry.EffectiveSize(view);
        Assert.True(ew >= ViewGeometry.MinViewSize);
        Assert.True(eh >= ViewGeometry.MinViewSize);

        var grown = ViewErodeDilate.Apply(10, 10, 3);
        Assert.Equal(16, grown.Width, 6);
        Assert.False(grown.Clamped);
    }

    [Fact]
    public void RotatedIoU_IdenticalIsOne_DisjointIsZero()
    {
        var a = new ViewItem { Cx = 10, Cy = 10, Width = 10, Height = 10 };
        var b = a.Clone();
        Assert.Equal(1, ViewGeometry.RotatedRectIoU(a, b), 5);

        b.Cx = 100;
        Assert.Equal(0, ViewGeometry.RotatedRectIoU(a, b), 5);
    }
}
