namespace VzAiStudio.Core.Keyboard;

/// <summary>
/// 標準大千式注音鍵盤對照。螢幕鍵盤顯示注音符號，實際送給系統輸入法的是對應實體鍵。
/// </summary>
public static class ZhuyinDaqianLayout
{
    /// <summary>注音鍵：畫面上的符號、要送給輸入法的虛擬鍵碼、以及對應的美式鍵名。</summary>
    public readonly record struct KeyCap(string Zhuyin, ushort VirtualKey, string UsKey);

    /// <summary>大千排列四列（不含空白、退格、完成）。</summary>
    public static IReadOnlyList<IReadOnlyList<KeyCap>> Rows { get; } =
    [
        [
            new("ㄅ", 0x31, "1"), new("ㄉ", 0x32, "2"), new("ˇ", 0x33, "3"), new("ˋ", 0x34, "4"),
            new("ㄓ", 0x35, "5"), new("ˊ", 0x36, "6"), new("˙", 0x37, "7"), new("ㄚ", 0x38, "8"),
            new("ㄞ", 0x39, "9"), new("ㄢ", 0x30, "0"), new("ㄦ", 0xBD, "-")
        ],
        [
            new("ㄆ", 0x51, "Q"), new("ㄊ", 0x57, "W"), new("ㄍ", 0x45, "E"), new("ㄐ", 0x52, "R"),
            new("ㄔ", 0x54, "T"), new("ㄗ", 0x59, "Y"), new("ㄧ", 0x55, "U"), new("ㄛ", 0x49, "I"),
            new("ㄟ", 0x4F, "O"), new("ㄣ", 0x50, "P")
        ],
        [
            new("ㄇ", 0x41, "A"), new("ㄋ", 0x53, "S"), new("ㄎ", 0x44, "D"), new("ㄑ", 0x46, "F"),
            new("ㄕ", 0x47, "G"), new("ㄘ", 0x48, "H"), new("ㄨ", 0x4A, "J"), new("ㄜ", 0x4B, "K"),
            new("ㄠ", 0x4C, "L"), new("ㄤ", 0xBA, ";")
        ],
        [
            new("ㄈ", 0x5A, "Z"), new("ㄌ", 0x58, "X"), new("ㄏ", 0x43, "C"), new("ㄒ", 0x56, "V"),
            new("ㄖ", 0x42, "B"), new("ㄙ", 0x4E, "N"), new("ㄩ", 0x4D, "M"), new("ㄝ", 0xBC, ","),
            new("ㄡ", 0xBE, "."), new("ㄥ", 0xBF, "/")
        ]
    ];

    public static bool TryGetVirtualKey(string zhuyin, out ushort virtualKey)
    {
        foreach (var row in Rows)
        {
            foreach (var cap in row)
            {
                if (cap.Zhuyin == zhuyin)
                {
                    virtualKey = cap.VirtualKey;
                    return true;
                }
            }
        }

        virtualKey = 0;
        return false;
    }

    /// <summary>「螺絲」的大千注音：ㄌㄨㄛˊ ㄙ。</summary>
    public static IReadOnlyList<string> LuoSiSequence { get; } = ["ㄌ", "ㄨ", "ㄛ", "ˊ", " ", "ㄙ", " "];

    /// <summary>「牙傷」的大千注音：ㄧㄚˊ ㄕㄤ。</summary>
    public static IReadOnlyList<string> YaShangSequence { get; } = ["ㄧ", "ㄚ", "ˊ", " ", "ㄕ", "ㄤ", " "];
}
