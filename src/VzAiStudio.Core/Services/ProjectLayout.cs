using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 專案與工作區目錄配置輔助。
/// </summary>
internal static class ProjectLayout
{
    public static string WorkspaceDescriptorPath(string workspaceRoot) =>
        Path.Combine(workspaceRoot, StudioFormat.WorkspaceDescriptorFileName);

    public static string WorkspaceSettingsPath(string workspaceRoot) =>
        Path.Combine(workspaceRoot, StudioFormat.WorkspaceSettingsFileName);

    public static string ProjectDescriptorPath(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.ProjectDescriptorFileName);

    public static string CatalogPath(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.ImagesFolderName, StudioFormat.ImageCatalogFileName);

    public static string TagCatalogPath(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.TagCatalogFileName);

    public static string FlowPath(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.FlowFileName);

    public static string VersionFlowPath(string projectRoot, string versionId) =>
        Path.Combine(VersionDir(projectRoot, versionId), StudioFormat.VersionFlowFileName);

    public static string VersionTagCatalogPath(string projectRoot, string versionId) =>
        Path.Combine(VersionDir(projectRoot, versionId), StudioFormat.VersionTagCatalogFileName);

    public static string ImagesDir(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.ImagesFolderName);

    public static string LabelsDir(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.LabelsFolderName);

    public static string ViewsDir(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.ViewsFolderName);

    public static string ModelsDir(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.ModelsFolderName);

    public static string VersionModelsDir(string projectRoot, string versionId) =>
        Path.Combine(VersionDir(projectRoot, versionId), StudioFormat.VersionModelsFolderName);

    public static string VersionViewsDir(string projectRoot, string versionId) =>
        Path.Combine(VersionDir(projectRoot, versionId), StudioFormat.ViewsFolderName);

    public static string VersionsDir(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.VersionsFolderName);

    public static string BlobsDir(string projectRoot) =>
        Path.Combine(VersionsDir(projectRoot), StudioFormat.VersionBlobsFolderName);

    public static string CacheDir(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.CacheFolderName);

    public static string TempDir(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.TempFolderName);

    public static string ThumbnailPath(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.ThumbnailFileName);

    public static string PendingRollbackPath(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.PendingRollbackFileName);

    public static string VersionDir(string projectRoot, string versionId) =>
        PathGuard.ResolveInside(VersionsDir(projectRoot), versionId, "版本識別碼");

    public static string VersionDescriptorPath(string projectRoot, string versionId) =>
        Path.Combine(VersionDir(projectRoot, versionId), StudioFormat.VersionDescriptorFileName);

    public static string BlobPath(string projectRoot, string contentHash)
    {
        if (string.IsNullOrWhiteSpace(contentHash) || contentHash.Length < 4)
            throw new Exceptions.StudioException("影像內容雜湊無效，無法定位版本 blob。");

        var prefix = contentHash[..2];
        return PathGuard.ResolveInside(BlobsDir(projectRoot), Path.Combine(prefix, contentHash), "版本 blob");
    }

    public static void EnsureProjectFolders(string projectRoot)
    {
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(ImagesDir(projectRoot));
        Directory.CreateDirectory(LabelsDir(projectRoot));
        Directory.CreateDirectory(ViewsDir(projectRoot));
        Directory.CreateDirectory(ModelsDir(projectRoot));
        Directory.CreateDirectory(Path.Combine(projectRoot, StudioFormat.JudgmentsFolderName));
        Directory.CreateDirectory(Path.Combine(projectRoot, StudioFormat.ToolsFolderName));
        Directory.CreateDirectory(VersionsDir(projectRoot));
        Directory.CreateDirectory(BlobsDir(projectRoot));
        Directory.CreateDirectory(CacheDir(projectRoot));
        Directory.CreateDirectory(TempDir(projectRoot));
    }

    public static void ValidateWorkspaceDocument(WorkspaceDocument document, string path)
    {
        if (!string.Equals(document.Format, StudioFormat.WorkspaceFormatId, StringComparison.OrdinalIgnoreCase))
            throw new Exceptions.StudioException($"工作區描述檔格式不符：{path}");
        if (string.IsNullOrWhiteSpace(document.Id) || string.IsNullOrWhiteSpace(document.Name))
            throw new Exceptions.StudioException($"工作區描述檔缺少必要欄位：{path}");
        document.Projects ??= new List<WorkspaceProjectRef>();
    }

    public static void ValidateProjectDocument(ProjectDocument document, string path)
    {
        if (!string.Equals(document.Format, StudioFormat.ProjectFormatId, StringComparison.OrdinalIgnoreCase))
            throw new Exceptions.StudioException($"專案描述檔格式不符：{path}");
        if (string.IsNullOrWhiteSpace(document.Id) || string.IsNullOrWhiteSpace(document.Name))
            throw new Exceptions.StudioException($"專案描述檔缺少必要欄位：{path}");
        document.Notes ??= "";
        document.FolderName ??= "";
        document.ThumbnailRelativePath ??= StudioFormat.ThumbnailFileName;
    }

    public static void ValidateCatalog(ImageCatalogDocument catalog, string path)
    {
        if (!string.Equals(catalog.Format, StudioFormat.ImageCatalogFormatId, StringComparison.OrdinalIgnoreCase))
            throw new Exceptions.StudioException($"影像清單格式不符：{path}");
        catalog.Images ??= new List<ProjectImageRecord>();
        CatalogNormalizer.NormalizeCatalog(catalog);
    }

    public static void CopyDirectory(string sourceDir, string destDir, Func<string, bool>? skipDirectory = null)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
        }

        foreach (var child in Directory.GetDirectories(sourceDir))
        {
            var name = Path.GetFileName(child);
            if (skipDirectory is not null && skipDirectory(name))
            {
                Directory.CreateDirectory(Path.Combine(destDir, name));
                continue;
            }

            CopyDirectory(child, Path.Combine(destDir, name), skipDirectory);
        }
    }
}
