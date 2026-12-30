using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

public sealed class ProjectServiceTests
{
    [Fact]
    public void CreateProject_WritesIndependentFolderLayout()
    {
        using var tmp = new TempWorkspace();
        var workspace = tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("外觀檢測", "第一版備註");

        Assert.True(File.Exists(Path.Combine(project.RootPath, StudioFormat.ProjectDescriptorFileName)));
        Assert.True(Directory.Exists(Path.Combine(project.RootPath, StudioFormat.ImagesFolderName)));
        Assert.True(Directory.Exists(Path.Combine(project.RootPath, StudioFormat.LabelsFolderName)));
        Assert.True(Directory.Exists(Path.Combine(project.RootPath, StudioFormat.VersionsFolderName)));
        Assert.True(Directory.Exists(Path.Combine(project.RootPath, StudioFormat.CacheFolderName)));
        Assert.True(Directory.Exists(Path.Combine(project.RootPath, StudioFormat.TempFolderName)));
        Assert.Equal("第一版備註", project.Document.Notes);
        Assert.StartsWith(workspace, project.RootPath);
    }

    [Fact]
    public void CreateProject_DuplicateName_Throws()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("同名專案");
        var ex = Assert.Throws<StudioException>(() => tmp.Session.CreateProject("同名專案"));
        Assert.Contains("名稱重複", ex.Message);
    }

    [Fact]
    public void CreateProject_WithoutWorkspace_Throws()
    {
        using var tmp = new TempWorkspace();
        var ex = Assert.Throws<StudioException>(() => tmp.Session.CreateProject("無工作區"));
        Assert.Contains("工作區", ex.Message);
    }

    [Fact]
    public void RenameProject_SyncsFolderAndDisplayName()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("舊專案名");
        var oldPath = project.RootPath;

        var newPath = tmp.Session.RenameActiveProject("新專案名");
        Assert.False(Directory.Exists(oldPath));
        Assert.True(Directory.Exists(newPath));
        Assert.Equal("新專案名", tmp.Session.ActiveProject!.Document.Name);
        Assert.Equal("新專案名", tmp.Session.ActiveProject.Document.FolderName);
        Assert.Contains(tmp.Session.ListWorkspaceProjects(), p => p.DisplayName == "新專案名" && !p.IsMissing);
    }

    [Fact]
    public void NotesAndInfo_ReflectCountsAndSizes()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("資訊專案");
        tmp.Session.UpdateActiveProjectNotes("更新後備註");
        var image = tmp.WriteDummyImage("a.png", "content-a"u8.ToArray());
        tmp.Session.ImportImages(new[] { image });
        tmp.Session.SaveActiveProjectVersion("v1");

        var info = tmp.Session.GetActiveProjectInfo();
        Assert.Equal("更新後備註", info.Notes);
        Assert.Equal(1, info.ImageCount);
        Assert.Equal(1, info.VersionCount);
        Assert.True(info.TotalBytes > 0);
    }

    [Fact]
    public void Refresh_DetectsMissingAndExternallyAddedImages()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("重掃專案");
        var image = tmp.WriteDummyImage("keep.png", "keep"u8.ToArray());
        tmp.Session.ImportImages(new[] { image });

        var imported = tmp.Session.ActiveProject!.Catalog.Images.Single();
        File.Delete(imported.SourceAddress ?? imported.OriginalSourcePath ?? image);

        var extra = Path.Combine(project.RootPath, StudioFormat.ImagesFolderName, "external.png");
        File.WriteAllBytes(extra, "external"u8.ToArray());

        var refresh = tmp.Session.RefreshActiveProject();
        Assert.Equal(1, refresh.MissingMarkedCount);
        Assert.Equal(1, refresh.ExternallyAddedCount);
        Assert.Contains(tmp.Session.ActiveProject.Catalog.Images, i => i.FileName == "keep.png" && i.IsMissing);
        Assert.Contains(tmp.Session.ActiveProject.Catalog.Images, i => i.FileName == "external.png" && !i.IsMissing);
    }

    [Fact]
    public void DeleteProject_RequiresExactName()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("刪除我");
        var path = project.RootPath;

        var ex = Assert.Throws<StudioException>(() => tmp.Session.DeleteActiveProject("不是這個"));
        Assert.Contains("確認名稱", ex.Message);
        Assert.True(Directory.Exists(path));

        tmp.Session.DeleteActiveProject("刪除我");
        Assert.False(Directory.Exists(path));
        Assert.Null(tmp.Session.ActiveProject);
    }

    [Fact]
    public void RecentProjects_LimitAndDropMissing()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var paths = new List<string>();
        for (int i = 0; i < 14; i++)
        {
            var project = tmp.Session.CreateProject($"專案{i:00}");
            paths.Add(project.RootPath);
        }

        var recent = tmp.Session.ListRecentProjects();
        Assert.Equal(StudioFormat.RecentProjectsLimit, recent.Count);
        Assert.Equal("專案13", recent[0].Name);

        tmp.Session.CloseAllProjects();
        Directory.Delete(paths[^1], recursive: true);
        var after = tmp.Session.ListRecentProjects();
        Assert.DoesNotContain(after, r => r.Name == "專案13");
    }

    [Fact]
    public void OpenProject_CorruptDescriptor_Throws()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("壞專案");
        tmp.Session.CloseCurrentProject();
        File.WriteAllText(Path.Combine(project.RootPath, StudioFormat.ProjectDescriptorFileName), "not-json");

        var ex = Assert.Throws<StudioException>(() => tmp.Session.OpenProject(project.RootPath));
        Assert.Contains("損毀", ex.Message);
    }

    [Fact]
    public void CloseCurrentAndCloseAll_UpdateActiveProject()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("甲");
        tmp.Session.CreateProject("乙");
        Assert.Equal("乙", tmp.Session.ActiveProject!.Document.Name);

        tmp.Session.CloseCurrentProject();
        Assert.Equal("甲", tmp.Session.ActiveProject!.Document.Name);

        tmp.Session.CloseAllProjects();
        Assert.Null(tmp.Session.ActiveProject);
        Assert.Empty(tmp.Session.OpenedProjects);
    }
}
