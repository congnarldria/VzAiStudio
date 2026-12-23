using VzAiStudio.Core.Segmentation;
using ZXing;
using ZXing.Common;

namespace VzAiStudio.Core.Tooling;

/// <summary>
/// 讀碼：以純 .NET 的 ZXing.Net 解碼 Code 128／Code 39／EAN-13／QR／DataMatrix。
/// 使用 RGB byte[] LuminanceSource，不依賴 System.Drawing。
/// </summary>
public static class BarcodeEngine
{
    public static VisionToolImageResult Run(VisionToolDocument document, RgbImageBuffer image, string imageId)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var work = image;
        if (document.BarcodeUseRoi && document.BarcodeRoi.Width > 2 && document.BarcodeRoi.Height > 2)
            work = Crop(image, document.BarcodeRoi);

        var hits = DecodeOnce(document, work, 0, 0);
        if (hits.Count == 0 && document.BarcodeRetryPreprocess)
        {
            var stretched = ImagePreprocessEngine.Apply(work,
            [
                new PreprocessStep { Kind = PreprocessStepKind.ContrastStretch, Enabled = true }
            ]);
            hits = DecodeOnce(document, stretched, 0, 0);
            if (hits.Count == 0)
            {
                var inverted = ImagePreprocessEngine.Apply(stretched,
                [
                    new PreprocessStep { Kind = PreprocessStepKind.Invert, Enabled = true }
                ]);
                hits = DecodeOnce(document, inverted, 0, 0);
            }

            if (hits.Count == 0)
            {
                var binary = ImagePreprocessEngine.Apply(work,
                [
                    new PreprocessStep { Kind = PreprocessStepKind.ThresholdOtsu, Enabled = true }
                ]);
                hits = DecodeOnce(document, binary, 0, 0);
            }
        }

        if (document.BarcodeUseRoi)
        {
            foreach (var hit in hits)
            {
                for (int i = 0; i < hit.Points.Count; i++)
                    hit.Points[i] = new VisionPoint(hit.Points[i].X + document.BarcodeRoi.X, hit.Points[i].Y + document.BarcodeRoi.Y);
            }
        }

        if (document.BarcodeDeduplicate)
        {
            hits = hits
                .GroupBy(h => h.Format + "|" + h.Text, StringComparer.Ordinal)
                .Select(g => g.First())
                .ToList();
        }

        if (!document.BarcodeDetectMultiple && hits.Count > 1)
            hits = hits.Take(1).ToList();

        sw.Stop();
        foreach (var hit in hits)
            hit.ElapsedMs = sw.Elapsed.TotalMilliseconds;

        return new VisionToolImageResult
        {
            ImageId = imageId,
            NodeId = document.NodeId,
            TypeId = document.TypeId,
            Success = hits.Count > 0,
            Barcodes = hits,
            ElapsedMs = sw.Elapsed.TotalMilliseconds,
            Message = hits.Count == 0
                ? $"未讀到啟用中的碼制。耗時 {sw.Elapsed.TotalMilliseconds:0.00} ms。"
                : $"讀到 {hits.Count} 筆：{string.Join("；", hits.Select(h => h.Format + "=" + h.Text))}。耗時 {sw.Elapsed.TotalMilliseconds:0.00} ms。"
        };
    }

    public static RgbImageBuffer Render(string text, BarcodeFormat format, int width, int height)
    {
        var writer = new BarcodeWriterPixelData
        {
            Format = format,
            Options = new EncodingOptions
            {
                Width = width,
                Height = height,
                Margin = 2,
                PureBarcode = true
            }
        };
        var pixels = writer.Write(text);
        var rgb = new byte[pixels.Width * pixels.Height * 3];
        // ZXing PixelData 為 BGRA。
        for (int i = 0, p = 0; i < pixels.Width * pixels.Height; i++, p += 4)
        {
            rgb[i * 3] = pixels.Pixels[p + 2];
            rgb[i * 3 + 1] = pixels.Pixels[p + 1];
            rgb[i * 3 + 2] = pixels.Pixels[p];
        }

        return new RgbImageBuffer(pixels.Width, pixels.Height, rgb);
    }

    private static List<BarcodeHit> DecodeOnce(VisionToolDocument document, RgbImageBuffer image, double ox, double oy)
    {
        var source = new RgbLuminanceSource(image.Rgb, image.Width, image.Height);
        var reader = new BarcodeReaderGeneric
        {
            AutoRotate = true,
            Options = new DecodingOptions
            {
                TryHarder = true,
                TryInverted = true,
                PossibleFormats = EnabledFormats(document)
            }
        };

        var hits = new List<BarcodeHit>();
        if (document.BarcodeDetectMultiple)
        {
            var results = reader.DecodeMultiple(source) ?? [];
            foreach (var result in results)
                hits.Add(ToHit(result, ox, oy));
        }
        else
        {
            var result = reader.Decode(source);
            if (result is not null)
                hits.Add(ToHit(result, ox, oy));
        }

        return hits.Where(h => FormatEnabled(document, h.Format)).ToList();
    }

    private static BarcodeHit ToHit(Result result, double ox, double oy)
    {
        var pts = (result.ResultPoints ?? []).Select(p => new VisionPoint(p.X + ox, p.Y + oy)).ToList();
        double angle = 0;
        if (pts.Count >= 2)
            angle = Math.Atan2(pts[1].Y - pts[0].Y, pts[1].X - pts[0].X) * 180.0 / Math.PI;
        return new BarcodeHit
        {
            Text = result.Text ?? "",
            Format = result.BarcodeFormat.ToString(),
            Points = pts,
            AngleDeg = angle
        };
    }

    private static List<BarcodeFormat> EnabledFormats(VisionToolDocument document)
    {
        var list = new List<BarcodeFormat>();
        if (document.EnableCode128) list.Add(BarcodeFormat.CODE_128);
        if (document.EnableCode39) list.Add(BarcodeFormat.CODE_39);
        if (document.EnableEan13) list.Add(BarcodeFormat.EAN_13);
        if (document.EnableQr) list.Add(BarcodeFormat.QR_CODE);
        if (document.EnableDataMatrix) list.Add(BarcodeFormat.DATA_MATRIX);
        return list;
    }

    private static bool FormatEnabled(VisionToolDocument document, string format) => format switch
    {
        "CODE_128" => document.EnableCode128,
        "CODE_39" => document.EnableCode39,
        "EAN_13" => document.EnableEan13,
        "QR_CODE" => document.EnableQr,
        "DATA_MATRIX" => document.EnableDataMatrix,
        _ => true
    };

    private static RgbImageBuffer Crop(RgbImageBuffer image, VisionRect roi)
    {
        int x0 = Math.Clamp((int)Math.Floor(roi.X), 0, image.Width - 1);
        int y0 = Math.Clamp((int)Math.Floor(roi.Y), 0, image.Height - 1);
        int w = Math.Clamp((int)Math.Ceiling(roi.Width), 1, image.Width - x0);
        int h = Math.Clamp((int)Math.Ceiling(roi.Height), 1, image.Height - y0);
        var rgb = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int si = image.Index(x0 + x, y0 + y);
                int di = (y * w + x) * 3;
                rgb[di] = image.Rgb[si];
                rgb[di + 1] = image.Rgb[si + 1];
                rgb[di + 2] = image.Rgb[si + 2];
            }
        }

        return new RgbImageBuffer(w, h, rgb);
    }

    /// <summary>純 byte[] RGB 亮度來源，避免 System.Drawing。</summary>
    private sealed class RgbLuminanceSource : BaseLuminanceSource
    {
        public RgbLuminanceSource(byte[] rgb, int width, int height)
            : base(width, height)
        {
            for (int i = 0, p = 0; i < width * height; i++, p += 3)
                luminances[i] = (byte)((rgb[p] * 77 + rgb[p + 1] * 150 + rgb[p + 2] * 29) >> 8);
        }

        private RgbLuminanceSource(byte[] luminances, int width, int height, bool alreadyLuminance)
            : base(luminances, width, height)
        {
            _ = alreadyLuminance;
        }

        protected override LuminanceSource CreateLuminanceSource(byte[] newLuminances, int width, int height) =>
            new RgbLuminanceSource(newLuminances, width, height, alreadyLuminance: true);
    }
}
