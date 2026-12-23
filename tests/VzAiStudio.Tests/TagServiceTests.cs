using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Models;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

public sealed class TagServiceTests
{
    [Fact]
    public void AddRenameRecolor_UsesStableIdAndRejectsDuplicates()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("Tag專案");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("a.png", "a"u8.ToArray()) });
        var imageId = tmp.Session.ActiveProject!.Catalog.Images[0].Id;

        var tag = tmp.Session.Tags.Add(tmp.Session.ActiveProject, TagKind.Image, "  批次A  ");
        Assert.Equal("批次A", tag.Name);
        Assert.False(string.IsNullOrWhiteSpace(tag.Id));

        tmp.Session.Tags.ApplyImageTags(tmp.Session.ActiveProject, [imageId], [tag.Id]);
        tmp.Session.Tags.Rename(tmp.Session.ActiveProject, tag.Id, "批次B");
        Assert.Equal("批次B", tmp.Session.ActiveProject.Tags.Tags.Single().Name);
        Assert.Contains(tag.Id, tmp.Session.ActiveProject.Catalog.Images[0].TagIds);

        var dup = Assert.Throws<StudioException>(() =>
            tmp.Session.Tags.Add(tmp.Session.ActiveProject, TagKind.Image, "批次b"));
        Assert.Contains("重複", dup.Message);

        var empty = Assert.Throws<StudioException>(() =>
            tmp.Session.Tags.Add(tmp.Session.ActiveProject, TagKind.Image, "   "));
        Assert.Contains("空白", empty.Message);

        tmp.Session.Tags.Add(tmp.Session.ActiveProject, TagKind.View, "批次B");
        tmp.Session.Tags.Recolor(tmp.Session.ActiveProject, tag.Id, "#112233");
        Assert.Equal("#112233", tmp.Session.ActiveProject.Tags.Tags.First(t => t.Id == tag.Id).Color);

        var colorDup = Assert.Throws<StudioException>(() =>
            tmp.Session.Tags.Add(tmp.Session.ActiveProject, TagKind.Image, "另一個", "#112233"));
        Assert.Contains("顏色重複", colorDup.Message);
    }

    [Fact]
    public void DeleteTag_RemovesReferencesAndReportsAffectedCount()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("刪Tag");
        tmp.Session.ImportImages(new[]
        {
            tmp.WriteDummyImage("a.png", "a"u8.ToArray()),
            tmp.WriteDummyImage("b.png", "b"u8.ToArray())
        });
        var project = tmp.Session.ActiveProject!;
        var tag = tmp.Session.Tags.Add(project, TagKind.Image, "缺陷");
        tmp.Session.Tags.ApplyImageTags(project, project.Catalog.Images.Select(i => i.Id), [tag.Id]);

        Assert.Equal(2, tmp.Session.Tags.CountImagesUsing(project, tag.Id));
        var deleted = tmp.Session.Tags.Delete(project, tag.Id);
        Assert.Equal(2, deleted.AffectedImageCount);
        Assert.Empty(project.Tags.Tags);
        Assert.All(project.Catalog.Images, image => Assert.Empty(image.TagIds));
    }

    [Fact]
    public void HotkeySlot_ToggleAndClearRequireConfirm()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("快捷鍵");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("a.png", "a"u8.ToArray()) });
        var project = tmp.Session.ActiveProject!;
        var imageId = project.Catalog.Images[0].Id;
        var first = tmp.Session.Tags.Add(project, TagKind.Image, "槽1", hotkeySlot: 1);
        var second = tmp.Session.Tags.Add(project, TagKind.Image, "槽改");
        tmp.Session.Tags.SetHotkeySlot(project, second.Id, 1);
        Assert.Null(project.Tags.Tags.First(t => t.Id == first.Id).HotkeySlot);
        Assert.Equal(1, project.Tags.Tags.First(t => t.Id == second.Id).HotkeySlot);

        tmp.Session.Tags.ToggleHotkeySlot(project, [imageId], 1);
        Assert.Contains(second.Id, project.Catalog.Images[0].TagIds);
        tmp.Session.Tags.ToggleHotkeySlot(project, [imageId], 1);
        Assert.DoesNotContain(second.Id, project.Catalog.Images[0].TagIds);

        tmp.Session.Tags.ApplyImageTags(project, [imageId], [first.Id, second.Id]);
        var blocked = Assert.Throws<StudioException>(() =>
            tmp.Session.Tags.ClearImageTags(project, [imageId], confirmed: false));
        Assert.Contains("確認", blocked.Message);
        tmp.Session.Tags.ClearImageTags(project, [imageId], confirmed: true);
        Assert.Empty(project.Catalog.Images[0].TagIds);

        var view = tmp.Session.Tags.Add(project, TagKind.View, "視圖特徵");
        var viewHotkey = Assert.Throws<StudioException>(() =>
            tmp.Session.Tags.SetHotkeySlot(project, view.Id, 2));
        Assert.Contains("圖像 Tag", viewHotkey.Message);
        var viewApply = Assert.Throws<StudioException>(() =>
            tmp.Session.Tags.ApplyImageTags(project, [imageId], [view.Id]));
        Assert.Contains("第 5 階段", viewApply.Message);
    }

    [Fact]
    public void ToggleMultipleImages_AddsWhenAnyMissing()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("切換");
        tmp.Session.ImportImages(new[]
        {
            tmp.WriteDummyImage("a.png", "a"u8.ToArray()),
            tmp.WriteDummyImage("b.png", "b"u8.ToArray())
        });
        var project = tmp.Session.ActiveProject!;
        var tag = tmp.Session.Tags.Add(project, TagKind.Image, "共用");
        tmp.Session.Tags.ApplyImageTags(project, [project.Catalog.Images[0].Id], [tag.Id]);

        tmp.Session.Tags.ToggleImageTag(project, project.Catalog.Images.Select(i => i.Id), tag.Id);
        Assert.All(project.Catalog.Images, image => Assert.Contains(tag.Id, image.TagIds));

        tmp.Session.Tags.ToggleImageTag(project, project.Catalog.Images.Select(i => i.Id), tag.Id);
        Assert.All(project.Catalog.Images, image => Assert.DoesNotContain(tag.Id, image.TagIds));
    }
}
