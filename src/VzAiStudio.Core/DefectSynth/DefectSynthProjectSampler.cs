using VzAiStudio.Core.Format;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.DefectSynth;

/// <summary>
/// 從既有 VzAiStudio 專案匯出第二階段裁切圖與遮罩，供 LoRA 訓練與生成使用。
/// 只讀專案，不改內部標註存法。
/// </summary>
public static class DefectSynthProjectSampler
{
    public sealed class CropSample
    {
        public string ImageId { get; set; } = "";
        public string FileName { get; set; } = "";
        public string ImagePath { get; set; } = "";
        public string MaskPath { get; set; } = "";
        public bool HasDefect { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    /// <summary>匯出指定分割節點中、檔名以 crop_ 開頭的影像與缺陷遮罩 PNG。</summary>
    public static List<CropSample> ExportCrops(
        string projectRoot,
        string nodeId,
        string outputDirectory,
        bool defectsOnly,
        int maxCount)
    {
        var catalogPath = Path.Combine(projectRoot, "images", "catalog.json");
        var catalog = IO.JsonFileStore.Read<ImageCatalogDocument>(catalogPath, "影像清單");
        var palettePath = Path.Combine(projectRoot, "labels", nodeId, "palette.vzseg.json");
        var document = File.Exists(palettePath)
            ? IO.JsonFileStore.Read<SegmentationAnnotationDocument>(palettePath, "分割標注檔")
            : SegmentationService.CreateEmpty(nodeId);

        Directory.CreateDirectory(outputDirectory);
        var result = new List<CropSample>();
        int cropSeen = 0, missingFile = 0, skippedStatus = 0;
        string? firstMissing = null;
        foreach (var image in catalog.Images.Where(i => !i.IsMissing))
        {
            if (!image.FileName.StartsWith("crop_", StringComparison.OrdinalIgnoreCase))
                continue;
            cropSeen++;

            bool hasDefect = document.Images.TryGetValue(image.Id, out var rec) &&
                             (rec.Status == SegmentationImageStatus.Ng ||
                              rec.Views.Values.Any(v => v.HasDefect));
            if (defectsOnly && !hasDefect)
            {
                skippedStatus++;
                continue;
            }
            if (!defectsOnly && hasDefect)
            {
                skippedStatus++;
                continue;
            }

            // 舊專案的 originalSourcePath 可能指向別台電腦的絕對路徑；雲端實跑時改讀工程內 images/ 複本。
            var src = Path.Combine(projectRoot, image.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(src))
                src = ProjectService.ResolveImagePath(projectRoot, image);
            if (!File.Exists(src))
            {
                missingFile++;
                firstMissing ??= src;
                continue;
            }

            var decoded = StudioImageCodec.DecodeFile(src);
            var maskFile = SegmentationService.MaskPath(projectRoot, nodeId, image.Id, "full", StudioFormat.DefectMaskSuffix);
            var maskPng = Path.Combine(outputDirectory, Path.GetFileNameWithoutExtension(image.FileName) + ".mask.png");
            var destImg = Path.Combine(outputDirectory, image.FileName);
            File.Copy(src, destImg, overwrite: true);

            var gray = new byte[decoded.Width * decoded.Height];
            if (File.Exists(maskFile))
            {
                var values = MaskRleCodec.DecodeUInt16(File.ReadAllBytes(maskFile), out int mw, out int mh);
                if (mw == decoded.Width && mh == decoded.Height)
                {
                    for (int i = 0; i < gray.Length; i++)
                        gray[i] = values[i] > 0 ? (byte)255 : (byte)0;
                }
            }

            GrayPngCodec.Write(maskPng, decoded.Width, decoded.Height, gray);
            result.Add(new CropSample
            {
                ImageId = image.Id,
                FileName = image.FileName,
                ImagePath = destImg,
                MaskPath = maskPng,
                HasDefect = hasDefect,
                Width = decoded.Width,
                Height = decoded.Height
            });
            if (result.Count >= maxCount)
                break;
        }

        if (result.Count == 0)
        {
            throw new InvalidOperationException(
                $"沒有匯出任何裁切樣本。crop={cropSeen}，狀態略過={skippedStatus}，找不到檔={missingFile}，清單={catalog.Images.Count}，例如：{firstMissing}");
        }

        return result;
    }
}
