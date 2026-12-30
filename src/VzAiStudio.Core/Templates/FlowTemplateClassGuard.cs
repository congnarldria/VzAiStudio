using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Templates;

/// <summary>比對既有類別與模板類別，避免遮罩索引被悄悄對到錯的類別。</summary>
public static class FlowTemplateClassGuard
{
    public static bool SegmentPaletteDiffers(IReadOnlyList<LabelClass> existing, IReadOnlyList<LabelClass>? template)
    {
        if (template is null || template.Count == 0)
            return false;
        if (existing.Count != template.Count)
            return true;
        for (int i = 0; i < existing.Count; i++)
        {
            if (existing[i].Id != template[i].Id ||
                !string.Equals(existing[i].Name, template[i].Name, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    public static bool ClassifyPaletteDiffers(IReadOnlyList<ClassificationLabelClass> existing, IReadOnlyList<ClassificationLabelClass>? template)
    {
        if (template is null || template.Count == 0)
            return false;
        if (existing.Count != template.Count)
            return true;
        for (int i = 0; i < existing.Count; i++)
        {
            if (existing[i].Id != template[i].Id ||
                !string.Equals(existing[i].Name, template[i].Name, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    public static bool DetectPaletteDiffers(IReadOnlyList<DetectionLabelClass> existing, IReadOnlyList<DetectionLabelClass>? template)
    {
        if (template is null || template.Count == 0)
            return false;
        if (existing.Count != template.Count)
            return true;
        for (int i = 0; i < existing.Count; i++)
        {
            if (existing[i].Id != template[i].Id ||
                !string.Equals(existing[i].Name, template[i].Name, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    public static List<LabelClass> MergeSegmentKeepExisting(IReadOnlyList<LabelClass> existing, IReadOnlyList<LabelClass>? template)
    {
        var merged = existing.Select(c => c.Clone()).ToList();
        if (template is null)
            return merged;

        var usedIds = merged.Select(c => c.Id).ToHashSet();
        var usedNames = merged.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var usedColors = merged.Select(c => c.Color).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in template)
        {
            if (usedNames.Contains(item.Name))
                continue;
            byte id = NextFreeId(usedIds);
            if (id == 0)
                break;
            var clone = item.Clone();
            clone.Id = id;
            if (!usedColors.Add(clone.Color))
                clone.Color = LabelPaletteService.DefaultDefectColor;
            merged.Add(clone);
            usedIds.Add(id);
            usedNames.Add(clone.Name);
        }

        return merged;
    }

    public static List<ClassificationLabelClass> MergeClassifyKeepExisting(
        IReadOnlyList<ClassificationLabelClass> existing,
        IReadOnlyList<ClassificationLabelClass>? template)
    {
        var merged = existing.Select(c => new ClassificationLabelClass { Id = c.Id, Name = c.Name, Color = c.Color, Visible = c.Visible }).ToList();
        if (template is null)
            return merged;
        var usedIds = merged.Select(c => c.Id).ToHashSet();
        var usedNames = merged.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in template)
        {
            if (usedNames.Contains(item.Name))
                continue;
            byte id = NextFreeId(usedIds);
            if (id == 0)
                break;
            merged.Add(new ClassificationLabelClass { Id = id, Name = item.Name, Color = item.Color, Visible = item.Visible });
            usedIds.Add(id);
            usedNames.Add(item.Name);
        }

        return merged;
    }

    public static List<DetectionLabelClass> MergeDetectKeepExisting(
        IReadOnlyList<DetectionLabelClass> existing,
        IReadOnlyList<DetectionLabelClass>? template)
    {
        var merged = existing.Select(c => new DetectionLabelClass { Id = c.Id, Name = c.Name, Color = c.Color, Visible = c.Visible }).ToList();
        if (template is null)
            return merged;
        var usedIds = merged.Select(c => c.Id).ToHashSet();
        var usedNames = merged.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in template)
        {
            if (usedNames.Contains(item.Name))
                continue;
            byte id = NextFreeId(usedIds);
            if (id == 0)
                break;
            merged.Add(new DetectionLabelClass { Id = id, Name = item.Name, Color = item.Color, Visible = item.Visible });
            usedIds.Add(id);
            usedNames.Add(item.Name);
        }

        return merged;
    }

    public static List<FlowTemplateClassMapEntry> SuggestSegmentMapping(
        IReadOnlyList<LabelClass> existing,
        IReadOnlyList<LabelClass>? template)
    {
        var result = new List<FlowTemplateClassMapEntry>();
        foreach (var old in existing)
        {
            var byName = template?.FirstOrDefault(t => string.Equals(t.Name, old.Name, StringComparison.OrdinalIgnoreCase));
            result.Add(new FlowTemplateClassMapEntry
            {
                OldId = old.Id,
                OldName = old.Name,
                NewId = byName?.Id ?? 0,
                NewName = byName?.Name ?? "背景"
            });
        }

        return result;
    }

    public static void RemapDefectMask(ushort[] defect, IReadOnlyList<FlowTemplateClassMapEntry> mapping)
    {
        var map = new Dictionary<ushort, ushort>();
        foreach (var entry in mapping)
            map[entry.OldId] = entry.NewId;

        for (int i = 0; i < defect.Length; i++)
        {
            ushort value = defect[i];
            if (value == 0)
                continue;
            defect[i] = map.TryGetValue(value, out var next) ? next : (ushort)0;
        }
    }

    private static byte NextFreeId(HashSet<byte> used)
    {
        for (int id = 1; id <= 255; id++)
        {
            if (!used.Contains((byte)id))
                return (byte)id;
        }

        return 0;
    }
}
