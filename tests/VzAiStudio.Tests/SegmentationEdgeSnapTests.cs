using System.Diagnostics;
using VzAiStudio.Core.Segmentation;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>監督分割半自動貼邊標注（最新演算法升級 P0-2）的純 CPU 測試。</summary>
public sealed class SegmentationEdgeSnapTests
{
    private readonly ITestOutputHelper _output;

    public SegmentationEdgeSnapTests(ITestOutputHelper output) => _output = output;

    private const int W = 782;
    private const int H = 582;

    /// <summary>合成金屬螺絲（帶輕微反光條紋）＋黑色背景。</summary>
    private static RgbImageBuffer MakeMetalScrew(int seed)
    {
        var rnd = new Random(seed);
        var img = new RgbImageBuffer(W, H, new byte[W * H * 3]);
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int i = img.Index(x, y);
                double nx = (x - 391) / 300.0, ny = (y - 291) / 230.0;
                int v = nx * nx + ny * ny <= 1 ? 155 + rnd.Next(-12, 12) + (int)(18 * Math.Sin(x / 9.0)) : rnd.Next(0, 8);
                img.Rgb[i] = (byte)v;
                img.Rgb[i + 1] = (byte)Math.Min(255, v + 2);
                img.Rgb[i + 2] = (byte)Math.Min(255, v + 5);
            }
        }

        return img;
    }

    private static void PaintEllipse(RgbImageBuffer img, bool[] gt, double cx, double cy, double rx, double ry, byte r, byte g, byte b, int seed)
    {
        var rnd = new Random(seed);
        for (int y = 0; y < img.Height; y++)
        {
            for (int x = 0; x < img.Width; x++)
            {
                double nx = (x + 0.5 - cx) / rx, ny = (y + 0.5 - cy) / ry;
                double wobble = 1 + 0.15 * Math.Sin(Math.Atan2(ny, nx) * 5);
                if (nx * nx + ny * ny <= wobble * wobble)
                {
                    int i = img.Index(x, y);
                    img.Rgb[i] = (byte)Math.Clamp(r + rnd.Next(-8, 9), 0, 255);
                    img.Rgb[i + 1] = (byte)Math.Clamp(g + rnd.Next(-6, 7), 0, 255);
                    img.Rgb[i + 2] = (byte)Math.Clamp(b + rnd.Next(-5, 6), 0, 255);
                    gt[y * img.Width + x] = true;
                }
            }
        }
    }

    private static double IoU(byte[] mask, bool[] gt)
    {
        int inter = 0, union = 0;
        for (int i = 0; i < gt.Length; i++)
        {
            bool m = mask[i] != 0;
            if (m && gt[i]) inter++;
            if (m || gt[i]) union++;
        }

        return union == 0 ? 0 : inter / (double)union;
    }

    private static byte[] RectMask(MaskRect r)
    {
        var m = new byte[W * H];
        for (int y = Math.Max(0, r.Y); y < Math.Min(H, r.Bottom); y++)
            for (int x = Math.Max(0, r.X); x < Math.Min(W, r.Right); x++)
                m[y * W + x] = 1;
        return m;
    }

    private static int CountDarkSelected(RgbImageBuffer img, byte[] mask, byte threshold)
    {
        int n = 0;
        for (int y = 0; y < img.Height; y++)
            for (int x = 0; x < img.Width; x++)
                if (mask[y * img.Width + x] != 0 && img.Gray(x, y) < threshold) n++;
        return n;
    }

    [Fact]
    public void BoxSnap_MetalRustPatch_BeatsRawBox_AndSkipsBlackBackground()
    {
        var img = MakeMetalScrew(7);
        var gt = new bool[W * H];
        PaintEllipse(img, gt, 330, 260, 48, 30, 140, 80, 40, 11);
        var box = new MaskRect(250, 200, 160, 120);

        var result = EdgeSnapEngine.SnapBox(img, box);
        Assert.True(result.Success, result.Message);
        double iou = IoU(result.Mask, gt);
        double boxIou = IoU(RectMask(box), gt);
        _output.WriteLine($"貼邊框選 IoU={iou:0.###}，原始矩形框 IoU={boxIou:0.###}，耗時 {result.ElapsedMilliseconds:0.#} ms");
        Assert.True(iou > boxIou + 0.3, $"貼邊 IoU {iou:0.###} 應明顯優於原始框 {boxIou:0.###}");
        Assert.True(iou > 0.85, $"貼邊 IoU {iou:0.###} 應貼近真實鏽斑");
        Assert.Equal(0, CountDarkSelected(img, result.Mask, 20));
        Assert.NotEmpty(result.Contours);
        Assert.All(result.Contours, c => Assert.True(c.Count >= 3));

        // 鏽斑靠近螺絲邊緣、框的外環一半落在黑底時，也不可把黑底誤標。
        var edgeImg = MakeMetalScrew(3);
        var edgeGt = new bool[W * H];
        PaintEllipse(edgeImg, edgeGt, 640, 291, 40, 28, 130, 75, 38, 5);
        var edgeBox = new MaskRect(580, 245, 120, 92);
        var edge = EdgeSnapEngine.SnapBox(edgeImg, edgeBox);
        Assert.True(edge.Success, edge.Message);
        double edgeIou = IoU(edge.Mask, edgeGt);
        _output.WriteLine($"邊緣鏽斑貼邊框選 IoU={edgeIou:0.###}，原始框 IoU={IoU(RectMask(edgeBox), edgeGt):0.###}");
        Assert.True(edgeIou > IoU(RectMask(edgeBox), edgeGt) + 0.3);
        Assert.Equal(0, CountDarkSelected(edgeImg, edge.Mask, 20));
    }

    [Fact]
    public void PointSnap_ThreadDefect_SticksToDefect_WithoutLeaking()
    {
        // 螺牙：週期亮暗條紋，中央一個暗色缺損。
        var rnd = new Random(5);
        var img = new RgbImageBuffer(W, H, new byte[W * H * 3]);
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int i = img.Index(x, y);
                int v = x < 120 || x > 660 ? 5 : (int)(140 + 60 * Math.Sin(y / 14.0 * Math.PI * 2) + rnd.Next(-6, 6));
                v = Math.Clamp(v, 0, 255);
                img.Rgb[i] = (byte)v;
                img.Rgb[i + 1] = (byte)v;
                img.Rgb[i + 2] = (byte)v;
            }
        }

        var gt = new bool[W * H];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                double nx = (x + 0.5 - 400) / 26.0, ny = (y + 0.5 - 300) / 14.0;
                if (nx * nx + ny * ny <= 1)
                {
                    int i = img.Index(x, y);
                    img.Rgb[i] = 55;
                    img.Rgb[i + 1] = 50;
                    img.Rgb[i + 2] = 48;
                    gt[y * W + x] = true;
                }
            }
        }

        var result = EdgeSnapEngine.SnapPoint(img, 400, 300);
        Assert.True(result.Success, result.Message);
        double iou = IoU(result.Mask, gt);
        int leak = 0, hit = 0, total = 0;
        for (int i = 0; i < gt.Length; i++)
        {
            if (gt[i]) total++;
            if (result.Mask[i] == 0) continue;
            if (gt[i]) hit++; else leak++;
        }

        _output.WriteLine($"螺牙缺損貼邊點選 IoU={iou:0.###}，命中 {hit}/{total}，外溢 {leak}，範圍 {result.Bounds}");
        Assert.True(iou > 0.85, $"IoU {iou:0.###} 應貼合缺損");
        Assert.True(leak <= total * 0.1, $"外溢像素 {leak} 過多");
        Assert.Equal(0, CountDarkSelected(img, result.Mask, 20));

        // 金屬上的鏽斑點選也應貼合。
        var rust = MakeMetalScrew(7);
        var rustGt = new bool[W * H];
        PaintEllipse(rust, rustGt, 330, 260, 48, 30, 140, 80, 40, 11);
        var pr = EdgeSnapEngine.SnapPoint(rust, 330, 260);
        Assert.True(pr.Success, pr.Message);
        double rustIou = IoU(pr.Mask, rustGt);
        _output.WriteLine($"鏽斑貼邊點選 IoU={rustIou:0.###}");
        Assert.True(rustIou > 0.85);
        Assert.Equal(0, CountDarkSelected(rust, pr.Mask, 20));
    }

    [Fact]
    public void ExtremeInputs_ReturnEmpty_WithoutCrashing()
    {
        var black = RgbImageBuffer.CreateSolid(100, 80, 0, 0, 0);
        var solid = RgbImageBuffer.CreateSolid(100, 80, 120, 120, 120);
        var img = MakeMetalScrew(1);

        var cases = new (string Name, EdgeSnapResult Result)[]
        {
            ("全黑框選", EdgeSnapEngine.SnapBox(black, new MaskRect(10, 10, 50, 40))),
            ("全黑點選", EdgeSnapEngine.SnapPoint(black, 50, 40)),
            ("純色框選", EdgeSnapEngine.SnapBox(solid, new MaskRect(10, 10, 50, 40))),
            ("純色點選", EdgeSnapEngine.SnapPoint(solid, 50, 40)),
            ("框在影像外", EdgeSnapEngine.SnapBox(solid, new MaskRect(500, 500, 20, 20))),
            ("負寬框", EdgeSnapEngine.SnapBox(solid, new MaskRect(10, 10, -5, 20))),
            ("零高框", EdgeSnapEngine.SnapBox(solid, new MaskRect(10, 10, 20, 0))),
            ("點在影像外", EdgeSnapEngine.SnapPoint(solid, -1, 5)),
            ("點超出右下", EdgeSnapEngine.SnapPoint(solid, 100, 80)),
            ("空影像框選", EdgeSnapEngine.SnapBox(null, new MaskRect(1, 1, 5, 5))),
            ("空影像點選", EdgeSnapEngine.SnapPoint(null, 1, 1)),
            ("邊界裁切純黑角落", EdgeSnapEngine.SnapBox(img, new MaskRect(-30, -20, 40, 30)))
        };

        foreach (var (name, r) in cases)
        {
            _output.WriteLine($"{name}：Success={r.Success}，像素={r.SelectedPixels}，{r.Message}");
            Assert.False(r.Success, name);
            Assert.Equal(0, r.SelectedPixels);
            Assert.All(r.Mask, v => Assert.Equal(0, v));
            Assert.False(string.IsNullOrWhiteSpace(r.Message));
        }

        // 部分超出邊界的框會被裁切，仍可正常貼邊。
        var gt = new bool[W * H];
        var rust = MakeMetalScrew(9);
        PaintEllipse(rust, gt, 150, 291, 30, 22, 140, 80, 40, 2);
        var clipped = EdgeSnapEngine.SnapBox(rust, new MaskRect(-40, 240, 250, 100));
        _output.WriteLine($"邊界裁切框選：Success={clipped.Success}，IoU={IoU(clipped.Mask, gt):0.###}");
        Assert.True(clipped.Success, clipped.Message);
        Assert.True(IoU(clipped.Mask, gt) > 0.8);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Performance_782x582_CpuSingleCall(bool box)
    {
        var img = MakeMetalScrew(7);
        var gt = new bool[W * H];
        PaintEllipse(img, gt, 330, 260, 48, 30, 140, 80, 40, 11);
        EdgeSnapResult Run() => box
            ? EdgeSnapEngine.SnapBox(img, new MaskRect(250, 200, 160, 120))
            : EdgeSnapEngine.SnapPoint(img, 330, 260);

        Assert.True(Run().Success);
        var times = new List<double>();
        for (int i = 0; i < 5; i++)
        {
            var sw = Stopwatch.StartNew();
            var r = Run();
            sw.Stop();
            Assert.True(r.Success);
            times.Add(sw.Elapsed.TotalMilliseconds);
        }

        times.Sort();
        double median = times[times.Count / 2];
        string mode = box ? "貼邊框選" : "貼邊點選";
#if DEBUG
        // Debug 組建未最佳化，且完整測試平行執行時會互相搶 CPU，只設寬裕的防退化上限；< 200 ms 目標以 Release 組建驗證。
        _output.WriteLine($"{mode} 782×582 Debug 中位數 {median:0.#} ms（各次：{string.Join(", ", times.Select(t => t.ToString("0.#")))}）；防退化上限 1500 ms，< 200 ms 目標以 Release 驗證。");
        Assert.True(median < 1500, $"{mode} Debug 中位數 {median:0.#} ms 超過 1500 ms");
#else
        _output.WriteLine($"{mode} 782×582 Release 中位數 {median:0.#} ms（各次：{string.Join(", ", times.Select(t => t.ToString("0.#")))}）");
        Assert.True(median < 200, $"{mode} Release 中位數 {median:0.#} ms 超過 200 ms");
#endif
    }

    private static SegmentationEditorState NewEditor(RgbImageBuffer image)
    {
        var doc = new SegmentationAnnotationDocument();
        LabelPaletteService.Normalize(doc.Palette);
        var editor = new SegmentationEditorState(doc, new MaskCanvas(image.Width, image.Height))
        {
            CurrentImage = image
        };
        return editor;
    }

    [Fact]
    public void Preview_AdjustSensitivity_Apply_Undo_RestoresPreviousAnnotation()
    {
        var img = MakeMetalScrew(7);
        var gt = new bool[W * H];
        PaintEllipse(img, gt, 330, 260, 48, 30, 140, 80, 40, 11);
        var editor = NewEditor(img);
        // 先用畫筆留下一段既有標注，確認 Undo 會回到這個狀態。
        editor.BeginStroke();
        editor.PaintStamp(100, 100);
        editor.EndStroke();
        var before = editor.Canvas.Clone();
        ushort paint = editor.PaintValue();

        var preview = editor.PreviewEdgeSnapBox(new MaskRect(250, 200, 160, 120));
        Assert.True(preview.Success, preview.Message);
        Assert.True(editor.HasEdgeSnapPreview);
        Assert.Same(editor.EdgeSnapPreviewMask, editor.CombinedPreviewMask);
        Assert.Equal(before.Defect, editor.Canvas.Defect); // 預覽不改正式標注

        editor.EdgeSnapOptions.Sensitivity = 35;
        var recomputed = editor.RecomputeEdgeSnapPreview();
        Assert.NotNull(recomputed);
        Assert.True(recomputed!.Success, recomputed.Message);
        Assert.Equal(before.Defect, editor.Canvas.Defect);
        int previewPixels = editor.EdgeSnapPreviewMask!.Count(v => v != 0);
        Assert.True(previewPixels > 0);

        var applied = editor.ApplyEdgeSnapPreview();
        Assert.True(applied.Success, applied.Message);
        Assert.False(editor.HasEdgeSnapPreview);
        int written = 0;
        for (int i = 0; i < editor.Canvas.Defect.Length; i++)
        {
            if (recomputed.Mask[i] == 0) continue;
            written++;
            Assert.Equal(paint, editor.Canvas.Defect[i]);
        }

        Assert.Equal(previewPixels, written);
        Assert.True(editor.CanUndo);

        Assert.True(editor.Undo());
        Assert.Equal(before.Defect, editor.Canvas.Defect);
        Assert.Equal(before.Focus, editor.Canvas.Focus);
        Assert.Equal(before.Ignore, editor.Canvas.Ignore);

        Assert.True(editor.Redo());
        Assert.Equal(written + before.Defect.Count(v => v != 0), editor.Canvas.Defect.Count(v => v != 0));
    }

    [Fact]
    public void Preview_Cancel_DoesNotChangeAnnotation()
    {
        var img = MakeMetalScrew(7);
        var gt = new bool[W * H];
        PaintEllipse(img, gt, 330, 260, 48, 30, 140, 80, 40, 11);
        var editor = NewEditor(img);
        editor.BeginStroke();
        editor.PaintStamp(120, 420);
        editor.EndStroke();
        var before = editor.Canvas.Clone();

        var preview = editor.PreviewEdgeSnapPoint(330, 260);
        Assert.True(preview.Success, preview.Message);
        Assert.True(editor.HasEdgeSnapPreview);
        editor.CancelEdgeSnapPreview();
        Assert.False(editor.HasEdgeSnapPreview);
        Assert.Null(editor.CombinedPreviewMask);
        Assert.Equal(before.Defect, editor.Canvas.Defect);

        var apply = editor.ApplyEdgeSnapPreview();
        Assert.False(apply.Success);
        Assert.Equal(before.Defect, editor.Canvas.Defect);

        // 失敗的貼邊（例如點在黑底）不會留下預覽。
        var dark = editor.PreviewEdgeSnapPoint(5, 5);
        Assert.False(dark.Success);
        Assert.False(editor.HasEdgeSnapPreview);
        Assert.Equal(before.Defect, editor.Canvas.Defect);
    }
}
