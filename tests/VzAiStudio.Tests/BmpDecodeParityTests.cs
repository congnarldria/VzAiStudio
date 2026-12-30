using VzAiStudio.App.Services;
using VzAiStudio.Core.Imaging;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>BMP 讀圖：各種寬度的列尾補位，以及 8 位元調色盤，都要與工作站畫面（WPF）解出相同像素。</summary>
public sealed class BmpDecodeParityTests
{
    private static byte[] Bmp8(int w, int h, byte[] pixels, Func<int, (byte R, byte G, byte B)>? palette)
    {
        int stride = (w + 3) & ~3, offset = 54 + 1024;
        var d = new byte[offset + stride * h];
        d[0] = (byte)'B'; d[1] = (byte)'M';
        BitConverter.GetBytes(d.Length).CopyTo(d, 2);
        BitConverter.GetBytes(offset).CopyTo(d, 10);
        BitConverter.GetBytes(40).CopyTo(d, 14);
        BitConverter.GetBytes(w).CopyTo(d, 18);
        BitConverter.GetBytes(h).CopyTo(d, 22);
        d[26] = 1; d[28] = 8;
        for (int i = 0; palette is not null && i < 256; i++)
            (d[54 + i * 4 + 2], d[54 + i * 4 + 1], d[54 + i * 4]) = palette(i);
        for (int y = 0; y < h; y++)
        {
            int row = offset + (h - 1 - y) * stride;
            Buffer.BlockCopy(pixels, y * w, d, row, w);
            // 補位塞入明顯的值，被當成像素讀進來時測試會失敗。
            for (int x = w; x < stride; x++) d[row + x] = 0xEE;
        }
        return d;
    }

    private static byte[] Pattern(int w, int h) => Enumerable.Range(0, w * h).Select(i => (byte)(i % w * 7 + i / w * 13)).ToArray();

    private static byte[] ViaWpf(byte[] bmp)
    {
        using var ms = new MemoryStream(bmp);
        var frame = System.Windows.Media.Imaging.BitmapDecoder.Create(ms, System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames[0];
        return RgbImageBufferConverter.FromBitmap(frame).Rgb;
    }

    [Theory]
    [InlineData(780)]
    [InlineData(781)]
    [InlineData(782)]
    [InlineData(783)]
    public void Gray8_AnyWidth_IsPixelExact(int w)
    {
        var px = Pattern(w, 9);
        var bmp = Bmp8(w, 9, px, i => ((byte)i, (byte)i, (byte)i));
        var got = StudioImageCodec.DecodeBytes(bmp, "g.bmp");
        Assert.True(got.IsGrayscale);
        Assert.Equal(px, got.Buffer.ToGrayscaleBytes());
        Assert.Equal(ViaWpf(bmp), got.Rgb);
    }

    [Fact]
    public void Gray8_InvertedPalette_MatchesWpf()
    {
        var px = Pattern(13, 9);
        var bmp = Bmp8(13, 9, px, i => ((byte)(255 - i), (byte)(255 - i), (byte)(255 - i)));
        var got = StudioImageCodec.DecodeBytes(bmp, "inv.bmp");
        Assert.True(got.IsGrayscale);
        Assert.Equal(px.Select(p => (byte)(255 - p)), got.Buffer.ToGrayscaleBytes());
        Assert.Equal(ViaWpf(bmp), got.Rgb);
    }

    [Fact]
    public void Color8_Palette_IsDecodedAsColor()
    {
        var bmp = Bmp8(13, 9, Pattern(13, 9), i => ((byte)i, (byte)(255 - i), (byte)(i / 2)));
        var got = StudioImageCodec.DecodeBytes(bmp, "idx.bmp");
        Assert.False(got.IsGrayscale);
        Assert.Equal(3, got.Channels);
        Assert.Equal(ViaWpf(bmp), got.Rgb);
    }

    [Fact]
    public void Gray8_EmptyPalette_UsesPixelValues()
    {
        var px = Pattern(13, 9);
        Assert.Equal(px, StudioImageCodec.DecodeBytes(Bmp8(13, 9, px, null), "raw.bmp").Buffer.ToGrayscaleBytes());
    }
}