using System.Text.Json;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

/// <summary>預設專案目錄準備結果。</summary>
public sealed class DefaultProjectDirectoryResult
{
    /// <summary>實際使用的預設專案目錄（正常情況為執行檔旁的 Projects）。</summary>
    public required string Directory { get; init; }

    /// <summary>執行檔旁 Projects 的理想路徑。</summary>
    public required string PreferredDirectory { get; init; }

    /// <summary>是否因執行檔旁無法寫入而改用 %LOCALAPPDATA%\VzAiStudio\Projects。</summary>
    public bool UsedFallback { get; init; }

    /// <summary>本次是否新建了 Projects 資料夾。</summary>
    public bool CreatedDirectory { get; init; }

    /// <summary>本次是否把 Projects 初始化成新的預設工作區。</summary>
    public bool CreatedWorkspace { get; init; }

    /// <summary>是否已成功載入（或建立）預設工作區。</summary>
    public bool WorkspaceReady { get; init; }

    /// <summary>繁體中文警告（回退或失敗時提供，供 UI 如實顯示）；正常時為 null。</summary>
    public string? Warning { get; init; }
}

/// <summary>
/// 固定預設專案目錄：執行檔旁邊的 Projects 資料夾。
/// 新建、開啟、儲存專案與對話框預設位置都以此為準；啟動時會自動準備成「預設工作區」（不建立任何專案）。
/// </summary>
public static class DefaultProjectPaths
{
    public const string FolderName = "Projects";
    public const string DefaultWorkspaceName = "預設工作區";

    private static readonly object Gate = new();
    private static DefaultProjectDirectoryResult? _last;

    /// <summary>執行檔旁邊的 Projects 路徑。</summary>
    public static string PreferredDirectory => Path.Combine(AppContext.BaseDirectory, FolderName);

    /// <summary>執行檔旁無法寫入時的備援路徑：%LOCALAPPDATA%\VzAiStudio\Projects。</summary>
    public static string FallbackDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VzAiStudio", FolderName);

    /// <summary>最近一次準備結果（尚未準備時為 null）。</summary>
    public static DefaultProjectDirectoryResult? LastResult
    {
        get { lock (Gate) return _last; }
    }

    /// <summary>目前應使用的預設專案目錄（尚未準備時回傳執行檔旁 Projects）。</summary>
    public static string CurrentDirectory => LastResult?.Directory ?? PreferredDirectory;

    /// <summary>指定資料夾是否為預設專案目錄（路徑比較依作業系統規則）。</summary>
    public static bool IsDefaultDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            return PathGuard.PathEquals(PathGuard.NormalizeRoot(path, "資料夾"), PathGuard.NormalizeRoot(CurrentDirectory, "預設專案目錄"));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 確保預設專案目錄存在且可寫入。只有在確實無法寫入（權限不足、路徑被檔案佔用、磁碟錯誤）時才改用備援目錄。
    /// </summary>
    public static DefaultProjectDirectoryResult EnsureDefaultDirectory(
        string? preferredDirectory = null,
        string? fallbackDirectory = null,
        Action<string>? writeProbe = null)
    {
        var preferred = Path.GetFullPath(preferredDirectory ?? PreferredDirectory);
        var fallback = Path.GetFullPath(fallbackDirectory ?? FallbackDirectory);
        writeProbe ??= ProbeWritable;

        string? preferredError = null;
        try
        {
            bool created = !Directory.Exists(preferred);
            Directory.CreateDirectory(preferred);
            writeProbe(preferred);
            return new DefaultProjectDirectoryResult
            {
                Directory = preferred,
                PreferredDirectory = preferred,
                CreatedDirectory = created
            };
        }
        catch (Exception ex) when (IsAccessOrIoError(ex))
        {
            preferredError = ex.Message;
        }

        try
        {
            bool created = !Directory.Exists(fallback);
            Directory.CreateDirectory(fallback);
            writeProbe(fallback);
            return new DefaultProjectDirectoryResult
            {
                Directory = fallback,
                PreferredDirectory = preferred,
                UsedFallback = true,
                CreatedDirectory = created,
                Warning = $"執行檔旁的預設專案目錄無法寫入：{preferred}\n原因：{preferredError}\n已改用備援目錄：{fallback}"
            };
        }
        catch (Exception ex) when (IsAccessOrIoError(ex))
        {
            return new DefaultProjectDirectoryResult
            {
                Directory = preferred,
                PreferredDirectory = preferred,
                Warning = $"預設專案目錄無法寫入：{preferred}\n原因：{preferredError}\n備援目錄也無法使用：{fallback}\n原因：{ex.Message}"
            };
        }
    }

    /// <summary>
    /// 啟動時準備預設專案目錄並載入成工作區：
    /// 已有 workspace.vzws.json 就直接載入；沒有就建立「預設工作區」。不會建立任何專案，也不會開啟任何專案。
    /// 可重複呼叫（冪等）。
    /// </summary>
    public static DefaultProjectDirectoryResult PrepareDefaultWorkspace(
        StudioSession session,
        string? preferredDirectory = null,
        string? fallbackDirectory = null,
        Action<string>? writeProbe = null)
    {
        var dir = EnsureDefaultDirectory(preferredDirectory, fallbackDirectory, writeProbe);
        bool createdWorkspace = false;
        bool ready = false;
        string? warning = dir.Warning;

        if (warning is null || dir.UsedFallback)
        {
            try
            {
                var descriptor = ProjectLayout.WorkspaceDescriptorPath(dir.Directory);
                if (File.Exists(descriptor))
                {
                    session.LoadWorkspace(dir.Directory);
                    ready = true;
                }
                else if (File.Exists(ProjectLayout.ProjectDescriptorPath(dir.Directory)))
                {
                    warning = Append(warning, $"預設專案目錄本身是一個專案資料夾，無法作為工作區：{dir.Directory}");
                }
                else
                {
                    session.CreateWorkspace(dir.Directory, DefaultWorkspaceName);
                    createdWorkspace = true;
                    ready = true;
                }
            }
            catch (Exception ex)
            {
                warning = Append(warning, $"無法準備預設工作區：{dir.Directory}\n原因：{ex.Message}");
            }
        }

        var result = new DefaultProjectDirectoryResult
        {
            Directory = dir.Directory,
            PreferredDirectory = dir.PreferredDirectory,
            UsedFallback = dir.UsedFallback,
            CreatedDirectory = dir.CreatedDirectory,
            CreatedWorkspace = createdWorkspace,
            WorkspaceReady = ready,
            Warning = warning
        };
        lock (Gate) _last = result;
        return result;
    }

    /// <summary>
    /// 確保目前已載入某個工作區；若尚未載入，改用預設專案目錄作為工作區。成功回傳 null，失敗回傳繁中錯誤。
    /// </summary>
    public static string? EnsureWorkspaceLoaded(StudioSession session)
    {
        if (session.WorkspaceRoot is not null && session.Workspace is not null)
            return null;

        var result = PrepareDefaultWorkspace(session);
        if (result.WorkspaceReady)
            return null;
        return result.Warning ?? $"無法載入預設專案目錄：{result.Directory}";
    }

    /// <summary>列出預設專案目錄底下真實存在的專案資料夾（含 project.vzproj.json），不建立任何東西。</summary>
    public static IReadOnlyList<RecentProjectEntry> ListProjectsInDefaultDirectory(string directory)
    {
        var list = new List<RecentProjectEntry>();
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return list;

        IEnumerable<string> dirs;
        try { dirs = Directory.GetDirectories(directory); }
        catch { return list; }

        foreach (var dir in dirs.OrderBy(d => d, PathGuard.PathComparer))
        {
            var descriptor = ProjectLayout.ProjectDescriptorPath(dir);
            if (!File.Exists(descriptor))
                continue;

            string name = Path.GetFileName(dir);
            string id = "";
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(descriptor));
                if ((doc.RootElement.TryGetProperty("name", out var n) || doc.RootElement.TryGetProperty("Name", out n)) &&
                    n.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString()))
                    name = n.GetString()!;
                if ((doc.RootElement.TryGetProperty("id", out var i) || doc.RootElement.TryGetProperty("Id", out i)) &&
                    i.ValueKind == JsonValueKind.String)
                    id = i.GetString() ?? "";
            }
            catch
            {
                // 描述檔損毀時仍列出資料夾名稱，開啟時再由專案服務如實回報錯誤。
            }

            DateTimeOffset modified;
            try { modified = new DateTimeOffset(Directory.GetLastWriteTimeUtc(dir), TimeSpan.Zero); }
            catch { modified = DateTimeOffset.MinValue; }

            list.Add(new RecentProjectEntry
            {
                ProjectId = id,
                Name = name,
                Path = PathGuard.NormalizeRoot(dir, "專案"),
                LastOpenedUtc = modified,
                IsMissing = false
            });
        }

        return list;
    }

    /// <summary>
    /// 合併最近開啟清單與預設專案目錄內的真實專案：最近開啟的排前面，其餘依資料夾修改時間新到舊排在後面，依完整路徑去重。
    /// </summary>
    public static IReadOnlyList<RecentProjectEntry> MergeRecentWithDefaultDirectory(
        IEnumerable<RecentProjectEntry> recent,
        string defaultDirectory)
    {
        var merged = new List<RecentProjectEntry>();
        var seen = new HashSet<string>(PathGuard.PathComparer);

        foreach (var item in recent)
        {
            var key = SafeNormalize(item.Path);
            if (seen.Add(key))
                merged.Add(item);
        }

        foreach (var item in ListProjectsInDefaultDirectory(defaultDirectory).OrderByDescending(p => p.LastOpenedUtc))
        {
            if (seen.Add(SafeNormalize(item.Path)))
                merged.Add(item);
        }

        return merged;
    }

    private static string SafeNormalize(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch { return path; }
    }

    private static string Append(string? existing, string next) =>
        string.IsNullOrWhiteSpace(existing) ? next : existing + "\n" + next;

    private static bool IsAccessOrIoError(Exception ex) =>
        ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or NotSupportedException;

    /// <summary>實際寫入並刪除一個暫存探測檔，確認資料夾可寫。</summary>
    private static void ProbeWritable(string directory)
    {
        var probe = Path.Combine(directory, ".vz-write-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                fs.WriteByte(0x56);
        }
        finally
        {
            try { if (File.Exists(probe)) File.Delete(probe); } catch { /* 探測檔刪除失敗不影響啟動 */ }
        }
    }
}
