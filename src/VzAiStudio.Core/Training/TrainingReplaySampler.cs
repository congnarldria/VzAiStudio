using System.IO;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.Training;

/// <summary>
/// P1-7：續訓舊樣本回放設定（同時作為節點專案設定檔 replay-settings.json 內容）。
/// 預設關閉（EnableReplayOnResume = false），對既有從頭訓練與舊專案行為完全無影響。
/// </summary>
public sealed class TrainingReplaySettings
{
    public const string ProjectSettingsFileName = StudioFormat.ReplaySettingsFileName;

    /// <summary>是否在續訓（TrainMode.Resume）時混入前版舊訓練樣本以減緩災難性遺忘。</summary>
    public bool EnableReplayOnResume { get; set; }

    /// <summary>從可用舊樣本中抽樣混入的比例（0.0～1.0，預設 0.5）。</summary>
    public double ReplayOldSampleRatio { get; set; } = 0.5;

    /// <summary>在可用舊樣本足夠的前提下，至少保留的舊樣本筆數（0～10000，預設 0）。</summary>
    public int ReplayMinSamples { get; set; }

    /// <summary>回放抽樣隨機種子（0 表示跟隨訓練 Seed，確保完全可重現）。</summary>
    public int ReplaySeed { get; set; }

    /// <summary>夾限到合法範圍，NaN／Inf 回退預設值。</summary>
    public void Clamp()
    {
        if (double.IsNaN(ReplayOldSampleRatio) || double.IsInfinity(ReplayOldSampleRatio))
            ReplayOldSampleRatio = 0.5;
        ReplayOldSampleRatio = Math.Clamp(ReplayOldSampleRatio, 0.0, 1.0);
        ReplayMinSamples = Math.Clamp(ReplayMinSamples, 0, 10000);
    }

    public TrainingReplaySettings Clone() => new()
    {
        EnableReplayOnResume = EnableReplayOnResume,
        ReplayOldSampleRatio = ReplayOldSampleRatio,
        ReplayMinSamples = ReplayMinSamples,
        ReplaySeed = ReplaySeed
    };

    /// <summary>儲存節點回放設定（重開專案時可還原 UI 選項）。</summary>
    public static void SaveProjectSettings(string nodeDir, TrainingReplaySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var copy = settings.Clone();
        copy.Clamp();
        Directory.CreateDirectory(nodeDir);
        JsonFileStore.Write(Path.Combine(nodeDir, ProjectSettingsFileName), copy);
    }

    /// <summary>嘗試讀取節點回放設定；找不到或毀損時回傳 null。</summary>
    public static TrainingReplaySettings? TryLoadProjectSettings(string nodeDir)
    {
        var path = Path.Combine(nodeDir, ProjectSettingsFileName);
        if (!File.Exists(path))
            return null;
        try
        {
            var doc = JsonFileStore.Read<TrainingReplaySettings>(path, "續訓回放設定");
            doc.Clamp();
            return doc;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>P1-7：續訓舊樣本回放抽樣結果與真實統計。</summary>
public sealed class TrainingReplayResult
{
    /// <summary>最終送入訓練的樣本清單（本次新樣本＋抽出的舊回放樣本，已去重）。</summary>
    public List<SegmentationTrainSample> MergedSamples { get; init; } = new();

    /// <summary>本次增量／輸入樣本數。</summary>
    public int NewSampleCount { get; init; }

    /// <summary>實際回放混入的舊樣本總數。</summary>
    public int ReplayedOldSampleCount { get; init; }

    /// <summary>實際回放的舊 OK（純背景）樣本數。</summary>
    public int ReplayedOldOkCount { get; init; }

    /// <summary>實際回放的舊 NG（含前景缺陷）樣本數。</summary>
    public int ReplayedOldNgCount { get; init; }

    /// <summary>合併後的總訓練樣本數。</summary>
    public int TotalSampleCount => MergedSamples.Count;

    /// <summary>實際回放的舊樣本 ImageId 清單（依抽樣結果保留順序）。</summary>
    public List<string> ReplayedSampleIds { get; init; } = new();

    /// <summary>本次抽樣實際使用的確定性種子。</summary>
    public int EffectiveSeed { get; init; }

    /// <summary>可讀的繁體中文摘要。</summary>
    public string SummaryMessage { get; init; } = "";
}

/// <summary>
/// P1-7：續訓舊樣本分層回放抽樣器（Incremental Replay）。
/// 依確定性種子從前版訓練樣本池中同時保留舊 OK 與舊 NG 樣本，避免只抽到單一類別。
/// </summary>
public static class TrainingReplaySampler
{
    /// <summary>判斷訓練樣本是否含有前景瑕疵像素（NG）。</summary>
    public static bool HasForegroundDefect(SegmentationTrainSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        var label = sample.Label;
        for (int i = 0; i < label.Length; i++)
        {
            if (label[i] > 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 依前版樣本 ID 清單與設定，從可用樣本池中做分層確定性抽樣並與本次新樣本合併去重。
    /// </summary>
    /// <param name="previousSampleIds">上次模型版本記錄的舊訓練樣本 ImageId 清單。</param>
    /// <param name="currentSamples">本次要送進續訓的樣本清單（例如新增的增量樣本）。</param>
    /// <param name="replayPool">可供取回舊樣本的候選樣本池（例如專案既有已標注樣本）。</param>
    /// <param name="settings">回放設定。</param>
    /// <param name="fallbackSeed">當 settings.ReplaySeed == 0 時使用的訓練種子。</param>
    public static TrainingReplayResult Select(
        IReadOnlyCollection<string>? previousSampleIds,
        IReadOnlyList<SegmentationTrainSample> currentSamples,
        IReadOnlyList<SegmentationTrainSample>? replayPool,
        TrainingReplaySettings settings,
        int fallbackSeed = 0)
    {
        ArgumentNullException.ThrowIfNull(currentSamples);
        ArgumentNullException.ThrowIfNull(settings);

        var cfg = settings.Clone();
        cfg.Clamp();

        // 先對本次樣本依 ImageId 去重，保留呼叫端順序。
        var merged = new List<SegmentationTrainSample>(currentSamples.Count);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in currentSamples)
        {
            if (s is null || string.IsNullOrWhiteSpace(s.ImageId))
                continue;
            if (seenIds.Add(s.ImageId))
                merged.Add(s);
        }

        int newCount = merged.Count;
        int effectiveSeed = cfg.ReplaySeed != 0 ? cfg.ReplaySeed : (fallbackSeed != 0 ? fallbackSeed : 42);

        if (!cfg.EnableReplayOnResume ||
            previousSampleIds is null || previousSampleIds.Count == 0 ||
            replayPool is null || replayPool.Count == 0 ||
            (cfg.ReplayOldSampleRatio <= 0 && cfg.ReplayMinSamples <= 0))
        {
            return new TrainingReplayResult
            {
                MergedSamples = merged,
                NewSampleCount = newCount,
                ReplayedOldSampleCount = 0,
                ReplayedOldOkCount = 0,
                ReplayedOldNgCount = 0,
                ReplayedSampleIds = new List<string>(),
                EffectiveSeed = effectiveSeed,
                SummaryMessage = $"續訓未混入額外舊樣本（本次 {newCount} 張）。"
            };
        }

        var prevSet = new HashSet<string>(previousSampleIds.Where(id => !string.IsNullOrWhiteSpace(id)), StringComparer.Ordinal);

        // 收集「屬於前版且不在本次樣本中」的舊樣本，並依 ImageId 排序確保與輸入順序無關。
        var candidateById = new Dictionary<string, SegmentationTrainSample>(StringComparer.Ordinal);
        foreach (var s in replayPool)
        {
            if (s is null || string.IsNullOrWhiteSpace(s.ImageId))
                continue;
            if (!prevSet.Contains(s.ImageId) || seenIds.Contains(s.ImageId))
                continue;
            candidateById.TryAdd(s.ImageId, s);
        }

        if (candidateById.Count == 0)
        {
            return new TrainingReplayResult
            {
                MergedSamples = merged,
                NewSampleCount = newCount,
                ReplayedOldSampleCount = 0,
                ReplayedOldOkCount = 0,
                ReplayedOldNgCount = 0,
                ReplayedSampleIds = new List<string>(),
                EffectiveSeed = effectiveSeed,
                SummaryMessage = $"續訓回放無可額外混入的舊樣本（本次 {newCount} 張）。"
            };
        }

        var candidates = candidateById.Values
            .OrderBy(s => s.ImageId, StringComparer.Ordinal)
            .ToList();

        int byRatio = (int)Math.Round(candidates.Count * cfg.ReplayOldSampleRatio, MidpointRounding.AwayFromZero);
        if (cfg.ReplayOldSampleRatio > 0 && byRatio == 0)
            byRatio = 1;
        int targetCount = Math.Clamp(Math.Max(byRatio, cfg.ReplayMinSamples), 0, candidates.Count);

        if (targetCount == 0)
        {
            return new TrainingReplayResult
            {
                MergedSamples = merged,
                NewSampleCount = newCount,
                ReplayedOldSampleCount = 0,
                ReplayedOldOkCount = 0,
                ReplayedOldNgCount = 0,
                ReplayedSampleIds = new List<string>(),
                EffectiveSeed = effectiveSeed,
                SummaryMessage = $"續訓回放目標張數為 0（本次 {newCount} 張）。"
            };
        }

        var oldNg = new List<SegmentationTrainSample>();
        var oldOk = new List<SegmentationTrainSample>();
        foreach (var s in candidates)
        {
            if (HasForegroundDefect(s))
                oldNg.Add(s);
            else
                oldOk.Add(s);
        }

        var rng = new Random(effectiveSeed);
        ShuffleDeterministic(oldNg, rng);
        ShuffleDeterministic(oldOk, rng);

        int ngTake;
        int okTake;
        if (oldNg.Count > 0 && oldOk.Count > 0 && targetCount >= 2)
        {
            // 按舊樣本原本的 NG／OK 佔比配置，並保證兩類至少各取 1 筆，避免只抽到單一類別。
            double ngProportion = (double)oldNg.Count / candidates.Count;
            ngTake = (int)Math.Round(targetCount * ngProportion, MidpointRounding.AwayFromZero);
            ngTake = Math.Clamp(ngTake, 1, Math.Min(oldNg.Count, targetCount - 1));
            okTake = Math.Min(oldOk.Count, targetCount - ngTake);

            int remaining = targetCount - (ngTake + okTake);
            if (remaining > 0)
            {
                int extraNg = Math.Min(remaining, oldNg.Count - ngTake);
                ngTake += extraNg;
                remaining -= extraNg;
                if (remaining > 0)
                    okTake += Math.Min(remaining, oldOk.Count - okTake);
            }
        }
        else if (oldNg.Count > 0 && oldOk.Count == 0)
        {
            ngTake = Math.Min(targetCount, oldNg.Count);
            okTake = 0;
        }
        else if (oldOk.Count > 0 && oldNg.Count == 0)
        {
            ngTake = 0;
            okTake = Math.Min(targetCount, oldOk.Count);
        }
        else
        {
            // targetCount == 1 且兩類都有：依確定性亂數或優先選 NG 皆可，這裡依原本比例決定
            bool pickNg = rng.NextDouble() < (double)oldNg.Count / candidates.Count;
            ngTake = pickNg ? 1 : 0;
            okTake = pickNg ? 0 : 1;
        }

        var replayed = new List<SegmentationTrainSample>(ngTake + okTake);
        for (int i = 0; i < ngTake; i++)
            replayed.Add(oldNg[i]);
        for (int i = 0; i < okTake; i++)
            replayed.Add(oldOk[i]);

        // 依 ImageId 排序回放清單，使輸出與後續雜湊完全可預期。
        replayed.Sort((a, b) => StringComparer.Ordinal.Compare(a.ImageId, b.ImageId));

        var replayedIds = new List<string>(replayed.Count);
        foreach (var s in replayed)
        {
            if (seenIds.Add(s.ImageId))
            {
                merged.Add(s);
                replayedIds.Add(s.ImageId);
            }
        }

        return new TrainingReplayResult
        {
            MergedSamples = merged,
            NewSampleCount = newCount,
            ReplayedOldSampleCount = replayedIds.Count,
            ReplayedOldOkCount = okTake,
            ReplayedOldNgCount = ngTake,
            ReplayedSampleIds = replayedIds,
            EffectiveSeed = effectiveSeed,
            SummaryMessage = $"續訓回放已混入舊樣本 {replayedIds.Count} 張（NG {ngTake}／OK {okTake}，種子 {effectiveSeed}），加上新樣本 {newCount} 張共 {merged.Count} 張。"
        };
    }

    private static void ShuffleDeterministic<T>(List<T> items, Random rng)
    {
        for (int i = items.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }
}
