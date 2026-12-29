using System.Globalization;
using System.Numerics;

namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 分割標注筆刷的四檔預設大小與手動輸入解析。圓形筆、方形筆、線形筆、方形線筆與橡皮擦共用同一個 BrushSize，
/// 因此選擇預設大小或手動輸入都會同時套用到這些工具。
/// </summary>
public static class BrushSizePresets
{
    /// <summary>尚未選過筆刷大小時的預設值：中 25 px。</summary>
    public const int DefaultSize = 25;

    /// <summary>四檔預設：小 5 px、中 25 px、大 50 px、特大 100 px。</summary>
    public static IReadOnlyList<BrushSizePreset> All { get; } =
    [
        new("小", 5),
        new("中", 25),
        new("大", 50),
        new("特大", 100)
    ];

    /// <summary>是否為四檔預設之一。</summary>
    public static bool IsPreset(int size) => All.Any(p => p.Size == size);

    /// <summary>偏好設定中的值轉成實際使用的大小。0（舊檔未設定）改用預設值，其餘夾在 1～512。</summary>
    public static int ResolveRemembered(int saved) => saved == 0 ? DefaultSize : MaskLimits.ClampBrush(saved);

    /// <summary>下拉選單示意圓點直徑（3～14 px），讓四檔大小看得出差別。</summary>
    public static double DotDiameter(int size) => Math.Clamp(3 + size * 0.11, 3, 14);

    /// <summary>下拉選單顯示文字。不在四檔時顯示「自訂 N px」。</summary>
    public static string DisplayText(int size)
    {
        var preset = All.FirstOrDefault(p => p.Size == size);
        return preset is null ? $"自訂 {size} px" : $"{preset.Name} {preset.Size} px";
    }

    /// <summary>下拉選單項目的繁中提示。</summary>
    public static string ToolTip(BrushSizePreset preset) =>
        $"{preset.Name}筆刷 — 將筆刷、線形筆與橡皮擦大小設為 {preset.Size} px";

    /// <summary>
    /// 解析在可編輯下拉選單中輸入的大小。只接受整數（可附「px」，或沿用原本的「中」「自訂」前綴）。
    /// 超出 1～512 時夾到邊界並附提示；不是整數時保留 <paramref name="current"/>。
    /// </summary>
    public static BrushSizeInputResult ParseInput(string? text, int current)
    {
        string raw = (text ?? "").Trim();
        // 全形數字轉半形，避免在中文輸入法下打的數字被當成無效。
        var chars = raw.Select(c => c is >= '０' and <= '９' ? (char)('0' + (c - '０')) : c).ToArray();
        string body = new string(chars).Trim();
        if (body.EndsWith("px", StringComparison.OrdinalIgnoreCase))
            body = body[..^2].TrimEnd();
        foreach (var prefix in All.Select(p => p.Name).Append("自訂").OrderByDescending(n => n.Length))
        {
            if (body.StartsWith(prefix, StringComparison.Ordinal))
            {
                body = body[prefix.Length..].TrimStart();
                break;
            }
        }

        string digits = body.StartsWith('-') || body.StartsWith('+') ? body[1..] : body;
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit))
            return new BrushSizeInputResult(current, false, false, $"「{raw}」不是整數，筆刷大小已還原為 {current} px。");

        var value = BigInteger.Parse(body, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        if (value < MaskLimits.MinBrushSize || value > MaskLimits.MaxBrushSize)
        {
            int clamped = value < MaskLimits.MinBrushSize ? MaskLimits.MinBrushSize : MaskLimits.MaxBrushSize;
            return new BrushSizeInputResult(clamped, true, true,
                $"筆刷大小只能是 {MaskLimits.MinBrushSize}～{MaskLimits.MaxBrushSize} px，已調整為 {clamped} px。");
        }
        return new BrushSizeInputResult((int)value, true, false, "");
    }
}

/// <summary>手動輸入筆刷大小的解析結果。</summary>
public sealed record BrushSizeInputResult(int Size, bool Accepted, bool Clamped, string Hint);

/// <summary>單一筆刷預設大小。</summary>
public sealed record BrushSizePreset(string Name, int Size)
{
    public string DisplayText => $"{Name} {Size} px";
}
