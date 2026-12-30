using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Gallery;

/// <summary>
/// 一次掃描專案標注與資料劃分，供圖庫角標使用。捲動時不再重讀磁碟。
/// </summary>
public sealed class GalleryBadgeIndex
{
    public HashSet<string> AnnotatedImageIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> SplitLabels { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static GalleryBadgeIndex Build(string projectRoot)
    {
        var index = new GalleryBadgeIndex();
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
            return index;

        ScanSegmentation(projectRoot, index);
        ScanDetection(projectRoot, index);
        ScanClassification(projectRoot, index);
        ScanSplits(projectRoot, index);
        return index;
    }

    public bool IsAnnotated(string? imageId) =>
        !string.IsNullOrWhiteSpace(imageId) && AnnotatedImageIds.Contains(imageId);

    public string SplitLabel(string? imageId)
    {
        if (string.IsNullOrWhiteSpace(imageId))
            return "";
        return SplitLabels.TryGetValue(imageId, out var label) ? label : "";
    }

    private static void ScanSegmentation(string projectRoot, GalleryBadgeIndex index)
    {
        var labelsDir = ProjectLayout.LabelsDir(projectRoot);
        if (!Directory.Exists(labelsDir))
            return;

        foreach (var nodeDir in Directory.GetDirectories(labelsDir))
        {
            var docPath = Path.Combine(nodeDir, StudioFormat.SegmentationDocumentFileName);
            if (!File.Exists(docPath))
                continue;
            try
            {
                var doc = JsonFileStore.Read<SegmentationAnnotationDocument>(docPath, "分割標注檔");
                foreach (var pair in doc.Images)
                {
                    if (pair.Value.Status != SegmentationImageStatus.Unlabeled ||
                        pair.Value.HasFocusLearning ||
                        pair.Value.HasIgnore ||
                        pair.Value.Views.Values.Any(v => v.HasDefect || v.HasFocusLearning || v.HasIgnore))
                    {
                        index.AnnotatedImageIds.Add(pair.Key);
                    }
                }
            }
            catch
            {
                // 單一節點標注檔損壞時略過，不阻斷圖庫。
            }
        }
    }

    private static void ScanDetection(string projectRoot, GalleryBadgeIndex index)
    {
        var labelsDir = ProjectLayout.LabelsDir(projectRoot);
        if (!Directory.Exists(labelsDir))
            return;

        foreach (var nodeDir in Directory.GetDirectories(labelsDir))
        {
            var docPath = Path.Combine(nodeDir, StudioFormat.DetectionDocumentFileName);
            if (File.Exists(docPath))
            {
                try
                {
                    var doc = JsonFileStore.Read<DetectionAnnotationDocument>(docPath, "檢測標注檔");
                    foreach (var pair in doc.Images)
                    {
                        if (pair.Value.Status != DetectionImageStatus.Unlabeled ||
                            pair.Value.HasIgnore ||
                            pair.Value.Views.Values.Any(v => v.Boxes.Count > 0 || v.HasIgnore))
                        {
                            index.AnnotatedImageIds.Add(pair.Key);
                        }
                    }
                }
                catch
                {
                    // 檢測文件讀取失敗時改看 boxes 資料夾。
                }
            }

            var boxes = Path.Combine(nodeDir, "boxes");
            if (!Directory.Exists(boxes))
                continue;
            foreach (var imageDir in Directory.GetDirectories(boxes))
            {
                if (Directory.EnumerateFiles(imageDir).Any())
                    index.AnnotatedImageIds.Add(Path.GetFileName(imageDir));
            }
        }
    }

    private static void ScanClassification(string projectRoot, GalleryBadgeIndex index)
    {
        var labelsDir = ProjectLayout.LabelsDir(projectRoot);
        if (!Directory.Exists(labelsDir))
            return;

        foreach (var nodeDir in Directory.GetDirectories(labelsDir))
        {
            var docPath = Path.Combine(nodeDir, StudioFormat.ClassificationDocumentFileName);
            if (!File.Exists(docPath))
                continue;
            try
            {
                var doc = JsonFileStore.Read<ClassificationAnnotationDocument>(docPath, "分類標注檔");
                foreach (var pair in doc.Images)
                {
                    if (pair.Value.Status != ClassificationImageStatus.Unlabeled || pair.Value.HasIgnore)
                        index.AnnotatedImageIds.Add(pair.Key);
                }
            }
            catch
            {
                // 分類文件讀取失敗時略過。
            }
        }
    }

    private static void ScanSplits(string projectRoot, GalleryBadgeIndex index)
    {
        var modelsDir = ProjectLayout.ModelsDir(projectRoot);
        if (!Directory.Exists(modelsDir))
            return;

        foreach (var nodeDir in Directory.GetDirectories(modelsDir))
        {
            var splitPath = Path.Combine(nodeDir, StudioFormat.SplitFileName);
            if (!File.Exists(splitPath))
                continue;
            try
            {
                var split = JsonFileStore.Read<DatasetSplitDocument>(splitPath, "資料劃分檔");
                foreach (var id in split.TrainImageIds ?? [])
                    index.SplitLabels[id] = "訓練";
                foreach (var id in split.TestImageIds ?? [])
                {
                    if (!index.SplitLabels.ContainsKey(id))
                        index.SplitLabels[id] = "測試";
                }
            }
            catch
            {
                // 劃分檔損壞時略過。
            }
        }
    }
}
