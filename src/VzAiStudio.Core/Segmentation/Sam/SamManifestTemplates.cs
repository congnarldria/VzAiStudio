using System.Text.Json;

namespace VzAiStudio.Core.Segmentation.Sam;

/// <summary>
/// 2026 SAM 2.1 與 HQ-SAM 2 分離式 ONNX 權重清單樣板產生器。
/// 統一規格：FP32 opset 17、RGB 直接雙線性縮放 1024×1024（不補邊）、ImageNet 正規化，
/// encoder 三輸出（high_res_feats_0／high_res_feats_1／image_embed），decoder 輸出 3 張 256×256 logits 與 iou_predictions。
/// </summary>
public static class SamManifestTemplates
{
    public static SamManifest CreateSam21Large(string encoderSha256 = "", string decoderSha256 = "") => new()
    {
        Name = "SAM 2.1 Large",
        License = "Apache-2.0",
        Architecture = "sam2",
        SourceUrl = "https://huggingface.co/facebook/sam2.1-hiera-large",
        OriginalSourceUrl = "https://github.com/facebookresearch/sam2",
        EncoderFile = "encoder.onnx",
        DecoderFile = "decoder.onnx",
        EncoderSha256 = encoderSha256,
        DecoderSha256 = decoderSha256,
        InputSize = 1024,
        MaskSize = 256,
        KeepAspectRatio = false,
        PadWithNotAPoint = true,
        HasSingleMaskOutput = false,
        EncoderInput = "normalized",
        // ImageNet mean/std 乘 255，與 (pixel/255 - mean) / std 數學等價。
        PixelMean = [123.675f, 116.28f, 103.53f],
        PixelStd = [58.395f, 57.12f, 57.375f],
        PadColor = [123.675f, 116.28f, 103.53f]
    };

    public static SamManifest CreateSam21BasePlus(string encoderSha256 = "", string decoderSha256 = "") => new()
    {
        Name = "SAM 2.1 Base+",
        License = "Apache-2.0",
        Architecture = "sam2",
        SourceUrl = "https://huggingface.co/facebook/sam2.1-hiera-base-plus",
        OriginalSourceUrl = "https://github.com/facebookresearch/sam2",
        EncoderFile = "encoder.onnx",
        DecoderFile = "decoder.onnx",
        EncoderSha256 = encoderSha256,
        DecoderSha256 = decoderSha256,
        InputSize = 1024,
        MaskSize = 256,
        KeepAspectRatio = false,
        PadWithNotAPoint = true,
        HasSingleMaskOutput = false,
        EncoderInput = "normalized",
        PixelMean = [123.675f, 116.28f, 103.53f],
        PixelStd = [58.395f, 57.12f, 57.375f],
        PadColor = [123.675f, 116.28f, 103.53f]
    };

    public static SamManifest CreateHqSam2Large(string encoderSha256 = "", string decoderSha256 = "") => new()
    {
        Name = "HQ-SAM 2 Large",
        License = "Apache-2.0",
        Architecture = "sam2",
        SourceUrl = "https://github.com/SysCV/sam-hq",
        OriginalSourceUrl = "https://github.com/SysCV/sam-hq",
        EncoderFile = "encoder.onnx",
        DecoderFile = "decoder.onnx",
        EncoderSha256 = encoderSha256,
        DecoderSha256 = decoderSha256,
        InputSize = 1024,
        MaskSize = 256,
        KeepAspectRatio = false,
        PadWithNotAPoint = true,
        HasSingleMaskOutput = false,
        EncoderInput = "normalized",
        PixelMean = [123.675f, 116.28f, 103.53f],
        PixelStd = [58.395f, 57.12f, 57.375f],
        PadColor = [123.675f, 116.28f, 103.53f]
    };

    /// <summary>輸出標準 vzsam 格式的 sam.json 文字。</summary>
    public static string SerializeVzSamJson(SamManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var doc = new
        {
            format = "vzsam",
            version = 2,
            name = manifest.Name,
            architecture = manifest.Architecture,
            license = manifest.License,
            source = manifest.SourceUrl,
            originalSourceUrl = manifest.OriginalSourceUrl,
            inputSize = manifest.InputSize,
            maskSize = manifest.MaskSize,
            resizeMode = manifest.KeepAspectRatio ? "keep" : "stretch",
            keepAspectRatio = manifest.KeepAspectRatio,
            padWithNotAPoint = manifest.PadWithNotAPoint,
            hasSingleMaskOutput = manifest.HasSingleMaskOutput,
            encoderInput = manifest.EncoderInput,
            pixelMean = manifest.PixelMean,
            pixelStd = manifest.PixelStd,
            padColor = manifest.PadColor,
            encoder = new
            {
                file = manifest.EncoderFile,
                sha256 = manifest.EncoderSha256
            },
            decoder = new
            {
                file = manifest.DecoderFile,
                sha256 = manifest.DecoderSha256
            }
        };
        return JsonSerializer.Serialize(doc, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }
}
