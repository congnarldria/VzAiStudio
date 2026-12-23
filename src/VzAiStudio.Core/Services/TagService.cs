using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

/// <summary>
/// Tag 定義與圖像 Tag 批次操作。全部不依賴 WPF，可直接單元測試。
/// </summary>
public sealed class TagService
{
    private readonly ProjectService _projects;

    public TagService(ProjectService? projects = null)
    {
        _projects = projects ?? new ProjectService();
    }

    public TagCatalogDocument Load(string projectRoot)
    {
        var path = ProjectLayout.TagCatalogPath(projectRoot);
        if (!File.Exists(path))
        {
            var empty = CreateEmpty();
            Save(projectRoot, empty);
            return empty;
        }

        var document = JsonFileStore.Read<TagCatalogDocument>(path, "Tag 定義檔");
        Validate(document, path);
        CatalogNormalizer.NormalizeTags(document);
        return document;
    }

    public void Save(string projectRoot, TagCatalogDocument document)
    {
        Validate(document, ProjectLayout.TagCatalogPath(projectRoot));
        CatalogNormalizer.NormalizeTags(document);
        JsonFileStore.Write(ProjectLayout.TagCatalogPath(projectRoot), document);
    }

    public static TagCatalogDocument CreateEmpty() => new()
    {
        Format = StudioFormat.TagCatalogFormatId,
        FormatVersion = StudioFormat.CurrentFormatVersion
    };

    public TagDefinition Add(OpenProjectState project, TagKind kind, string? name, string? color = null, int? hotkeySlot = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        var validated = ValidateName(name);
        EnsureUniqueName(project.Tags, kind, validated, exceptId: null);

        var usedColors = project.Tags.Tags.Where(t => t.Kind == kind).Select(t => t.Color);
        var resolvedColor = string.IsNullOrWhiteSpace(color)
            ? TagColorPalette.Allocate(usedColors)
            : TagColorPalette.Normalize(color);
        if (!string.IsNullOrWhiteSpace(color))
            TagColorPalette.EnsureUnique(resolvedColor, usedColors);

        var tag = new TagDefinition
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = kind,
            Name = validated,
            Color = resolvedColor
        };

        if (hotkeySlot is not null)
            AssignHotkeySlot(project.Tags, tag, hotkeySlot);

        project.Tags.Tags.Add(tag);
        Persist(project);
        return tag;
    }

    public TagDefinition Rename(OpenProjectState project, string tagId, string? newName)
    {
        var tag = RequireTag(project, tagId);
        var validated = ValidateName(newName);
        EnsureUniqueName(project.Tags, tag.Kind, validated, tag.Id);
        tag.Name = validated;
        Persist(project);
        return tag;
    }

    public TagDefinition Recolor(OpenProjectState project, string tagId, string? color)
    {
        var tag = RequireTag(project, tagId);
        var normalized = TagColorPalette.Normalize(color);
        var used = project.Tags.Tags.Where(t => t.Kind == tag.Kind && t.Id != tag.Id).Select(t => t.Color);
        TagColorPalette.EnsureUnique(normalized, used);
        tag.Color = normalized;
        Persist(project);
        return tag;
    }

    public TagDefinition SetHotkeySlot(OpenProjectState project, string tagId, int? slot)
    {
        var tag = RequireTag(project, tagId);
        if (tag.Kind != TagKind.Image)
            throw new StudioException("只有圖像 Tag 可以指定 Ctrl+1～Ctrl+9 快捷鍵槽位。");

        AssignHotkeySlot(project.Tags, tag, slot);
        Persist(project);
        return tag;
    }

    /// <summary>
    /// 刪除 Tag 定義，並同步移除所有影像上的該 Tag 引用。
    /// </summary>
    public TagDeleteResult Delete(OpenProjectState project, string tagId)
    {
        var tag = RequireTag(project, tagId);
        int affected = 0;
        int affectedViews = 0;
        if (tag.Kind == TagKind.Image)
        {
            foreach (var image in project.Catalog.Images)
            {
                int removed = image.TagIds.RemoveAll(id => string.Equals(id, tag.Id, StringComparison.OrdinalIgnoreCase));
                if (removed > 0)
                    affected++;
            }
        }
        else if (tag.Kind == TagKind.View)
        {
            affectedViews = new ViewConverterService().RemoveViewTagFromAllDocuments(project.RootPath, tag.Id);
        }

        project.Tags.Tags.RemoveAll(t => string.Equals(t.Id, tag.Id, StringComparison.OrdinalIgnoreCase));
        Persist(project);
        return new TagDeleteResult
        {
            TagId = tag.Id,
            TagName = tag.Name,
            Kind = tag.Kind,
            AffectedImageCount = affected,
            AffectedViewCount = affectedViews
        };
    }

    public int CountImagesUsing(OpenProjectState project, string tagId)
    {
        return project.Catalog.Images.Count(image =>
            image.TagIds.Any(id => string.Equals(id, tagId, StringComparison.OrdinalIgnoreCase)));
    }

    public TagBatchResult ApplyImageTags(OpenProjectState project, IEnumerable<string> imageIds, IEnumerable<string> tagIds)
    {
        var tags = RequireImageTags(project, tagIds);
        return Mutate(project, imageIds, (image, changed) =>
        {
            foreach (var tag in tags)
            {
                if (image.TagIds.Any(id => string.Equals(id, tag.Id, StringComparison.OrdinalIgnoreCase)))
                    continue;
                image.TagIds.Add(tag.Id);
                changed.Added++;
                changed.Dirty = true;
            }
        });
    }

    public TagBatchResult RemoveImageTags(OpenProjectState project, IEnumerable<string> imageIds, IEnumerable<string> tagIds)
    {
        var tags = RequireImageTags(project, tagIds);
        var idSet = new HashSet<string>(tags.Select(t => t.Id), StringComparer.OrdinalIgnoreCase);
        return Mutate(project, imageIds, (image, changed) =>
        {
            int removed = image.TagIds.RemoveAll(id => idSet.Contains(id));
            if (removed > 0)
            {
                changed.Removed += removed;
                changed.Dirty = true;
            }
        });
    }

    /// <summary>
    /// 切換指定圖像 Tag：已有則移除，沒有則加上。多張影像時，若全部都有則全部移除，否則全部補上。
    /// </summary>
    public TagBatchResult ToggleImageTag(OpenProjectState project, IEnumerable<string> imageIds, string tagId)
    {
        var tag = RequireImageTag(project, tagId);
        var images = ResolveImages(project, imageIds);
        bool allHave = images.Count > 0 && images.All(image =>
            image.TagIds.Any(id => string.Equals(id, tag.Id, StringComparison.OrdinalIgnoreCase)));

        return allHave
            ? RemoveImageTags(project, images.Select(i => i.Id), [tag.Id])
            : ApplyImageTags(project, images.Select(i => i.Id), [tag.Id]);
    }

    public TagBatchResult ToggleHotkeySlot(OpenProjectState project, IEnumerable<string> imageIds, int slot)
    {
        var tag = FindByHotkeySlot(project.Tags, slot)
            ?? throw new StudioException($"尚未把任何圖像 Tag 指定到 Ctrl+{slot}。");
        return ToggleImageTag(project, imageIds, tag.Id);
    }

    /// <summary>
    /// 清空所選影像的全部圖像 Tag。呼叫端必須先完成防誤操作確認。
    /// </summary>
    public TagBatchResult ClearImageTags(OpenProjectState project, IEnumerable<string> imageIds, bool confirmed)
    {
        if (!confirmed)
            throw new StudioException("清空圖像 Tag 前必須先確認，已取消操作。");

        return Mutate(project, imageIds, (image, changed) =>
        {
            if (image.TagIds.Count == 0)
                return;
            changed.Removed += image.TagIds.Count;
            image.TagIds.Clear();
            changed.Dirty = true;
        });
    }

    public TagDefinition? FindByHotkeySlot(TagCatalogDocument tags, int slot)
    {
        if (slot < StudioFormat.MinTagHotkeySlot || slot > StudioFormat.MaxTagHotkeySlot)
            return null;
        return tags.Tags.FirstOrDefault(t => t.Kind == TagKind.Image && t.HotkeySlot == slot);
    }

    public IReadOnlyList<TagDefinition> List(TagCatalogDocument tags, TagKind kind) =>
        tags.Tags.Where(t => t.Kind == kind).ToList();

    public static string ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new StudioException("Tag 名稱不可為空白。");

        var trimmed = name.Trim();
        if (trimmed.Length > StudioFormat.MaxNameLength)
            throw new StudioException($"Tag 名稱不可超過 {StudioFormat.MaxNameLength} 個字元。");
        return trimmed;
    }

    public static void Validate(TagCatalogDocument document, string path)
    {
        if (!string.Equals(document.Format, StudioFormat.TagCatalogFormatId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException($"Tag 定義檔格式不符：{path}");
        document.Tags ??= new List<TagDefinition>();
    }

    private void Persist(OpenProjectState project)
    {
        CatalogNormalizer.NormalizeCatalog(project.Catalog, project.Tags);
        Save(project.RootPath, project.Tags);
        _projects.SaveCatalog(project.RootPath, project.Catalog);
        _projects.SaveDocument(project.RootPath, project.Document);
    }

    private static void EnsureUniqueName(TagCatalogDocument tags, TagKind kind, string name, string? exceptId)
    {
        bool duplicated = tags.Tags.Any(t =>
            t.Kind == kind &&
            !string.Equals(t.Id, exceptId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        if (duplicated)
            throw new StudioException($"同類型 Tag 名稱重複：{name}");
    }

    private static TagDefinition RequireTag(OpenProjectState project, string tagId)
    {
        ArgumentNullException.ThrowIfNull(project);
        var tag = project.Tags.Tags.FirstOrDefault(t => string.Equals(t.Id, tagId, StringComparison.OrdinalIgnoreCase));
        return tag ?? throw new StudioException("找不到指定的 Tag。");
    }

    private static TagDefinition RequireImageTag(OpenProjectState project, string tagId)
    {
        var tag = RequireTag(project, tagId);
        if (tag.Kind != TagKind.Image)
            throw new StudioException("視圖 Tag 不能指派到影像。請在視圖轉換器中對個別視圖指派視圖 Tag。");
        return tag;
    }

    private static List<TagDefinition> RequireImageTags(OpenProjectState project, IEnumerable<string> tagIds)
    {
        var result = new List<TagDefinition>();
        foreach (var tagId in tagIds.Distinct(StringComparer.OrdinalIgnoreCase))
            result.Add(RequireImageTag(project, tagId));
        if (result.Count == 0)
            throw new StudioException("請至少指定一個圖像 Tag。");
        return result;
    }

    private static List<ProjectImageRecord> ResolveImages(OpenProjectState project, IEnumerable<string> imageIds)
    {
        ArgumentNullException.ThrowIfNull(project);
        var ids = imageIds?.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            ?? [];
        if (ids.Count == 0)
            throw new StudioException("請先選取至少一張影像。");

        var images = new List<ProjectImageRecord>();
        foreach (var id in ids)
        {
            var image = project.Catalog.Images.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
            if (image is null)
                throw new StudioException($"找不到影像：{id}");
            CatalogNormalizer.NormalizeImage(image);
            images.Add(image);
        }

        return images;
    }

    private TagBatchResult Mutate(
        OpenProjectState project,
        IEnumerable<string> imageIds,
        Action<ProjectImageRecord, MutationCounter> mutate)
    {
        var images = ResolveImages(project, imageIds);
        var counter = new MutationCounter();
        int changedImages = 0;
        foreach (var image in images)
        {
            counter.Dirty = false;
            mutate(image, counter);
            if (counter.Dirty)
                changedImages++;
        }

        if (changedImages > 0)
            Persist(project);

        return new TagBatchResult
        {
            ImageCount = images.Count,
            ChangedImageCount = changedImages,
            AddedCount = counter.Added,
            RemovedCount = counter.Removed
        };
    }

    private static void AssignHotkeySlot(TagCatalogDocument tags, TagDefinition tag, int? slot)
    {
        if (slot is null)
        {
            tag.HotkeySlot = null;
            return;
        }

        if (slot < StudioFormat.MinTagHotkeySlot || slot > StudioFormat.MaxTagHotkeySlot)
            throw new StudioException($"快捷鍵槽位必須介於 {StudioFormat.MinTagHotkeySlot} 到 {StudioFormat.MaxTagHotkeySlot}。");

        foreach (var other in tags.Tags.Where(t => t.Kind == TagKind.Image && t.Id != tag.Id && t.HotkeySlot == slot))
            other.HotkeySlot = null;

        tag.HotkeySlot = slot;
    }

    private sealed class MutationCounter
    {
        public int Added;
        public int Removed;
        public bool Dirty;
    }
}
