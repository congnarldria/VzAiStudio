using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 把第 2 階段舊清單補上第 3 階段預設值，並清掉無效 Tag 引用。
/// </summary>
public static class CatalogNormalizer
{
    public static void NormalizeCatalog(ImageCatalogDocument catalog, TagCatalogDocument? tags = null)
    {
        catalog.Images ??= new List<ProjectImageRecord>();
        var knownImageTagIds = tags is null
            ? null
            : new HashSet<string>(
                tags.Tags.Where(t => t.Kind == TagKind.Image).Select(t => t.Id),
                StringComparer.OrdinalIgnoreCase);

        int nextIndex = 1;
        foreach (var image in catalog.Images)
        {
            NormalizeImage(image, knownImageTagIds);
            if (image.DisplayIndex <= 0)
                image.DisplayIndex = nextIndex;
            nextIndex = Math.Max(nextIndex, image.DisplayIndex + 1);
        }
    }

    public static void NormalizeTags(TagCatalogDocument tags)
    {
        tags.Tags ??= new List<TagDefinition>();
        var usedSlots = new HashSet<int>();
        foreach (var tag in tags.Tags)
        {
            tag.Id = string.IsNullOrWhiteSpace(tag.Id) ? Guid.NewGuid().ToString("N") : tag.Id.Trim();
            tag.Name = tag.Name?.Trim() ?? "";
            tag.Color = TagColorPalette.NormalizeOrDefault(tag.Color);
            if (tag.Kind != TagKind.Image)
            {
                tag.HotkeySlot = null;
                continue;
            }

            if (tag.HotkeySlot is int slot)
            {
                if (slot < Format.StudioFormat.MinTagHotkeySlot ||
                    slot > Format.StudioFormat.MaxTagHotkeySlot ||
                    !usedSlots.Add(slot))
                {
                    tag.HotkeySlot = null;
                }
            }
        }
    }

    public static void NormalizeImage(ProjectImageRecord image, HashSet<string>? knownImageTagIds = null)
    {
        image.Id ??= "";
        image.FileName ??= "";
        image.RelativePath ??= "";
        image.ContentHash ??= "";
        image.Notes ??= "";
        image.TagIds ??= new List<string>();
        if (image.Width < 0) image.Width = 0;
        if (image.Height < 0) image.Height = 0;
        if (!Enum.IsDefined(image.JudgmentStatus))
            image.JudgmentStatus = JudgmentStatus.Unknown;

        var unique = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tagId in image.TagIds)
        {
            if (string.IsNullOrWhiteSpace(tagId))
                continue;
            var id = tagId.Trim();
            if (!seen.Add(id))
                continue;
            if (knownImageTagIds is not null && !knownImageTagIds.Contains(id))
                continue;
            unique.Add(id);
        }

        image.TagIds = unique;
    }

    public static int NextDisplayIndex(ImageCatalogDocument catalog)
    {
        int max = 0;
        foreach (var image in catalog.Images)
            max = Math.Max(max, image.DisplayIndex);
        return max + 1;
    }
}
