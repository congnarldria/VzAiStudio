using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Training;

/// <summary>
/// 資料劃分：比例、數量、自動類間均衡，以及訓練集推薦。
/// 只要模型指紋改變，推薦集必須自動清空。
/// </summary>
public static class DatasetSplitService
{
    public const double RecommendedMinTrainRatio = 0.05;
    public const double DefaultRecommendPickRatio = 0.05;

    public sealed class ImageClassHint
    {
        public string ImageId { get; set; } = "";
        public HashSet<byte> DefectClassIds { get; set; } = new();
        public bool IsOk { get; set; }
    }

    public static DatasetSplitDocument SplitByRatio(IReadOnlyList<string> imageIds, double trainRatio, string nodeId)
    {
        if (imageIds.Count == 0)
            throw new StudioException("沒有可劃分的影像。");
        trainRatio = Math.Clamp(trainRatio, 0, 1);
        int trainCount = (int)Math.Round(imageIds.Count * trainRatio);
        trainCount = Math.Clamp(trainCount, 0, imageIds.Count);
        return SplitByCount(imageIds, trainCount, nodeId, DatasetSplitMode.Ratio, trainRatio);
    }

    public static DatasetSplitDocument SplitByCount(IReadOnlyList<string> imageIds, int trainCount, string nodeId) =>
        SplitByCount(imageIds, trainCount, nodeId, DatasetSplitMode.Count, imageIds.Count == 0 ? 0 : trainCount / (double)imageIds.Count);

    private static DatasetSplitDocument SplitByCount(
        IReadOnlyList<string> imageIds,
        int trainCount,
        string nodeId,
        DatasetSplitMode mode,
        double ratio)
    {
        if (imageIds.Count == 0)
            throw new StudioException("沒有可劃分的影像。");
        trainCount = Math.Clamp(trainCount, 0, imageIds.Count);
        var ordered = imageIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new DatasetSplitDocument
        {
            NodeId = nodeId,
            Mode = mode,
            TrainRatio = ratio,
            TrainCount = trainCount,
            TrainImageIds = ordered.Take(trainCount).ToList(),
            TestImageIds = ordered.Skip(trainCount).ToList()
        };
    }

    /// <summary>
    /// 自動類間均衡：總預算平均分給各缺陷類別，不足者按上限加入。
    /// </summary>
    public static DatasetSplitDocument SplitByClassBalance(
        IReadOnlyList<ImageClassHint> images,
        int totalBudget,
        string nodeId)
    {
        if (images.Count == 0)
            throw new StudioException("沒有可劃分的影像。");

        totalBudget = Math.Clamp(totalBudget, 0, images.Count);
        var classIds = images.SelectMany(i => i.DefectClassIds).Distinct().OrderBy(v => v).ToList();
        var train = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (classIds.Count == 0)
        {
            foreach (var img in images.Take(totalBudget))
                train.Add(img.ImageId);
        }
        else
        {
            int quota = Math.Max(1, totalBudget / classIds.Count);
            foreach (var classId in classIds)
            {
                var candidates = images.Where(i => i.DefectClassIds.Contains(classId)).Select(i => i.ImageId).ToList();
                int take = Math.Min(quota, candidates.Count);
                int added = 0;
                foreach (var id in candidates)
                {
                    if (added >= take)
                        break;
                    if (train.Add(id))
                        added++;
                }
            }

            // 若因重疊導致未達預算，再依原順序補齊，但不超過各影像上限。
            foreach (var img in images)
            {
                if (train.Count >= totalBudget)
                    break;
                train.Add(img.ImageId);
            }
        }

        var trainList = images.Select(i => i.ImageId).Where(train.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (trainList.Count > totalBudget)
            trainList = trainList.Take(totalBudget).ToList();
        var testList = images.Select(i => i.ImageId).Where(id => !trainList.Contains(id, StringComparer.OrdinalIgnoreCase)).ToList();

        return new DatasetSplitDocument
        {
            NodeId = nodeId,
            Mode = DatasetSplitMode.ClassBalance,
            ClassBalanceBudget = totalBudget,
            TrainCount = trainList.Count,
            TrainRatio = images.Count == 0 ? 0 : trainList.Count / (double)images.Count,
            TrainImageIds = trainList,
            TestImageIds = testList
        };
    }

    /// <summary>訓練集推薦：預設挑選全集 5%，並檢查訓練集／全集是否 ≥ 5%。</summary>
    public static List<string> RecommendTrainSet(IReadOnlyList<string> allImageIds, IReadOnlyList<string> alreadyTrain, double pickRatio = DefaultRecommendPickRatio)
    {
        pickRatio = Math.Clamp(pickRatio, 0, 1);
        int pick = Math.Max(1, (int)Math.Round(allImageIds.Count * pickRatio));
        pick = Math.Min(pick, allImageIds.Count);
        var train = new HashSet<string>(alreadyTrain, StringComparer.OrdinalIgnoreCase);
        return allImageIds.Where(id => !train.Contains(id)).Take(pick).ToList();
    }

    public static bool MeetsRecommendedTrainRatio(int trainCount, int totalCount)
    {
        if (totalCount <= 0)
            return false;
        return trainCount / (double)totalCount + 1e-12 >= RecommendedMinTrainRatio;
    }

    /// <summary>
    /// 若訓練集與測試集都是空的，依預設比例 0.8 補上真實劃分。
    /// 已有任一清單時不改動，避免覆寫使用者手動劃分。
    /// </summary>
    public static DatasetSplitDocument EnsureSplit(
        DatasetSplitDocument? existing,
        IReadOnlyList<string> imageIds,
        string nodeId,
        double trainRatio = 0.8)
    {
        existing ??= new DatasetSplitDocument { NodeId = nodeId };
        existing.TrainImageIds ??= [];
        existing.TestImageIds ??= [];
        existing.RecommendedImageIds ??= [];
        if (existing.TrainImageIds.Count > 0 || existing.TestImageIds.Count > 0)
            return existing;
        if (imageIds.Count == 0)
            return existing;
        var split = SplitByRatio(imageIds, trainRatio, nodeId);
        split.RecommendedImageIds = existing.RecommendedImageIds;
        split.ModelFingerprint = existing.ModelFingerprint;
        return split;
    }

    /// <summary>依實際參與訓練／驗證的樣本識別碼寫入劃分紀錄。</summary>
    public static DatasetSplitDocument FromSampleIds(
        IReadOnlyList<string> trainIds,
        IReadOnlyList<string> testIds,
        string nodeId,
        DatasetSplitDocument? previous = null)
    {
        var train = trainIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var test = testIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int total = train.Count + test.Count;
        return new DatasetSplitDocument
        {
            NodeId = nodeId,
            Mode = previous?.Mode ?? DatasetSplitMode.Ratio,
            TrainRatio = total == 0 ? previous?.TrainRatio ?? 0.8 : train.Count / (double)total,
            TrainCount = train.Count,
            ClassBalanceBudget = previous?.ClassBalanceBudget ?? 0,
            TrainImageIds = train,
            TestImageIds = test,
            RecommendedImageIds = previous?.RecommendedImageIds ?? [],
            ModelFingerprint = previous?.ModelFingerprint ?? ""
        };
    }

    /// <summary>模型指紋改變時清空推薦集。</summary>
    public static bool ClearRecommendationsIfModelChanged(DatasetSplitDocument split, string newFingerprint)
    {
        ArgumentNullException.ThrowIfNull(split);
        newFingerprint ??= "";
        if (string.Equals(split.ModelFingerprint ?? "", newFingerprint, StringComparison.Ordinal))
            return false;
        split.RecommendedImageIds = new List<string>();
        split.ModelFingerprint = newFingerprint;
        return true;
    }

    public static string BuildFingerprint(ModelMetaDocument? meta)
    {
        if (meta is null)
            return "";
        return $"{meta.Architecture}|{meta.ChannelMode}|{meta.NumClasses}|{meta.InputWidth}x{meta.InputHeight}|{meta.EpochsFinished}|{meta.TrainedUtc:O}";
    }
}
