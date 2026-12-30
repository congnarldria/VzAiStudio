namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>把解碼結果整理成訓練用的 1 或 3 通道緊密緩衝，不改來源檔。</summary>
public static class NativeChannelDecoder
{
    public static PinnedPixelLease DecodeBytes(byte[] bytes, string? hintName)
    {
        if (ImageDecodeRuntime.BytesDecoder is { } custom)
            return custom(bytes, hintName);
        var decoded = StudioImageCodec.DecodeBytes(bytes, hintName);
        return FromDecoded(decoded);
    }

    public static PinnedPixelLease DecodeFile(string path)
    {
        if (ImageDecodeRuntime.FileDecoder is { } custom)
            return custom(path);
        var decoded = StudioImageCodec.DecodeFile(path);
        return FromDecoded(decoded);
    }

    public static PinnedPixelLease FromDecoded(DecodedImage decoded)
    {
        if (decoded.IsGrayscale)
        {
            var gray = decoded.Buffer.ToGrayscaleBytes();
            return new PinnedPixelLease(gray, decoded.Width, decoded.Height, decoded.Width, 1, ImagePixelFormat.Gray8);
        }

        var rgb = decoded.Rgb;
        return new PinnedPixelLease(rgb, decoded.Width, decoded.Height, decoded.Width * 3, 3, ImagePixelFormat.Rgb24);
    }
}
