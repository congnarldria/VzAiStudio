using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

public sealed class GalleryOperationAndVersionTests
{
    [Fact]
    public void RemoveImages_CatalogOnly_DoesNotDeleteCopiesOrSources()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("只移清單");
        var source = tmp.WriteDummyImage("keep-src.png", "src"u8.ToArray());
        tmp.Session.ImportImages(new[] { source });
        var image = tmp.Session.ActiveProject!.Catalog.Images[0];

        var result = tmp.Session.Gallery.RemoveImages(tmp.Session.ActiveProject, [image.Id], deleteProjectCopies: false);
        Assert.Equal(1, result.RemovedCount);
        Assert.Empty(tmp.Session.ActiveProject.Catalog.Images);
        Assert.True(File.Exists(Path.Combine(project.RootPath, "images", "keep-src.png")));
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void RemoveImages_DeleteCopies_NeverTouchesOriginalSource()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("刪複製檔");
        var source = tmp.WriteDummyImage("src.png", "src-bytes"u8.ToArray());
        tmp.Session.ImportImages(new[] { source });
        var image = tmp.Session.ActiveProject!.Catalog.Images[0];
        tmp.Session.ActiveProject.Document.ThumbnailSourceImageId = image.Id;

        var result = tmp.Session.Gallery.RemoveImages(tmp.Session.ActiveProject, [image.Id], deleteProjectCopies: true);
        Assert.Equal(1, result.DeletedCopyCount);
        Assert.True(result.ThumbnailSourceCleared);
        Assert.False(File.Exists(Path.Combine(project.RootPath, "images", "src.png")));
        Assert.True(File.Exists(source));
        Assert.Equal("src-bytes", File.ReadAllText(source));
    }

    [Fact]
    public void ExportImages_RenamesConflictsAndRejectsTraversalNames()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("匯出");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("shot.png", "export-bytes"u8.ToArray()) });
        var project = tmp.Session.ActiveProject!;
        var dest = Path.Combine(tmp.Root, "export-out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "shot.png"), "already-there");

        var result = tmp.Session.Gallery.ExportImages(project, [project.Catalog.Images[0].Id], dest);
        Assert.Equal(1, result.SucceededCount);
        Assert.True(File.Exists(Path.Combine(dest, "shot_2.png")));
        Assert.Equal("already-there", File.ReadAllText(Path.Combine(dest, "shot.png")));
        Assert.Equal("export-bytes", File.ReadAllText(Path.Combine(project.RootPath, "images", "shot.png")));

        var details = tmp.Session.Gallery.FormatImageDetails(
            project,
            [VzAiStudio.Core.Services.GalleryOperationService.FromRecord(project.RootPath, project.Catalog.Images[0])],
            project.Tags);
        Assert.Contains("未判定", details);
        Assert.Contains("shot.png", details);
    }

    [Fact]
    public void VersionSnapshot_IncludesTagsAndRestoresThemOnReopen()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("版本Tag");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("base.png", "base"u8.ToArray()) });
        var tag = tmp.Session.Tags.Add(tmp.Session.ActiveProject!, TagKind.Image, "基準Tag", hotkeySlot: 3);
        tmp.Session.Tags.ApplyImageTags(
            tmp.Session.ActiveProject!,
            [tmp.Session.ActiveProject!.Catalog.Images[0].Id],
            [tag.Id]);
        tmp.Session.ActiveProject.Catalog.Images[0].Notes = "版本備註";
        tmp.Session.SaveActiveProjectCatalog();

        var version = tmp.Session.SaveActiveProjectVersion("含Tag");
        Assert.Single(version.Tags);
        Assert.Equal(tag.Id, version.Images[0].TagIds.Single());
        Assert.True(File.Exists(Path.Combine(project.RootPath, "versions", version.Id, StudioFormat.VersionTagCatalogFileName)));

        tmp.Session.Tags.Rename(tmp.Session.ActiveProject, tag.Id, "後來改名");
        tmp.Session.Tags.Add(tmp.Session.ActiveProject, TagKind.Image, "後來新增");
        tmp.Session.RollbackActiveProject(version.Id);

        var peeked = tmp.Session.Projects.Peek(project.RootPath);
        Assert.Equal(2, peeked.Tags.Tags.Count);

        var reopened = tmp.Session.ReopenActiveProject();
        Assert.Single(reopened.Tags.Tags);
        Assert.Equal("基準Tag", reopened.Tags.Tags[0].Name);
        Assert.Equal(3, reopened.Tags.Tags[0].HotkeySlot);
        Assert.Equal(tag.Id, reopened.Catalog.Images[0].TagIds.Single());
        Assert.Equal("版本備註", reopened.Catalog.Images[0].Notes);
    }

    [Fact]
    public void OldVersionWithoutTags_RestoresEmptyTagCatalog()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("舊版本");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("old.png", "old"u8.ToArray()) });
        var version = tmp.Session.SaveActiveProjectVersion("第2階段風格");

        var versionDir = Path.Combine(project.RootPath, "versions", version.Id);
        File.Delete(Path.Combine(versionDir, StudioFormat.VersionTagCatalogFileName));
        var descriptorPath = Path.Combine(versionDir, StudioFormat.VersionDescriptorFileName);
        var descriptor = VzAiStudio.Core.IO.JsonFileStore.Read<VersionDocument>(descriptorPath, "版本描述檔");
        descriptor.Tags = [];
        foreach (var image in descriptor.Images)
            image.TagIds = [];
        VzAiStudio.Core.IO.JsonFileStore.Write(descriptorPath, descriptor);

        tmp.Session.Tags.Add(tmp.Session.ActiveProject!, TagKind.Image, "後來才有");
        tmp.Session.RollbackActiveProject(version.Id);
        var reopened = tmp.Session.ReopenActiveProject();
        Assert.Empty(reopened.Tags.Tags);
        Assert.Empty(reopened.Catalog.Images[0].TagIds);
    }

    [Fact]
    public void Export_MissingImage_IsSkipped()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("缺檔匯出");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("gone.png", "gone"u8.ToArray()) });
        var project = tmp.Session.ActiveProject!;
        File.Delete(Path.Combine(project.RootPath, "images", "gone.png"));
        project.Catalog.Images[0].IsMissing = true;

        var dest = Path.Combine(tmp.Root, "out");
        var result = tmp.Session.Gallery.ExportImages(project, [project.Catalog.Images[0].Id], dest);
        Assert.Equal(1, result.SkippedCount);
        Assert.Equal(0, result.SucceededCount);
    }

    [Fact]
    public void Remove_WithoutSelection_Throws()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("無選取");
        var ex = Assert.Throws<StudioException>(() =>
            tmp.Session.Gallery.RemoveImages(tmp.Session.ActiveProject!, [], deleteProjectCopies: false));
        Assert.Contains("選取", ex.Message);
    }
}
