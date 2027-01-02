using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using VzAiStudio.Core.Keyboard;

namespace VzAiStudio.App.ScreenKeyboard;

/// <summary>
/// 偵測並切換 Windows 內建「微軟注音」，再把大千按鍵送給目前焦點欄位。
/// 候選字由系統輸入法顯示，程式不自帶字典。
/// </summary>
internal static class WindowsBopomofoIme
{
    public const string MissingImeMessage =
        "⚠ 這台電腦尚未啟用 Windows 內建的微軟注音輸入法，中文模式無法使用。請到「設定 → 時間與語言 → 語言與地區」新增「中文（台灣）」，並確認輸入法為微軟注音後再試。英文與數字鍵盤仍可使用。";

    private const string BopomofoTipClsid = "{B115690A-EA02-48D5-A231-E3578D2FDF80}";
    private const string BopomofoProfileGuid = "{B2F9C502-1742-11D4-9790-0080C882687E}";
    private const uint KlfActivate = 0x00000001;
    private const int WmInputLangChangeRequest = 0x0050;
    private const uint InputKeyboard = 1;
    private const uint KeyeventfExtendedKey = 0x0001;
    private const uint KeyeventfKeyup = 0x0002;
    private const uint KeyeventfScancode = 0x0008;
    private const int ImeCmodeNative = 0x0001;
    private const int ImeCmodeLanguage = 0x0003;

    public static bool IsAvailable()
    {
        if (!TipRegistered())
            return false;
        if (!ChtImePresent())
            return false;
        return UserHasTraditionalChinese() || LayoutListHasTraditionalChinese();
    }

    public static bool TryActivate(IntPtr hwnd, out string error)
    {
        error = "";
        if (!IsAvailable())
        {
            error = MissingImeMessage;
            return false;
        }

        var hkl = FindTraditionalChineseLayout();
        if (hkl == IntPtr.Zero)
            hkl = LoadKeyboardLayout("00000404", KlfActivate);
        if (hkl == IntPtr.Zero)
        {
            error = MissingImeMessage;
            return false;
        }

        var currentLang = (ushort)((ulong)GetKeyboardLayout(0).ToInt64() & 0xFFFF);
        if (currentLang != 0x0404)
        {
            ActivateKeyboardLayout(hkl, 0);
            if (hwnd != IntPtr.Zero)
                PostMessage(hwnd, WmInputLangChangeRequest, IntPtr.Zero, hkl);
        }

        TrySetNativeConversion(hwnd);
        return true;
    }

    public static void ActivateEnglish(IntPtr hwnd = default)
    {
        var hkl = LoadKeyboardLayout("00000409", KlfActivate);
        if (hkl != IntPtr.Zero)
            ActivateKeyboardLayout(hkl, 0);
        if (hwnd == IntPtr.Zero)
            hwnd = GetForegroundWindow();
        if (hwnd != IntPtr.Zero && hkl != IntPtr.Zero)
            PostMessage(hwnd, WmInputLangChangeRequest, IntPtr.Zero, hkl);
    }

    public static void SendVirtualKey(ushort virtualKey)
    {
        var scan = (ushort)MapVirtualKey(virtualKey, 0);
        var down = new INPUT
        {
            type = InputKeyboard,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = virtualKey,
                    wScan = scan,
                    dwFlags = FlagsFor(virtualKey)
                }
            }
        };
        var up = down;
        up.U.ki.dwFlags = FlagsFor(virtualKey) | KeyeventfKeyup;
        var inputs = new[] { down, up };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        _ = KeyeventfScancode;
    }

    private static uint FlagsFor(ushort virtualKey) =>
        OnScreenKeyboardEditingKeys.IsExtendedKey(virtualKey) ? KeyeventfExtendedKey : 0;

    private static bool TipRegistered()
    {
        using var key = Registry.LocalMachine.OpenSubKey(
            $@"SOFTWARE\Microsoft\CTF\TIP\{BopomofoTipClsid}\LanguageProfile\0x00000404\{BopomofoProfileGuid}");
        if (key is null)
            return false;
        var desc = key.GetValue("Description") as string;
        return desc is null ||
               desc.Contains("Bopomofo", StringComparison.OrdinalIgnoreCase) ||
               desc.Contains("注音", StringComparison.Ordinal);
    }

    private static bool ChtImePresent()
    {
        var path = Path.Combine(Environment.SystemDirectory, "InputMethod", "CHT", "ChtIME.exe");
        return File.Exists(path);
    }

    private static bool UserHasTraditionalChinese()
    {
        try
        {
            using var preload = Registry.CurrentUser.OpenSubKey(@"Keyboard Layout\Preload");
            if (preload is not null)
            {
                foreach (var name in preload.GetValueNames())
                {
                    var value = preload.GetValue(name) as string;
                    if (!string.IsNullOrEmpty(value) &&
                        value.Contains("0404", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            using var assemblies = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\CTF\SortOrder\AssemblyItem\0x00000404");
            if (assemblies is not null)
                return true;
        }
        catch
        {
            // 讀不到使用者輸入法清單時，改看系統鍵盤配置。
        }

        return CultureInfo.CurrentCulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase) &&
               LayoutListHasTraditionalChinese();
    }

    private static bool LayoutListHasTraditionalChinese()
    {
        return FindTraditionalChineseLayout() != IntPtr.Zero;
    }

    private static IntPtr FindTraditionalChineseLayout()
    {
        var count = GetKeyboardLayoutList(0, null);
        if (count <= 0)
            return IntPtr.Zero;
        var list = new IntPtr[count];
        GetKeyboardLayoutList(count, list);
        foreach (var hkl in list)
        {
            var lang = (ushort)((ulong)hkl.ToInt64() & 0xFFFF);
            if (lang == 0x0404)
                return hkl;
        }

        return IntPtr.Zero;
    }

    private static void TrySetNativeConversion(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return;

        var himc = ImmGetContext(hwnd);
        if (himc == IntPtr.Zero)
            return;
        try
        {
            ImmSetOpenStatus(himc, true);
            if (ImmGetConversionStatus(himc, out var conversion, out var sentence))
            {
                conversion |= ImeCmodeNative | ImeCmodeLanguage;
                ImmSetConversionStatus(himc, conversion, sentence);
            }
        }
        finally
        {
            ImmReleaseContext(hwnd, himc);
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

    [DllImport("user32.dll")]
    private static extern int GetKeyboardLayoutList(int nBuff, [Out] IntPtr[]? lpList);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadKeyboardLayout(string pwszKLID, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr ActivateKeyboardLayout(IntPtr hkl, uint flags);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hWnd);

    [DllImport("imm32.dll")]
    private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);

    [DllImport("imm32.dll")]
    private static extern bool ImmSetOpenStatus(IntPtr hIMC, bool open);

    [DllImport("imm32.dll")]
    private static extern bool ImmGetConversionStatus(IntPtr hIMC, out int conversion, out int sentence);

    [DllImport("imm32.dll")]
    private static extern bool ImmSetConversionStatus(IntPtr hIMC, int conversion, int sentence);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }
}
