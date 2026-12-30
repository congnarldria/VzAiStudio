namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>
/// 依模型輸入通道，在送進訓練時才轉換。不修改來源資料。
/// 灰→三通道複製；彩→灰階使用亮度權重。
/// </summary>
public static class ChannelLayoutConverter
{
    public static (byte[] Data, int Channels, int Stride) ConvertForModel(
        ReadOnlySpan<byte> source,
        int width,
        int height,
        int stride,
        int sourceChannels,
        int targetChannels)
    {
        if (targetChannels is not (1 or 3))
            throw new ArgumentOutOfRangeException(nameof(targetChannels), "模型通道數只支援 1 或 3。");
        if (sourceChannels is not (1 or 3))
            throw new ArgumentOutOfRangeException(nameof(sourceChannels), "來源通道數只支援 1 或 3。");

        if (sourceChannels == targetChannels)
        {
            int packedStride = width * sourceChannels;
            if (stride == packedStride)
                return (source.ToArray(), sourceChannels, packedStride);
            return (Pack(source, width, height, stride, sourceChannels), sourceChannels, packedStride);
        }

        var packed = stride == width * sourceChannels
            ? source
            : Pack(source, width, height, stride, sourceChannels);

        if (targetChannels == 3)
        {
            var rgb = new byte[checked(width * height * 3)];
            for (int i = 0; i < width * height; i++)
            {
                byte g = packed[i];
                int d = i * 3;
                rgb[d] = g;
                rgb[d + 1] = g;
                rgb[d + 2] = g;
            }

            return (rgb, 3, width * 3);
        }

        var gray = new byte[checked(width * height)];
        for (int i = 0; i < gray.Length; i++)
        {
            int p = i * 3;
            gray[i] = (byte)((packed[p] * 77 + packed[p + 1] * 150 + packed[p + 2] * 29) >> 8);
        }

        return (gray, 1, width);
    }

    public static byte[] Pack(ReadOnlySpan<byte> source, int width, int height, int stride, int channels)
    {
        int row = width * channels;
        var packed = new byte[checked(row * height)];
        for (int y = 0; y < height; y++)
            source.Slice(y * stride, row).CopyTo(packed.AsSpan(y * row, row));
        return packed;
    }
}
