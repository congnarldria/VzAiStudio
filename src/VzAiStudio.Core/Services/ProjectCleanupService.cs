using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 專案體積清理。只刪除 cache/ 與 temp/ 內可重建的暫存檔，絕不碰影像、標注、模型、流程圖或版本快照。
/// </summary>
public sealed class ProjectCleanupService
{
    private static readonly HashSet<string> AllowedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        StudioFormat.CacheFolderName,
        StudioFormat.TempFolderName
    };

    public CleanupScanResult ScanRebuildableFiles(string projectRoot)
    {
        var root = PathGuard.NormalizeRoot(projectRoot, "專案");
        if (!Directory.Exists(root))
            throw new StudioException($"找不到專案資料夾：{root}");
        if (!File.Exists(ProjectLayout.ProjectDescriptorPath(root)))
            throw new StudioException($"此資料夾不是有效的 VzAiStudio 專案：{root}");

        var items = new List<CleanupScanItem>();
        long total = 0;
        foreach (var folderName in AllowedFolders)
        {
            var folder = Path.Combine(root, folderName);
            if (!Directory.Exists(folder))
                continue;
            foreach (var file in DirectorySize.EnumerateFilesSafe(folder))
            {
                PathGuard.EnsureInside(folder, file, "暫存檔");
                EnsureNotProtected(root, file);
                long size = 0;
                try { size = new FileInfo(file).Length; } catch { }
                total += size;
                items.Add(new CleanupScanItem
                {
                    RelativePath = Path.GetRelativePath(root, file).Replace('\\', '/'),
                    Bytes = size,
                    Kind = ClassifyTemp(file)
                });
            }
        }

        return new CleanupScanResult
        {
            Items = items,
            TotalBytes = total
        };
    }

    public CleanupResult CleanupRebuildableFiles(string projectRoot)
    {
        var root = PathGuard.NormalizeRoot(projectRoot, "專案");
        if (!Directory.Exists(root))
            throw new StudioException($"找不到專案資料夾：{root}");
        if (!File.Exists(ProjectLayout.ProjectDescriptorPath(root)))
            throw new StudioException($"此資料夾不是有效的 VzAiStudio 專案：{root}");

        int deleted = 0;
        long freed = 0;
        var deletedRelative = new List<string>();

        foreach (var folderName in AllowedFolders)
        {
            var folder = Path.Combine(root, folderName);
            if (!Directory.Exists(folder))
            {
                Directory.CreateDirectory(folder);
                continue;
            }

            PathGuard.EnsureInside(root, folder, "暫存目錄");

            foreach (var file in DirectorySize.EnumerateFilesSafe(folder).ToList())
            {
                PathGuard.EnsureInside(folder, file, "暫存檔");
                EnsureNotProtected(root, file);

                long size = 0;
                try { size = new FileInfo(file).Length; } catch { }

                try
                {
                    File.Delete(file);
                    deleted++;
                    freed += size;
                    deletedRelative.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
                }
                catch (Exception ex)
                {
                    throw new StudioException($"清理暫存檔失敗：{file}\n{ex.Message}", ex);
                }
            }

            RemoveEmptySubdirectories(folder);
        }

        return new CleanupResult
        {
            DeletedFileCount = deleted,
            FreedBytes = freed,
            DeletedRelativePaths = deletedRelative
        };
    }

    private static void EnsureNotProtected(string projectRoot, string filePath)
    {
        var relative = Path.GetRelativePath(projectRoot, filePath).Replace('\\', '/');
        var first = relative.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";

        if (!AllowedFolders.Contains(first))
            throw new StudioException($"清理程序拒絕刪除非暫存檔：{relative}");

        if (relative.StartsWith(StudioFormat.ImagesFolderName + "/", StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith(StudioFormat.LabelsFolderName + "/", StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith(StudioFormat.ViewsFolderName + "/", StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith(StudioFormat.ModelsFolderName + "/", StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith(StudioFormat.JudgmentsFolderName + "/", StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith(StudioFormat.ToolsFolderName + "/", StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith(StudioFormat.VersionsFolderName + "/", StringComparison.OrdinalIgnoreCase) ||
            relative.Equals(StudioFormat.ProjectDescriptorFileName, StringComparison.OrdinalIgnoreCase) ||
            relative.Equals(StudioFormat.TagCatalogFileName, StringComparison.OrdinalIgnoreCase) ||
            relative.Equals(StudioFormat.FlowFileName, StringComparison.OrdinalIgnoreCase) ||
            relative.Equals(StudioFormat.ThumbnailFileName, StringComparison.OrdinalIgnoreCase))
        {
            throw new StudioException($"清理程序拒絕刪除受保護檔案：{relative}");
        }
    }

    private static string ClassifyTemp(string file)
    {
        var name = Path.GetFileName(file);
        if (name.Contains("thumb", StringComparison.OrdinalIgnoreCase) ||
            file.Contains("thumb", StringComparison.OrdinalIgnoreCase))
            return "縮圖快取";
        if (name.Contains("render", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("preview", StringComparison.OrdinalIgnoreCase))
            return "暫存渲染圖";
        return "中斷殘檔／暫存";
    }

    private static void RemoveEmptySubdirectories(string folder)
    {
        foreach (var dir in Directory.GetDirectories(folder, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir, recursive: false);
            }
            catch
            {
                // 空白子目錄刪除失敗可忽略。
            }
        }
    }
}
