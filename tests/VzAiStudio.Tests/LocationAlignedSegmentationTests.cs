using System.Diagnostics;
using VzAiStudio.Core.Factory;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.GeometricMatching;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Inference;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Sdk;
using VzAiStudio.Tests.TestSupport;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>
/// P1-5：幾何匹配（Shape Match）／定位（Location）串聯視圖轉換器自動轉正對齊後送分割的完整測試（全程純 CPU）。
/// 涵蓋多角度轉正與反投影精度、端到端串聯推論、工廠模式、多目標／無目標邊界，以及可選的本機真實圖唯讀記憶體轉正實測。
/// </summary>
[Collection("NativeSeed")]
public sealed class LocationAlignedSegmentationTests
{
    private readonly ITestOutputHelper _output;

    public LocationAlignedSegmentationTests(ITestOutputHelper output) => _output = output;

    private static double Dist(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);

    private static (byte[] Rgb, byte[] Mask) MakeSyntheticScrew(
        int width,
        int height,
        bool withDefect,
        double defectRelX = 20.0,
        double defectRelY = 0.0,
        double defectRadius = 9.0)
    {
        var rgb = new byte[width * height * 3];
        var mask = new byte[width * height];
        double cx = width * 0.5;
        double cy = height * 0.5;

        for (int y = 0; y < height; y++)
        {
            double dy = y - cy;
            for (int x = 0; x < width; x++)
            {
                double dx = x - cx;
                int idx = y * width + x;
                int p = idx * 3;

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

                if (withDefect && inShaft)
                {
                    double ddx = dx - defectRelX;
                    double ddy = dy - defectRelY;
                    if (ddx * ddx + ddy * ddy <= defectRadius * defectRadius)
                    {
                        r = 228;
                        g = 62;
                        b = 26;
                        mask[idx] = 1;
                    }
                }

                rgb[p] = r;
                rgb[p + 1] = g;
                rgb[p + 2] = b;
            }
        }

        return (rgb, mask);
    }

    private static void StampRotatedScrew(
        byte[] srcRgb, byte[] srcMask, int srcW, int srcH,
        byte[] dstRgb, byte[] dstMask, int dstW, int dstH,
        double dstCx, double dstCy, double angleDeg)
    {
        double rad = angleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        double halfW = srcW * 0.5;
        double halfH = srcH * 0.5;

        for (int oy = 0; oy < dstH; oy++)
        {
            double dy = (oy + 0.5) - dstCy;
            for (int ox = 0; ox < dstW; ox++)
            {
                double dx = (ox + 0.5) - dstCx;
                double lx = dx * cos + dy * sin;
                double ly = -dx * sin + dy * cos;
                double sx = lx + halfW - 0.5;
                double sy = ly + halfH - 0.5;
                if (sx < -0.5 || sy < -0.5 || sx > srcW - 0.5 || sy > srcH - 0.5)
                    continue;

                double cx = Math.Clamp(sx, 0, srcW - 1);
                double cy = Math.Clamp(sy, 0, srcH - 1);
                int x0 = (int)Math.Floor(cx);
                int y0 = (int)Math.Floor(cy);
                int x1 = Math.Min(x0 + 1, srcW - 1);
                int y1 = Math.Min(y0 + 1, srcH - 1);
                double fx = cx - x0;
                double fy = cy - y0;
                double w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;

                int i00 = (y0 * srcW + x0) * 3;
                int i10 = (y0 * srcW + x1) * 3;
                int i01 = (y1 * srcW + x0) * 3;
                int i11 = (y1 * srcW + x1) * 3;
                int dIdx = oy * dstW + ox;
                int dp = dIdx * 3;

                double rv = srcRgb[i00] * w00 + srcRgb[i10] * w10 + srcRgb[i01] * w01 + srcRgb[i11] * w11;
                double gv = srcRgb[i00 + 1] * w00 + srcRgb[i10 + 1] * w10 + srcRgb[i01 + 1] * w01 + srcRgb[i11 + 1] * w11;
                double bv = srcRgb[i00 + 2] * w00 + srcRgb[i10 + 2] * w10 + srcRgb[i01 + 2] * w01 + srcRgb[i11 + 2] * w11;
                if (rv > 26 || gv > 28 || bv > 32)
                {
                    dstRgb[dp] = (byte)Math.Clamp((int)Math.Round(rv), 0, 255);
                    dstRgb[dp + 1] = (byte)Math.Clamp((int)Math.Round(gv), 0, 255);
                    dstRgb[dp + 2] = (byte)Math.Clamp((int)Math.Round(bv), 0, 255);
                }

                int nx = Math.Clamp((int)Math.Round(sx), 0, srcW - 1);
                int ny = Math.Clamp((int)Math.Round(sy), 0, srcH - 1);
                if (srcMask[ny * srcW + nx] != 0)
                    dstMask[dIdx] = srcMask[ny * srcW + nx];
            }
        }
    }

    private static byte[] CreateDarkCanvas(int w, int h)
    {
        var rgb = new byte[w * h * 3];
        for (int i = 0; i < w * h; i++)
        {
            rgb[i * 3] = 18;
            rgb[i * 3 + 1] = 20;
            rgb[i * 3 + 2] = 24;
        }
        return rgb;
    }

    private static double ComputeNcc(byte[] rgbA, byte[] rgbB, int width, int height, int margin = 6)
    {
        double sumA = 0, sumB = 0;
        int n = 0;
        for (int y = margin; y < height - margin; y++)
        {
            for (int x = margin; x < width - margin; x++)
            {
                int p = (y * width + x) * 3;
                double a = 0.299 * rgbA[p] + 0.587 * rgbA[p + 1] + 0.114 * rgbA[p + 2];
                double b = 0.299 * rgbB[p] + 0.587 * rgbB[p + 1] + 0.114 * rgbB[p + 2];
                sumA += a;
                sumB += b;
                n++;
            }
        }
        if (n == 0) return 0;
        double meanA = sumA / n, meanB = sumB / n;
        double num = 0, denA = 0, denB = 0;
        for (int y = margin; y < height - margin; y++)
        {
            for (int x = margin; x < width - margin; x++)
            {
                int p = (y * width + x) * 3;
                double a = 0.299 * rgbA[p] + 0.587 * rgbA[p + 1] + 0.114 * rgbA[p + 2] - meanA;
                double b = 0.299 * rgbB[p] + 0.587 * rgbB[p + 1] + 0.114 * rgbB[p + 2] - meanB;
                num += a * b;
                denA += a * a;
                denB += b * b;
            }
        }
        double denom = Math.Sqrt(denA * denB);
        return denom < 1e-9 ? 0 : num / denom;
    }

    private static (double IoU, double CenterErrPx, int PredCount, int GtCount) CompareBinaryMasks(
        byte[] pred, byte[] gt, int width, int height)
    {
        int inter = 0, union = 0, pCount = 0, gCount = 0;
        double pSumX = 0, pSumY = 0, gSumX = 0, gSumY = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = y * width + x;
                bool p = pred[i] != 0;
                bool g = gt[i] != 0;
                if (p && g) inter++;
                if (p || g) union++;
                if (p) { pCount++; pSumX += x; pSumY += y; }
                if (g) { gCount++; gSumX += x; gSumY += y; }
            }
        }

        double iou = union == 0 ? 1.0 : (double)inter / union;
        double err = (pCount > 0 && gCount > 0)
            ? Dist(pSumX / pCount - gSumX / gCount, pSumY / pCount - gSumY / gCount)
            : 999.0;
        return (iou, err, pCount, gCount);
    }

    private static ProbabilityMap MaskToProbMap(byte[] mask, int w, int h)
    {
        int plane = w * h;
        var scores = new float[2 * plane];
        for (int i = 0; i < plane; i++)
        {
            if (mask[i] != 0)
            {
                scores[i] = 0.02f;
                scores[plane + i] = 0.98f;
            }
            else
            {
                scores[i] = 0.98f;
                scores[plane + i] = 0.02f;
            }
        }
        return new ProbabilityMap { Width = w, Height = h, NumClasses = 2, Scores = scores };
    }

    private static byte[] ProbMapToMask(ProbabilityMap map, float threshold = 0.5f)
    {
        int plane = map.Width * map.Height;
        var mask = new byte[plane];
        if (map.NumClasses < 2) return mask;
        for (int i = 0; i < plane; i++)
        {
            if (map.Scores[plane + i] >= threshold)
                mask[i] = 1;
        }
        return mask;
    }

    private static void WriteBmpFile(string path, byte[] rgb, int w, int h)
    {
        int stride = ((w * 3 + 3) / 4) * 4;
        int imgSize = stride * h;
        int fileSize = 54 + imgSize;
        var data = new byte[fileSize];
        data[0] = (byte)'B';
        data[1] = (byte)'M';
        BitConverter.GetBytes(fileSize).CopyTo(data, 2);
        BitConverter.GetBytes(54).CopyTo(data, 10);
        BitConverter.GetBytes(40).CopyTo(data, 14);
        BitConverter.GetBytes(w).CopyTo(data, 18);
        BitConverter.GetBytes(h).CopyTo(data, 22);
        BitConverter.GetBytes((short)1).CopyTo(data, 26);
        BitConverter.GetBytes((short)24).CopyTo(data, 28);
        BitConverter.GetBytes(imgSize).CopyTo(data, 34);

        for (int y = 0; y < h; y++)
        {
            int dstRow = 54 + (h - 1 - y) * stride;
            int srcRow = y * w * 3;
            for (int x = 0; x < w; x++)
            {
                data[dstRow + x * 3] = rgb[srcRow + x * 3 + 2];
                data[dstRow + x * 3 + 1] = rgb[srcRow + x * 3 + 1];
                data[dstRow + x * 3 + 2] = rgb[srcRow + x * 3];
            }
        }
        File.WriteAllBytes(path, data);
    }

    [Fact]
    public void MultiAngleAlignmentAndBackProjection_AccuracyAndSpeed()
    {
        const int tmplW = 144, tmplH = 84;
        const int imgW = 320, imgH = 260;
        var (tmplRgb, tmplMask) = MakeSyntheticScrew(tmplW, tmplH, withDefect: true, defectRelX: 22, defectRelY: -2, defectRadius: 10);
        var tmplProb = MaskToProbMap(tmplMask, tmplW, tmplH);

        var testCases = new (double AngleDeg, double Cx, double Cy)[]
        {
            (0.0, 160.0, 130.0),
            (27.0, 174.0, 122.0),
            (-38.0, 148.0, 138.0),
            (90.0, 165.0, 130.0)
        };

        var settings = new ViewLocationAlignSettings
        {
            Enabled = true,
            CompensateRotation = true,
            RoiMode = ViewAlignmentRoiMode.FixedSize,
            RoiWidth = tmplW,
            RoiHeight = tmplH
        };

        double totalMs = 0;
        const int benchRepeats = 10;

        foreach (var tc in testCases)
        {
            var canvasRgb = CreateDarkCanvas(imgW, imgH);
            var gtMask = new byte[imgW * imgH];
            StampRotatedScrew(tmplRgb, tmplMask, tmplW, tmplH, canvasRgb, gtMask, imgW, imgH, tc.Cx, tc.Cy, tc.AngleDeg);

            var pose = new AlignedTargetPose
            {
                TargetIndex = 0,
                SourceNodeId = "geo1",
                SourceTypeId = LocationAlignmentEngine.GeometricMatchTypeId,
                Cx = tc.Cx,
                Cy = tc.Cy,
                AngleDeg = tc.AngleDeg,
                Scale = 1.0,
                TemplateWidth = tmplW,
                TemplateHeight = tmplH,
                Score = 0.99
            };

            var views = LocationAlignmentEngine.BuildAlignedViews([pose], settings);
            Assert.Single(views);
            var view = views[0];

            var tf = ViewPredictionMapper.BuildTransform(view);
            var back = tf.OriginalToView(tf.ViewToOriginal(37.25, 41.75).X, tf.ViewToOriginal(37.25, 41.75).Y);
            Assert.True(Dist(back.X - 37.25, back.Y - 41.75) < 1e-9, "雙向仿射變換往返誤差過大");

            var sw = Stopwatch.StartNew();
            RgbImageBuffer? alignedBuf = null;
            ProbabilityMap? mappedProb = null;
            for (int r = 0; r < benchRepeats; r++)
            {
                alignedBuf = ViewImageCropper.Crop(new RgbImageBuffer(imgW, imgH, canvasRgb), view);
                mappedProb = ViewPredictionMapper.MapProbabilityMapsToOriginal([(view, tmplProb)], imgW, imgH);
            }
            sw.Stop();
            double avgMs = sw.Elapsed.TotalMilliseconds / benchRepeats;
            totalMs += avgMs;

            Assert.NotNull(alignedBuf);
            Assert.NotNull(mappedProb);

            double ncc = ComputeNcc(alignedBuf!.Rgb, tmplRgb, tmplW, tmplH);
            var predMask = ProbMapToMask(mappedProb!, 0.5f);
            var (iou, centerErr, predPx, gtPx) = CompareBinaryMasks(predMask, gtMask, imgW, imgH);
            var mappedByteMask = ViewPredictionMapper.MapMasksToOriginal([(view, tmplMask, tmplW, tmplH)], imgW, imgH);
            var (maskIou, maskCenterErr, _, _) = CompareBinaryMasks(mappedByteMask, gtMask, imgW, imgH);

            _output.WriteLine($"[角度 {tc.AngleDeg,+6:F1}°] 轉正NCC={ncc:F4} | 機率反投影 IoU={iou:F4}, 中心誤差={centerErr:F3}px (pred={predPx}, gt={gtPx}) | 遮罩反投影 IoU={maskIou:F4}, 誤差={maskCenterErr:F3}px | 平均耗時={avgMs:F2}ms");

            Assert.True(ncc >= 0.90, $"角度 {tc.AngleDeg}° 轉正後 NCC 過低：{ncc:F4}");
            Assert.True(iou >= 0.90, $"角度 {tc.AngleDeg}° 機率反投影 IoU 過低：{iou:F4}");
            Assert.True(centerErr <= 2.0, $"角度 {tc.AngleDeg}° 中心誤差超過 2px：{centerErr:F3}px");
            Assert.True(maskIou >= 0.90, $"角度 {tc.AngleDeg}° 遮罩反投影 IoU 過低：{maskIou:F4}");
            Assert.True(maskCenterErr <= 2.0, $"角度 {tc.AngleDeg}° 遮罩中心誤差超過 2px：{maskCenterErr:F3}px");
        }

        _output.WriteLine($"四角度平均單張（轉正裁切＋反投影）純 CPU 耗時：{totalMs / testCases.Length:F2} ms");
    }

    [Fact]
    public void GeometricMatch_ViewConverter_SupervisedSegmentation_EndToEnd_CpuOnly()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("螺絲轉正對齊分割實測");

        const int tmplW = 144, tmplH = 84;
        const int imgW = 300, imgH = 240;

        var (cleanScrew, _) = MakeSyntheticScrew(tmplW, tmplH, withDefect: false);
        var (defectScrew, defectMask) = MakeSyntheticScrew(tmplW, tmplH, withDefect: true, defectRelX: 22, defectRelY: 0, defectRadius: 10);

        var trainImgPath = Path.Combine(tmp.Root, "train_0deg.bmp");
        var trainCanvas = CreateDarkCanvas(imgW, imgH);
        var trainGt = new byte[imgW * imgH];
        StampRotatedScrew(defectScrew, defectMask, tmplW, tmplH, trainCanvas, trainGt, imgW, imgH, 150, 120, 0.0);
        WriteBmpFile(trainImgPath, trainCanvas, imgW, imgH);

        const double testAngle = 24.0;
        const double testCx = 158.0, testCy = 124.0;
        var testImgPath = Path.Combine(tmp.Root, "test_24deg.bmp");
        var testCanvas = CreateDarkCanvas(imgW, imgH);
        var testGt = new byte[imgW * imgH];
        StampRotatedScrew(defectScrew, defectMask, tmplW, tmplH, testCanvas, testGt, imgW, imgH, testCx, testCy, testAngle);
        WriteBmpFile(testImgPath, testCanvas, imgW, imgH);

        tmp.Session.ImportImages([trainImgPath, testImgPath]);
        var trainRec = project.Catalog.Images[0];
        var testRec = project.Catalog.Images[1];
        trainRec.Width = imgW; trainRec.Height = imgH;
        testRec.Width = imgW; testRec.Height = imgH;
        tmp.Session.SaveActiveProjectCatalog();

        var flow = new FlowEditorState(project.Flow);
        var inputId = flow.Document.Nodes[0].Id;
        var addGeo = flow.AddNode(GeometricMatchService.TypeId, inputId);
        Assert.True(addGeo.Success, addGeo.Message);
        var geoId = addGeo.NodeId!;
        var addVc = flow.AddNode(ToolRegistry.ViewConverterTypeId, geoId);
        Assert.True(addVc.Success, addVc.Message);
        var vcId = addVc.NodeId!;
        var addSeg = flow.AddNode("segment", vcId);
        Assert.True(addSeg.Success, addSeg.Message);
        var segId = addSeg.NodeId!;
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();

        var geoDoc = tmp.Session.GeometricMatches.LoadOrCreate(project, geoId);
        var tmpl = GeometricMatchEngine.CropTemplate(cleanScrew, tmplW, tmplH, 3, 1, "螺絲範本", "#3498DB", 0, 0, tmplW, tmplH);
        geoDoc.Templates.Add(tmpl);
        geoDoc.Config.AngleMinDeg = -45;
        geoDoc.Config.AngleMaxDeg = 45;
        geoDoc.Config.AngleStepDeg = 2.0;
        geoDoc.Config.ScaleMin = 1.0;
        geoDoc.Config.ScaleMax = 1.0;
        geoDoc.Config.ScaleStep = 0.1;
        geoDoc.Config.MinScore = 0.35;
        geoDoc.Config.MaxOutputs = 4;
        tmp.Session.GeometricMatches.Save(project.RootPath, geoDoc);

        var vcDoc = tmp.Session.ViewConverters.LoadOrCreate(project, vcId);
        vcDoc.LocationAlign = new ViewLocationAlignSettings
        {
            Enabled = true,
            CompensateRotation = true,
            CompensateScale = true,
            RoiMode = ViewAlignmentRoiMode.AutoFromMatch,
            SizeScale = 1.0,
            MinScore = 0.35
        };
        vcDoc.Applied = true;
        tmp.Session.ViewConverters.Save(project.RootPath, vcDoc);

        tmp.Session.Segmentations.LoadOrCreate(project, segId);
        var trainSamples = new List<SegmentationTrainSample>();
        for (int i = 0; i < 6; i++)
        {
            double dx = (i - 2.5) * 4.0;
            var (sRgb, sMask) = MakeSyntheticScrew(tmplW, tmplH, withDefect: true, defectRelX: 20 + dx, defectRelY: (i % 2 == 0 ? 1 : -1), defectRadius: 10);
            var lbl = new ushort[tmplW * tmplH];
            for (int k = 0; k < lbl.Length; k++) lbl[k] = sMask[k];
            trainSamples.Add(new SegmentationTrainSample
            {
                ImageId = $"s_{i}",
                Width = tmplW,
                Height = tmplH,
                Channels = 3,
                Image = sRgb,
                Label = lbl,
                Focus = new byte[tmplW * tmplH],
                Ignore = new byte[tmplW * tmplH]
            });
        }

        var trainCfg = new SegmentationTrainConfig
        {
            Architecture = SegmentationArchitecture.SmallDefect,
            ChannelMode = ChannelMode.Color,
            PrecisionMode = PrecisionLevelMode.Manual,
            CustomInputWidth = 128,
            CustomInputHeight = 96,
            Epochs = 24,
            BatchSize = 2,
            Seed = 2026,
            DeviceMode = ComputeDeviceMode.Cpu,
            PreferCuda = false,
            CpuThreads = 4
        };
        var trainRes = tmp.Session.Training.Train(project, segId, trainCfg, trainSamples);
        Assert.True(trainRes.Success, "純 CPU 監督分割訓練失敗：" + trainRes.Message);

        var inferCfg = tmp.Session.Training.LoadThresholdsOrDefault(project.RootPath, segId);
        inferCfg.DeviceMode = ComputeDeviceMode.Cpu;
        inferCfg.PreferCuda = false;
        inferCfg.CpuThreads = 4;
        tmp.Session.Training.SaveThresholds(project.RootPath, segId, inferCfg);

        var oneClick = new OneClickInferenceService(tmp.Session);
        var geoNode = FlowGraph.FindNode(project.Flow, geoId)!;
        var segNode = FlowGraph.FindNode(project.Flow, segId)!;

        var geoCall = oneClick.InferImage(project, geoNode, testRec);
        Assert.True(geoCall.Success, "幾何匹配失敗：" + geoCall.Message);

        var geoAfter = tmp.Session.GeometricMatches.LoadOrCreate(project, geoId);
        Assert.True(geoAfter.LastResults.TryGetValue(testRec.Id, out var hits) && hits.Count >= 1, "幾何匹配應命中旋轉螺絲");
        var topHit = hits[0];
        double angleErr = Math.Abs(topHit.AngleDeg - testAngle);
        double posErr = Dist(topHit.X - testCx, topHit.Y - testCy);
        _output.WriteLine($"[上游幾何匹配] 命中 ({topHit.X:F1}, {topHit.Y:F1}), 角度={topHit.AngleDeg:F1}° (真值 {testAngle:F1}°, 誤差={angleErr:F2}°), 中心誤差={posErr:F2}px, 分數={topHit.Score:F3}");
        Assert.True(angleErr <= 4.0, $"幾何匹配角度誤差過大：{angleErr:F2}°");
        Assert.True(posErr <= 4.0, $"幾何匹配中心誤差過大：{posErr:F2}px");

        var sw = Stopwatch.StartNew();
        var segCall = oneClick.InferImage(project, segNode, testRec, writeProbCache: true);
        sw.Stop();
        Assert.True(segCall.Success, "端到端轉正分割失敗：" + segCall.Message);

        var prob = tmp.Session.Training.TryLoadPrediction(project.RootPath, segId, testRec.Id);
        Assert.NotNull(prob);
        Assert.Equal(imgW, prob!.Width);
        Assert.Equal(imgH, prob.Height);

        var predMask = ProbMapToMask(prob, 0.35f);
        var (iou, centerErr, predPx, gtPx) = CompareBinaryMasks(predMask, testGt, imgW, imgH);
        _output.WriteLine($"[端到端轉正分割] 原圖缺陷 predPx={predPx}, gtPx={gtPx}, IoU={iou:F3}, 中心誤差={centerErr:F2}px, 純 CPU 耗時={sw.Elapsed.TotalMilliseconds:F1}ms");

        Assert.True(predPx > 20, $"轉正分割應檢出原圖中的生鏽缺陷，但 predPx={predPx}");
        Assert.True(centerErr <= 8.0, $"反投影後的缺陷中心應落在旋轉原圖真實缺陷附近，實測誤差={centerErr:F2}px");

        using var runner = new VzInferenceRunner(new VzInferenceOptions { DeviceMode = VzDeviceMode.Cpu, CpuThreads = 4 });
        runner.LoadProject(project.RootPath);
        var sdkResult = runner.Infer(VzImageInput.FromRawPixels(testCanvas, imgW, imgH, 3));
        var sdkSeg = sdkResult.Nodes.First(n => n.NodeId == segId);
        _output.WriteLine($"[SDK 流程管線] Status={sdkSeg.Status}, Judgment={sdkSeg.NodeJudgment}, Regions={sdkSeg.Regions.Count}, Note={sdkSeg.ErrorOrNote}");
        Assert.Equal(VzNodeStatus.Completed, sdkSeg.Status);
        Assert.Equal("NG", sdkSeg.NodeJudgment);
        Assert.NotEmpty(sdkSeg.Regions);
    }

    [Fact]
    public void FactoryMode_MultiTarget_ZeroTarget_And_LocationUpstream_Tests()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("工廠模式多目標與無目標對齊測試");

        const int tmplW = 144, tmplH = 84;
        const int imgW = 480, imgH = 340;
        var (cleanScrew, _) = MakeSyntheticScrew(tmplW, tmplH, withDefect: false);
        var (defectScrew, defectMask) = MakeSyntheticScrew(tmplW, tmplH, withDefect: true, defectRelX: 22, defectRelY: 0, defectRadius: 10);

        var flow = new FlowEditorState(project.Flow);
        var inputId = flow.Document.Nodes[0].Id;
        var addGeo = flow.AddNode(GeometricMatchService.TypeId, inputId);
        Assert.True(addGeo.Success, addGeo.Message);
        var geoId = addGeo.NodeId!;
        var addVc = flow.AddNode(ToolRegistry.ViewConverterTypeId, geoId);
        Assert.True(addVc.Success, addVc.Message);
        var vcId = addVc.NodeId!;
        var addSeg = flow.AddNode("segment", vcId);
        Assert.True(addSeg.Success, addSeg.Message);
        var segId = addSeg.NodeId!;
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();

        var geoDoc = tmp.Session.GeometricMatches.LoadOrCreate(project, geoId);
        geoDoc.Templates.Add(GeometricMatchEngine.CropTemplate(cleanScrew, tmplW, tmplH, 3, 1, "螺絲範本", "#3498DB", 0, 0, tmplW, tmplH));
        geoDoc.Config.AngleMinDeg = -40;
        geoDoc.Config.AngleMaxDeg = 40;
        geoDoc.Config.AngleStepDeg = 2.0;
        geoDoc.Config.ScaleMin = 1.0;
        geoDoc.Config.ScaleMax = 1.0;
        geoDoc.Config.ScaleStep = 0.1;
        geoDoc.Config.MinScore = 0.35;
        geoDoc.Config.MaxOutputs = 4;
        tmp.Session.GeometricMatches.Save(project.RootPath, geoDoc);

        var vcDoc = tmp.Session.ViewConverters.LoadOrCreate(project, vcId);
        vcDoc.LocationAlign = new ViewLocationAlignSettings
        {
            Enabled = true,
            CompensateRotation = true,
            RoiMode = ViewAlignmentRoiMode.AutoFromMatch,
            MinScore = 0.35
        };
        vcDoc.Applied = true;
        tmp.Session.ViewConverters.Save(project.RootPath, vcDoc);

        tmp.Session.Segmentations.LoadOrCreate(project, segId);
        var samples = Enumerable.Range(0, 5).Select(i =>
        {
            var (sRgb, sMask) = MakeSyntheticScrew(tmplW, tmplH, withDefect: true, defectRelX: 18 + i * 2, defectRelY: 0, defectRadius: 10);
            var lbl = new ushort[tmplW * tmplH];
            for (int k = 0; k < lbl.Length; k++) lbl[k] = sMask[k];
            return new SegmentationTrainSample
            {
                ImageId = $"f_{i}",
                Width = tmplW,
                Height = tmplH,
                Channels = 3,
                Image = sRgb,
                Label = lbl,
                Focus = new byte[tmplW * tmplH],
                Ignore = new byte[tmplW * tmplH]
            };
        }).ToList();

        var trainRes = tmp.Session.Training.Train(project, segId, new SegmentationTrainConfig
        {
            Architecture = SegmentationArchitecture.SmallDefect,
            ChannelMode = ChannelMode.Color,
            PrecisionMode = PrecisionLevelMode.Manual,
            CustomInputWidth = 128,
            CustomInputHeight = 96,
            Epochs = 20,
            BatchSize = 2,
            Seed = 2026,
            DeviceMode = ComputeDeviceMode.Cpu,
            PreferCuda = false,
            CpuThreads = 4
        }, samples);
        Assert.True(trainRes.Success, trainRes.Message);

        var inferCfg = tmp.Session.Training.LoadThresholdsOrDefault(project.RootPath, segId);
        inferCfg.DeviceMode = ComputeDeviceMode.Cpu;
        inferCfg.PreferCuda = false;
        inferCfg.CpuThreads = 4;
        tmp.Session.Training.SaveThresholds(project.RootPath, segId, inferCfg);

        var multiCanvas = CreateDarkCanvas(imgW, imgH);
        var multiGt = new byte[imgW * imgH];
        StampRotatedScrew(defectScrew, defectMask, tmplW, tmplH, multiCanvas, multiGt, imgW, imgH, 125, 105, -20.0);
        StampRotatedScrew(defectScrew, defectMask, tmplW, tmplH, multiCanvas, multiGt, imgW, imgH, 355, 235, 30.0);
        var multiPath = Path.Combine(tmp.Root, "factory_multi.bmp");
        WriteBmpFile(multiPath, multiCanvas, imgW, imgH);

        var emptyCanvas = CreateDarkCanvas(imgW, imgH);
        var emptyPath = Path.Combine(tmp.Root, "factory_empty.bmp");
        WriteBmpFile(emptyPath, emptyCanvas, imgW, imgH);

        var imported = tmp.Session.Factory.ImportLocalFiles(project, [multiPath, emptyPath]);
        Assert.Equal(2, imported.Count);
        var multiFactoryImg = imported[0];
        var emptyFactoryImg = imported[1];

        var factoryInfer = new FactoryInferenceService(tmp.Session);
        var segNode = FlowGraph.FindNode(project.Flow, segId)!;

        var multiRes = factoryInfer.InferOne(project, multiFactoryImg, segNode, writeProbCache: false);
        _output.WriteLine($"[工廠模式-多目標] Success={multiRes.Success}, OK={multiRes.PredictedOk}, Items={multiRes.Items.Count}, Msg={multiRes.Message}");
        Assert.True(multiRes.Success, multiRes.Message);
        Assert.False(multiRes.PredictedOk);
        Assert.True(multiRes.Items.Count >= 2, $"雙螺絲多目標應檢出至少 2 個缺陷區域，實測 {multiRes.Items.Count}");

        var emptyRes = factoryInfer.InferOne(project, emptyFactoryImg, segNode, writeProbCache: false);
        _output.WriteLine($"[工廠模式-無目標] Success={emptyRes.Success}, OK={emptyRes.PredictedOk}, Items={emptyRes.Items.Count}, Msg={emptyRes.Message}");
        Assert.True(emptyRes.Success, emptyRes.Message);
        Assert.True(emptyRes.PredictedOk);
        Assert.Empty(emptyRes.Items);
        Assert.Contains("未偵測到", emptyRes.Message);

        var locFlow = new FlowEditorState(new FlowDocument { Nodes = [new FlowNodeRecord { Id = "in1", TypeId = ToolRegistry.InputTypeId, DisplayName = "Input" }] });
        var locIn = locFlow.Document.Nodes[0].Id;
        var addLoc = locFlow.AddNode("location", locIn);
        Assert.True(addLoc.Success, addLoc.Message);
        var locId = addLoc.NodeId!;
        var addLocVc = locFlow.AddNode(ToolRegistry.ViewConverterTypeId, locId);
        Assert.True(addLocVc.Success, addLocVc.Message);
        var locVcId = addLocVc.NodeId!;
        var foundSrc = LocationAlignmentEngine.FindUpstreamAlignmentSource(locFlow.Document, locVcId);
        Assert.NotNull(foundSrc);
        Assert.Equal("location", foundSrc!.TypeId);

        var locCache = new LocationPredictionCache
        {
            ImageId = "loc_img_1",
            Poses =
            [
                new Pose2D { TemplateName = "螺絲定位", X = 210, Y = 150, AngleDeg = -33.5, Scale = 1.0, Error = 0.25 }
            ]
        };
        var locPoses = LocationAlignmentEngine.ExtractFromLocation(locId, locCache, 160, 96, preferPose: true);
        var locViews = LocationAlignmentEngine.BuildAlignedViews(locPoses, new ViewLocationAlignSettings
        {
            Enabled = true,
            CompensateRotation = true,
            RoiMode = ViewAlignmentRoiMode.FixedSize,
            RoiWidth = 160,
            RoiHeight = 96,
            OffsetX = 10,
            OffsetY = -5
        });
        Assert.Single(locViews);
        Assert.Equal(-33.5, locViews[0].AngleDeg, 3);
        Assert.Equal(ViewSourceKind.LocationAligned, locViews[0].Source);
    }

    [Fact]
    public void RealScrewImage_ReadOnly_InMemoryRotationAndRealignment()
    {
        string? samplePath = Environment.GetEnvironmentVariable("VZ_REAL_SCREW_SAMPLE");
        if (string.IsNullOrWhiteSpace(samplePath) || !File.Exists(samplePath))
        {
            _output.WriteLine("略過真實圖唯讀驗證（未設定環境變數 VZ_REAL_SCREW_SAMPLE，或該檔不存在）。");
            return;
        }

        var decoded = OneClickInferenceService.DecodeImageFile(samplePath);
        int cropSide = Math.Min(256, Math.Min(decoded.Width, decoded.Height));
        var centerView = new ViewItem
        {
            ViewId = "ref0",
            Cx = decoded.Width * 0.5,
            Cy = decoded.Height * 0.5,
            Width = cropSide,
            Height = cropSide,
            AngleDeg = 0
        };
        var refPatch = ViewImageCropper.Crop(decoded, centerView);

        const double angle = 27.0;
        var rotView = new ViewItem
        {
            ViewId = "rot27",
            Cx = decoded.Width * 0.5,
            Cy = decoded.Height * 0.5,
            Width = cropSide,
            Height = cropSide,
            AngleDeg = angle
        };
        var sw = Stopwatch.StartNew();
        var rotated = ViewImageCropper.Crop(decoded, rotView);
        var realignView = new ViewItem
        {
            ViewId = "realign",
            Cx = cropSide * 0.5,
            Cy = cropSide * 0.5,
            Width = cropSide,
            Height = cropSide,
            AngleDeg = -angle
        };
        var realigned = ViewImageCropper.Crop(rotated, realignView);
        sw.Stop();

        double ncc = ComputeNcc(refPatch.Rgb, realigned.Rgb, cropSide, cropSide, margin: cropSide / 5);
        _output.WriteLine($"[真實螺絲圖唯讀記憶體驗證] {Path.GetFileName(samplePath)} ({decoded.Width}x{decoded.Height}) -> 旋轉 +{angle}° 再轉正 NCC={ncc:F4}, 耗時={sw.Elapsed.TotalMilliseconds:F2}ms");
        Assert.True(ncc >= 0.90, $"真實螺絲圖旋轉再轉正後 NCC 應 >= 0.90，實測 {ncc:F4}");
    }
}
