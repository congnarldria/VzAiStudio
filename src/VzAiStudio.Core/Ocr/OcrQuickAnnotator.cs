namespace VzAiStudio.Core.Ocr;

/// <summary>快速標注：先連續框字元，再一次輸入整串，依閱讀順序指派。</summary>
public static class OcrQuickAnnotator
{
    public static List<OcrCharBox> Assign(IReadOnlyList<OcrCharBox> boxes, string text, OcrPalette palette)
    {
        var ordered = boxes
            .OrderBy(b => Math.Round(b.CenterY / Math.Max(8.0, boxes.Average(x => Math.Max(1, x.Height)))))
            .ThenBy(b => b.CenterX)
            .Select(b => b.Clone())
            .ToList();
        var chars = (text ?? "").Where(c => !char.IsWhiteSpace(c)).Select(c => c.ToString()).ToList();
        int n = Math.Min(ordered.Count, chars.Count);
        for (int i = 0; i < n; i++)
        {
            ordered[i].Text = chars[i];
            var cls = OcrPaletteService.FindByChar(palette, chars[i]);
            if (cls is not null)
                ordered[i].ClassId = cls.Id;
        }

        return ordered;
    }

    public static List<OcrCharBox> ReadingOrder(IEnumerable<OcrCharBox> boxes)
    {
        var list = boxes.ToList();
        if (list.Count == 0)
            return [];
        double line = Math.Max(8.0, list.Average(x => Math.Max(1, x.Height)));
        return list
            .OrderBy(b => Math.Round(b.CenterY / line))
            .ThenBy(b => b.CenterX)
            .ToList();
    }
}
