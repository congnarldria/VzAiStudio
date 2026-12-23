using System.IO.Compression;
using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Training;

/// <summary>
/// 推理機率圖的緊湊快取。變更閾值時讀此檔重算，不必重跑 GPU。
/// </summary>
public static class PredictionCacheCodec
{
    private static readonly byte[] Magic = "VZPRD1"u8.ToArray();

    public static byte[] Encode(ProbabilityMap map)
    {
        ArgumentNullException.ThrowIfNull(map);
        using var raw = new MemoryStream();
        using (var writer = new BinaryWriter(raw, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(map.Width);
            writer.Write(map.Height);
            writer.Write(map.NumClasses);
            writer.Write(map.ElapsedMs);
            int count = checked(map.Width * map.Height * map.NumClasses);
            if (map.Scores.Length < count)
                throw new StudioException("機率圖長度不足，無法寫入快取。");
            for (int i = 0; i < count; i++)
                writer.Write(map.Scores[i]);
        }

        using var output = new MemoryStream();
        raw.Position = 0;
        using (var deflate = new DeflateStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            raw.CopyTo(deflate);
        return output.ToArray();
    }

    public static ProbabilityMap Decode(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        using var input = new MemoryStream(data);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        deflate.CopyTo(raw);
        raw.Position = 0;
        using var reader = new BinaryReader(raw);
        var magic = reader.ReadBytes(6);
        if (magic.Length != 6 || !magic.AsSpan().SequenceEqual(Magic))
            throw new StudioException("推理快取格式不符。");
        var map = new ProbabilityMap
        {
            Width = reader.ReadInt32(),
            Height = reader.ReadInt32(),
            NumClasses = reader.ReadInt32(),
            ElapsedMs = reader.ReadDouble()
        };
        if (map.Width <= 0 || map.Height <= 0 || map.NumClasses <= 0)
            throw new StudioException("推理快取尺寸無效。");
        int count = checked(map.Width * map.Height * map.NumClasses);
        map.Scores = new float[count];
        for (int i = 0; i < count; i++)
            map.Scores[i] = reader.ReadSingle();
        return map;
    }
}
