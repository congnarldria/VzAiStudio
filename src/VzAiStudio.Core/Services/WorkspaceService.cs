using VzAiStudio.Core.Abstractions;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 工作區資料夾的建立、載入、重新命名、另存、刪除與專案清單維護。
/// </summary>
public sealed class WorkspaceService
{
    private readonly IClock _clock;
    private readonly ProjectService _projects;

    public WorkspaceService(IClock? clock = null)
    {
        _clock = clock ?? new SystemClock();
        _projects = new ProjectService(_clock);
    }

    public WorkspaceDocument Create(string workspaceRoot, string displayName)
    {
        var name = NameRules.ValidateDisplayName(displayName, "工作區");
        var root = PathGuard.NormalizeRoot(workspaceRoot, "工作區");

        if (File.Exists(ProjectLayout.WorkspaceDescriptorPath(root)))
            throw new StudioException($"此資料夾已是工作區：{root}");
        if (File.Exists(ProjectLayout.ProjectDescriptorPath(root)))
            throw new StudioException($"此資料夾是專案，不能直接當成工作區：{root}");

        Directory.CreateDirectory(root);

        var now = _clock.UtcNow;
        var document = new WorkspaceDocument
        {
            Format = StudioFormat.WorkspaceFormatId,
            FormatVersion = StudioFormat.CurrentFormatVersion,
            Id = Guid.NewGuid().ToString("N"),
            Name = name,
            CreatedUtc = now,
            ModifiedUtc = now
        };

        Save(root, document);
        SaveSettings(root, new WorkspaceSettingsDocument
        {
            Format = StudioFormat.WorkspaceSettingsFormatId,
            FormatVersion = StudioFormat.CurrentFormatVersion
        });
        return document;
    }

    public WorkspaceDocument Load(string workspaceRoot)
    {
        var root = RequireWorkspaceRoot(workspaceRoot);
        var path = ProjectLayout.WorkspaceDescriptorPath(root);
        var document = JsonFileStore.Read<WorkspaceDocument>(path, "工作區描述檔");
        ProjectLayout.ValidateWorkspaceDocument(document, path);
        ScanAndSyncProjects(root, document);
        return document;
    }

    public WorkspaceSettingsDocument LoadSettings(string workspaceRoot)
    {
        var path = ProjectLayout.WorkspaceSettingsPath(workspaceRoot);
        if (!File.Exists(path))
        {
            var created = new WorkspaceSettingsDocument
            {
                Format = StudioFormat.WorkspaceSettingsFormatId,
                FormatVersion = StudioFormat.CurrentFormatVersion
            };
            SaveSettings(workspaceRoot, created);
            return created;
        }

        try
        {
            var settings = JsonFileStore.Read<WorkspaceSettingsDocument>(path, "工作區設定");
            settings.OpenedProjectIds ??= new List<string>();
            return settings;
        }
        catch (StudioException)
        {
            var fallback = new WorkspaceSettingsDocument
            {
                Format = StudioFormat.WorkspaceSettingsFormatId,
                FormatVersion = StudioFormat.CurrentFormatVersion
            };
            SaveSettings(workspaceRoot, fallback);
            return fallback;
        }
    }

    public void Save(string workspaceRoot, WorkspaceDocument document)
    {
        document.ModifiedUtc = _clock.UtcNow;
        JsonFileStore.Write(ProjectLayout.WorkspaceDescriptorPath(workspaceRoot), document);
    }

    public void SaveSettings(string workspaceRoot, WorkspaceSettingsDocument settings)
    {
        JsonFileStore.Write(ProjectLayout.WorkspaceSettingsPath(workspaceRoot), settings);
    }

    public void Rename(string workspaceRoot, WorkspaceDocument document, string newDisplayName)
    {
        document.Name = NameRules.ValidateDisplayName(newDisplayName, "工作區");
        Save(workspaceRoot, document);
    }

    /// <summary>
    /// 將工作區完整複製到新資料夾，並寫入新的工作區識別碼與名稱。
    /// cache/ 與 temp/ 只保留空目錄，避免把暫存垃圾一起複製。
    /// </summary>
    public string SaveAs(string sourceWorkspaceRoot, string destinationParent, string newDisplayName)
    {
        var sourceRoot = RequireWorkspaceRoot(sourceWorkspaceRoot);
        var name = NameRules.ValidateDisplayName(newDisplayName, "工作區");
        var parent = PathGuard.NormalizeRoot(destinationParent, "另存目標父目錄");
        Directory.CreateDirectory(parent);

        var destRoot = Path.Combine(parent, NameRules.ToFolderName(name));
        if (Directory.Exists(destRoot) || File.Exists(destRoot))
            throw new StudioException($"另存失敗，目標資料夾已存在：{destRoot}");
        if (PathGuard.IsInside(sourceRoot, destRoot))
            throw new StudioException("另存目標不可位於來源工作區內部。");

        ProjectLayout.CopyDirectory(sourceRoot, destRoot, skipDirectory: folderName =>
            folderName.Equals(StudioFormat.CacheFolderName, StringComparison.OrdinalIgnoreCase) ||
            folderName.Equals(StudioFormat.TempFolderName, StringComparison.OrdinalIgnoreCase));

        var document = Load(destRoot);
        document.Id = Guid.NewGuid().ToString("N");
        document.Name = name;
        document.CreatedUtc = _clock.UtcNow;
        Save(destRoot, document);
        return destRoot;
    }

    public void Delete(string workspaceRoot, string confirmationName)
    {
        var root = RequireWorkspaceRoot(workspaceRoot);
        var document = Load(root);
        if (!string.Equals(document.Name, confirmationName?.Trim(), StringComparison.Ordinal))
            throw new StudioException("刪除確認名稱與工作區名稱不符，已取消刪除。");

        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (Exception ex)
        {
            throw new StudioException($"刪除工作區失敗：{root}\n{ex.Message}", ex);
        }
    }

    public WorkspaceInfo GetInfo(string workspaceRoot)
    {
        var root = RequireWorkspaceRoot(workspaceRoot);
        var document = Load(root);
        var projects = ListProjects(root, document);
        return new WorkspaceInfo
        {
            Id = document.Id,
            Name = document.Name,
            RootPath = root,
            CreatedUtc = document.CreatedUtc,
            ModifiedUtc = document.ModifiedUtc,
            ProjectCount = projects.Count,
            TotalBytes = DirectorySize.ComputeBytes(root),
            Projects = projects
        };
    }

    public IReadOnlyList<WorkspaceProjectListItem> ListProjects(string workspaceRoot, WorkspaceDocument? document = null)
    {
        var root = RequireWorkspaceRoot(workspaceRoot);
        document ??= Load(root);
        var items = new List<WorkspaceProjectListItem>();

        foreach (var projectRef in document.Projects)
        {
            string fullPath;
            try
            {
                fullPath = PathGuard.ResolveInside(root, projectRef.RelativePath, "專案相對路徑");
            }
            catch (StudioException ex)
            {
                items.Add(new WorkspaceProjectListItem
                {
                    Id = projectRef.Id,
                    DisplayName = projectRef.DisplayName,
                    RelativePath = projectRef.RelativePath,
                    FullPath = projectRef.RelativePath,
                    IsMissing = true,
                    DescriptorCorrupt = true,
                    Error = ex.Message
                });
                continue;
            }

            bool missing = !Directory.Exists(fullPath) || !File.Exists(ProjectLayout.ProjectDescriptorPath(fullPath));
            bool corrupt = false;
            string? error = null;
            string display = projectRef.DisplayName;

            if (!missing)
            {
                try
                {
                    var project = _projects.LoadDocument(fullPath);
                    display = project.Name;
                    projectRef.DisplayName = project.Name;
                    projectRef.Id = project.Id;
                }
                catch (StudioException ex)
                {
                    corrupt = true;
                    error = ex.Message;
                }
            }
            else
            {
                error = $"找不到專案：{fullPath}";
            }

            items.Add(new WorkspaceProjectListItem
            {
                Id = projectRef.Id,
                DisplayName = display,
                RelativePath = projectRef.RelativePath,
                FullPath = fullPath,
                IsMissing = missing,
                DescriptorCorrupt = corrupt,
                Error = error
            });
        }

        return items;
    }

    public void RegisterProject(string workspaceRoot, WorkspaceDocument document, OpenProjectState project)
    {
        var relative = Path.GetRelativePath(workspaceRoot, project.RootPath).Replace('\\', '/');
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new StudioException("專案必須位於工作區資料夾內，才能登錄到工作區清單。");

        PathGuard.ResolveInside(workspaceRoot, relative, "專案相對路徑");

        var existing = document.Projects.FirstOrDefault(p =>
            string.Equals(p.Id, project.Document.Id, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.RelativePath.Replace('\\', '/'), relative, StringComparison.OrdinalIgnoreCase));

        if (existing is null)
        {
            document.Projects.Add(new WorkspaceProjectRef
            {
                Id = project.Document.Id,
                RelativePath = relative,
                DisplayName = project.Document.Name
            });
        }
        else
        {
            existing.Id = project.Document.Id;
            existing.RelativePath = relative;
            existing.DisplayName = project.Document.Name;
        }

        Save(workspaceRoot, document);
    }

    public void UnregisterProject(string workspaceRoot, WorkspaceDocument document, string projectId)
    {
        document.Projects.RemoveAll(p => string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase));
        Save(workspaceRoot, document);
    }

    public OpenProjectState CreateProjectInWorkspace(string workspaceRoot, WorkspaceDocument document, string projectName, string? notes = null)
    {
        var project = _projects.Create(workspaceRoot, projectName, notes);
        RegisterProject(workspaceRoot, document, project);
        return project;
    }

    /// <summary>
    /// 掃描工作區子資料夾，把尚未登錄但含有專案描述檔的目錄補進清單。
    /// </summary>
    public void ScanAndSyncProjects(string workspaceRoot, WorkspaceDocument document)
    {
        var known = new HashSet<string>(
            document.Projects.Select(p => p.RelativePath.Replace('\\', '/')),
            StringComparer.OrdinalIgnoreCase);

        foreach (var dir in Directory.GetDirectories(workspaceRoot))
        {
            var descriptor = ProjectLayout.ProjectDescriptorPath(dir);
            if (!File.Exists(descriptor))
                continue;

            var relative = Path.GetFileName(dir);
            if (known.Contains(relative))
                continue;

            try
            {
                var project = _projects.LoadDocument(dir);
                document.Projects.Add(new WorkspaceProjectRef
                {
                    Id = project.Id,
                    RelativePath = relative,
                    DisplayName = project.Name
                });
                known.Add(relative);
            }
            catch (StudioException)
            {
                document.Projects.Add(new WorkspaceProjectRef
                {
                    Id = "",
                    RelativePath = relative,
                    DisplayName = relative
                });
                known.Add(relative);
            }
        }

        Save(workspaceRoot, document);
    }

    private static string RequireWorkspaceRoot(string workspaceRoot)
    {
        var root = PathGuard.NormalizeRoot(workspaceRoot, "工作區");
        if (!Directory.Exists(root))
            throw new StudioException($"找不到工作區資料夾：{root}");
        if (!File.Exists(ProjectLayout.WorkspaceDescriptorPath(root)))
            throw new StudioException($"此資料夾不是有效的 VzAiStudio 工作區（缺少 {StudioFormat.WorkspaceDescriptorFileName}）：{root}");
        return root;
    }
}
