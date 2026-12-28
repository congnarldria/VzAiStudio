using System.IO.Compression;
using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Deployment;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Tooling;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>
/// 驗證：
/// 1. 灰階 PNG 原生 1ch 直通（IsGrayscale、ToGrayscaleBytes、ModelChannels、裁切保留灰階旗標）。
/// 2. 寬度非 4 倍數（13×9）8-bit 灰階／24-bit 彩色 BMP 的 4-byte stride 解碼零斜切錯位與 4 倍數對齊輔助。
/// 3. 分割畫布頂部圖層開關（缺陷／不學習／重點學習／測試推論結果）。
/// 4. PretrainedWeightsLoader（含繁體中文 .vzmodel 路徑、純 ASCII 暫存 .pt 檔名、無效檔保護、微調學習率計算）。
/// </summary>
public sealed class GrayscaleBmpAndPretrainedTests
{
    [Fact]
    public void GrayscalePng_DecodesAsNative1Ch_WithoutForcing3Ch()
    {
        const int w = 13, h = 9;
        var expected = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                expected[y * w + x] = (byte)((y * 23 + x * 11 + 7) & 0xFF);

        byte[] png = EncodeGrayscalePng(w, h, expected);
        var decoded = StudioImageCodec.DecodeBytes(png, "gray_screw_13x9.png");

        Assert.True(decoded.IsGrayscale);
        Assert.Equal(1, decoded.Channels);
        Assert.True(decoded.Buffer.IsGrayscale);
        Assert.Equal(1, decoded.Buffer.ModelChannels);

        var grayBytes = decoded.Buffer.ToGrayscaleBytes();
        Assert.Equal(w * h, grayBytes.Length);
        Assert.Equal(expected, grayBytes);
        Assert.Equal(expected, decoded.Buffer.ModelBytes);

        var (autoData, autoCh) = decoded.Buffer.GetModelInput();
        Assert.Equal(1, autoCh);
        Assert.Equal(expected, autoData);

        var (rgbData, rgbCh) = decoded.Buffer.GetModelInput(3);
        Assert.Equal(3, rgbCh);
        Assert.Equal(w * h * 3, rgbData.Length);

        // 裁切後仍保留 IsGrayscale == true
        var cropped = ViewImageCropper.Crop(decoded.Buffer, new ViewItem
        {
            ViewId = "v1",
            Cx = 6.5,
            Cy = 4.5,
            Width = 8,
            Height = 6,
            AngleDeg = 0
        });
        Assert.True(cropped.IsGrayscale);
        Assert.Equal(1, cropped.ModelChannels);
        Assert.Equal(cropped.Width * cropped.Height, cropped.ToGrayscaleBytes().Length);
    }

    [Fact]
    public void NonMultipleOf4Bmp_8BitGrayscaleAnd24BitColor_DecodePixelExactWithoutSkew()
    {
        const int w = 13, h = 9;

        // 1. 13×9 8-bit 灰階 BMP（stride = 16，每列尾端 3 bytes 塞入 0xEE 驗證不會誤讀 padding）
        var expectedGray = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                expectedGray[y * w + x] = (byte)((x * 17 + y * 29 + 5) & 0xFF);

        byte[] bmp8 = Build8BitGrayscaleBmp(w, h, expectedGray, paddingCanary: 0xEE);
        var dec8 = StudioImageCodec.DecodeBytes(bmp8, "gray_13x9.bmp");
        Assert.True(dec8.IsGrayscale);
        Assert.Equal(1, dec8.Channels);
        Assert.Equal(w, dec8.Buffer.Width);
        Assert.Equal(h, dec8.Buffer.Height);
        Assert.Equal(expectedGray, dec8.Buffer.ToGrayscaleBytes());

        // 2. 13×9 24-bit 彩色 BMP（stride = 40，每列尾端 1 byte 塞入 0xEE）
        var expectedRgb = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 3;
                expectedRgb[i] = (byte)((x * 19 + 3) & 0xFF);
                expectedRgb[i + 1] = (byte)((y * 27 + 11) & 0xFF);
                expectedRgb[i + 2] = (byte)(((x + y) * 13 + 7) & 0xFF);
            }
        }

        byte[] bmp24 = Build24BitColorBmp(w, h, expectedRgb, paddingCanary: 0xEE);
        var dec24 = StudioImageCodec.DecodeBytes(bmp24, "color_13x9.bmp");
        Assert.False(dec24.IsGrayscale);
        Assert.Equal(3, dec24.Channels);
        Assert.Equal(expectedRgb, dec24.Buffer.Rgb);

        // 同步驗證 VisionBmpCodec.Read / Write 往返 100% 精準
        string tmpPath = Path.Combine(Path.GetTempPath(), $"vz_bmp13x9_{Guid.NewGuid():N}.bmp");
        try
        {
            File.WriteAllBytes(tmpPath, bmp24);
            var viaVision = VisionBmpCodec.Read(tmpPath);
            Assert.Equal(w, viaVision.Width);
            Assert.Equal(h, viaVision.Height);
            Assert.Equal(expectedRgb, viaVision.Rgb);
        }
        finally
        {
            if (File.Exists(tmpPath)) File.Delete(tmpPath);
        }

        // 3. 驗證 4 倍數對齊輔助（補黑邊與複製邊界）
        var padBlack = dec8.Buffer.PadWidthToMultipleOf4(replicateEdge: false);
        Assert.Equal(16, padBlack.Width);
        Assert.Equal(h, padBlack.Height);
        Assert.True(padBlack.IsGrayscale);
        padBlack.GetPixel(12, 4, out byte r12, out _, out _);
        padBlack.GetPixel(13, 4, out byte r13, out _, out _);
        Assert.Equal(expectedGray[4 * w + 12], r12);
        Assert.Equal(0, r13);

        var padEdge = dec8.Buffer.PadWidthToMultipleOf4(replicateEdge: true);
        Assert.Equal(16, padEdge.Width);
        padEdge.GetPixel(15, 4, out byte r15, out _, out _);
        Assert.Equal(expectedGray[4 * w + 12], r15);
    }

    [Fact]
    public void OverlayComposer_RespectsLayerVisibilityFlags_AndPredictionMask()
    {
        var canvas = new MaskCanvas(4, 4);
        canvas.Defect[0] = 1; // (0,0)
        canvas.Focus[1] = 1;  // (1,0)
        canvas.Ignore[2] = 1; // (2,0)
        var pred = new byte[16];
        pred[3] = 1;          // (3,0)

        var palette = LabelPaletteService.CreateDefault();
        var allOn = AnnotationOverlayComposer.ComposeBgra(
            canvas, palette, 0.5, null, new OverlayVisibilityOptions(), pred);
        Assert.True(allOn[0 * 4 + 3] > 0);
        Assert.True(allOn[1 * 4 + 3] > 0);
        Assert.True(allOn[2 * 4 + 3] > 0);
        Assert.True(allOn[3 * 4 + 3] > 0);

        var onlyPred = AnnotationOverlayComposer.ComposeBgra(
            canvas, palette, 0.5, null,
            new OverlayVisibilityOptions { ShowDefect = false, ShowFocus = false, ShowIgnore = false, ShowPrediction = true },
            pred);
        Assert.Equal(0, onlyPred[0 * 4 + 3]);
        Assert.Equal(0, onlyPred[1 * 4 + 3]);
        Assert.Equal(0, onlyPred[2 * 4 + 3]);
        Assert.True(onlyPred[3 * 4 + 3] > 0);
    }

    [Fact]
    public void PretrainedWeightsLoader_ExtractsFromTraditionalChineseVzModel_ToAsciiTempFile_AndComputesFineTuneLr()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"VzPretrainedTest_{Guid.NewGuid():N}");
        string zhDir = Path.Combine(workDir, "產線模型目錄");
        Directory.CreateDirectory(zhDir);
        string vzModelPath = Path.Combine(zhDir, "產線模型_螺絲牙傷.vzmodel");
        byte[] fakeWeights = Encoding.ASCII.GetBytes("FAKE-TORCH-WEIGHTS-V1-SCREW-SEG");

        try
        {
            // 建立內含 manifest.json（繁中類別名稱）與 weights/seg_stage.pt 的 .vzmodel（顯式 UTF-8）
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            using (var fs = File.Create(vzModelPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: utf8))
            {
                var mf = zip.CreateEntry("manifest.json");
                using (var sw = new StreamWriter(mf.Open(), utf8))
                {
                    sw.Write("""
                        {
                          "stages": [
                            { "stageId": "seg-1", "moduleType": "Segmentation", "weightsEntry": "weights/螺絲牙傷.pt" }
                          ],
                          "classes": [
                            { "id": 1, "name": "螺絲牙傷" },
                            { "id": 2, "name": "表面生鏽" }
                          ]
                        }
                        """);
                }
                var wt = zip.CreateEntry("weights/螺絲牙傷.pt");
                using (var s = wt.Open())
                    s.Write(fakeWeights, 0, fakeWeights.Length);
            }

            var res = PretrainedWeightsLoader.Resolve(vzModelPath, tempDirectory: zhDir);
            Assert.True(res.Success, res.Message);
            Assert.True(res.IsTemporaryFile);
            Assert.Equal(".vzmodel", res.SourceKind);
            Assert.Equal("seg-1", res.StageId);
            Assert.True(File.Exists(res.ExtractedWeightsPath));
            Assert.Equal(fakeWeights, File.ReadAllBytes(res.ExtractedWeightsPath));

            // 暫存解壓檔名與路徑不得含非 ASCII 字元，確保英文版 Windows（CP1252）原生 torch::load 安全
            Assert.All(res.ExtractedWeightsPath, ch => Assert.True(ch <= 127, $"解壓路徑含非 ASCII 字元：{res.ExtractedWeightsPath}"));

            PretrainedWeightsLoader.CleanupIfTemporary(res);
            Assert.False(File.Exists(res.ExtractedWeightsPath));

            // 直接 .pt 檔驗證
            string ptPath = Path.Combine(workDir, "base_weights.pt");
            File.WriteAllBytes(ptPath, fakeWeights);
            var ptRes = PretrainedWeightsLoader.Resolve(ptPath);
            Assert.True(ptRes.Success, ptRes.Message);
            Assert.False(ptRes.IsTemporaryFile);
            Assert.Equal(Path.GetFullPath(ptPath), ptRes.ExtractedWeightsPath);

            // 無效檔案保護
            Assert.False(PretrainedWeightsLoader.Resolve(Path.Combine(workDir, "not_found.vzmodel")).Success);
            string badExt = Path.Combine(workDir, "notes.txt");
            File.WriteAllText(badExt, "hello", utf8);
            Assert.False(PretrainedWeightsLoader.Resolve(badExt).Success);
            string corruptZip = Path.Combine(workDir, "corrupt.vzmodel");
            File.WriteAllText(corruptZip, "not-a-zip", utf8);
            Assert.False(PretrainedWeightsLoader.Resolve(corruptZip).Success);

            // 訓練設定讀寫與微調學習率計算
            var cfg = new SegmentationTrainConfig
            {
                LearningRate = 0.002,
                PretrainedModelPath = vzModelPath,
                FineTuneLrScale = 0.25
            };
            cfg.Clamp();
            Assert.Equal(0.0005, cfg.GetEffectiveLearningRate(), precision: 9);

            string json = JsonSerializer.Serialize(cfg);
            var reloaded = JsonSerializer.Deserialize<SegmentationTrainConfig>(json);
            Assert.NotNull(reloaded);
            Assert.Equal(vzModelPath, reloaded!.PretrainedModelPath);
            Assert.Equal(0.25, reloaded.FineTuneLrScale, precision: 6);
            Assert.Equal(0.0005, reloaded.GetEffectiveLearningRate(), precision: 9);

            reloaded.PretrainedModelPath = null;
            Assert.Equal(0.002, reloaded.GetEffectiveLearningRate(), precision: 9);
        }
        finally
        {
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
        }
    }

    private static byte[] Build8BitGrayscaleBmp(int width, int height, byte[] gray, byte paddingCanary)
    {
        int stride = ((width + 3) / 4) * 4;
        int paletteBytes = 256 * 4;
        int pixelOffset = 54 + paletteBytes;
        int pixelBytes = stride * height;
        var data = new byte[pixelOffset + pixelBytes];

        data[0] = (byte)'B';
        data[1] = (byte)'M';
        WriteInt32(data, 2, data.Length);
        WriteInt32(data, 10, pixelOffset);
        WriteInt32(data, 14, 40);
        WriteInt32(data, 18, width);
        WriteInt32(data, 22, height); // bottom-up
        data[26] = 1;
        data[28] = 8;
        WriteInt32(data, 34, pixelBytes);
        WriteInt32(data, 46, 256);

        for (int i = 0; i < 256; i++)
        {
            int p = 54 + i * 4;
            data[p] = (byte)i;
            data[p + 1] = (byte)i;
            data[p + 2] = (byte)i;
        }

        for (int y = 0; y < height; y++)
        {
            int dstRow = pixelOffset + (height - 1 - y) * stride;
            for (int x = 0; x < width; x++)
                data[dstRow + x] = gray[y * width + x];
            for (int x = width; x < stride; x++)
                data[dstRow + x] = paddingCanary;
        }

        return data;
    }

    private static byte[] Build24BitColorBmp(int width, int height, byte[] rgb, byte paddingCanary)
    {
        int stride = ((width * 3 + 3) / 4) * 4;
        int pixelOffset = 54;
        int pixelBytes = stride * height;
        var data = new byte[pixelOffset + pixelBytes];

        data[0] = (byte)'B';
        data[1] = (byte)'M';
        WriteInt32(data, 2, data.Length);
        WriteInt32(data, 10, pixelOffset);
        WriteInt32(data, 14, 40);
        WriteInt32(data, 18, width);
        WriteInt32(data, 22, height); // bottom-up
        data[26] = 1;
        data[28] = 24;
        WriteInt32(data, 34, pixelBytes);

        for (int y = 0; y < height; y++)
        {
            int dstRow = pixelOffset + (height - 1 - y) * stride;
            for (int x = 0; x < width; x++)
            {
                int si = (y * width + x) * 3;
                int di = dstRow + x * 3;
                data[di] = rgb[si + 2];     // B
                data[di + 1] = rgb[si + 1]; // G
                data[di + 2] = rgb[si];     // R
            }
            for (int b = width * 3; b < stride; b++)
                data[dstRow + b] = paddingCanary;
        }

        return data;
    }

    private static byte[] EncodeGrayscalePng(int width, int height, byte[] gray)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });

        var ihdr = new byte[13];
        WriteBigEndianInt32(ihdr, 0, width);
        WriteBigEndianInt32(ihdr, 4, height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 0; // color type 0 = grayscale
        WritePngChunk(ms, "IHDR", ihdr);

        byte[] raw = new byte[(width + 1) * height];
        for (int y = 0; y < height; y++)
        {
            raw[y * (width + 1)] = 0; // filter None
            Buffer.BlockCopy(gray, y * width, raw, y * (width + 1) + 1, width);
        }

        byte[] zlib;
        using (var zms = new MemoryStream())
        {
            using (var zs = new ZLibStream(zms, CompressionLevel.Fastest, leaveOpen: true))
                zs.Write(raw, 0, raw.Length);
            zlib = zms.ToArray();
        }
        WritePngChunk(ms, "IDAT", zlib);
        WritePngChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        WriteBigEndianInt32(len, 0, data.Length);
        s.Write(len);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);
        var crcBytes = new byte[4];
        WriteBigEndianInt32(crcBytes, 0, unchecked((int)ComputeCrc32(typeBytes, data)));
        s.Write(crcBytes);
    }

    private static uint ComputeCrc32(byte[] a, byte[] b)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte v in a) crc = UpdateCrc(crc, v);
        foreach (byte v in b) crc = UpdateCrc(crc, v);
        return crc ^ 0xFFFFFFFF;
    }

    private static uint UpdateCrc(uint crc, byte v)
    {
        crc ^= v;
        for (int k = 0; k < 8; k++)
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        return crc;
    }

    private static void WriteInt32(byte[] buf, int offset, int value)
    {
        buf[offset] = (byte)value;
        buf[offset + 1] = (byte)(value >> 8);
        buf[offset + 2] = (byte)(value >> 16);
        buf[offset + 3] = (byte)(value >> 24);
    }

    private static void WriteBigEndianInt32(byte[] buf, int offset, int value)
    {
        buf[offset] = (byte)(value >> 24);
        buf[offset + 1] = (byte)(value >> 16);
        buf[offset + 2] = (byte)(value >> 8);
        buf[offset + 3] = (byte)value;
    }
}
