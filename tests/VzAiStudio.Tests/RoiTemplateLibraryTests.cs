using System.Diagnostics;
using System.Text.Json;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.GeometricMatching;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>
/// P2-4：多型號 ROI 模板複用（區域建模概念）測試。全程純 CPU，模板庫與匯出檔皆位於獨立暫存目錄並於 finally 清除。
/// </summary>
public sealed class RoiTemplateLibraryTests
{
    private readonly ITestOutputHelper _output;

    public RoiTemplateLibraryTests(ITestOutputHelper output) => _output = output;

    private static string NewTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vz-roi-template-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // 清除失敗時再試一次
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    private static ViewItem MakeView(string id, double cx, double cy, double w, double h, double angle = 0) => new()
    {
        ViewId = id,
        TransformGroupId = "g_" + id,
        Cx = cx,
        Cy = cy,
        Width = w,
        Height = h,
        AngleDeg = angle,
        Source = ViewSourceKind.Manual
    };

    /// <summary>建立 640×480 來源文件：整張圖預設視圖＋三個具語義的視圖（含旋轉框）＋一個多邊形遮罩，並啟用定位對齊。</summary>
    private static ViewConverterDocument MakeSourceDocument(string imageId)
    {
        var doc = new ViewConverterDocument { NodeId = "vc_src" };
        var state = new ImageViewState { ImageId = imageId };
        state.Views.Add(new ViewItem { ViewId = "default", TransformGroupId = "g_default", Cx = 320, Cy = 240, Width = 640, Height = 480, Source = ViewSourceKind.Default });
        state.Views.Add(MakeView("thread", 400, 240, 160, 60));
        state.Views.Add(MakeView("head", 250, 240, 70, 110, 15));
        state.Views.Add(MakeView("rust", 320, 240, 300, 140, -10));
        state.Masks.Add(new ViewMaskRegion
        {
            Id = "mask1",
            Shape = ViewMaskShape.Polygon,
            Mode = ViewMaskMode.Exclude,
            Source = ViewMaskSource.Manual,
            Label = "背景排除區",
            Points = [new ViewPoint(20, 20), new ViewPoint(120, 30), new ViewPoint(100, 90), new ViewPoint(30, 80)]
        });
        doc.Images[imageId] = state;
        doc.LocationAlign = new ViewLocationAlignSettings
        {
            Enabled = true,
            CompensateRotation = true,
            CompensateScale = true,
            ReferenceAngleDeg = 0,
            RoiMode = ViewAlignmentRoiMode.FixedSize,
            RoiWidth = 300,
            RoiHeight = 140,
            MinScore = 0.4
        };
        return doc;
    }

    private static readonly Dictionary<string, string> Labels = new()
    {
        ["thread"] = "螺牙區",
        ["head"] = "螺頭端面",
        ["rust"] = "外徑防鏽區"
    };

    [Fact]
    public void SaveLoad_ExportImport_AcrossLibraries_PreservesAllFields()
    {
        string root = NewTempDir();
        try
        {
            var libA = new RoiTemplateLibraryService(Path.Combine(root, "libA"));
            var libB = new RoiTemplateLibraryService(Path.Combine(root, "libB"));
            var doc = MakeSourceDocument("img1");
            var pose = new RoiTemplatePose { Cx = 320, Cy = 240, AngleDeg = 0, Scale = 1, Label = "螺絲範本" };
            var sw = Stopwatch.StartNew();
            var template = libA.CreateFromView(doc, "img1", 640, 480, "M5x14 螺絲區域模板", "M5x14 螺絲", "螺牙、螺頭端面與外徑防鏽區", regionLabels: Labels, sourcePose: pose);
            libA.SaveTemplate(template);

            var other = libA.CreateFromView(doc, "img1", 640, 480, "墊片模板", "防鏽墊片", "墊片外徑");
            libA.SaveTemplate(other);

            Assert.Equal(4, template.Regions.Count); // 3 視圖 + 1 遮罩，整張圖預設視圖不算 ROI
            Assert.Contains(template.Regions, r => r.Label == "螺牙區");
            Assert.Contains(template.Regions, r => r.Label == "螺頭端面" && Math.Abs(r.AngleDeg - 15) < 1e-12);
            Assert.Contains(template.Regions, r => r.Label == "外徑防鏽區" && Math.Abs(r.AngleDeg + 10) < 1e-12);
            Assert.Contains(template.Regions, r => r.Kind == RoiTemplateRegionKind.Mask && r.Label == "背景排除區" && r.RefPoints.Count == 4);

            Assert.Equal(2, libA.ListTemplates().Count);
            var filtered = libA.ListTemplates("墊片");
            Assert.Single(filtered);
            Assert.Equal("墊片模板", filtered[0].Name);
            Assert.Single(libA.ListTemplates("M5x14"));

            string exportPath = Path.Combine(root, "export", "m5.vzroi.json");
            var stored = libA.GetTemplate(template.TemplateId);
            libA.ExportTemplateFile(stored, exportPath);
            var imported = libB.ImportTemplateFile(exportPath);
            libB.SaveTemplate(imported, preserveTimestamps: true);
            var roundTrip = libB.GetTemplate(template.TemplateId);
            sw.Stop();

            string a = JsonSerializer.Serialize(stored, VzAiStudio.Core.IO.JsonFileStore.Options);
            string b = JsonSerializer.Serialize(roundTrip, VzAiStudio.Core.IO.JsonFileStore.Options);
            Assert.Equal(a, b);
            
            Assert.NotNull(roundTrip.AlignmentConfig);
            Assert.True(roundTrip.AlignmentConfig!.Enabled);
            Assert.Equal(0.4, roundTrip.AlignmentConfig.MinScore, 12);
            Assert.NotNull(roundTrip.SourcePose);
            Assert.Equal(320, roundTrip.SourcePose!.Cx, 12);
            var thread = roundTrip.Regions.Single(r => r.Label == "螺牙區");
            Assert.Equal(400 / 640.0, thread.RelCx, 12);
            Assert.Equal(160, thread.RefWidth, 12);

            libA.DeleteTemplate(other.TemplateId);
            Assert.Single(libA.ListTemplates());
            _output.WriteLine($"[儲存／匯出／匯入] 區域數={roundTrip.Regions.Count}，序列化內容完全一致={a == b}，耗時={sw.Elapsed.TotalMilliseconds:F2} ms");
        }
        finally
        {
            DeleteDir(root);
        }
    }

    [Fact]
    public void ProportionalScale_CrossResolution_IsExact_AndOutOfBoundsIsClampedWithWarning()
    {
        string root = NewTempDir();
        try
        {
            var lib = new RoiTemplateLibraryService(Path.Combine(root, "lib"));
            var template = lib.CreateFromView(MakeSourceDocument("img1"), "img1", 640, 480, "跨解析度模板", "M5x14 螺絲", regionLabels: Labels);

            var sw = Stopwatch.StartNew();
            var up = lib.PreviewApply(template, 1280, 960, RoiTemplateApplyMode.ProportionalScale);
            var down = lib.PreviewApply(template, 320, 240, RoiTemplateApplyMode.ProportionalScale);
            sw.Stop();
            Assert.True(up.Success, up.Message);
            Assert.True(down.Success, down.Message);
            Assert.False(up.WasClamped);
            Assert.False(down.WasClamped);

            double maxUp = 0, maxDown = 0;
            foreach (var src in template.Regions)
            {
                var u = up.Regions.Single(r => r.RegionId == src.RegionId);
                var d = down.Regions.Single(r => r.RegionId == src.RegionId);
                if (src.Kind == RoiTemplateRegionKind.View)
                {
                    maxUp = Math.Max(maxUp, Math.Abs(u.Cx - src.RefCx * 2));
                    maxUp = Math.Max(maxUp, Math.Abs(u.Cy - src.RefCy * 2));
                    maxUp = Math.Max(maxUp, Math.Abs(u.Width - src.RefWidth * 2));
                    maxUp = Math.Max(maxUp, Math.Abs(u.Height - src.RefHeight * 2));
                    maxDown = Math.Max(maxDown, Math.Abs(d.Cx - src.RefCx * 0.5));
                    maxDown = Math.Max(maxDown, Math.Abs(d.Cy - src.RefCy * 0.5));
                    maxDown = Math.Max(maxDown, Math.Abs(d.Width - src.RefWidth * 0.5));
                    maxDown = Math.Max(maxDown, Math.Abs(d.Height - src.RefHeight * 0.5));
                    Assert.Equal(src.AngleDeg, u.AngleDeg, 12);
                }
                else
                {
                    for (int i = 0; i < src.RefPoints.Count; i++)
                    {
                        maxUp = Math.Max(maxUp, Math.Abs(u.Points[i].X - src.RefPoints[i].X * 2));
                        maxUp = Math.Max(maxUp, Math.Abs(u.Points[i].Y - src.RefPoints[i].Y * 2));
                        maxDown = Math.Max(maxDown, Math.Abs(d.Points[i].X - src.RefPoints[i].X * 0.5));
                        maxDown = Math.Max(maxDown, Math.Abs(d.Points[i].Y - src.RefPoints[i].Y * 0.5));
                    }
                }
            }
            Assert.Equal(0, maxUp, 9);
            Assert.Equal(0, maxDown, 9);

            // 故意超出邊界：來源區域貼近右下角，套用到較小且比例不同的目標時超出；另加入旋轉框超出。
            var edgeDoc = new ViewConverterDocument { NodeId = "vc_edge" };
            var edgeState = new ImageViewState { ImageId = "e" };
            edgeState.Views.Add(MakeView("corner", 600, 450, 80, 60));
            edgeState.Views.Add(MakeView("rot", 620, 60, 120, 40, 30));
            edgeState.Masks.Add(new ViewMaskRegion { Id = "m", Shape = ViewMaskShape.Polygon, Label = "邊緣遮罩", Points = [new ViewPoint(600, 440), new ViewPoint(639, 470), new ViewPoint(610, 479)] });
            edgeDoc.Images["e"] = edgeState;
            var edgeTemplate = lib.CreateFromView(edgeDoc, "e", 640, 480, "超界模板");
            var target = new ViewConverterDocument { NodeId = "vc_target" };
            target.Filter.KeepOk = true;
            target.Images["other"] = new ImageViewState { ImageId = "other", Views = [MakeView("keep", 50, 50, 20, 20)] };
            var clamped = lib.ApplyToView(edgeTemplate, target, "t", 320, 240, RoiTemplateApplyMode.PixelPreserve);

            Assert.True(clamped.Success, clamped.Message);
            Assert.True(clamped.WasClamped);
            Assert.NotEmpty(clamped.Warnings);
            Assert.True(clamped.Warnings.Count(w => w.Contains("超出目標影像") && w.Contains("夾限")) >= 1);
            foreach (var w in clamped.Warnings) _output.WriteLine("  [超界] " + w);
            foreach (var rr in clamped.Regions) _output.WriteLine("  [超界區域] " + rr.Describe());
            foreach (var r in clamped.Regions)
            {
                foreach (var p in r.Points)
                {
                    Assert.InRange(p.X, 0, 320);
                    Assert.InRange(p.Y, 0, 240);
                }
            }
            Assert.True(clamped.WrittenToTarget);
            Assert.True(target.Filter.KeepOk);
            Assert.Single(target.Images["other"].Views);
            Assert.Equal("keep", target.Images["other"].Views[0].ViewId);
            Assert.Equal(2, target.Images["t"].Views.Count);
            Assert.Single(target.Images["t"].Masks);

            // 維持原像素尺寸：尺寸不變
            var keep = lib.PreviewApply(template, 800, 600, RoiTemplateApplyMode.PixelPreserve);
            var keepThread = keep.Regions.Single(r => r.Label == "螺牙區");
            Assert.Equal(160, keepThread.Width, 9);
            Assert.Equal(60, keepThread.Height, 9);

            _output.WriteLine($"[跨解析度] 640×480→1280×960 最大誤差={maxUp:0.############} px；640×480→320×240 最大誤差={maxDown:0.############} px；兩次預覽合計耗時={sw.Elapsed.TotalMilliseconds:F3} ms");
            _output.WriteLine($"[超界夾限] WasClamped={clamped.WasClamped}，警告數={clamped.Warnings.Count}");
            foreach (var r in clamped.Regions)
                _output.WriteLine("  " + r.Describe());
            foreach (var w in clamped.Warnings)
                _output.WriteLine("  警告：" + w);
        }
        finally
        {
            DeleteDir(root);
        }
    }

    // ---------------- 合成工件 ----------------

    private static byte[] MakeSyntheticScrew(int width, int height)
    {
        var rgb = new byte[width * height * 3];
        double cx = width * 0.5;
        double cy = height * 0.5;
        for (int y = 0; y < height; y++)
        {
            double dy = y - cy;
            for (int x = 0; x < width; x++)
            {
                double dx = x - cx;
                int p = (y * width + x) * 3;
                byte r = 18, g = 20, b = 24;
                bool inHead = dx >= -56 && dx <= -28 && Math.Abs(dy) <= 24;
                bool inShaft = dx > -28 && dx <= 56 && Math.Abs(dy) <= 14;
                if (inHead)
                {
                    double shade = 195 - Math.Abs(dy) * 1.4;
                    if (dx >= -46 && dx <= -38 && dy >= -14 && dy <= 14)
                        shade -= 55;
                    byte v = (byte)Math.Clamp((int)Math.Round(shade), 40, 240);
                    r = v; g = v; b = (byte)Math.Min(255, v + 6);
                }
                else if (inShaft)
                {
                    double thread = 148 + 52 * Math.Cos(2.0 * Math.PI * (dx + 28.0) / 10.0) - Math.Abs(dy) * 1.8;
                    byte v = (byte)Math.Clamp((int)Math.Round(thread), 45, 240);
                    r = v; g = v; b = (byte)Math.Min(255, v + 4);
                }
                rgb[p] = r;
                rgb[p + 1] = g;
                rgb[p + 2] = b;
            }
        }
        return rgb;
    }

    private static byte[] StampRotated(byte[] srcRgb, int srcW, int srcH, int dstW, int dstH, double dstCx, double dstCy, double angleDeg)
    {
        var dst = new byte[dstW * dstH * 3];
        for (int i = 0; i < dstW * dstH; i++)
        {
            dst[i * 3] = 18; dst[i * 3 + 1] = 20; dst[i * 3 + 2] = 24;
        }
        double rad = angleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        for (int oy = 0; oy < dstH; oy++)
        {
            double dy = (oy + 0.5) - dstCy;
            for (int ox = 0; ox < dstW; ox++)
            {
                double dx = (ox + 0.5) - dstCx;
                double lx = dx * cos + dy * sin;
                double ly = -dx * sin + dy * cos;
                double sx = lx + srcW * 0.5 - 0.5;
                double sy = ly + srcH * 0.5 - 0.5;
                if (sx < 0 || sy < 0 || sx > srcW - 1 || sy > srcH - 1)
                    continue;
                int x0 = (int)Math.Floor(sx), y0 = (int)Math.Floor(sy);
                int x1 = Math.Min(x0 + 1, srcW - 1), y1 = Math.Min(y0 + 1, srcH - 1);
                double fx = sx - x0, fy = sy - y0;
                int dp = (oy * dstW + ox) * 3;
                for (int c = 0; c < 3; c++)
                {
                    double v00 = srcRgb[(y0 * srcW + x0) * 3 + c];
                    double v10 = srcRgb[(y0 * srcW + x1) * 3 + c];
                    double v01 = srcRgb[(y1 * srcW + x0) * 3 + c];
                    double v11 = srcRgb[(y1 * srcW + x1) * 3 + c];
                    double v = (v00 * (1 - fx) + v10 * fx) * (1 - fy) + (v01 * (1 - fx) + v11 * fx) * fy;
                    dst[dp + c] = (byte)Math.Clamp((int)Math.Round(v), 0, 255);
                }
            }
        }
        return dst;
    }

    /// <summary>以來源姿態為基準，將來源點依「目標姿態相對來源姿態」的剛體變換換算到目標影像（真值）。</summary>
    private static ViewPoint GroundTruth(double x, double y, RoiTemplatePose s, AlignedTargetPose t)
    {
        double delta = (t.AngleDeg - s.AngleDeg) * Math.PI / 180.0;
        double sa = -s.AngleDeg * Math.PI / 180.0;
        double ox = x - s.Cx, oy = y - s.Cy;
        double lx = ox * Math.Cos(sa) - oy * Math.Sin(sa);
        double ly = ox * Math.Sin(sa) + oy * Math.Cos(sa);
        double k = t.Scale / s.Scale;
        lx *= k; ly *= k;
        double ta = t.AngleDeg * Math.PI / 180.0;
        return new ViewPoint(t.Cx + lx * Math.Cos(ta) - ly * Math.Sin(ta), t.Cy + lx * Math.Sin(ta) + ly * Math.Cos(ta));
    }

    [Fact]
    public void LocationAligned_RotatedAndTranslatedWorkpiece_FitsTemplateRoi()
    {
        string root = NewTempDir();
        try
        {
            const int tmplW = 160, tmplH = 80;
            var geoDocEarly = new GeometricMatchDocument();
            const int imgW = 480, imgH = 360;
            var screw = MakeSyntheticScrew(tmplW, tmplH);
            var matchTemplate = GeometricMatchEngine.CropTemplate(screw, tmplW, tmplH, 3, 1, "螺絲範本", "#3498DB", 0, 0, tmplW, tmplH);
            var config = new GeometricMatchConfig
            {
                AngleMinDeg = -45,
                AngleMaxDeg = 45,
                AngleStepDeg = 1.0,
                ScaleMin = 1.0,
                ScaleMax = 1.0,
                ScaleStep = 0.1,
                MinScore = 0.35,
                MaxOutputs = 4
            };

            // 來源：工件位於 (200, 170)，角度 0°
            double srcCx = 200, srcCy = 170, srcAngle = 0;
            var srcCanvas = StampRotated(screw, tmplW, tmplH, imgW, imgH, srcCx, srcCy, srcAngle);
            // 目標：平移 (+70, +35) 並旋轉 +25°
            double dstCx = srcCx + 70, dstCy = srcCy + 35, dstAngle = 25;
            var dstCanvas = StampRotated(screw, tmplW, tmplH, imgW, imgH, dstCx, dstCy, dstAngle);

            var swMatch = Stopwatch.StartNew();
            var matchService = new GeometricMatchService();
            geoDocEarly.Templates.Add(matchTemplate);
            geoDocEarly.Config = config;
            var native = new NativeSegmentationBridge();
            var srcHits = matchService.Find(geoDocEarly, srcCanvas, imgW, imgH, 3, native);
            var dstHits = matchService.Find(geoDocEarly, dstCanvas, imgW, imgH, 3, native);
            swMatch.Stop();
            Assert.NotEmpty(srcHits);
            Assert.NotEmpty(dstHits);

            var geoDoc = geoDocEarly;
            
            var srcPoses = LocationAlignmentEngine.ExtractFromGeometricMatch("geo", geoDoc, [srcHits[0]]);
            var dstPoses = LocationAlignmentEngine.ExtractFromGeometricMatch("geo", geoDoc, [dstHits[0]]);
            _output.WriteLine($"[幾何匹配] 來源命中 ({srcHits[0].X:F2}, {srcHits[0].Y:F2}) 角度 {srcHits[0].AngleDeg:F2}° 分數 {srcHits[0].Score:F3}；目標命中 ({dstHits[0].X:F2}, {dstHits[0].Y:F2}) 角度 {dstHits[0].AngleDeg:F2}° 分數 {dstHits[0].Score:F3}；匹配耗時 {swMatch.Elapsed.TotalMilliseconds:F1} ms");

            // 來源 ROI：以工件局部座標定義螺牙區、螺頭端面、外徑防鏽區（來源角度 0°）
            var doc = new ViewConverterDocument { NodeId = "vc" };
            var state = new ImageViewState { ImageId = "src" };
            state.Views.Add(MakeView("thread", srcCx + 14, srcCy, 84, 28));
            state.Views.Add(MakeView("head", srcCx - 42, srcCy, 28, 48));
            state.Views.Add(MakeView("rust", srcCx, srcCy + 0, 112, 28, 0));
            doc.Images["src"] = state;
            doc.LocationAlign = new ViewLocationAlignSettings { Enabled = true, CompensateRotation = true, CompensateScale = true };

            var lib = new RoiTemplateLibraryService(Path.Combine(root, "lib"));
            var sourcePose = RoiTemplatePose.FromAlignedTarget(srcPoses[0]);
            var template = lib.CreateFromView(doc, "src", imgW, imgH, "螺絲區域模板", "M5x14 螺絲", regionLabels: Labels, sourcePose: sourcePose);

            var target = new ViewConverterDocument { NodeId = "vc2" };
            var sw = Stopwatch.StartNew();
            var result = lib.ApplyToView(template, target, "dst", imgW, imgH, RoiTemplateApplyMode.LocationAligned,
                new RoiTemplateApplyOptions { TargetPoses = dstPoses });
            sw.Stop();
            Assert.True(result.Success, result.Message);
            Assert.False(result.WasClamped);

            // 真值：以實際擺放的工件姿態換算
            var trueSrc = new RoiTemplatePose { Cx = srcCx, Cy = srcCy, AngleDeg = srcAngle, Scale = 1 };
            var trueDst = new AlignedTargetPose { Cx = dstCx, Cy = dstCy, AngleDeg = dstAngle, Scale = 1 };
            double maxCenterErr = 0, minIou = 1;
            foreach (var src in template.Regions)
            {
                var applied = result.Regions.Single(r => r.RegionId == src.RegionId);
                var gtCenter = GroundTruth(src.RefCx, src.RefCy, trueSrc, trueDst);
                double err = Math.Sqrt(Math.Pow(applied.Cx - gtCenter.X, 2) + Math.Pow(applied.Cy - gtCenter.Y, 2));
                var gtView = new ViewItem { Cx = gtCenter.X, Cy = gtCenter.Y, Width = src.RefWidth, Height = src.RefHeight, AngleDeg = src.AngleDeg + dstAngle - srcAngle };
                var apView = new ViewItem { Cx = applied.Cx, Cy = applied.Cy, Width = applied.Width, Height = applied.Height, AngleDeg = applied.AngleDeg };
                double iou = ViewGeometry.RotatedRectIoU(gtView, apView);
                maxCenterErr = Math.Max(maxCenterErr, err);
                minIou = Math.Min(minIou, iou);
                _output.WriteLine($"  [{src.Label}] 套用中心 ({applied.Cx:F3}, {applied.Cy:F3}) 角度 {applied.AngleDeg:F3}°｜真值中心 ({gtCenter.X:F3}, {gtCenter.Y:F3})｜中心誤差 {err:F3} px｜IoU {iou:F4}");
            }

            Assert.Equal(3, target.Images["dst"].Views.Count);
            Assert.All(target.Images["dst"].Views, v => Assert.Equal(ViewSourceKind.LocationAligned, v.Source));
            Assert.True(target.LocationAlign.Enabled, "應沿用模板的定位對齊規則");
            _output.WriteLine($"[定位對齊貼合] 平移 ({result.TranslationX:F2}, {result.TranslationY:F2}) px、旋轉 {result.RotationDeg:F2}°、縮放 ×{result.ScaleRatio:F4}；最大中心誤差={maxCenterErr:F3} px；最小 IoU={minIou:F4}；套用耗時={sw.Elapsed.TotalMilliseconds:F3} ms");
            Assert.True(maxCenterErr <= 2.0, $"中心誤差過大：{maxCenterErr:F3}px");
            Assert.True(minIou >= 0.90, $"IoU 過低：{minIou:F4}");
            Assert.InRange(result.RotationDeg, 21, 29);
        }
        finally
        {
            DeleteDir(root);
        }
    }

    [Fact]
    public void InvalidInputs_ReportTraditionalChineseErrors_WithoutCrash()
    {
        string root = NewTempDir();
        try
        {
            var lib = new RoiTemplateLibraryService(Path.Combine(root, "lib"));
            var doc = MakeSourceDocument("img1");

            var emptyName = Assert.Throws<StudioException>(() => lib.CreateFromView(doc, "img1", 640, 480, "   "));
            Assert.Contains("模板名稱不可為空", emptyName.Message);

            var noRoiDoc = new ViewConverterDocument { NodeId = "vc" };
            noRoiDoc.Images["x"] = new ImageViewState
            {
                ImageId = "x",
                Views = [new ViewItem { ViewId = "d", Cx = 320, Cy = 240, Width = 640, Height = 480, Source = ViewSourceKind.Default }]
            };
            var noRoi = Assert.Throws<StudioException>(() => lib.CreateFromView(noRoiDoc, "x", 640, 480, "無 ROI"));
            Assert.Contains("沒有任何 ROI", noRoi.Message);

            string corrupt = Path.Combine(root, "corrupt.vzroi.json");
            File.WriteAllText(corrupt, "{ this is not json ");
            var corruptEx = Assert.Throws<StudioException>(() => lib.ImportTemplateFile(corrupt));
            Assert.Contains("損毀", corruptEx.Message);

            string missing = Path.Combine(root, "missing-field.vzroi.json");
            File.WriteAllText(missing, "{\"format\":\"vzroi\",\"schemaVersion\":1,\"templateId\":\"abc\",\"sourceImageWidth\":640,\"sourceImageHeight\":480,\"regions\":[]}");
            var missingEx = Assert.Throws<StudioException>(() => lib.ImportTemplateFile(missing));
            Assert.Contains("缺少必填欄位", missingEx.Message);
            Assert.Contains("name", missingEx.Message);

            var notFound = Assert.Throws<StudioException>(() => lib.ImportTemplateFile(Path.Combine(root, "no-such-file.vzroi.json")));
            Assert.Contains("找不到", notFound.Message);

            var template = lib.CreateFromView(doc, "img1", 640, 480, "版本測試");
            string badVersion = Path.Combine(root, "bad-version.vzroi.json");
            lib.ExportTemplateFile(template, badVersion);
            File.WriteAllText(badVersion, File.ReadAllText(badVersion).Replace("\"schemaVersion\": 1", "\"schemaVersion\": 99"));
            var versionEx = Assert.Throws<StudioException>(() => lib.ImportTemplateFile(badVersion));
            Assert.Contains("不支援的 ROI 模板版本", versionEx.Message);

            string badCoord = Path.Combine(root, "bad-coord.vzroi.json");
            lib.ExportTemplateFile(template, badCoord);
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(badCoord))!;
            node["regions"]![0]!["relWidth"] = -5;
            File.WriteAllText(badCoord, node.ToJsonString());
            var coordEx = Assert.Throws<StudioException>(() => lib.ImportTemplateFile(badCoord));
            Assert.Contains("寬高必須大於 0", coordEx.Message);

            lib.SaveTemplate(template);
            var dup = template.Clone();
            dup.TemplateId = Guid.NewGuid().ToString("N");
            var dupEx = Assert.Throws<StudioException>(() => lib.SaveTemplate(dup));
            Assert.Contains("已存在", dupEx.Message);

            var noPose = lib.PreviewApply(template, 640, 480, RoiTemplateApplyMode.LocationAligned);
            Assert.False(noPose.Success);
            Assert.Contains("來源工件姿態", noPose.Message);
            template.SourcePose = new RoiTemplatePose { Cx = 320, Cy = 240 };
            var noTarget = lib.PreviewApply(template, 640, 480, RoiTemplateApplyMode.LocationAligned);
            Assert.False(noTarget.Success);
            Assert.Contains("目標工件姿態", noTarget.Message);
            var badSize = lib.PreviewApply(template, 0, 480, RoiTemplateApplyMode.ProportionalScale);
            Assert.False(badSize.Success);
            Assert.Contains("目標影像尺寸無效", badSize.Message);

            foreach (var msg in new[] { emptyName.Message, noRoi.Message, corruptEx.Message, missingEx.Message, notFound.Message, versionEx.Message, coordEx.Message, dupEx.Message, noPose.Message, noTarget.Message, badSize.Message })
                _output.WriteLine("  錯誤訊息：" + msg);
        }
        finally
        {
            DeleteDir(root);
        }
    }
}
