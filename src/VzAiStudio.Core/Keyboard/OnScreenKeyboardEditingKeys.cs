namespace VzAiStudio.Core.Keyboard;

/// <summary>微軟注音候選字操作，皆以 Windows 虛擬鍵碼傳入。</summary>
public readonly record struct ZhuyinCandidateKey(string Label, ushort VirtualKey, string ToolTip);

/// <summary>螢幕鍵盤的退格與注音選字按鍵定義。</summary>
public static class OnScreenKeyboardEditingKeys
{
    public const ushort Backspace = 0x08;
    public const ushort Down = 0x28;
    public const ushort PreviousPage = 0x21;
    public const ushort NextPage = 0x22;

    public static ZhuyinCandidateKey OpenCandidates { get; } =
        new("選字", Down, "開啟或移動微軟注音候選字窗（↓）");

    public static ZhuyinCandidateKey CandidatesPreviousPage { get; } =
        new("上一頁", PreviousPage, "候選字上一頁");

    public static ZhuyinCandidateKey CandidatesNextPage { get; } =
        new("下一頁", NextPage, "候選字下一頁");

    public static IReadOnlyList<ZhuyinCandidateKey> CandidateNumbers { get; } =
        Enumerable.Range(1, 9)
            .Select(n => new ZhuyinCandidateKey(
                n.ToString(System.Globalization.CultureInfo.InvariantCulture),
                (ushort)(0x31 + n - 1),
                $"選擇候選字 {n}（請先按「選字」開啟候選窗）"))
            .ToArray();

    public const string ZhuyinHint =
        "組字後按「選字 ↓」開候選窗，再點 1–9 選字（◀／▶ 翻頁），完成按「完成」。";

    /// <summary>方向鍵與翻頁鍵屬於延伸按鍵，需與數字鍵盤的同碼按鍵區分。</summary>
    public static bool IsExtendedKey(ushort virtualKey) =>
        virtualKey is Down or PreviousPage or NextPage;
}
