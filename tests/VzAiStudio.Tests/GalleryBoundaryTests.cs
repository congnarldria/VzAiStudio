using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Gallery;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

public sealed class GalleryBoundaryTests
{
    [Fact]
    public void EmptyFilter_MatchesAll_AndUnknownDimensionsStayZero()
    {
        var images = new[]
        {
            new GalleryImageSnapshot { Id = "a", DisplayIndex = 1, FileName = "a.png" }
        };
        Assert.True(GalleryFilterEngine.Matches(images[0], new GalleryFilterExpression()));
        Assert.True(GalleryFilterEngine.Matches(images[0], null));

        var width = new GalleryFilterExpression
        {
            Clauses = { new GalleryFilterClause { Field = GalleryFilterField.Width, MinInt = 1 } }
        };
        Assert.Empty(GalleryFilterEngine.Filter(images, width));
    }

    [Fact]
    public void NaturalComparer_TreatsLeadingZerosAsSameNumberButKeepsOrder()
    {
        var cmp = NaturalStringComparer.OrdinalIgnoreCase;
        Assert.True(cmp.Compare("img2.png", "img10.png") < 0);
        Assert.True(cmp.Compare("IMG2.png", "img2.png") == 0);
        Assert.True(cmp.Compare("img01.png", "img1.png") > 0);
    }

    [Fact]
    public void HotkeySlot_OutOfRange_Throws()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("槽位");
        var tag = tmp.Session.Tags.Add(tmp.Session.ActiveProject!, TagKind.Image, "超界");
        var ex = Assert.Throws<StudioException>(() =>
            tmp.Session.Tags.SetHotkeySlot(tmp.Session.ActiveProject!, tag.Id, 10));
        Assert.Contains("槽位", ex.Message);
    }

    [Fact]
    public void TagsPersistAcrossReopen()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("持久化");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("p.png", "p"u8.ToArray()) });
        var tag = tmp.Session.Tags.Add(tmp.Session.ActiveProject!, TagKind.Image, "保存", hotkeySlot: 2);
        tmp.Session.Tags.ApplyImageTags(
            tmp.Session.ActiveProject!,
            [tmp.Session.ActiveProject!.Catalog.Images[0].Id],
            [tag.Id]);

        tmp.Session.CloseCurrentProject();
        var reopened = tmp.Session.OpenProject(project.RootPath);
        Assert.Single(reopened.Tags.Tags);
        Assert.Equal("保存", reopened.Tags.Tags[0].Name);
        Assert.Equal(2, reopened.Tags.Tags[0].HotkeySlot);
        Assert.Equal(tag.Id, reopened.Catalog.Images[0].TagIds.Single());
        Assert.Equal(JudgmentStatus.Unknown, reopened.Catalog.Images[0].JudgmentStatus);
    }

    [Fact]
    public void ColorPalette_AllocatesUnusedColor()
    {
        var first = TagColorPalette.Allocate([]);
        var second = TagColorPalette.Allocate([first]);
        Assert.NotEqual(first, second);
        Assert.StartsWith("#", first);
    }

    [Fact]
    public void Sort_ByTagCountAndResolution()
    {
        var images = new[]
        {
            new GalleryImageSnapshot { Id = "a", DisplayIndex = 1, FileName = "a.png", TagIds = ["t1"], Width = 10, Height = 10 },
            new GalleryImageSnapshot { Id = "b", DisplayIndex = 2, FileName = "b.png", TagIds = ["t1", "t2"], Width = 30, Height = 30 }
        };
        var byTags = GallerySortEngine.Sort(images, GallerySortField.TagCount, GallerySortDirection.Descending);
        Assert.Equal("b", byTags[0].Id);
        var byRes = GallerySortEngine.Sort(images, GallerySortField.Resolution, GallerySortDirection.Ascending);
        Assert.Equal("a", byRes[0].Id);
    }
}
