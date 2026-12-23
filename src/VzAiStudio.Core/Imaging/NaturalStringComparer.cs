using System.Globalization;

namespace VzAiStudio.Core.Imaging;

/// <summary>
/// 檔名自然排序：把連續數字當成數值比較，因此 img2 會排在 img10 前面。
/// 非數字片段以不區分大小寫的序數比較，結果穩定可重現。
/// </summary>
public sealed class NaturalStringComparer : IComparer<string>
{
    public static NaturalStringComparer OrdinalIgnoreCase { get; } = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
            return 0;
        if (x is null)
            return -1;
        if (y is null)
            return 1;

        int ix = 0;
        int iy = 0;
        while (ix < x.Length && iy < y.Length)
        {
            bool dx = char.IsDigit(x[ix]);
            bool dy = char.IsDigit(y[iy]);
            if (dx && dy)
            {
                int cmp = CompareNumber(x, ref ix, y, ref iy);
                if (cmp != 0)
                    return cmp;
                continue;
            }

            int cx = char.ToUpper(x[ix], CultureInfo.InvariantCulture);
            int cy = char.ToUpper(y[iy], CultureInfo.InvariantCulture);
            if (cx != cy)
                return cx.CompareTo(cy);
            ix++;
            iy++;
        }

        return (x.Length - ix).CompareTo(y.Length - iy);
    }

    private static int CompareNumber(string x, ref int ix, string y, ref int iy)
    {
        int startX = ix;
        int startY = iy;
        while (ix < x.Length && char.IsDigit(x[ix])) ix++;
        while (iy < y.Length && char.IsDigit(y[iy])) iy++;

        ReadOnlySpan<char> nx = TrimLeadingZeros(x.AsSpan(startX, ix - startX));
        ReadOnlySpan<char> ny = TrimLeadingZeros(y.AsSpan(startY, iy - startY));
        if (nx.Length != ny.Length)
            return nx.Length.CompareTo(ny.Length);

        int digitCmp = nx.SequenceCompareTo(ny);
        if (digitCmp != 0)
            return digitCmp;

        // 數值相同時，較短的前導零寫法排前面，避免 01 與 1 無法區分。
        return (ix - startX).CompareTo(iy - startY);
    }

    private static ReadOnlySpan<char> TrimLeadingZeros(ReadOnlySpan<char> value)
    {
        int i = 0;
        while (i < value.Length - 1 && value[i] == '0')
            i++;
        return value[i..];
    }
}
