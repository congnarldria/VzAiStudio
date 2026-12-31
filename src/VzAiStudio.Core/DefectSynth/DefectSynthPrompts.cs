namespace VzAiStudio.Core.DefectSynth;

/// <summary>牙傷子類型。真實樣本沒有標註時，由使用者用 CSV 指定。</summary>
public enum DefectSynthThreadSubtype
{
    Generic = 0,
    Dent = 1,
    Break = 2
}

/// <summary>訓練與生成共用的提示詞。觸發詞讓 LoRA 把子類型和工業特寫分開學。</summary>
public static class DefectSynthPrompts
{
    public const string ThreadDentTrigger = "vzthreaddent";
    public const string ThreadBreakTrigger = "vzthreadbreak";
    public const string ThreadGenericTrigger = "vzthreaddamage";
    public const string RustTrigger = "vzrustrain";

    public const string ThreadDent =
        "vzthreaddent, grayscale industrial camera close-up of a metal screw thread, crushed and flattened thread crest, deformed metal and changed highlight, black and white inspection photo";

    public const string ThreadBreak =
        "vzthreadbreak, grayscale industrial camera close-up of a metal screw thread, broken thread with a missing segment, interrupted crest, black and white inspection photo";

    public const string ThreadGeneric =
        "vzthreaddamage, grayscale industrial camera close-up of a metal screw thread, local thread damage, black and white inspection photo";

    public const string Rust =
        "vzrustrain, color industrial camera close-up of a metal part, dark brown rust stain on the middle layer, inspection photo";

    public static DefectSynthThreadSubtype ParseSubtype(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return DefectSynthThreadSubtype.Generic;
        var value = text.Trim();
        if (value.Equals("dent", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("壓傷", StringComparison.OrdinalIgnoreCase) ||
            value.Equals(ThreadDentTrigger, StringComparison.OrdinalIgnoreCase))
            return DefectSynthThreadSubtype.Dent;
        if (value.Equals("break", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("斷牙", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("斷裂", StringComparison.OrdinalIgnoreCase) ||
            value.Equals(ThreadBreakTrigger, StringComparison.OrdinalIgnoreCase))
            return DefectSynthThreadSubtype.Break;
        return DefectSynthThreadSubtype.Generic;
    }

    public static string Trigger(DefectSynthKind kind, DefectSynthThreadSubtype subtype)
    {
        if (kind == DefectSynthKind.Rust)
            return RustTrigger;
        return subtype switch
        {
            DefectSynthThreadSubtype.Dent => ThreadDentTrigger,
            DefectSynthThreadSubtype.Break => ThreadBreakTrigger,
            _ => ThreadGenericTrigger
        };
    }

    /// <summary>使用者不用手打觸發詞。若提示詞裡還沒有，就自動補在最前面。</summary>
    public static string EnsureTrigger(string? prompt, DefectSynthKind kind, DefectSynthThreadSubtype subtype)
    {
        var text = (prompt ?? "").Trim();
        if (text.Length == 0)
            text = For(kind, subtype);
        var trigger = Trigger(kind, subtype);
        if (text.Contains(trigger, StringComparison.OrdinalIgnoreCase))
            return text;
        return trigger + ", " + text;
    }

    public static string For(DefectSynthKind kind, DefectSynthThreadSubtype subtype)
    {
        if (kind == DefectSynthKind.Rust)
            return Rust;
        return subtype switch
        {
            DefectSynthThreadSubtype.Dent => ThreadDent,
            DefectSynthThreadSubtype.Break => ThreadBreak,
            _ => ThreadGeneric
        };
    }

    /// <summary>讀取「檔名,子類型」CSV。沒有檔案或沒寫到的樣本維持通用牙傷。</summary>
    public static Dictionary<string, DefectSynthThreadSubtype> LoadSubtypeCsv(string? path)
    {
        var map = new Dictionary<string, DefectSynthThreadSubtype>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return map;

        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("檔名", StringComparison.Ordinal) ||
                line.StartsWith("filename", StringComparison.OrdinalIgnoreCase))
                continue;
            var parts = line.Split(',');
            if (parts.Length < 2)
                continue;
            var name = Path.GetFileName(parts[0].Trim());
            if (name.Length == 0)
                continue;
            map[name] = ParseSubtype(parts[1]);
            map[Path.GetFileNameWithoutExtension(name)] = ParseSubtype(parts[1]);
        }

        return map;
    }

    public static DefectSynthThreadSubtype Lookup(Dictionary<string, DefectSynthThreadSubtype> map, string fileName)
    {
        if (map.TryGetValue(Path.GetFileName(fileName), out var subtype))
            return subtype;
        if (map.TryGetValue(Path.GetFileNameWithoutExtension(fileName), out subtype))
            return subtype;
        return DefectSynthThreadSubtype.Generic;
    }
}
