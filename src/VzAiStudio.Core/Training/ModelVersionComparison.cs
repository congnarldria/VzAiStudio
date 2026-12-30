using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Training;

/// <summary>P1-7：訓練資料集確定性指紋計算結果。</summary>
public sealed class DatasetFingerprintResult
{
    /// <summary>64 碼小寫十六進位 SHA256 指紋。</summary>
    public string Sha256 { get; init; } = "";

    /// <summary>前 8 碼簡稱，供 UI 列表顯示。</summary>
    public string ShortSha256 => Sha256.Length >= 8 ? Sha256[..8] : Sha256;

    public int TrainSampleCount { get; init; }
    public int ValidationSampleCount { get; init; }
    public int ForegroundSampleCount { get; init; }
    public int OkSampleCount { get; init; }
    public List<string> SampleIds { get; init; } = new();
    public List<string> ForegroundSampleIds { get; init; } = new();
    public List<string> OkSampleIds { get; init; } = new();
}

/// <summary>
/// P1-7：資料指紋計算引擎。
/// 對訓練樣本的 ImageId、尺寸、影像雜湊、標注／Focus／Ignore 遮罩雜湊排序後計算確定性 SHA256。
/// 相同資料不論輸入順序必產生相同 SHA256；任何樣本增減或任一標注／影像像素更動必產生不同 SHA256。
/// </summary>
public static class DatasetFingerprintEngine
{
    public static DatasetFingerprintResult Compute(
        IReadOnlyList<SegmentationTrainSample> trainSamples,
        IReadOnlyList<SegmentationTrainSample>? validationSamples = null)
    {
        ArgumentNullException.ThrowIfNull(trainSamples);

        var entries = new List<(string ImageId, int Width, int Height, int Channels, string ImageHash, string LabelHash, string FocusHash, string IgnoreHash, bool HasFg)>(trainSamples.Count);
        foreach (var s in trainSamples)
        {
            if (s is null)
                continue;
            var imgHash = HashBytes(s.Image);
            var labelBytes = s.Label is { Length: > 0 }
                ? MemoryMarshal.AsBytes(s.Label.AsSpan())
                : ReadOnlySpan<byte>.Empty;
            var lblHash = HashSpan(labelBytes);
            var focusHash = HashBytes(s.Focus);
            var ignoreHash = HashBytes(s.Ignore);
            bool hasFg = TrainingReplaySampler.HasForegroundDefect(s);
            entries.Add((s.ImageId ?? "", s.Width, s.Height, s.Channels, imgHash, lblHash, focusHash, ignoreHash, hasFg));
        }

        // 依 ImageId 與各雜湊確定性排序，確保輸入順序不同仍得出完全相同 SHA256。
        entries.Sort((a, b) =>
        {
            int c = StringComparer.Ordinal.Compare(a.ImageId, b.ImageId);
            if (c != 0) return c;
            c = a.Width.CompareTo(b.Width);
            if (c != 0) return c;
            c = a.Height.CompareTo(b.Height);
            if (c != 0) return c;
            c = StringComparer.Ordinal.Compare(a.ImageHash, b.ImageHash);
            if (c != 0) return c;
            return StringComparer.Ordinal.Compare(a.LabelHash, b.LabelHash);
        });

        var sb = new StringBuilder(entries.Count * 160 + 32);
        sb.Append("vz-dataset-fp-v1|count=").Append(entries.Count).Append('\n');

        var sampleIds = new List<string>(entries.Count);
        var fgIds = new List<string>();
        var okIds = new List<string>();
        int fgCount = 0;
        int okCount = 0;

        foreach (var e in entries)
        {
            sb.Append(e.ImageId).Append('|')
              .Append(e.Width).Append('x').Append(e.Height).Append('x').Append(e.Channels).Append('|')
              .Append(e.ImageHash).Append('|')
              .Append(e.LabelHash).Append('|')
              .Append(e.FocusHash).Append('|')
              .Append(e.IgnoreHash).Append('\n');

            if (!string.IsNullOrWhiteSpace(e.ImageId))
            {
                sampleIds.Add(e.ImageId);
                if (e.HasFg) fgIds.Add(e.ImageId);
                else okIds.Add(e.ImageId);
            }
            if (e.HasFg) fgCount++;
            else okCount++;
        }

        var sha = HashBytes(Encoding.UTF8.GetBytes(sb.ToString()));
        return new DatasetFingerprintResult
        {
            Sha256 = sha,
            TrainSampleCount = entries.Count,
            ValidationSampleCount = validationSamples?.Count ?? 0,
            ForegroundSampleCount = fgCount,
            OkSampleCount = okCount,
            SampleIds = sampleIds.Distinct(StringComparer.Ordinal).ToList(),
            ForegroundSampleIds = fgIds.Distinct(StringComparer.Ordinal).ToList(),
            OkSampleIds = okIds.Distinct(StringComparer.Ordinal).ToList()
        };
    }

    private static string HashBytes(byte[]? data) =>
        data is { Length: > 0 } ? HashSpan(data.AsSpan()) : HashSpan(ReadOnlySpan<byte>.Empty);

    private static string HashSpan(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

/// <summary>P1-7：模型版本訓練參數關鍵摘要。</summary>
public sealed class ModelVersionParamSummary
{
    public int InputWidth { get; set; }
    public int InputHeight { get; set; }
    public string Architecture { get; set; } = "";
    public string ChannelMode { get; set; } = "";
    public string ColorPreprocessMode { get; set; } = "";
    public string LossMode { get; set; } = "";
    public double TverskyAlpha { get; set; } = 0.3;
    public double TverskyBeta { get; set; } = 0.7;
    public bool UsePixelOhem { get; set; }
    public double OhemTopKRatio { get; set; } = 0.25;
    public bool UseEma { get; set; }
    public double EmaDecay { get; set; }
    public bool KeepBestValidationCheckpoint { get; set; }
    public bool EnableTiling { get; set; }
    public int TileWidth { get; set; }
    public int TileHeight { get; set; }
    public int TileOverlap { get; set; }
    public bool EnableDefectCopyPaste { get; set; }
    public bool EnableReplayOnResume { get; set; }
    public double ReplayOldSampleRatio { get; set; }
    public int ReplayMinSamples { get; set; }
    public int ReplaySeed { get; set; }
    public string Device { get; set; } = "";
    public int BatchSize { get; set; }
    public int Epochs { get; set; }
    public int Seed { get; set; }
}

/// <summary>P1-7：單次訓練產出的模型版本快照中繼資料。</summary>
public sealed class ModelVersionSnapshot
{
    public string Format { get; set; } = StudioFormat.ModelVersionFormatId;
    public int FormatVersion { get; set; } = StudioFormat.CurrentFormatVersion;
    public string VersionId { get; set; } = "";
    public string NodeId { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public bool IsResume { get; set; }
    public string? ParentVersionId { get; set; }

    // ===== 資料指紋與樣本統計 =====
    public string DatasetFingerprint { get; set; } = "";
    public int TrainSampleCount { get; set; }
    public int ValidationSampleCount { get; set; }
    public int ForegroundSampleCount { get; set; }
    public int OkSampleCount { get; set; }
    public List<string> SampleIds { get; set; } = new();
    public List<string> ForegroundSampleIds { get; set; } = new();
    public List<string> OkSampleIds { get; set; } = new();

    // ===== 續訓回放統計 =====
    public bool ReplayEnabled { get; set; }
    public double ReplayOldSampleRatio { get; set; }
    public int ReplaySeed { get; set; }
    public int ReplayNewSampleCount { get; set; }
    public int ReplayedOldSampleCount { get; set; }
    public int ReplayedOldOkCount { get; set; }
    public int ReplayedOldNgCount { get; set; }
    public List<string> ReplayedSampleIds { get; set; } = new();

    // ===== 真實指標與耗時 =====
    public double TrainingElapsedMs { get; set; }
    public double FinalLoss { get; set; }
    public double BestLoss { get; set; }
    public int BestEpoch { get; set; }
    public int EpochsFinished { get; set; }
    public bool UsedEma { get; set; }
    public string BestWeightSource { get; set; } = "";
    public double? BestValLoss { get; set; }
    public double? BestValDice { get; set; }

    // ===== 評估指標（執行評估後寫入真實數值；未評估時維持 null） =====
    public double? PixelIoU { get; set; }
    public double? PixelDice { get; set; }
    public double? ImageMissRate { get; set; }
    public double? ImageOverkillRate { get; set; }
    public double? ImageF1 { get; set; }
    public DateTimeOffset? EvaluatedAt { get; set; }

    // ===== 參數摘要與模型檔案 =====
    public ModelVersionParamSummary Parameters { get; set; } = new();
    public string ModelFingerprint { get; set; } = "";
    public string WeightsFile { get; set; } = StudioFormat.ModelWeightsFileName;

    [JsonIgnore]
    public string DatasetFingerprintShort =>
        DatasetFingerprint.Length >= 8 ? DatasetFingerprint[..8] : DatasetFingerprint;
}

/// <summary>P1-7：兩版本間單一訓練參數變更紀錄。</summary>
public sealed class ModelParameterChange
{
    public string ParameterName { get; init; } = "";
    public string BaselineValue { get; init; } = "";
    public string CandidateValue { get; init; } = "";
}

/// <summary>P1-7：兩個模型版本的並排比較結果。</summary>
public sealed class ModelVersionComparisonResult
{
    public string BaselineVersionId { get; init; } = "";
    public string CandidateVersionId { get; init; } = "";
    public bool SameDatasetFingerprint { get; init; }
    public string BaselineDatasetFingerprint { get; init; } = "";
    public string CandidateDatasetFingerprint { get; init; } = "";
    public List<string> AddedSampleIds { get; init; } = new();
    public List<string> RemovedSampleIds { get; init; } = new();
    public int CommonSampleCount { get; init; }

    public double DeltaFinalLoss { get; init; }
    public double DeltaBestLoss { get; init; }
    public double DeltaTrainingElapsedMs { get; init; }
    public double? DeltaBestValLoss { get; init; }
    public double? DeltaBestValDice { get; init; }
    public double? DeltaPixelIoU { get; init; }
    public double? DeltaPixelDice { get; init; }
    public double? DeltaImageMissRate { get; init; }
    public double? DeltaImageOverkillRate { get; init; }
    public double? DeltaImageF1 { get; init; }

    public List<ModelParameterChange> ParameterChanges { get; init; } = new();
    public string SummaryText { get; init; } = "";
}

/// <summary>P1-7：還原歷史模型快照結果。</summary>
public sealed class ModelVersionRestoreResult
{
    public bool Success { get; init; }
    public string VersionId { get; init; } = "";
    public string Message { get; init; } = "";
    public ModelVersionSnapshot? RestoredSnapshot { get; init; }
}

/// <summary>
/// P1-7：模型版本快照管理、並排差異比較與安全還原引擎。
/// </summary>
public static class ModelVersionComparisonEngine
{
    private static readonly string[] SnapshotArtifactFiles =
    [
        StudioFormat.ModelWeightsFileName,
        ExternalData.TrainingProvenanceStore.EvaluationWeightsFileName,
        ExternalData.TrainingProvenanceStore.FileName,
        ExternalData.TrainingProvenanceStore.MarkerFileName,
        StudioFormat.ModelMetaFileName,
        StudioFormat.ModelOptimizerFileName,
        StudioFormat.ModelEmaWeightsFileName,
        StudioFormat.ModelBestWeightsFileName,
        StudioFormat.ModelLastWeightsFileName,
        StudioFormat.ResumeMetaFileName,
        StudioFormat.CurvesFileName
    ];

    public static string VersionsRootDir(string projectRoot, string nodeId) =>
        Path.Combine(SegmentationTrainingService.NodeDir(projectRoot, nodeId), StudioFormat.ModelVersionsFolderName);

    public static string SnapshotDir(string projectRoot, string nodeId, string versionId)
    {
        var safeId = SegmentationService.ValidateId(versionId, "模型版本識別碼");
        return PathGuard.ResolveInside(VersionsRootDir(projectRoot, nodeId), safeId, "模型版本識別碼");
    }

    public static string SnapshotMetaPath(string projectRoot, string nodeId, string versionId) =>
        Path.Combine(SnapshotDir(projectRoot, nodeId, versionId), StudioFormat.ModelVersionSnapshotFileName);

    /// <summary>產生唯一且路徑安全的版本識別碼（依 UTC+8／本機時間戳加上流水號避免碰撞）。</summary>
    public static string AllocateVersionId(string projectRoot, string nodeId, DateTimeOffset createdAt)
    {
        var root = VersionsRootDir(projectRoot, nodeId);
        var baseId = "v" + createdAt.ToString("yyyyMMdd-HHmmss-fff");
        var candidate = baseId;
        int seq = 2;
        while (Directory.Exists(Path.Combine(root, candidate)))
        {
            candidate = $"{baseId}-{seq}";
            seq++;
        }
        return candidate;
    }

    /// <summary>將當前活躍模型權重與中繼檔備份成一份不可變的歷史版本快照。</summary>
    public static ModelVersionSnapshot RecordSnapshot(
        string projectRoot,
        string nodeId,
        ModelVersionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (string.IsNullOrWhiteSpace(snapshot.VersionId))
            snapshot.VersionId = AllocateVersionId(projectRoot, nodeId, snapshot.CreatedAt == default ? DateTimeOffset.Now : snapshot.CreatedAt);
        if (snapshot.CreatedAt == default)
            snapshot.CreatedAt = DateTimeOffset.Now;

        snapshot.Format = StudioFormat.ModelVersionFormatId;
        snapshot.FormatVersion = StudioFormat.CurrentFormatVersion;
        snapshot.NodeId = nodeId;
        snapshot.SampleIds ??= new List<string>();
        snapshot.ForegroundSampleIds ??= new List<string>();
        snapshot.OkSampleIds ??= new List<string>();
        snapshot.ReplayedSampleIds ??= new List<string>();
        snapshot.Parameters ??= new ModelVersionParamSummary();

        var nodeDir = SegmentationTrainingService.NodeDir(projectRoot, nodeId);
        var snapDir = SnapshotDir(projectRoot, nodeId, snapshot.VersionId);
        Directory.CreateDirectory(snapDir);
        if (snapshot.WeightsFile == ExternalData.TrainingProvenanceStore.EvaluationWeightsFileName)
            ExternalData.TrainingProvenanceStore.RenameSegmentWeights(nodeDir, true);
        foreach (var stale in new[] { StudioFormat.ModelWeightsFileName, ExternalData.TrainingProvenanceStore.EvaluationWeightsFileName, ExternalData.TrainingProvenanceStore.FileName, ExternalData.TrainingProvenanceStore.MarkerFileName })
            if (!File.Exists(Path.Combine(nodeDir, stale))) File.Delete(Path.Combine(snapDir, stale));

        foreach (var fileName in SnapshotArtifactFiles)
        {
            var src = Path.Combine(nodeDir, fileName);
            if (!File.Exists(src))
                continue;
            var dst = Path.Combine(snapDir, fileName);
            AtomicFileWriter.WriteAllBytes(dst, File.ReadAllBytes(src));
        }

        JsonFileStore.Write(SnapshotMetaPath(projectRoot, nodeId, snapshot.VersionId), snapshot);
        return snapshot;
    }

    /// <summary>列出指定分割節點的所有歷史模型版本（依建立時間倒序）。</summary>
    public static IReadOnlyList<ModelVersionSnapshot> ListVersions(string projectRoot, string nodeId)
    {
        var root = VersionsRootDir(projectRoot, nodeId);
        if (!Directory.Exists(root))
            return Array.Empty<ModelVersionSnapshot>();

        var list = new List<ModelVersionSnapshot>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var metaPath = Path.Combine(dir, StudioFormat.ModelVersionSnapshotFileName);
            if (!File.Exists(metaPath))
                continue;
            try
            {
                var doc = JsonFileStore.Read<ModelVersionSnapshot>(metaPath, "模型版本快照");
                doc.SampleIds ??= new List<string>();
                doc.ForegroundSampleIds ??= new List<string>();
                doc.OkSampleIds ??= new List<string>();
                doc.ReplayedSampleIds ??= new List<string>();
                doc.Parameters ??= new ModelVersionParamSummary();
                list.Add(doc);
            }
            catch
            {
                // 容錯略過毀損快照，避免影響其餘版本顯示。
            }
        }

        return list
            .OrderByDescending(v => v.CreatedAt)
            .ThenByDescending(v => v.VersionId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>嘗試讀取指定版本的快照中繼資料。</summary>
    public static ModelVersionSnapshot? TryLoadVersion(string projectRoot, string nodeId, string versionId)
    {
        if (string.IsNullOrWhiteSpace(versionId))
            return null;
        try
        {
            var path = SnapshotMetaPath(projectRoot, nodeId, versionId);
            if (!File.Exists(path))
                return null;
            var doc = JsonFileStore.Read<ModelVersionSnapshot>(path, "模型版本快照");
            doc.SampleIds ??= new List<string>();
            doc.ForegroundSampleIds ??= new List<string>();
            doc.OkSampleIds ??= new List<string>();
            doc.ReplayedSampleIds ??= new List<string>();
            doc.Parameters ??= new ModelVersionParamSummary();
            return doc;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>將真實評估指標寫回指定模型版本快照（未評估時不寫假數值）。</summary>
    public static ModelVersionSnapshot? UpdateEvaluationMetrics(
        string projectRoot,
        string nodeId,
        string versionId,
        SegmentationDetailedEvaluation detailed)
    {
        ArgumentNullException.ThrowIfNull(detailed);
        if (!detailed.HasData)
            return null;
        return UpdateEvaluationMetrics(
            projectRoot,
            nodeId,
            versionId,
            pixelIoU: detailed.PixelLevel.IoU,
            pixelDice: detailed.PixelLevel.Dice,
            imageMissRate: detailed.ImageLevel.MissRate,
            imageOverkillRate: detailed.ImageLevel.OverkillRate,
            imageF1: detailed.ImageLevel.F1);
    }

    /// <summary>將指定真實評估指標寫回指定模型版本快照。</summary>
    public static ModelVersionSnapshot? UpdateEvaluationMetrics(
        string projectRoot,
        string nodeId,
        string versionId,
        double? pixelIoU,
        double? pixelDice,
        double? imageMissRate,
        double? imageOverkillRate,
        double? imageF1)
    {
        var snap = TryLoadVersion(projectRoot, nodeId, versionId);
        if (snap is null)
            return null;

        snap.PixelIoU = pixelIoU;
        snap.PixelDice = pixelDice;
        snap.ImageMissRate = imageMissRate;
        snap.ImageOverkillRate = imageOverkillRate;
        snap.ImageF1 = imageF1;
        snap.EvaluatedAt = DateTimeOffset.Now;

        JsonFileStore.Write(SnapshotMetaPath(projectRoot, nodeId, versionId), snap);
        return snap;
    }

    /// <summary>並排比較兩個模型版本（candidate − baseline）。</summary>
    public static ModelVersionComparisonResult Compare(ModelVersionSnapshot baseline, ModelVersionSnapshot candidate)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);

        var baseSet = new HashSet<string>(baseline.SampleIds ?? [], StringComparer.Ordinal);
        var candSet = new HashSet<string>(candidate.SampleIds ?? [], StringComparer.Ordinal);

        var added = candSet.Except(baseSet, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var removed = baseSet.Except(candSet, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        int common = baseSet.Intersect(candSet, StringComparer.Ordinal).Count();
        bool sameFp = !string.IsNullOrEmpty(baseline.DatasetFingerprint) &&
                      string.Equals(baseline.DatasetFingerprint, candidate.DatasetFingerprint, StringComparison.OrdinalIgnoreCase);

        var deltaValLoss = SubtractNullable(candidate.BestValLoss, baseline.BestValLoss);
        var deltaValDice = SubtractNullable(candidate.BestValDice, baseline.BestValDice);
        var deltaIoU = SubtractNullable(candidate.PixelIoU, baseline.PixelIoU);
        var deltaDice = SubtractNullable(candidate.PixelDice, baseline.PixelDice);
        var deltaMiss = SubtractNullable(candidate.ImageMissRate, baseline.ImageMissRate);
        var deltaOver = SubtractNullable(candidate.ImageOverkillRate, baseline.ImageOverkillRate);
        var deltaF1 = SubtractNullable(candidate.ImageF1, baseline.ImageF1);

        var changes = DiffParameters(baseline.Parameters ?? new ModelVersionParamSummary(), candidate.Parameters ?? new ModelVersionParamSummary());

        var sb = new StringBuilder();
        sb.AppendLine($"版本比較：{baseline.VersionId}（基準） → {candidate.VersionId}（對照）");
        sb.AppendLine(sameFp
            ? $"資料指紋：相同（{baseline.DatasetFingerprintShort}，共 {common} 張樣本）"
            : $"資料指紋：不同（{baseline.DatasetFingerprintShort} → {candidate.DatasetFingerprintShort}；共同 {common} 張，新增 {added.Count} 張，移除 {removed.Count} 張）");
        sb.AppendLine($"最終 Loss：{baseline.FinalLoss:0.####} → {candidate.FinalLoss:0.####}（Δ {FormatSigned(candidate.FinalLoss - baseline.FinalLoss, "0.####")}）");
        sb.AppendLine($"最佳 Loss：{baseline.BestLoss:0.####} → {candidate.BestLoss:0.####}（Δ {FormatSigned(candidate.BestLoss - baseline.BestLoss, "0.####")}）");
        sb.AppendLine($"訓練耗時：{baseline.TrainingElapsedMs:0} ms → {candidate.TrainingElapsedMs:0} ms（Δ {FormatSigned(candidate.TrainingElapsedMs - baseline.TrainingElapsedMs, "0")} ms）");

        if (deltaValDice.HasValue)
            sb.AppendLine($"驗證 Dice：{baseline.BestValDice:P2} → {candidate.BestValDice:P2}（Δ {FormatSignedPercent(deltaValDice.Value)}）");
        if (deltaIoU.HasValue)
            sb.AppendLine($"像素 IoU：{baseline.PixelIoU:P2} → {candidate.PixelIoU:P2}（Δ {FormatSignedPercent(deltaIoU.Value)}）");
        if (deltaDice.HasValue)
            sb.AppendLine($"像素 Dice：{baseline.PixelDice:P2} → {candidate.PixelDice:P2}（Δ {FormatSignedPercent(deltaDice.Value)}）");
        if (deltaMiss.HasValue)
            sb.AppendLine($"圖級漏殺率：{baseline.ImageMissRate:P2} → {candidate.ImageMissRate:P2}（Δ {FormatSignedPercent(deltaMiss.Value)}）");
        if (deltaOver.HasValue)
            sb.AppendLine($"圖級過殺率：{baseline.ImageOverkillRate:P2} → {candidate.ImageOverkillRate:P2}（Δ {FormatSignedPercent(deltaOver.Value)}）");
        if (deltaF1.HasValue)
            sb.AppendLine($"圖級 F1：{baseline.ImageF1:P2} → {candidate.ImageF1:P2}（Δ {FormatSignedPercent(deltaF1.Value)}）");

        if (changes.Count == 0)
        {
            sb.AppendLine("參數變更：無差異。");
        }
        else
        {
            sb.AppendLine($"參數變更（{changes.Count} 項）：");
            foreach (var ch in changes)
                sb.AppendLine($"  • {ch.ParameterName}：{ch.BaselineValue} → {ch.CandidateValue}");
        }

        return new ModelVersionComparisonResult
        {
            BaselineVersionId = baseline.VersionId,
            CandidateVersionId = candidate.VersionId,
            SameDatasetFingerprint = sameFp,
            BaselineDatasetFingerprint = baseline.DatasetFingerprint,
            CandidateDatasetFingerprint = candidate.DatasetFingerprint,
            AddedSampleIds = added,
            RemovedSampleIds = removed,
            CommonSampleCount = common,
            DeltaFinalLoss = candidate.FinalLoss - baseline.FinalLoss,
            DeltaBestLoss = candidate.BestLoss - baseline.BestLoss,
            DeltaTrainingElapsedMs = candidate.TrainingElapsedMs - baseline.TrainingElapsedMs,
            DeltaBestValLoss = deltaValLoss,
            DeltaBestValDice = deltaValDice,
            DeltaPixelIoU = deltaIoU,
            DeltaPixelDice = deltaDice,
            DeltaImageMissRate = deltaMiss,
            DeltaImageOverkillRate = deltaOver,
            DeltaImageF1 = deltaF1,
            ParameterChanges = changes,
            SummaryText = sb.ToString().TrimEnd()
        };
    }

    /// <summary>
    /// 安全還原／切換到指定歷史版本快照：
    /// 覆寫活躍模型權重與 model-meta.json、更新權重檔修改時間使原生推論快取自動重載、並清除節點預測快取。
    /// </summary>
    public static ModelVersionRestoreResult RestoreVersion(
        string projectRoot,
        string nodeId,
        string versionId,
        SegmentationTrainingService? trainingService = null)
    {
        var snap = TryLoadVersion(projectRoot, nodeId, versionId);
        if (snap is null)
        {
            return new ModelVersionRestoreResult
            {
                Success = false,
                VersionId = versionId,
                Message = $"找不到模型版本快照：{versionId}"
            };
        }

        var snapDir = SnapshotDir(projectRoot, nodeId, versionId);
        var srcWeights = ExternalData.TrainingProvenanceStore.SegmentWeightsIn(snapDir);
        var srcMeta = Path.Combine(snapDir, StudioFormat.ModelMetaFileName);
        if (!File.Exists(srcWeights) || !File.Exists(srcMeta))
        {
            return new ModelVersionRestoreResult
            {
                Success = false,
                VersionId = versionId,
                Message = $"版本 {versionId} 缺少必要檔案（model.vzseg.pt 或 model-meta.json），無法還原。"
            };
        }

        var nodeDir = SegmentationTrainingService.NodeDir(projectRoot, nodeId);
        Directory.CreateDirectory(nodeDir);

        var currentWeights = ExternalData.TrainingProvenanceStore.SegmentWeightsIn(nodeDir);
        DateTime prevWeightsMtime = File.Exists(currentWeights) ? File.GetLastWriteTimeUtc(currentWeights) : DateTime.MinValue;
        // 來源紀錄與檔名跟著還原的版本走，不沿用目前模型的。
        foreach (var stale in new[] { Path.GetFileName(srcWeights) == StudioFormat.ModelWeightsFileName ? ExternalData.TrainingProvenanceStore.EvaluationWeightsFileName : StudioFormat.ModelWeightsFileName,
                     ExternalData.TrainingProvenanceStore.FileName, ExternalData.TrainingProvenanceStore.MarkerFileName })
            File.Delete(Path.Combine(nodeDir, stale));
        var dstWeights = Path.Combine(nodeDir, Path.GetFileName(srcWeights));

        // 複製快照內所有存在的模型與中繼檔回活躍節點目錄。
        foreach (var fileName in SnapshotArtifactFiles)
        {
            var src = Path.Combine(snapDir, fileName);
            if (!File.Exists(src))
                continue;
            var dst = Path.Combine(nodeDir, fileName);
            AtomicFileWriter.WriteAllBytes(dst, File.ReadAllBytes(src));
        }

        // 確保 model.vzseg.pt 的修改時間嚴格變化，讓原生 DLL 的 (path, mtime, size) 快取鍵強制失效重載。
        var nextMtime = DateTime.UtcNow;
        if (nextMtime <= prevWeightsMtime)
            nextMtime = prevWeightsMtime.AddMilliseconds(20);
        File.SetLastWriteTimeUtc(dstWeights, nextMtime);

        // 更新 model-meta.json 中的 ActiveVersionId，並同步清除推薦集與預測快取。
        var service = trainingService ?? new SegmentationTrainingService();
        var meta = service.TryLoadMeta(projectRoot, nodeId);
        if (meta is not null)
        {
            meta.ActiveVersionId = snap.VersionId;
            service.SaveMeta(projectRoot, meta);

            var split = service.LoadSplitOrDefault(projectRoot, nodeId);
            DatasetSplitService.ClearRecommendationsIfModelChanged(split, meta.Fingerprint + "|restore|" + snap.VersionId);
            service.SaveSplit(projectRoot, split);
        }

        service.ClearNodePredictionCache(projectRoot, nodeId);

        return new ModelVersionRestoreResult
        {
            Success = true,
            VersionId = snap.VersionId,
            RestoredSnapshot = snap,
            Message = $"已還原模型至版本 {snap.VersionId}（資料指紋 {snap.DatasetFingerprintShort}），並已清除過期推理快取。"
        };
    }

    private static double? SubtractNullable(double? a, double? b) =>
        a.HasValue && b.HasValue ? a.Value - b.Value : null;

    private static string FormatSigned(double value, string fmt) =>
        (value >= 0 ? "+" : "") + value.ToString(fmt);

    private static string FormatSignedPercent(double value) =>
        (value >= 0 ? "+" : "") + value.ToString("P2");

    private static List<ModelParameterChange> DiffParameters(ModelVersionParamSummary a, ModelVersionParamSummary b)
    {
        var list = new List<ModelParameterChange>();
        void AddIfDiff(string name, string va, string vb)
        {
            if (!string.Equals(va, vb, StringComparison.Ordinal))
                list.Add(new ModelParameterChange { ParameterName = name, BaselineValue = va, CandidateValue = vb });
        }

        AddIfDiff("輸入尺寸", $"{a.InputWidth}x{a.InputHeight}", $"{b.InputWidth}x{b.InputHeight}");
        AddIfDiff("模型架構", a.Architecture, b.Architecture);
        AddIfDiff("通道模式", a.ChannelMode, b.ChannelMode);
        AddIfDiff("前處理模式", a.ColorPreprocessMode, b.ColorPreprocessMode);
        AddIfDiff("損失函數", a.LossMode, b.LossMode);
        if (string.Equals(a.LossMode, SegmentationLossSettings.FocalTverskyName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(b.LossMode, SegmentationLossSettings.FocalTverskyName, StringComparison.OrdinalIgnoreCase))
        {
            AddIfDiff("Tversky Alpha/Beta", $"{a.TverskyAlpha:0.##}/{a.TverskyBeta:0.##}", $"{b.TverskyAlpha:0.##}/{b.TverskyBeta:0.##}");
        }
        AddIfDiff("像素 OHEM", a.UsePixelOhem ? $"開啟({a.OhemTopKRatio:0.##})" : "關閉", b.UsePixelOhem ? $"開啟({b.OhemTopKRatio:0.##})" : "關閉");
        AddIfDiff("EMA 平滑", a.UseEma ? $"開啟({a.EmaDecay:0.####})" : "關閉", b.UseEma ? $"開啟({b.EmaDecay:0.####})" : "關閉");
        AddIfDiff("最佳驗證檢查點", a.KeepBestValidationCheckpoint ? "開啟" : "關閉", b.KeepBestValidationCheckpoint ? "開啟" : "關閉");
        AddIfDiff("高解析切片", a.EnableTiling ? $"開啟({a.TileWidth}x{a.TileHeight}/重疊{a.TileOverlap})" : "關閉", b.EnableTiling ? $"開啟({b.TileWidth}x{b.TileHeight}/重疊{b.TileOverlap})" : "關閉");
        AddIfDiff("瑕疵貼紙增強", a.EnableDefectCopyPaste ? "開啟" : "關閉", b.EnableDefectCopyPaste ? "開啟" : "關閉");
        AddIfDiff("續訓舊樣本回放", a.EnableReplayOnResume ? $"開啟(比例{a.ReplayOldSampleRatio:0.##}/種子{a.ReplaySeed})" : "關閉", b.EnableReplayOnResume ? $"開啟(比例{b.ReplayOldSampleRatio:0.##}/種子{b.ReplaySeed})" : "關閉");
        AddIfDiff("訓練輪數", a.Epochs.ToString(), b.Epochs.ToString());
        AddIfDiff("批次大小", a.BatchSize.ToString(), b.BatchSize.ToString());
        AddIfDiff("運算裝置", a.Device, b.Device);
        return list;
    }
}
