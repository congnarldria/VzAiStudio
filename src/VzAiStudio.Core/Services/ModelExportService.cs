using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

public sealed class ModelExportManifest
{
    public string Format { get; set; } = "vzmodel-export";
    public int FormatVersion { get; set; } = 1;
    public string Product { get; set; } = "VzAiStudio";
    public string CompatibilityNote { get; set; } =
        "VzAiStudio 格式，與阿丘 .vfmodel 不相容。本封裝只供 VzAiStudio 使用，不能載入 AIDI。";
    public string NodeId { get; set; } = "";
    public string TypeId { get; set; } = "";
    public string ModuleName { get; set; } = "";
    public DateTimeOffset ExportedUtc { get; set; }
    public List<string> Files { get; set; } = new();
    public VzAiStudio.Runtime.VzTrainingProvenance? TrainingData { get; set; }
}

/// <summary>匯出 VzAiStudio 自訂模型封裝。</summary>
public sealed class ModelExportService
{
    public const string HonestyNote = "VzAiStudio 格式，與阿丘 .vfmodel 不相容";

    public string Export(OpenProjectState project, string nodeId, string typeId, string moduleName, string destinationDir, bool allowEvaluationOnly = false)
    {
        ArgumentNullException.ThrowIfNull(project);
        var source = Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, nodeId);
        if (!Directory.Exists(source))
            throw new StudioException($"找不到模組模型資料夾：{source}");

        var prov = ExternalData.TrainingProvenanceStore.ForExport(project, source, nodeId);
        // 舊的受限版本快照不跟著正式匯出；全量匯出僅限評估用途。
        var versionsDir = Path.Combine(source, StudioFormat.ModelVersionsFolderName);
        var versions = Directory.Exists(versionsDir) ? Directory.GetDirectories(versionsDir).Select(d => ExternalData.TrainingProvenanceStore.TryLoad(d)).Where(v => v is { EvaluationOnly: true }).Select(v => v!).ToList() : [];
        bool skipVersions = versions.Count > 0 && !allowEvaluationOnly;
        if (versions.Count > 0 && allowEvaluationOnly) prov = ExternalData.TrainingProvenanceStore.Merge(versions.Prepend(prov));
        if (!ExternalData.TrainingProvenanceStore.AuthorizeExport(prov, allowEvaluationOnly)) throw new StudioException(ExternalData.TrainingProvenanceStore.BlockMessage(prov));
        if (prov.HasUnrecordedWeights && !allowEvaluationOnly && !ExternalData.LicenseExportPolicy.AllowUnrecordedWeightsForRelease)
            throw new StudioException(ExternalData.TrainingProvenanceStore.UnrecordedBlockMessage(prov));
        if ((prov.EvaluationOnly || ExternalData.TrainingProvenanceStore.BlocksUnrecordedRelease(prov)) && !ExternalData.DataLicense.HasEvaluationMark(destinationDir))
            destinationDir = destinationDir.TrimEnd('/', '\\') + "_" + ExternalData.DataLicense.EvaluationOnlyLabel;
        Directory.CreateDirectory(destinationDir);
        var manifest = new ModelExportManifest
        {
            NodeId = nodeId,
            TypeId = typeId,
            ModuleName = moduleName,
            ExportedUtc = DateTimeOffset.UtcNow,
            TrainingData = prov
        };

        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var firstSegment = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            // 排除訓練暫存與專案內影像推理快取，避免匯出的模型封裝夾帶龐大的 .vzprd 快取檔。
            if ((skipVersions && string.Equals(firstSegment, StudioFormat.ModelVersionsFolderName, StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(firstSegment, "train-cache", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(firstSegment, StudioFormat.PredictionsFolderName, StringComparison.OrdinalIgnoreCase))
                continue;
            var dest = Path.Combine(destinationDir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
            manifest.Files.Add(relative.Replace('\\', '/'));
        }

        if (manifest.Files.Count == 0)
            throw new StudioException("此模組尚無可匯出的權重或參數檔。");

        JsonFileStore.Write(Path.Combine(destinationDir, "manifest.json"), manifest);
        File.WriteAllText(
            Path.Combine(destinationDir, "README.txt"),
            "VzAiStudio 模型封裝\n" + HonestyNote + "\n請勿把本資料夾當成阿丘 .vfmodel 使用。\n" + (prov.EvaluationOnly ? prov.RestrictionNote + "\n" : ""));
        return destinationDir;
    }

    public ModelExportManifest ReadManifest(string exportDir)
    {
        var path = Path.Combine(exportDir, "manifest.json");
        var manifest = JsonFileStore.Read<ModelExportManifest>(path, "模型匯出清單");
        if (!manifest.CompatibilityNote.Contains(".vfmodel", StringComparison.OrdinalIgnoreCase) ||
            !manifest.CompatibilityNote.Contains("不相容", StringComparison.Ordinal))
        {
            throw new StudioException("模型匯出清單缺少與 .vfmodel 不相容的誠實標示。");
        }

        return manifest;
    }
}
