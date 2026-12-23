using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

public sealed class WorkspaceServiceTests
{
    [Fact]
    public void CreateAndLoadWorkspace_WritesDescriptorAndSettings()
    {
        using var tmp = new TempWorkspace();
        var root = tmp.CreateWorkspaceFolder("產線A");

        Assert.True(File.Exists(Path.Combine(root, StudioFormat.WorkspaceDescriptorFileName)));
        Assert.True(File.Exists(Path.Combine(root, StudioFormat.WorkspaceSettingsFileName)));

        var loaded = tmp.Session.LoadWorkspace(root);
        Assert.Equal("產線A", loaded.Name);
        Assert.Equal(StudioFormat.WorkspaceFormatId, loaded.Format);
    }

    [Fact]
    public void CreateWorkspace_DuplicateDescriptor_Throws()
    {
        using var tmp = new TempWorkspace();
        var root = tmp.CreateWorkspaceFolder("重複工作區");
        var session2 = new Core.Services.StudioSession(tmp.SettingsDir);
        var ex = Assert.Throws<StudioException>(() => session2.CreateWorkspace(root, "重複工作區"));
        Assert.Contains("已是工作區", ex.Message);
    }

    [Fact]
    public void RenameWorkspace_UpdatesDisplayName()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder("舊名稱");
        tmp.Session.RenameWorkspace("新名稱");
        Assert.Equal("新名稱", tmp.Session.Workspace!.Name);
        Assert.Equal("新名稱", tmp.Session.GetWorkspaceInfo().Name);
    }

    [Fact]
    public void SaveAs_CopiesProjectsAndAssignsNewId()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder("來源工作區");
        tmp.Session.CreateProject("專案甲");
        var originalId = tmp.Session.Workspace!.Id;

        var destParent = Path.Combine(tmp.Root, "另存區");
        Directory.CreateDirectory(destParent);
        var copied = tmp.Session.SaveWorkspaceAs(destParent, "複本工作區");

        Assert.True(File.Exists(Path.Combine(copied, StudioFormat.WorkspaceDescriptorFileName)));
        Assert.True(File.Exists(Path.Combine(copied, "專案甲", StudioFormat.ProjectDescriptorFileName)));

        var copySession = new Core.Services.StudioSession(tmp.SettingsDir);
        var copyDoc = copySession.LoadWorkspace(copied);
        Assert.Equal("複本工作區", copyDoc.Name);
        Assert.NotEqual(originalId, copyDoc.Id);
    }

    [Fact]
    public void DeleteWorkspace_RequiresMatchingConfirmationName()
    {
        using var tmp = new TempWorkspace();
        var root = tmp.CreateWorkspaceFolder("待刪工作區");
        var ex = Assert.Throws<StudioException>(() => tmp.Session.DeleteWorkspace("錯誤名稱"));
        Assert.Contains("確認名稱", ex.Message);
        Assert.True(Directory.Exists(root));

        tmp.Session.DeleteWorkspace("待刪工作區");
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void LoadWorkspace_CorruptJson_Throws()
    {
        using var tmp = new TempWorkspace();
        var root = Path.Combine(tmp.Root, "壞工作區");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, StudioFormat.WorkspaceDescriptorFileName), "{broken");

        var ex = Assert.Throws<StudioException>(() => tmp.Session.LoadWorkspace(root));
        Assert.Contains("損毀", ex.Message);
    }

    [Fact]
    public void OpenAllProjects_TracksOpenedProjectsAndActiveSwitch()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder("多專案工作區");
        var first = tmp.Session.CreateProject("專案一");
        tmp.Session.CreateProject("專案二");
        tmp.Session.CloseAllProjects();

        var opened = tmp.Session.OpenAllProjectsInWorkspace();
        Assert.Equal(2, opened.Count);
        Assert.Equal(2, tmp.Session.OpenedProjects.Count);

        tmp.Session.SetActiveProjectById(first.Document.Id);
        Assert.Equal("專案一", tmp.Session.ActiveProject!.Document.Name);
    }

    [Fact]
    public void ListProjects_MarksMissingProject()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder("缺檔工作區");
        var project = tmp.Session.CreateProject("會消失的專案");
        tmp.Session.CloseAllProjects();
        Directory.Delete(project.RootPath, recursive: true);

        var list = tmp.Session.ListWorkspaceProjects();
        Assert.Contains(list, p => p.DisplayName == "會消失的專案" && p.IsMissing);
    }
}
