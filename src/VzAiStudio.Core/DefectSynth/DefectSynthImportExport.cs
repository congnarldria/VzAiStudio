using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.ExternalLabeling;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.DefectSynth;

/// <summary>
/// 把挑圖後保留的合成圖寫入專案。影像走既有 ImportImages；遮罩走既有 SegmentationService.SaveCanvas。
/// 不改內部 vzrle 存法。工廠模式禁止寫入標註。
/// </summary>
public static class DefectSynthImportExport
{
    public static DefectSynthImportResult ImportKept(
        StudioSession session,
        OpenProjectState project,
        string nodeId,
        DefectSynthReviewStore review,
        bool factoryMode = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(review);
        FactoryModeService.EnsureNotAnnotating(factoryMode);

        var kept = review.Kept;
        if (kept.Count == 0)
            return new DefectSynthImportResult { Success = false, Message = "沒有保留的合成圖可匯入。請先在挑圖介面按「保留」。" };

        var import = session.ImportImages(kept.Select(s => s.GeneratedImagePath), ImportConflictPolicy.Rename);
        var document = session.Segmentations.LoadOrCreate(project, nodeId);
        EnsureClass(document, kept[0].ClassName);

        int written = 0;
        foreach (var sample in kept)
        {
            var record = import.ImportedImages.FirstOrDefault(i =>
                             string.Equals(i.OriginalSourcePath, sample.GeneratedImagePath, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(i.SourceAddress, sample.GeneratedImagePath, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(i.FileName, Path.GetFileName(sample.GeneratedImagePath), StringComparison.OrdinalIgnoreCase))
                         ?? project.Catalog.Images.FirstOrDefault(i =>
                             string.Equals(i.FileName, Path.GetFileName(sample.GeneratedImagePath), StringComparison.OrdinalIgnoreCase));
            if (record is null)
                continue;

            record.Notes = "合成圖 synthetic=true；來源 " + Path.GetFileName(sample.SourceOkPath);
            var decoded = StudioImageCodec.DecodeFile(sample.GeneratedImagePath);
            var mask = DefectSynthPipeline.ReadMaskBytes(
                File.Exists(sample.MaskVzrlePath) ? sample.MaskVzrlePath : sample.MaskPngPath,
                decoded.Width, decoded.Height);
            var canvas = session.Segmentations.LoadCanvas(
                project.RootPath, nodeId, record.Id, ViewClipBuilder.FullViewId, decoded.Width, decoded.Height);
            byte classId = ResolveClassId(document, sample.ClassName);
            for (int i = 0; i < mask.Length && i < canvas.Defect.Length; i++)
                canvas.Defect[i] = mask[i] == 0 ? (ushort)0 : classId;
            session.Segmentations.SaveCanvas(project.RootPath, document, record.Id, ViewClipBuilder.FullViewId, canvas);
            written++;
        }

        session.SaveActiveProjectCatalog();
        review.Persist();
        return new DefectSynthImportResult
        {
            Success = written > 0,
            ImportedCount = written,
            Message = written > 0
                ? $"已匯入 {written} 張保留的合成圖與遮罩。檔名保留 synth_ 前綴，備註標記 synthetic。"
                : "匯入完成但沒有寫入任何標註。"
        };
    }

    /// <summary>
    /// 只匯出保留樣本。先匯入目前專案（若尚未匯入），再呼叫既有外部標註交換匯出。
    /// 若呼叫端不想改專案，可改用 ExportKeptFolder 只寫交換資料夾。
    /// </summary>
    public static DefectSynthExportResult ExportKeptWithExistingExchange(
        StudioSession session,
        OpenProjectState project,
        FlowNodeRecord node,
        DefectSynthReviewStore review,
        string outputDirectory,
        bool factoryMode = false)
    {
        var imported = ImportKept(session, project, node.Id, review, factoryMode);
        if (!imported.Success)
            return new DefectSynthExportResult { Success = false, Message = imported.Message };

        var export = ExternalLabelingExchangeService.Export(session, project, node, new ExternalLabelingExportOptions
        {
            Tool = ExternalLabelingTool.XAnyLabeling,
            OutputDirectory = outputDirectory,
            LinkImages = false,
            OpenExternalTool = false
        });

        return new DefectSynthExportResult
        {
            Success = true,
            ExchangeDirectory = export.ExchangeDirectory,
            ExportedCount = review.Kept.Count,
            Message = "已用既有外部標註匯出功能寫出交換資料夾。" + export.Summary
        };
    }

    /// <summary>只把保留的合成圖、PNG 遮罩、vzrle 與 metadata 複製到資料夾，不改專案。</summary>
    public static DefectSynthExportResult ExportKeptFolder(DefectSynthReviewStore review, string outputDirectory)
    {
        ArgumentNullException.ThrowIfNull(review);
        var kept = review.Kept;
        if (kept.Count == 0)
            return new DefectSynthExportResult { Success = false, Message = "沒有保留的合成圖可匯出。" };

        Directory.CreateDirectory(outputDirectory);
        var palette = LabelPaletteService.CreateDefault();
        palette.Classes[0].Name = kept[0].ClassName;
        File.WriteAllLines(Path.Combine(outputDirectory, ExternalLabelingExchangeService.ClassesFileName),
            palette.Classes.Select(c => c.Name));

        foreach (var sample in kept)
        {
            CopyIfExists(sample.GeneratedImagePath, outputDirectory);
            CopyIfExists(sample.MaskPngPath, outputDirectory);
            CopyIfExists(sample.MaskVzrlePath, outputDirectory);
            CopyIfExists(sample.OverlayPath, outputDirectory);
            CopyIfExists(sample.MetadataPath, outputDirectory);
            WriteLabelmeBeside(sample, outputDirectory, palette);
        }

        File.WriteAllText(Path.Combine(outputDirectory, "README_synth.txt"),
            "此資料夾只含挑圖後保留的合成圖。檔名前綴 synth_ 與 .synth.json 表示 synthetic=true。\r\n" +
            "同名 JSON 為既有 X-AnyLabeling／Labelme 交換格式，之後可用「從外部標註工具匯入」。\r\n");
        return new DefectSynthExportResult
        {
            Success = true,
            ExchangeDirectory = outputDirectory,
            ExportedCount = kept.Count,
            Message = $"已匯出 {kept.Count} 張保留的合成圖。"
        };
    }

    /// <summary>從目前專案的定位節點收集個體／端面遮罩，供生成時限制位置。</summary>
    public static string? TryExportLocateMasks(StudioSession session, OpenProjectState project, string outputDirectory)
    {
        var locate = project.Flow.Nodes.FirstOrDefault(n =>
            string.Equals(n.TypeId, "segment", StringComparison.OrdinalIgnoreCase) &&
            FlowNodeRoles.IsLocateTarget(project, n.Id));
        if (locate is null)
            return null;

        Directory.CreateDirectory(outputDirectory);
        var doc = session.Segmentations.PeekOrDefault(project.RootPath, locate.Id);
        int written = 0;
        foreach (var image in project.Catalog.Images.Where(i => !i.IsMissing))
        {
            try
            {
                var path = ProjectService.ResolveImagePath(project.RootPath, image);
                if (!File.Exists(path))
                    continue;
                var decoded = StudioImageCodec.DecodeFile(path);
                var canvas = session.Segmentations.LoadCanvas(
                    project.RootPath, locate.Id, image.Id, ViewClipBuilder.FullViewId, decoded.Width, decoded.Height);
                if (!canvas.HasAnyDefect())
                    continue;
                var gray = new byte[decoded.Width * decoded.Height];
                for (int i = 0; i < gray.Length; i++)
                    gray[i] = canvas.Defect[i] > 0 ? (byte)255 : (byte)0;
                GrayPngCodec.Write(Path.Combine(outputDirectory, Path.GetFileNameWithoutExtension(image.FileName) + ".png"),
                    decoded.Width, decoded.Height, gray);
                written++;
            }
            catch
            {
                // 單張失敗不中斷整批。
            }
        }

        return written > 0 ? outputDirectory : null;
    }

    private static void EnsureClass(SegmentationAnnotationDocument document, string className)
    {
        document.Palette ??= LabelPaletteService.CreateDefault();
        if (document.Palette.Classes.Any(c => string.Equals(c.Name, className, StringComparison.Ordinal)))
            return;
        if (document.Palette.Classes.Count == 1 && document.Palette.Classes[0].Name == "缺陷")
        {
            document.Palette.Classes[0].Name = className;
            return;
        }

        LabelPaletteService.Add(document.Palette, className);
    }

    private static byte ResolveClassId(SegmentationAnnotationDocument document, string className)
    {
        var found = document.Palette.Classes.FirstOrDefault(c =>
            string.Equals(c.Name, className, StringComparison.Ordinal));
        return found?.Id ?? document.Palette.DefaultLabelId;
    }

    private static void CopyIfExists(string? path, string destDir)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;
        File.Copy(path, Path.Combine(destDir, Path.GetFileName(path)), overwrite: true);
    }

    /// <summary>用既有 MaskToPolygons 與 Labelme JSON 編解碼寫出交換標註，不另訂內部格式。</summary>
    private static void WriteLabelmeBeside(DefectSynthSample sample, string destDir, LabelPalette palette)
    {
        if (!File.Exists(sample.GeneratedImagePath))
            return;
        var decoded = StudioImageCodec.DecodeFile(sample.GeneratedImagePath);
        var mask = DefectSynthPipeline.ReadMaskBytes(
            File.Exists(sample.MaskVzrlePath) ? sample.MaskVzrlePath : sample.MaskPngPath,
            decoded.Width, decoded.Height);
        var canvas = new MaskCanvas(decoded.Width, decoded.Height);
        byte classId = palette.Classes[0].Id;
        for (int i = 0; i < mask.Length; i++)
            canvas.Defect[i] = mask[i] == 0 ? (ushort)0 : classId;

        var shapes = LabelmeExportService.MaskToPolygons(canvas, palette);
        var document = new LabelmeDocument
        {
            Version = LabelmeExportService.LabelmeVersion,
            ImagePath = Path.GetFileName(sample.GeneratedImagePath),
            ImageWidth = decoded.Width,
            ImageHeight = decoded.Height,
            Description = "synthetic=true"
        };
        foreach (var s in shapes)
        {
            document.Shapes.Add(new LabelmeShapeRecord
            {
                Label = s.Label,
                ShapeType = s.ShapeType,
                Points = [.. s.Points],
                GroupId = s.GroupId,
                Description = "synthetic"
            });
        }

        var jsonName = Path.GetFileNameWithoutExtension(sample.GeneratedImagePath) + ".json";
        File.WriteAllText(Path.Combine(destDir, jsonName), LabelmeJsonCodec.Write(document));
    }
}
