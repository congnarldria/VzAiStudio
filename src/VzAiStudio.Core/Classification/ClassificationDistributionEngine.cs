using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Classification;

/// <summary>樣本分佈：訓練集綠、測試集紅，並列出各類訓測數量。</summary>
public static class ClassificationDistributionEngine
{
    public const string TrainBarColor = "#2ECC71";
    public const string TestBarColor = "#E74C3C";

    public static List<ClassificationDistributionRow> Build(
        ClassificationAnnotationDocument document,
        DatasetSplitDocument split)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(split);
        ClassificationPaletteService.Normalize(document.Palette);
        var train = new HashSet<string>(split.TrainImageIds ?? [], StringComparer.OrdinalIgnoreCase);
        var test = new HashSet<string>(split.TestImageIds ?? [], StringComparer.OrdinalIgnoreCase);
        var rows = new List<ClassificationDistributionRow>();
        foreach (var cls in document.Palette.Classes.OrderBy(c => c.Id))
        {
            int tr = 0, te = 0;
            foreach (var img in document.Images.Values)
            {
                if (img.Status != ClassificationImageStatus.Labeled || img.ClassId != cls.Id)
                    continue;
                if (train.Contains(img.ImageId))
                    tr++;
                else if (test.Contains(img.ImageId))
                    te++;
            }

            rows.Add(new ClassificationDistributionRow
            {
                ClassId = cls.Id,
                ClassName = cls.Name,
                TrainCount = tr,
                TestCount = te
            });
        }

        return rows;
    }
}
