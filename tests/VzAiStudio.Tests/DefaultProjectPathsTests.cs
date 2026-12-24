using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 固定預設專案目錄（執行檔旁 Projects）的建立、工作區初始化、權限回退與最近開啟合併測試。
/// 全部使用系統暫存目錄，不會碰到實際的 Projects 資料夾。
/// </summary>
public sealed class DefaultProjectPathsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", "DefaultProjects-" + Guid.NewGuid().ToString("N"));

    public DefaultProjectPathsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* 測試結束清理失敗不影響結果 */ }
    }

    private StudioSession NewSession() => new(Path.Combine(_root, "_settings-" + Guid.NewGuid().ToString("N")));

    [Fact]
    public void 預設目錄位於執行檔旁邊的Projects()
    {
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "Projects"), DefaultProjectPaths.PreferredDirectory);
    }

    [Fact]
    public void 自動建立預設目錄並初始化成預設工作區_不建立任何專案()
    {
        var preferred = Path.Combine(_root, "exe", "Projects");
        var session = NewSession();

        var result = DefaultProjectPaths.PrepareDefaultWorkspace(session, preferred, Path.Combine(_root, "fallback"));

        Assert.True(Directory.Exists(preferred));
        Assert.True(result.CreatedDirectory);
        Assert.True(result.CreatedWorkspace);
        Assert.True(result.WorkspaceReady);
        Assert.False(result.UsedFallback);
        Assert.Null(result.Warning);
        Assert.Equal(Path.GetFullPath(preferred), result.Directory);
        Assert.True(File.Exists(Path.Combine(preferred, StudioFormat.WorkspaceDescriptorFileName)));
        Assert.Equal(DefaultProjectPaths.DefaultWorkspaceName, session.Workspace!.Name);
        Assert.Equal(Path.GetFullPath(preferred), session.WorkspaceRoot);
        Assert.Empty(session.ListWorkspaceProjects());
        Assert.Empty(Directory.GetDirectories(preferred));
        Assert.Null(session.ActiveProject);
        Assert.Empty(Directory.GetFiles(preferred, ".vz-write-probe-*"));
    }

    [Fact]
    public void 重複準備具冪等性_沿用既有工作區且不新增專案()
    {
        var preferred = Path.Combine(_root, "exe", "Projects");
        var session = NewSession();

        var first = DefaultProjectPaths.PrepareDefaultWorkspace(session, preferred, Path.Combine(_root, "fallback"));
        var id1 = session.Workspace!.Id;
        session.CreateProject("真實測試專案");

        var session2 = NewSession();
        var second = DefaultProjectPaths.PrepareDefaultWorkspace(session2, preferred, Path.Combine(_root, "fallback"));

        Assert.True(first.CreatedWorkspace);
        Assert.False(second.CreatedWorkspace);
        Assert.False(second.CreatedDirectory);
        Assert.True(second.WorkspaceReady);
        Assert.Equal(id1, session2.Workspace!.Id);
        Assert.Single(session2.ListWorkspaceProjects());
        Assert.Null(session2.ActiveProject);
    }

    [Fact]
    public void 執行檔旁無法寫入時安全回退到備援目錄並回傳繁中警告()
    {
        var preferred = Path.Combine(_root, "readonly-exe", "Projects");
        var fallback = Path.Combine(_root, "localappdata", "VzAiStudio", "Projects");

        var result = DefaultProjectPaths.EnsureDefaultDirectory(preferred, fallback, dir =>
        {
            if (Path.GetFullPath(dir) == Path.GetFullPath(preferred))
                throw new UnauthorizedAccessException("模擬沒有寫入權限");
        });

        Assert.True(result.UsedFallback);
        Assert.Equal(Path.GetFullPath(fallback), result.Directory);
        Assert.NotNull(result.Warning);
        Assert.Contains("無法寫入", result.Warning);
        Assert.Contains("備援目錄", result.Warning);
    }

    [Fact]
    public void 預設路徑被同名檔案佔用時也會回退()
    {
        var exe = Path.Combine(_root, "exe-file");
        Directory.CreateDirectory(exe);
        var preferred = Path.Combine(exe, "Projects");
        File.WriteAllText(preferred, "這是檔案，不是資料夾");
        var fallback = Path.Combine(_root, "fallback-file");

        var result = DefaultProjectPaths.EnsureDefaultDirectory(preferred, fallback);

        Assert.True(result.UsedFallback);
        Assert.Equal(Path.GetFullPath(fallback), result.Directory);
        Assert.True(Directory.Exists(fallback));
    }

    [Fact]
    public void 兩邊都無法寫入時不丟例外並回報警告()
    {
        var preferred = Path.Combine(_root, "p");
        var fallback = Path.Combine(_root, "f");

        var result = DefaultProjectPaths.PrepareDefaultWorkspace(NewSession(), preferred, fallback,
            _ => throw new IOException("模擬磁碟錯誤"));

        Assert.False(result.WorkspaceReady);
        Assert.NotNull(result.Warning);
        Assert.Contains("備援目錄也無法使用", result.Warning);
    }

    [Fact]
    public void 合併最近開啟與預設目錄內真實專案_依完整路徑去重()
    {
        var preferred = Path.Combine(_root, "exe", "Projects");
        var session = NewSession();
        DefaultProjectPaths.PrepareDefaultWorkspace(session, preferred, Path.Combine(_root, "fallback"));
        var inside = session.CreateProject("目錄內專案").RootPath;
        session.CreateProject("只在目錄內未開啟過");

        var otherWs = Path.Combine(_root, "其他工作區");
        session.CreateWorkspace(otherWs, "其他工作區");
        var outside = session.CreateProject("外部專案").RootPath;

        // 放一個沒有專案描述檔的普通資料夾，不應被當成專案列出。
        Directory.CreateDirectory(Path.Combine(preferred, "普通資料夾"));

        var recent = new List<RecentProjectEntry>
        {
            new() { Name = "外部專案", Path = outside, LastOpenedUtc = DateTimeOffset.UtcNow },
            new() { Name = "目錄內專案", Path = inside + Path.DirectorySeparatorChar, LastOpenedUtc = DateTimeOffset.UtcNow.AddMinutes(-1) }
        };

        var merged = DefaultProjectPaths.MergeRecentWithDefaultDirectory(recent, preferred);
        var names = merged.Select(m => m.Name).ToList();

        Assert.Equal(3, merged.Count);
        Assert.Equal("外部專案", names[0]);
        Assert.Equal("目錄內專案", names[1]);
        Assert.Contains("只在目錄內未開啟過", names);
        Assert.DoesNotContain("普通資料夾", names);

        // 外部專案從最近移除後就不再出現；目錄內專案即使不在最近清單也仍會列出。
        var merged2 = DefaultProjectPaths.MergeRecentWithDefaultDirectory(Array.Empty<RecentProjectEntry>(), preferred);
        Assert.Equal(2, merged2.Count);
        Assert.DoesNotContain(merged2, m => m.Name == "外部專案");
    }

    [Fact]
    public void 預設目錄不存在時合併只回傳最近開啟()
    {
        var recent = new List<RecentProjectEntry> { new() { Name = "A", Path = Path.Combine(_root, "A") } };
        var merged = DefaultProjectPaths.MergeRecentWithDefaultDirectory(recent, Path.Combine(_root, "不存在"));
        Assert.Single(merged);
    }
}
