using System.IO.Compression;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

public sealed class ModulePackageManifest
{
    public string Format { get; set; } = "vzpack";
    public int FormatVersion { get; set; } = 1;
    public string Product { get; set; } = "VzAiStudio";
    public string CompatibilityNote { get; set; } = "VzAiStudio 模組資料包，與阿丘 AIDI 資料包不相容。";
    public string NodeId { get; set; } = "";
    public string TypeId { get; set; } = "";
    public string ModuleName { get; set; } = "";
    public bool IncludeImages { get; set; }
    public bool IncludeLabels { get; set; }
    public bool IncludeRendered { get; set; }
    public List<ModulePackageImageEntry> Images { get; set; } = new();
}

public sealed class ModulePackageImageEntry
{
    public string ImageId { get; set; } = "";
    public string FileName { get; set; } = "";
    public List<string> TagIds { get; set; } = new();
}

public sealed class ModulePackageExportOptions
{
    public bool IncludeImages { get; set; } = true;
    public bool IncludeLabels { get; set; } = true;
    public bool IncludeRendered { get; set; }
    public bool AsZip { get; set; }
}

public sealed class ModulePackageImportOptions
{
    public bool ImportImages { get; set; } = true;
    public bool ImportLabels { get; set; } = true;
    public bool LabelsOnlyMatchExistingNames { get; set; }
    public List<string> AndTagIds { get; set; } = new();
}

/// <summary>以模組為單位匯出／匯入資料包。</summary>
public sealed class ModuleDataPackageService
{
    public string Export(OpenProjectState project, string nodeId, string typeId, string moduleName, string destination, ModulePackageExportOptions options)
    {
        ArgumentNullException.ThrowIfNull(project);
        options ??= new ModulePackageExportOptions();
        var work = options.AsZip
            ? Path.Combine(Path.GetTempPath(), "VzAiStudioPack", Guid.NewGuid().ToString("N"))
            : destination;
        Directory.CreateDirectory(work);

        var manifest = new ModulePackageManifest
        {
            NodeId = nodeId,
            TypeId = typeId,
            ModuleName = moduleName,
            IncludeImages = options.IncludeImages,
            IncludeLabels = options.IncludeLabels,
            IncludeRendered = options.IncludeRendered
        };

        foreach (var image in project.Catalog.Images)
        {
            manifest.Images.Add(new ModulePackageImageEntry
            {
                ImageId = image.Id,
                FileName = image.FileName,
                TagIds = image.TagIds.ToList()
            });

            if (options.IncludeImages)
            {
                var src = Path.Combine(project.RootPath, image.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(src))
                {
                    var destDir = Path.Combine(work, "images");
                    Directory.CreateDirectory(destDir);
                    File.Copy(src, Path.Combine(destDir, image.FileName), overwrite: true);
                }
            }
        }

        if (options.IncludeLabels)
        {
            var labelDir = Path.Combine(project.RootPath, StudioFormat.LabelsFolderName, nodeId);
            if (Directory.Exists(labelDir))
                CopyDirectory(labelDir, Path.Combine(work, "labels"));
        }

        if (options.IncludeRendered)
        {
            var predDir = Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, nodeId, StudioFormat.PredictionsFolderName);
            if (Directory.Exists(predDir))
                CopyDirectory(predDir, Path.Combine(work, "rendered"));
        }

        JsonFileStore.Write(Path.Combine(work, "manifest.json"), manifest);

        if (!options.AsZip)
            return work;

        if (File.Exists(destination))
            File.Delete(destination);
        ZipFile.CreateFromDirectory(work, destination);
        try { Directory.Delete(work, recursive: true); } catch { }
        return destination;
    }

    public int Import(
        OpenProjectState project,
        string packagePath,
        string targetNodeId,
        ModulePackageImportOptions options,
        ImageImportService imports)
    {
        options ??= new ModulePackageImportOptions();
        if (options.AndTagIds.Count > 3)
            throw new StudioException("資料包匯入最多只能設定 3 個「且」Tag 條件。");

        var root = PreparePackageRoot(packagePath);
        var manifestPath = Path.Combine(root, "manifest.json");
        if (!File.Exists(manifestPath))
            throw new StudioException("資料包缺少 manifest.json。");
        var manifest = JsonFileStore.Read<ModulePackageManifest>(manifestPath, "模組資料包清單");
        var selected = manifest.Images.Where(img => MatchesAndTags(img.TagIds, options.AndTagIds)).ToList();

        int imported = 0;
        if (options.LabelsOnlyMatchExistingNames)
        {
            foreach (var entry in selected)
            {
                var existing = project.Catalog.Images.FirstOrDefault(i =>
                    string.Equals(i.FileName, entry.FileName, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                    continue;
                if (options.ImportLabels)
                    CopyLabelsForImage(root, project.RootPath, targetNodeId, entry.ImageId, existing.Id);
                imported++;
            }

            return imported;
        }

        if (options.ImportImages)
        {
            var imageDir = Path.Combine(root, "images");
            var files = selected
                .Select(e => Path.Combine(imageDir, e.FileName))
                .Where(File.Exists)
                .ToList();
            var result = imports.ImportFiles(project, files, ImportConflictPolicy.Rename);
            imported += result.ImportedCount;
        }

        if (options.ImportLabels)
        {
            foreach (var entry in selected)
            {
                var existing = project.Catalog.Images.FirstOrDefault(i =>
                    string.Equals(i.FileName, entry.FileName, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                    continue;
                CopyLabelsForImage(root, project.RootPath, targetNodeId, entry.ImageId, existing.Id);
            }
        }

        return imported;
    }

    public static bool MatchesAndTags(IReadOnlyList<string> imageTags, IReadOnlyList<string> required)
    {
        if (required.Count == 0)
            return true;
        return required.All(tag => imageTags.Any(id => string.Equals(id, tag, StringComparison.OrdinalIgnoreCase)));
    }

    private static string PreparePackageRoot(string packagePath)
    {
        if (Directory.Exists(packagePath))
            return packagePath;
        if (File.Exists(packagePath) && packagePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var dest = Path.Combine(Path.GetTempPath(), "VzAiStudioPackIn", Guid.NewGuid().ToString("N"));
            ZipFile.ExtractToDirectory(packagePath, dest);
            return dest;
        }

        throw new StudioException($"找不到資料包：{packagePath}");
    }

    private static void CopyLabelsForImage(string packageRoot, string projectRoot, string targetNodeId, string sourceImageId, string targetImageId)
    {
        var src = Path.Combine(packageRoot, "labels");
        if (!Directory.Exists(src))
            return;
        var destRoot = Path.Combine(projectRoot, StudioFormat.LabelsFolderName, targetNodeId);
        Directory.CreateDirectory(destRoot);
        foreach (var file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(src, file).Replace('\\', '/');
            relative = relative.Replace(sourceImageId, targetImageId, StringComparison.OrdinalIgnoreCase);
            var dest = Path.Combine(destRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(dest, Path.GetRelativePath(source, dir)));
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(dest, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}
