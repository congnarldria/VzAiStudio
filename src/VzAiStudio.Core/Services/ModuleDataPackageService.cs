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
    public List<VzAiStudio.Runtime.VzTrainingDataSource>? ExternalSources { get; set; }

    /// <summary>渲染圖格式（目前固定為 PNG，標準無損格式）。</summary>
    public string RenderedFormat { get; set; } = "";

    /// <summary>渲染圖說明。</summary>
    public string RenderedNote { get; set; } = "";

    /// <summary>每張影像的渲染圖紀錄（是否疊加標注／推理結果、無疊加原因）。</summary>
    public List<ModulePackageRenderedEntry> Rendered { get; set; } = new();
}

public sealed class ModulePackageImageEntry
{
    public string ImageId { get; set; } = "";
    public string FileName { get; set; } = "";
    public List<string> TagIds { get; set; } = new();
    /// <summary>公開資料來源；自家影像不寫入。</summary>
    public string? ExternalSourceId { get; set; }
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

        var registry = ExternalData.ExternalDataRegistry.Load(project.RootPath);
        foreach (var image in project.Catalog.Images)
        {
            var ext = registry.SourceOf(image);
            if (ext is not null)
            {
                manifest.ExternalSources ??= [];
                if (!manifest.ExternalSources.Any(s => s.SourceId == ext.SourceId)) manifest.ExternalSources.Add(ext.Clone());
            }
            manifest.Images.Add(new ModulePackageImageEntry
            {
                ImageId = image.Id,
                FileName = image.FileName,
                TagIds = image.TagIds.ToList(),
                ExternalSourceId = ext?.SourceId
            });

            if (options.IncludeImages)
            {
                var src = ProjectService.ResolveImagePath(project.RootPath, image);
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
            // 真實渲染圖：原圖疊加該模組的標注與推理結果，輸出可獨立檢視的 PNG（不再只是複製推理快取二進位檔）。
            var renderedDir = Path.Combine(work, "rendered");
            manifest.Rendered = new ModuleRenderExportService().ExportRendered(project, nodeId, typeId, renderedDir);
            manifest.RenderedFormat = "png";
            int overlay = manifest.Rendered.Count(r => r.HasLabelOverlay || r.HasPredictionOverlay);
            int plain = manifest.Rendered.Count(r => !string.IsNullOrEmpty(r.RenderedFile) && !r.HasLabelOverlay && !r.HasPredictionOverlay);
            int missing = manifest.Rendered.Count(r => string.IsNullOrEmpty(r.RenderedFile));
            manifest.RenderedNote = $"rendered/ 內為 PNG 渲染圖：原圖疊加此模組的標注與推理結果。有疊加 {overlay} 張、無標注也無推理結果而輸出原圖副本 {plain} 張、未產生 {missing} 張。";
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

        var root = PreparePackageRoot(packagePath, project.RootPath);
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
            CarryOverSources(project, manifest, selected, imageDir);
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

    // 資料包裡的公開影像要連同來源與授權一起帶入，不能在新工程變成自家影像。
    private static void CarryOverSources(OpenProjectState project, ModulePackageManifest manifest, List<ModulePackageImageEntry> selected, string imageDir)
    {
        var tagged = selected.Where(e => !string.IsNullOrEmpty(e.ExternalSourceId) && File.Exists(Path.Combine(imageDir, e.FileName))).ToList();
        if (tagged.Count == 0) return;
        var registry = ExternalData.ExternalDataRegistry.Load(project.RootPath);
        var sources = new List<VzAiStudio.Runtime.VzTrainingDataSource>();
        foreach (var id in tagged.Select(e => e.ExternalSourceId!).Distinct())
        {
            var s = manifest.ExternalSources?.FirstOrDefault(x => x.SourceId == id)
                ?? new VzAiStudio.Runtime.VzTrainingDataSource { SourceId = id, Name = id, Kind = "Public" };
            sources.Add(registry.Register(s));
        }
        ExternalData.DataLicense.RequireEvaluationMode(sources, registry.EvaluationMode, "匯入資料包");
        foreach (var e in tagged) registry.ImageHashes[FileHash.ComputeSha256(Path.Combine(imageDir, e.FileName))] = e.ExternalSourceId!;
        registry.Save(project.RootPath);
    }

    public static bool MatchesAndTags(IReadOnlyList<string> imageTags, IReadOnlyList<string> required)
    {
        if (required.Count == 0)
            return true;
        return required.All(tag => imageTags.Any(id => string.Equals(id, tag, StringComparison.OrdinalIgnoreCase)));
    }

    private static string PreparePackageRoot(string packagePath, string projectRoot)
    {
        if (Directory.Exists(packagePath))
            return packagePath;
        if (File.Exists(packagePath) && packagePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            // zip 解開後的檔案就是後續讀圖位址，必須留在專案內，不可放到會被清掉的系統暫存。
            var dest = Path.Combine(projectRoot, "imported-packages", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dest);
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
