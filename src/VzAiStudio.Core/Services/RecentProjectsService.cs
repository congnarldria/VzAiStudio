using VzAiStudio.Core.Abstractions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 最近開啟專案清單。上限固定，開啟時會自動標註或移除失效項。
/// </summary>
public sealed class RecentProjectsService
{
    private readonly string _storePath;
    private readonly IClock _clock;

    public RecentProjectsService(string storeDirectory, IClock? clock = null)
    {
        if (string.IsNullOrWhiteSpace(storeDirectory))
            throw new ArgumentException("最近開啟紀錄目錄不可為空白。", nameof(storeDirectory));

        Directory.CreateDirectory(storeDirectory);
        _storePath = Path.Combine(storeDirectory, StudioFormat.RecentProjectsFileName);
        _clock = clock ?? new SystemClock();
    }

    public string StorePath => _storePath;

    /// <summary>
    /// 讀取清單。預設會移除資料夾已不存在的項目；若 keepMissing 為 true 則改為標註失聯。
    /// </summary>
    public IReadOnlyList<RecentProjectEntry> List(bool keepMissing = false)
    {
        var document = LoadOrCreate();
        bool changed = false;

        foreach (var item in document.Items)
        {
            bool missing = !Directory.Exists(item.Path) || !File.Exists(ProjectLayout.ProjectDescriptorPath(item.Path));
            if (item.IsMissing != missing)
            {
                item.IsMissing = missing;
                changed = true;
            }
        }

        if (!keepMissing)
        {
            int removed = document.Items.RemoveAll(i => i.IsMissing);
            if (removed > 0)
                changed = true;
        }

        if (changed)
            Save(document);

        return document.Items
            .OrderByDescending(i => i.LastOpenedUtc)
            .Take(StudioFormat.RecentProjectsLimit)
            .Select(Clone)
            .ToList();
    }

    public void Remember(string projectId, string name, string projectPath)
    {
        var document = LoadOrCreate();
        var fullPath = PathGuard.NormalizeRoot(projectPath, "專案");
        document.Items.RemoveAll(i =>
            PathGuard.PathEquals(i.Path, fullPath) ||
            (!string.IsNullOrWhiteSpace(projectId) && string.Equals(i.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)));

        document.Items.Insert(0, new RecentProjectEntry
        {
            ProjectId = projectId,
            Name = name,
            Path = fullPath,
            LastOpenedUtc = _clock.UtcNow,
            IsMissing = false
        });

        if (document.Items.Count > StudioFormat.RecentProjectsLimit)
            document.Items.RemoveRange(StudioFormat.RecentProjectsLimit, document.Items.Count - StudioFormat.RecentProjectsLimit);

        Save(document);
    }

    public void Remove(string projectPath)
    {
        var document = LoadOrCreate();
        var fullPath = PathGuard.NormalizeRoot(projectPath, "專案");
        document.Items.RemoveAll(i => PathGuard.PathEquals(i.Path, fullPath));
        Save(document);
    }

    public void UpdatePath(string oldPath, string newPath, string newName)
    {
        var document = LoadOrCreate();
        var oldFull = PathGuard.NormalizeRoot(oldPath, "專案");
        var newFull = PathGuard.NormalizeRoot(newPath, "專案");
        foreach (var item in document.Items.Where(i => PathGuard.PathEquals(i.Path, oldFull)))
        {
            item.Path = newFull;
            item.Name = newName;
            item.IsMissing = false;
        }

        Save(document);
    }

    private RecentProjectsDocument LoadOrCreate()
    {
        if (!File.Exists(_storePath))
        {
            return new RecentProjectsDocument
            {
                Format = StudioFormat.RecentProjectsFormatId,
                FormatVersion = StudioFormat.CurrentFormatVersion
            };
        }

        try
        {
            var document = JsonFileStore.Read<RecentProjectsDocument>(_storePath, "最近開啟清單");
            document.Items ??= new List<RecentProjectEntry>();
            return document;
        }
        catch
        {
            // 損毀時重建空清單，避免整個程式無法啟動。
            return new RecentProjectsDocument
            {
                Format = StudioFormat.RecentProjectsFormatId,
                FormatVersion = StudioFormat.CurrentFormatVersion
            };
        }
    }

    private void Save(RecentProjectsDocument document)
    {
        document.Format = StudioFormat.RecentProjectsFormatId;
        document.FormatVersion = StudioFormat.CurrentFormatVersion;
        JsonFileStore.Write(_storePath, document);
    }

    private static RecentProjectEntry Clone(RecentProjectEntry item) => new()
    {
        ProjectId = item.ProjectId,
        Name = item.Name,
        Path = item.Path,
        LastOpenedUtc = item.LastOpenedUtc,
        IsMissing = item.IsMissing
    };
}
