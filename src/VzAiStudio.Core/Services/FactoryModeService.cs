using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Factory;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 工廠模式資料。驗證專用，禁止標注。影像獨立存放於 factory/。
/// </summary>
public sealed class FactoryModeService
{
    public const string FolderName = "factory";
    public const string CatalogFileName = "catalog.json";
    public const string ResultFileName = "results.json";

    public static string Root(string projectRoot) => Path.Combine(projectRoot, FolderName);
    public static string ImagesDir(string projectRoot) => Path.Combine(Root(projectRoot), "images");
    public static string CatalogPath(string projectRoot) => Path.Combine(Root(projectRoot), CatalogFileName);
    public static string ResultPath(string projectRoot) => Path.Combine(Root(projectRoot), ResultFileName);

    public FactoryCatalogDocument LoadCatalog(string projectRoot)
    {
        EnsureFolders(projectRoot);
        var path = CatalogPath(projectRoot);
        if (!File.Exists(path))
            return new FactoryCatalogDocument();
        var doc = JsonFileStore.Read<FactoryCatalogDocument>(path, "工廠模式清單");
        doc.Images ??= new List<FactoryImageRecord>();
        return doc;
    }

    public void SaveCatalog(string projectRoot, FactoryCatalogDocument document)
    {
        EnsureFolders(projectRoot);
        JsonFileStore.Write(CatalogPath(projectRoot), document);
    }

    public FactoryResultDocument LoadResults(string projectRoot)
    {
        EnsureFolders(projectRoot);
        var path = ResultPath(projectRoot);
        if (!File.Exists(path))
            return new FactoryResultDocument();
        var doc = JsonFileStore.Read<FactoryResultDocument>(path, "工廠模式結果");
        doc.Results ??= new List<FactoryImageResult>();
        return doc;
    }

    public void SaveResults(string projectRoot, FactoryResultDocument document)
    {
        EnsureFolders(projectRoot);
        JsonFileStore.Write(ResultPath(projectRoot), document);
    }

    public List<FactoryImageRecord> ImportLocalFiles(
        OpenProjectState project,
        IEnumerable<string> sourcePaths,
        IEnumerable<string>? tagIds = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        var catalog = LoadCatalog(project.RootPath);
        var imported = new List<FactoryImageRecord>();
        foreach (var source in sourcePaths)
        {
            if (!File.Exists(source) || !SupportedImageFormats.IsSupportedFile(source))
                continue;
            var record = CopyIntoFactory(project.RootPath, catalog, source, Path.GetFileName(source), null);
            ApplyTags(record, tagIds);
            imported.Add(record);
        }

        SaveCatalog(project.RootPath, catalog);
        return imported;
    }

    public List<FactoryImageRecord> ImportFromRegularInput(
        OpenProjectState project,
        IEnumerable<string> imageIds,
        IEnumerable<string>? tagIds = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        var catalog = LoadCatalog(project.RootPath);
        var imported = new List<FactoryImageRecord>();
        foreach (var imageId in imageIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var src = project.Catalog.Images.FirstOrDefault(i =>
                string.Equals(i.Id, imageId, StringComparison.OrdinalIgnoreCase));
            if (src is null)
                continue;
            var full = Path.Combine(project.RootPath, src.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full))
                continue;
            var record = CopyIntoFactory(project.RootPath, catalog, full, src.FileName, src.Id);
            record.Width = src.Width;
            record.Height = src.Height;
            record.TagIds = src.TagIds.ToList();
            ApplyTags(record, tagIds);
            imported.Add(record);
        }

        SaveCatalog(project.RootPath, catalog);
        return imported;
    }

    public void ApplyBatchTags(string projectRoot, IEnumerable<string> factoryImageIds, IEnumerable<string> tagIds)
    {
        var catalog = LoadCatalog(projectRoot);
        var ids = factoryImageIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var image in catalog.Images.Where(i => ids.Contains(i.Id)))
            ApplyTags(image, tagIds);
        SaveCatalog(projectRoot, catalog);
    }

    public void SaveImageResult(string projectRoot, FactoryImageResult result)
    {
        var results = LoadResults(projectRoot);
        results.Results.RemoveAll(r =>
            string.Equals(r.ImageId, result.ImageId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.NodeId, result.NodeId, StringComparison.OrdinalIgnoreCase));
        results.Results.Add(result);
        SaveResults(projectRoot, results);

        var catalog = LoadCatalog(projectRoot);
        var image = catalog.Images.FirstOrDefault(i => string.Equals(i.Id, result.ImageId, StringComparison.OrdinalIgnoreCase));
        if (image is not null)
        {
            image.Inferred = result.Success;
            image.PredictedClass = result.PredictedClass;
            image.PredictedOk = result.PredictedOk;
            image.DetectCount = result.Items.Count;
            image.MaxScore = result.Items.Count == 0 ? 0 : result.Items.Max(i => i.Score);
            image.TotalArea = result.Items.Sum(i => i.Area);
            SaveCatalog(projectRoot, catalog);
        }
    }

    public ProjectImageRecord AddBackToRegularInput(OpenProjectState project, string factoryImageId, ImageImportService imports)
    {
        var catalog = LoadCatalog(project.RootPath);
        var factory = catalog.Images.FirstOrDefault(i => string.Equals(i.Id, factoryImageId, StringComparison.OrdinalIgnoreCase))
            ?? throw new StudioException("找不到工廠模式影像。");
        var full = Path.Combine(project.RootPath, factory.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(full))
            throw new StudioException($"工廠模式影像檔遺失：{factory.FileName}");
        var imported = imports.ImportFiles(project, [full], ImportConflictPolicy.Rename);
        var added = imported.ImportedImages.FirstOrDefault()
            ?? project.Catalog.Images.FirstOrDefault(i => string.Equals(i.FileName, factory.FileName, StringComparison.OrdinalIgnoreCase))
            ?? throw new StudioException("無法把工廠模式影像加回常規模式 Input 節點。");
        return added;
    }

    public static void EnsureNotAnnotating(bool factoryMode)
    {
        if (factoryMode)
            throw new StudioException("工廠模式是驗證專用，禁止標注。請切回常規模式後再標注。");
    }

    public static IReadOnlyList<FlowNodeRecord> ResolveInferNodes(FlowDocument flow, FactoryInferScope scope, string? branchNodeId)
    {
        var tools = flow.Nodes.Where(n =>
            n.Enabled &&
            !string.Equals(n.TypeId, ToolRegistry.InputTypeId, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(n.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (scope == FactoryInferScope.Global)
            return tools;
        if (string.IsNullOrWhiteSpace(branchNodeId))
            throw new StudioException("分支推理需要指定一個模組。");
        var node = tools.FirstOrDefault(n => string.Equals(n.Id, branchNodeId, StringComparison.OrdinalIgnoreCase))
            ?? throw new StudioException("找不到指定的分支模組。");
        return [node];
    }

    private FactoryImageRecord CopyIntoFactory(
        string projectRoot,
        FactoryCatalogDocument catalog,
        string sourcePath,
        string fileName,
        string? sourceProjectImageId)
    {
        EnsureFolders(projectRoot);
        var safeName = NameRules.SanitizeFileName(fileName);
        var destName = UniqueName(ImagesDir(projectRoot), safeName);
        var dest = Path.Combine(ImagesDir(projectRoot), destName);
        File.Copy(sourcePath, dest, overwrite: false);
        ImageDimensionReader.TryRead(dest, out var width, out var height);

        var record = new FactoryImageRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            FileName = destName,
            RelativePath = Path.Combine(FolderName, "images", destName).Replace('\\', '/'),
            SourceProjectImageId = sourceProjectImageId,
            Width = width,
            Height = height
        };
        catalog.Images.Add(record);
        return record;
    }

    private static void ApplyTags(FactoryImageRecord record, IEnumerable<string>? tagIds)
    {
        if (tagIds is null)
            return;
        foreach (var tag in tagIds)
        {
            if (!record.TagIds.Any(id => string.Equals(id, tag, StringComparison.OrdinalIgnoreCase)))
                record.TagIds.Add(tag);
        }
    }

    private static string UniqueName(string folder, string fileName)
    {
        var dest = Path.Combine(folder, fileName);
        if (!File.Exists(dest))
            return fileName;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int i = 2; i < 10000; i++)
        {
            var candidate = $"{stem}_{i}{ext}";
            if (!File.Exists(Path.Combine(folder, candidate)))
                return candidate;
        }

        return $"{stem}_{Guid.NewGuid():N}{ext}";
    }

    private static void EnsureFolders(string projectRoot)
    {
        Directory.CreateDirectory(Root(projectRoot));
        Directory.CreateDirectory(ImagesDir(projectRoot));
    }
}
