using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Tests;

public sealed class SegmentationDrawingTests
{
    [Fact]
    public void CircleAndSquareBrush_StampExpectedPixels()
    {
        var canvas = new MaskCanvas(21, 21);
        var clip = MaskClip.Full(21, 21);
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.Defect, 10, 10, 5, BrushShape.Circle, 1, clip, false, null);
        Assert.Equal(1, canvas.Defect[canvas.Index(10, 10)]);
        Assert.Equal(1, canvas.Defect[canvas.Index(12, 10)]);
        Assert.Equal(0, canvas.Defect[canvas.Index(13, 13)]);

        var square = new MaskCanvas(21, 21);
        BrushStampEngine.Stamp(square, AnnotationLayerType.Defect, 10, 10, 5, BrushShape.Square, 1, clip, false, null);
        Assert.Equal(1, square.Defect[square.Index(8, 8)]);
        Assert.Equal(1, square.Defect[square.Index(12, 12)]);
        Assert.Equal(0, square.Defect[square.Index(7, 10)]);
    }

    [Fact]
    public void LineBrush_HasNoGapsAlongBresenham()
    {
        var canvas = new MaskCanvas(40, 20);
        var clip = MaskClip.Full(40, 20);
        BrushStampEngine.StampLine(canvas, AnnotationLayerType.Defect, 2, 3, 35, 16, 1, BrushShape.Circle, 1, clip, false, null);
        foreach (var p in BrushStampEngine.Bresenham(2, 3, 35, 16))
            Assert.Equal(1, canvas.Defect[canvas.Index(p.X, p.Y)]);

        var squareLine = new MaskCanvas(30, 20);
        BrushStampEngine.StampLine(squareLine, AnnotationLayerType.Defect, 1, 10, 28, 10, 3, BrushShape.Square, 1, clip: MaskClip.Full(30, 20), false, null);
        for (int x = 1; x <= 28; x++)
            Assert.Equal(1, squareLine.Defect[squareLine.Index(x, 10)]);
        Assert.Equal(1, squareLine.Defect[squareLine.Index(10, 9)]);
        Assert.Equal(1, squareLine.Defect[squareLine.Index(10, 11)]);
    }

    [Fact]
    public void PenFill_HandlesConcaveLShapeAndSelfIntersectionWithoutCrash()
    {
        var canvas = new MaskCanvas(30, 30);
        var clip = MaskClip.Full(30, 30);
        MaskPoint[] lShape =
        [
            new(2, 2), new(20, 2), new(20, 8), new(8, 8), new(8, 20), new(2, 20)
        ];
        PolygonFillEngine.Fill(canvas, AnnotationLayerType.Defect, lShape, 1, clip);
        Assert.Equal(1, canvas.Defect[canvas.Index(4, 4)]);
        Assert.Equal(1, canvas.Defect[canvas.Index(4, 18)]);
        Assert.Equal(0, canvas.Defect[canvas.Index(15, 15)]);

        var bowtie = new MaskCanvas(20, 20);
        MaskPoint[] selfIntersect = [new(2, 2), new(17, 17), new(17, 2), new(2, 17)];
        var ex = Record.Exception(() => PolygonFillEngine.Fill(bowtie, AnnotationLayerType.Defect, selfIntersect, 1, MaskClip.Full(20, 20)));
        Assert.Null(ex);
        Assert.Contains(bowtie.Defect, v => v == 1);
    }

    [Fact]
    public void PencilFill_ClosesAndFillsInterior()
    {
        var canvas = new MaskCanvas(24, 24);
        MaskPoint[] freehand = [new(4, 4), new(18, 5), new(17, 18), new(5, 17), new(4, 4)];
        PolygonFillEngine.Fill(canvas, AnnotationLayerType.Defect, freehand, 1, MaskClip.Full(24, 24));
        Assert.Equal(1, canvas.Defect[canvas.Index(10, 10)]);
        Assert.Equal(0, canvas.Defect[canvas.Index(1, 1)]);
    }

    [Fact]
    public void TwoPointCircle_FillsAreaAndBoundary()
    {
        var canvas = new MaskCanvas(40, 40);
        PolygonFillEngine.FillCircle(canvas, AnnotationLayerType.Defect, 20, 20, 8, 1, MaskClip.Full(40, 40));
        Assert.Equal(1, canvas.Defect[canvas.Index(20, 20)]);
        Assert.Equal(1, canvas.Defect[canvas.Index(28, 20)]);
        Assert.Equal(0, canvas.Defect[canvas.Index(30, 20)]);
        int area = canvas.Defect.Count(v => v == 1);
        Assert.InRange(area, 180, 230);
    }

    [Fact]
    public void Eraser_SpecificClass_DoesNotDamageOtherClasses()
    {
        var canvas = new MaskCanvas(16, 16);
        var clip = MaskClip.Full(16, 16);
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.Defect, 5, 5, 5, BrushShape.Square, 1, clip, false, null);
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.Defect, 10, 10, 5, BrushShape.Square, 2, clip, false, null);
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.Defect, 8, 8, 9, BrushShape.Circle, 0, clip, erase: true, eraseOnlyClass: 1);
        Assert.Equal(0, canvas.Defect[canvas.Index(5, 5)]);
        Assert.Equal(2, canvas.Defect[canvas.Index(10, 10)]);

        BrushStampEngine.StampLine(canvas, AnnotationLayerType.Defect, 8, 10, 12, 10, 3, BrushShape.Square, 0, clip, erase: true, eraseOnlyClass: 2);
        Assert.Equal(0, canvas.Defect[canvas.Index(10, 10)]);
    }

    [Fact]
    public void Invert_RespectsViewClip()
    {
        var canvas = new MaskCanvas(10, 10);
        canvas.Defect[canvas.Index(1, 1)] = 1;
        var allowed = new bool[100];
        for (int y = 0; y < 5; y++)
        for (int x = 0; x < 5; x++)
            allowed[y * 10 + x] = true;
        var clip = new MaskClip(10, 10, allowed);
        MorphologyEngine.Invert(canvas, AnnotationLayerType.Defect, 1, clip);
        Assert.Equal(0, canvas.Defect[canvas.Index(1, 1)]);
        Assert.Equal(1, canvas.Defect[canvas.Index(2, 2)]);
        Assert.Equal(0, canvas.Defect[canvas.Index(8, 8)]);
    }

    [Fact]
    public void Morphology_SpecificClass_DoesNotCrossBoundsOrOverwriteOthers()
    {
        var canvas = new MaskCanvas(12, 12);
        canvas.Defect[canvas.Index(0, 0)] = 1;
        canvas.Defect[canvas.Index(6, 6)] = 2;
        MorphologyEngine.ApplyToClass(canvas, AnnotationLayerType.Defect, 1, 2, StructuringElementShape.Square, MaskClip.Full(12, 12));
        Assert.Equal(1, canvas.Defect[canvas.Index(1, 1)]);
        Assert.Equal(2, canvas.Defect[canvas.Index(6, 6)]);
        Assert.Equal(0, canvas.Defect[canvas.Index(11, 11)]);

        MorphologyEngine.ApplyToClass(canvas, AnnotationLayerType.Defect, 1, -1, StructuringElementShape.Circle, MaskClip.Full(12, 12));
        Assert.Equal(2, canvas.Defect[canvas.Index(6, 6)]);
    }
}
