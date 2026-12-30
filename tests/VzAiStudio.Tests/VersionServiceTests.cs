using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

public sealed class VersionServiceTests
{
    [Fact]
    public void SaveVersion_StoresSnapshotMetadataAndBlobs()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("版本專案");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("one.png", "one"u8.ToArray()) });

        var version = tmp.Session.SaveActiveProjectVersion("初版", "第一個快照");
        Assert.Equal("初版", version.Name);
        Assert.Equal("第一個快照", version.Notes);
        Assert.Single(version.Images);
        Assert.True(File.Exists(Path.Combine(project.RootPath, StudioFormat.VersionsFolderName, version.Id, StudioFormat.VersionDescriptorFileName)));

        var blob = Path.Combine(project.RootPath, version.Images[0].BlobRelativePath);
        Assert.True(File.Exists(blob));
    }

    [Fact]
    public void SaveVersion_DuplicateName_Throws()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("版本專案");
        tmp.Session.SaveActiveProjectVersion("同名版本");
        var ex = Assert.Throws<StudioException>(() => tmp.Session.SaveActiveProjectVersion("同名版本"));
        Assert.Contains("重複", ex.Message);
    }

    [Fact]
    public void Rollback_DoesNotApplyUntilProjectReopened()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("回退專案");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("base.png", "base-content"u8.ToArray()) });
        var version = tmp.Session.SaveActiveProjectVersion("基準");

        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("later.png", "later-content"u8.ToArray()) });
        Assert.Equal(2, tmp.Session.ActiveProject!.Catalog.Images.Count);

        var rollback = tmp.Session.RollbackActiveProject(version.Id);
        Assert.Contains("重新開啟", rollback.Message);

        // 回退當下：工作記憶與磁碟工作複本都還不能被偷偷覆蓋。
        Assert.Equal(2, tmp.Session.ActiveProject.Catalog.Images.Count);
        Assert.Contains(tmp.Session.ActiveProject.Catalog.Images, i => i.FileName == "later.png");
        Assert.True(File.Exists(Path.Combine(project.RootPath, StudioFormat.PendingRollbackFileName)));

        var peeked = tmp.Session.Projects.Peek(project.RootPath);
        Assert.Equal(2, peeked.Catalog.Images.Count);
        Assert.NotNull(peeked.PendingRollback);
        Assert.Equal(version.Id, peeked.PendingRollback!.TargetVersionId);

        var reopened = tmp.Session.ReopenActiveProject();
        Assert.Single(reopened.Catalog.Images);
        Assert.Equal("base.png", reopened.Catalog.Images[0].FileName);
        Assert.False(File.Exists(Path.Combine(project.RootPath, "images", "later.png")));
        Assert.False(File.Exists(Path.Combine(project.RootPath, StudioFormat.PendingRollbackFileName)));
        Assert.True(File.Exists(Path.Combine(project.RootPath, "images", "base.png")));
    }

    [Fact]
    public void RollbackToLatest_UsesNewestVersion()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("最近版本");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("a.png", "a"u8.ToArray()) });
        tmp.Session.SaveActiveProjectVersion("舊版");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("b.png", "b"u8.ToArray()) });
        var latest = tmp.Session.SaveActiveProjectVersion("新版");

        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("c.png", "c"u8.ToArray()) });
        var result = tmp.Session.RollbackActiveProjectToLatest();
        Assert.Equal(latest.Id, result.TargetVersionId);

        var reopened = tmp.Session.ReopenActiveProject();
        Assert.Equal(2, reopened.Catalog.Images.Count);
        Assert.DoesNotContain(reopened.Catalog.Images, i => i.FileName == "c.png");
    }

    [Fact]
    public void EditAndDeleteVersion_DoesNotTouchWorkingImages()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("管理版本");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("keep.png", "keep"u8.ToArray()) });
        var version = tmp.Session.SaveActiveProjectVersion("可改名");

        tmp.Session.UpdateActiveProjectVersion(version.Id, "已改名", "新備註");
        var listed = tmp.Session.ListActiveProjectVersions().Single();
        Assert.Equal("已改名", listed.Name);
        Assert.Equal("新備註", listed.Notes);

        tmp.Session.DeleteActiveProjectVersion(version.Id, "已改名");
        Assert.Empty(tmp.Session.ListActiveProjectVersions());
        Assert.True(File.Exists(tmp.Session.ActiveProject!.Catalog.Images[0].SourceAddress!));
        Assert.True(File.Exists(Path.Combine(project.RootPath, StudioFormat.ProjectDescriptorFileName)));
    }

    [Fact]
    public void SaveVersion_MissingImage_Throws()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("缺檔版本");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("gone.png", "gone"u8.ToArray()) });
        File.Delete(tmp.Session.ActiveProject!.Catalog.Images[0].SourceAddress!);

        var ex = Assert.Throws<StudioException>(() => tmp.Session.SaveActiveProjectVersion("不該成功"));
        Assert.Contains("缺檔", ex.Message);
    }

    [Fact]
    public void SharedBlob_IsReusedAcrossVersions()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("共用 blob");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("same.png", "same-bytes"u8.ToArray()) });
        var v1 = tmp.Session.SaveActiveProjectVersion("v1");
        var v2 = tmp.Session.SaveActiveProjectVersion("v2");

        Assert.Equal(v1.Images[0].ContentHash, v2.Images[0].ContentHash);
        var blobs = Directory.GetFiles(Path.Combine(project.RootPath, "versions", "blobs"), "*", SearchOption.AllDirectories);
        Assert.Single(blobs);
    }
}
