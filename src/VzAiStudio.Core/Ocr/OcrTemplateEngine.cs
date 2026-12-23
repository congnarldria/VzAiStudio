using System.Text.RegularExpressions;

namespace VzAiStudio.Core.Ocr;

public sealed class OcrStringResult
{
    public string Raw { get; set; } = "";
    public string Corrected { get; set; } = "";
    public bool PassedFilter { get; set; } = true;
    public string FilterMessage { get; set; } = "";
}

/// <summary>字串模板、字元校正、正則篩選與字元節點模板。</summary>
public static class OcrTemplateEngine
{
    public static string BuildString(IEnumerable<OcrCharBox> boxes) =>
        string.Concat(OcrQuickAnnotator.ReadingOrder(boxes).Select(b => string.IsNullOrEmpty(b.Text) ? "?" : b.Text));

    public static string Correct(string text, IReadOnlyList<CharCorrectionRule> rules)
    {
        if (string.IsNullOrEmpty(text) || rules.Count == 0)
            return text;
        var chars = text.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            var rule = i < rules.Count ? rules[i] : rules[^1];
            chars[i] = ApplyRule(chars[i], rule);
        }

        return new string(chars);
    }

    public static bool Filter(string text, string pattern, out string message)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            message = "未設定字串篩選。";
            return true;
        }

        try
        {
            bool ok = Regex.IsMatch(text ?? "", pattern);
            message = ok ? "字串符合篩選模板。" : "字串不符合篩選模板。";
            return ok;
        }
        catch (Exception ex)
        {
            message = "正則表達式無效：" + ex.Message;
            return false;
        }
    }

    public static OcrStringResult ApplyStringTemplate(IEnumerable<OcrCharBox> boxes, StringTemplate template)
    {
        var raw = BuildString(boxes);
        var corrected = Correct(raw, template.Corrections);
        bool pass = Filter(corrected, template.FilterRegex, out var msg);
        return new OcrStringResult { Raw = raw, Corrected = corrected, PassedFilter = pass, FilterMessage = msg };
    }

    public static bool MatchNodeTemplate(CharNodeTemplate template, IReadOnlyList<OcrCharBox> boxes, out string assembled)
    {
        assembled = "";
        if (template.Nodes.Count == 0 || boxes.Count == 0)
            return false;
        var ordered = OcrQuickAnnotator.ReadingOrder(boxes);
        var origin = ordered[0];
        var used = new bool[ordered.Count];
        var chars = new List<string>();
        foreach (var node in template.Nodes.OrderBy(n => n.Index))
        {
            int best = -1;
            double bestD = template.MaxDeviation;
            for (int i = 0; i < ordered.Count; i++)
            {
                if (used[i])
                    continue;
                double dx = (ordered[i].CenterX - origin.CenterX) - node.Dx;
                double dy = (ordered[i].CenterY - origin.CenterY) - node.Dy;
                double d = Math.Sqrt(dx * dx + dy * dy);
                if (d <= bestD)
                {
                    bestD = d;
                    best = i;
                }
            }

            if (best < 0)
                return false;
            used[best] = true;
            chars.Add(ordered[best].Text);
        }

        assembled = Correct(string.Concat(chars), template.Corrections);
        return true;
    }

    private static char ApplyRule(char c, CharCorrectionRule rule)
    {
        var kind = rule.Kind ?? "";
        if (kind is "Fixed" or "固定字元")
            return string.IsNullOrEmpty(rule.FixedChar) ? c : rule.FixedChar[0];
        if (kind is "Digit" or "數字位")
        {
            return c switch
            {
                'O' or 'o' or 'D' => '0',
                'I' or 'l' or '|' => '1',
                'Z' or 'z' => '2',
                'S' or 's' => '5',
                'B' => '8',
                'g' or 'q' => '9',
                _ => c
            };
        }

        if (kind is "Upper" or "大寫位")
        {
            return c switch
            {
                '0' => 'O',
                '1' => 'I',
                '2' => 'Z',
                '5' => 'S',
                '8' => 'B',
                _ => char.ToUpperInvariant(c)
            };
        }

        if (kind is "Lower" or "小寫位")
        {
            return c switch
            {
                '0' => 'o',
                '1' => 'l',
                _ => char.ToLowerInvariant(c)
            };
        }

        return c;
    }
}
