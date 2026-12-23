using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 單張影像／視圖的三層遮罩。缺陷用 ushort（實際類別 ID 落在 0～254），重點學習與不學習用獨立二值遮罩。
/// </summary>
public sealed class MaskCanvas
{
    public MaskCanvas(int width, int height)
    {
        MaskLimits.EnsureSize(width, height);
        Width = width;
        Height = height;
        Defect = new ushort[width * height];
        Focus = new byte[width * height];
        Ignore = new byte[width * height];
    }

    public int Width { get; }
    public int Height { get; }
    public ushort[] Defect { get; }
    public byte[] Focus { get; }
    public byte[] Ignore { get; }

    public int PixelCount => Width * Height;

    public int Index(int x, int y) => y * Width + x;

    public bool InBounds(int x, int y) => (uint)x < (uint)Width && (uint)y < (uint)Height;

    public bool HasAnyDefect()
    {
        for (int i = 0; i < Defect.Length; i++)
        {
            if (Defect[i] != 0)
                return true;
        }

        return false;
    }

    public bool HasAny(byte[] mask)
    {
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] != 0)
                return true;
        }

        return false;
    }

    public MaskCanvas Clone()
    {
        var copy = new MaskCanvas(Width, Height);
        Array.Copy(Defect, copy.Defect, Defect.Length);
        Array.Copy(Focus, copy.Focus, Focus.Length);
        Array.Copy(Ignore, copy.Ignore, Ignore.Length);
        return copy;
    }

    public void CopyFrom(MaskCanvas other)
    {
        if (other.Width != Width || other.Height != Height)
            throw new StudioException("遮罩尺寸不一致，無法複製。");
        Array.Copy(other.Defect, Defect, Defect.Length);
        Array.Copy(other.Focus, Focus, Focus.Length);
        Array.Copy(other.Ignore, Ignore, Ignore.Length);
    }

    public void RemapClass(byte fromId, byte toId)
    {
        for (int i = 0; i < Defect.Length; i++)
        {
            if (Defect[i] == fromId)
                Defect[i] = toId;
        }
    }

    public void ClearClass(byte classId) => RemapClass(classId, 0);

    public MaskRect ComputeDirtyBounds(MaskCanvas before)
    {
        int minX = Width, minY = Height, maxX = -1, maxY = -1;
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int i = Index(x, y);
                if (Defect[i] != before.Defect[i] || Focus[i] != before.Focus[i] || Ignore[i] != before.Ignore[i])
                {
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX < 0)
            return new MaskRect(0, 0, 0, 0);
        return new MaskRect(minX, minY, maxX - minX + 1, maxY - minY + 1);
    }
}

/// <summary>視圖有效範圍裁切。Allowed 為 null 表示整張圖都可標注。</summary>
public sealed class MaskClip
{
    public MaskClip(int width, int height, bool[]? allowed = null)
    {
        Width = width;
        Height = height;
        Allowed = allowed;
    }

    public int Width { get; }
    public int Height { get; }
    public bool[]? Allowed { get; }

    public bool Allows(int x, int y)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
            return false;
        return Allowed is null || Allowed[y * Width + x];
    }

    public static MaskClip Full(int width, int height) => new(width, height);
}
