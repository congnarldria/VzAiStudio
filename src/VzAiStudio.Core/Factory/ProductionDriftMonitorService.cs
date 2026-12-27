using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Factory;

/// <summary>
/// P2-5：產線分數漂移監控與誤報回饋。
/// 資料存放於 &lt;projectDir&gt;\monitoring\（records.jsonl 逐行紀錄、baseline.json 基線）。
/// 所有 PSI、均值偏移、NG 率與回饋統計皆由實際紀錄計算；回流樣本透過專案既有影像匯入與資料劃分機制處理。
/// </summary>
public sealed class ProductionDriftMonitorService
{
    public const string FolderName = "monitoring";
    public const string RecordsFileName = "records.jsonl";
    public const string BaselineFileName = "baseline.json";
    public const int BinCount = 10;

    /// <summary>建立基線所需的最少樣本數。</summary>
    public const int MinimumBaselineSamples = 5;

    /// <summary>評估漂移所需的最少近期樣本數。</summary>
    public const int MinimumRecentSamples = 5;

    /// <summary>直方圖平滑量，避免比例為 0 造成除零或 ln(0)。</summary>
    public const double HistogramEpsilon = 1e-4;

    /// <summary>回流樣本套用的圖像 Tag 名稱。</summary>
    public const string FeedbackTagName = "回流待覆核";

    private static readonly ConcurrentDictionary<string, object> FileLocks = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions LineOptions = new(JsonFileStore.Options)
    {
        WriteIndented = false
    };

    private readonly string _projectDir;
    private readonly object _gate;

    public ProductionDriftMonitorService(string projectDir)
    {
        if (string.IsNullOrWhiteSpace(projectDir))
            throw new StudioException("產線漂移監控需要有效的專案目錄。");
        _projectDir = Path.GetFullPath(projectDir);
        MonitoringDirectory = Path.Combine(_projectDir, FolderName);
        RecordsPath = Path.Combine(MonitoringDirectory, RecordsFileName);
        BaselinePath = Path.Combine(MonitoringDirectory, BaselineFileName);
        _gate = FileLocks.GetOrAdd(RecordsPath, _ => new object());
    }

    public string ProjectDirectory => _projectDir;
    public string MonitoringDirectory { get; }
    public string RecordsPath { get; }
    public string BaselinePath { get; }

    public static string AlertLevelText(DriftAlertLevel level) => level switch
    {
        DriftAlertLevel.Normal => "正常",
        DriftAlertLevel.Warning => "注意",
        DriftAlertLevel.Alert => "告警",
        _ => "樣本不足"
    };

    public static string FeedbackKindText(ProductionFeedbackKind kind) => kind switch
    {
        ProductionFeedbackKind.FalsePositiveActualOk => "誤報（實際 OK）",
        ProductionFeedbackKind.FalseNegativeActualNg => "漏報（實際 NG）",
        _ => "未回饋"
    };

    // ───────────────────────── 紀錄讀寫 ─────────────────────────

    /// <summary>安全附加寫入一筆推論紀錄（同一檔案跨執行緒序列化）。</summary>
    public ProductionInferenceRecord RecordInference(ProductionInferenceRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var copy = record.Clone();
        if (string.IsNullOrWhiteSpace(copy.RecordId))
            copy.RecordId = Guid.NewGuid().ToString("N");
        if (copy.TimestampUtc == default)
            copy.TimestampUtc = DateTimeOffset.UtcNow;
        copy.MaxDefectScore = Clamp01(copy.MaxDefectScore);
        copy.MeanDefectScore = Clamp01(copy.MeanDefectScore);
        copy.DefectAreaRatio = Clamp01(copy.DefectAreaRatio);
        copy.DefectCount = Math.Max(0, copy.DefectCount);

        string line = JsonSerializer.Serialize(copy, LineOptions);
        lock (_gate)
        {
            Directory.CreateDirectory(MonitoringDirectory);
            // 若前一次寫入中斷留下沒有換行的尾行，先補換行，避免新紀錄黏在壞行後面。
            string prefix = "";
            if (File.Exists(RecordsPath))
            {
                using var fs = new FileStream(RecordsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length > 0)
                {
                    fs.Seek(-1, SeekOrigin.End);
                    int last = fs.ReadByte();
                    if (last != '\n')
                        prefix = "\n";
                }
            }
            File.AppendAllText(RecordsPath, prefix + line + "\n", new UTF8Encoding(false));
        }

        record.RecordId = copy.RecordId;
        record.TimestampUtc = copy.TimestampUtc;
        return copy;
    }

    /// <summary>讀取全部紀錄；單筆壞行會被略過，不影響其他紀錄。</summary>
    public List<ProductionInferenceRecord> LoadRecords() => LoadRecords(out _);

    public List<ProductionInferenceRecord> LoadRecords(out int skippedCorruptLines)
    {
        skippedCorruptLines = 0;
        var list = new List<ProductionInferenceRecord>();
        lock (_gate)
        {
            if (!File.Exists(RecordsPath))
                return list;
            string[] lines;
            using (var fs = new FileStream(RecordsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                lines = reader.ReadToEnd().Split('\n');
            }

            foreach (var raw in lines)
            {
                string line = raw.Trim().TrimStart('\uFEFF');
                if (line.Length == 0)
                    continue;
                try
                {
                    var rec = JsonSerializer.Deserialize<ProductionInferenceRecord>(line, LineOptions);
                    if (rec is null || string.IsNullOrWhiteSpace(rec.RecordId))
                    {
                        skippedCorruptLines++;
                        continue;
                    }
                    list.Add(rec);
                }
                catch (JsonException)
                {
                    skippedCorruptLines++;
                }
            }
        }
        return list;
    }

    private void RewriteRecords(List<ProductionInferenceRecord> records)
    {
        Directory.CreateDirectory(MonitoringDirectory);
        var sb = new StringBuilder();
        foreach (var r in records)
            sb.Append(JsonSerializer.Serialize(r, LineOptions)).Append('\n');
        AtomicFileWriter.WriteAllText(RecordsPath, sb.ToString());
    }

    // ───────────────────────── 基線 ─────────────────────────

    public ProductionDriftBaseline? TryLoadBaseline()
    {
        lock (_gate)
        {
            if (!File.Exists(BaselinePath))
                return null;
            var b = JsonFileStore.TryRead<ProductionDriftBaseline>(BaselinePath, "產線漂移基線檔", out _);
            if (b is null || b.SampleCount <= 0 || b.ScoreHistogram10Bins is null || b.ScoreHistogram10Bins.Count != BinCount)
                return null;
            return b;
        }
    }

    /// <summary>以最近 maxSamples 筆紀錄建立基線。</summary>
    public ProductionDriftBaseline CreateBaselineFromRecent(int maxSamples = 200, string? note = null)
    {
        if (maxSamples <= 0)
            throw new StudioException("建立基線的樣本上限必須大於 0。");
        var all = LoadRecords();
        var recent = all.Skip(Math.Max(0, all.Count - maxSamples)).ToList();
        return CreateBaselineFromRecords(recent, note);
    }

    public ProductionDriftBaseline CreateBaselineFromRecords(IReadOnlyList<ProductionInferenceRecord> records, string? note = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count < MinimumBaselineSamples)
            throw new StudioException($"建立產線基線至少需要 {MinimumBaselineSamples} 筆推論紀錄，目前只有 {records.Count} 筆，請先累積足夠的產線推論紀錄。");

        var scores = records.Select(r => Clamp01(r.MaxDefectScore)).ToList();
        double mean = scores.Average();
        double variance = scores.Sum(s => (s - mean) * (s - mean)) / scores.Count;
        var baseline = new ProductionDriftBaseline
        {
            BaselineId = Guid.NewGuid().ToString("N"),
            CreatedAtUtc = DateTimeOffset.UtcNow,
            SampleCount = records.Count,
            MeanScore = mean,
            StdDevScore = Math.Sqrt(variance),
            NgRate = records.Count(r => r.PredictedNg) / (double)records.Count,
            ScoreHistogram10Bins = BuildHistogram(scores),
            RecordIds = records.Select(r => r.RecordId).ToList(),
            Note = note
        };
        lock (_gate)
        {
            Directory.CreateDirectory(MonitoringDirectory);
            JsonFileStore.Write(BaselinePath, baseline);
        }
        return baseline;
    }

    /// <summary>計算 10 bin 比例分布（加入 eps 平滑後正規化）。</summary>
    public static List<double> BuildHistogram(IReadOnlyList<double> scores)
    {
        var counts = new double[BinCount];
        foreach (var s in scores)
        {
            double v = Clamp01(s);
            int bin = Math.Min(BinCount - 1, (int)Math.Floor(v * BinCount));
            counts[bin]++;
        }
        double total = scores.Count + HistogramEpsilon * BinCount;
        var result = new List<double>(BinCount);
        for (int i = 0; i < BinCount; i++)
            result.Add((counts[i] + HistogramEpsilon) / total);
        return result;
    }

    /// <summary>PSI = Σ (pᵢ − qᵢ)·ln(pᵢ / qᵢ)，q 為基線分布、p 為近期分布。</summary>
    public static double ComputePsi(IReadOnlyList<double> baseline, IReadOnlyList<double> recent)
    {
        if (baseline.Count != BinCount || recent.Count != BinCount)
            throw new StudioException("PSI 計算需要基線與近期各 10 個 bin 的分布。");
        double psi = 0;
        for (int i = 0; i < BinCount; i++)
        {
            double q = Math.Max(baseline[i], HistogramEpsilon / 2);
            double p = Math.Max(recent[i], HistogramEpsilon / 2);
            psi += (p - q) * Math.Log(p / q);
        }
        return Math.Max(0, psi);
    }

    // ───────────────────────── 漂移評估 ─────────────────────────

    public ProductionDriftReport EvaluateDrift(
        int recentWindowSize = 50,
        double psiWarning = 0.10,
        double psiAlert = 0.25,
        double ngRateWarningDelta = 0.08,
        double ngRateAlertDelta = 0.15)
    {
        if (recentWindowSize <= 0)
            throw new StudioException("近期視窗大小必須大於 0。");
        if (!(psiWarning > 0) || !(psiAlert >= psiWarning) || !(ngRateWarningDelta > 0) || !(ngRateAlertDelta >= ngRateWarningDelta))
            throw new StudioException("漂移門檻設定不合理：需滿足 0 < PSI 注意門檻 ≤ PSI 告警門檻，且 0 < NG 率注意門檻 ≤ NG 率告警門檻。");

        var all = LoadRecords(out int skipped);
        var report = new ProductionDriftReport
        {
            TotalRecordCount = all.Count,
            SkippedCorruptLines = skipped,
            FalsePositiveCount = all.Count(r => r.FeedbackKind == ProductionFeedbackKind.FalsePositiveActualOk),
            FalseNegativeCount = all.Count(r => r.FeedbackKind == ProductionFeedbackKind.FalseNegativeActualNg),
            AddedToTrainingCount = all.Count(r => r.AddedToTrainingSet)
        };
        report.FeedbackTotalCount = report.FalsePositiveCount + report.FalseNegativeCount;

        var baseline = TryLoadBaseline();
        var recent = all.Skip(Math.Max(0, all.Count - recentWindowSize)).ToList();
        report.RecentWindowCount = recent.Count;

        if (baseline is null)
        {
            report.AlertLevel = DriftAlertLevel.InsufficientData;
            report.Reasons.Add($"尚未建立產線基線（目前共有 {all.Count} 筆推論紀錄）。請在產線狀態穩定時按「以近期紀錄建立基線」。");
            report.SummaryText = "樣本不足：尚未建立產線基線，暫時無法判斷分數漂移。";
            AppendFeedbackReason(report);
            return report;
        }

        report.BaselineSampleCount = baseline.SampleCount;
        report.BaselineMeanScore = baseline.MeanScore;
        report.BaselineNgRate = baseline.NgRate;

        if (recent.Count < MinimumRecentSamples)
        {
            report.AlertLevel = DriftAlertLevel.InsufficientData;
            report.Reasons.Add($"近期推論紀錄只有 {recent.Count} 筆，至少需要 {MinimumRecentSamples} 筆才能評估漂移。");
            report.SummaryText = $"樣本不足：近期推論紀錄 {recent.Count} 筆，少於 {MinimumRecentSamples} 筆。";
            AppendFeedbackReason(report);
            return report;
        }

        var scores = recent.Select(r => Clamp01(r.MaxDefectScore)).ToList();
        report.RecentHistogram10Bins = BuildHistogram(scores);
        report.Psi = ComputePsi(baseline.ScoreHistogram10Bins, report.RecentHistogram10Bins);
        report.RecentMeanScore = scores.Average();
        report.MeanScoreShift = report.RecentMeanScore - baseline.MeanScore;
        double se = baseline.StdDevScore / Math.Sqrt(recent.Count);
        if (se > 1e-12)
            report.MeanShiftZScore = report.MeanScoreShift / se;
        else
            report.MeanShiftZScore = Math.Abs(report.MeanScoreShift) <= 1e-12 ? 0 : Math.Sign(report.MeanScoreShift) * 99;
        report.RecentNgRate = recent.Count(r => r.PredictedNg) / (double)recent.Count;
        report.NgRateDelta = report.RecentNgRate - baseline.NgRate;

        bool psiAlertHit = report.Psi >= psiAlert;
        bool psiWarnHit = report.Psi >= psiWarning;
        bool ngAlertHit = report.NgRateDelta >= ngRateAlertDelta;
        bool ngWarnHit = report.NgRateDelta >= ngRateWarningDelta;

        report.AlertLevel = psiAlertHit || ngAlertHit
            ? DriftAlertLevel.Alert
            : psiWarnHit || ngWarnHit
                ? DriftAlertLevel.Warning
                : DriftAlertLevel.Normal;

        report.Reasons.Add(string.Create(CultureInfo.InvariantCulture,
            $"PSI = {report.Psi:0.0000}（注意門檻 {psiWarning:0.00}、告警門檻 {psiAlert:0.00}）：{(psiAlertHit ? "分數分布明顯改變" : psiWarnHit ? "分數分布有變化" : "分數分布穩定")}。"));
        report.Reasons.Add(string.Create(CultureInfo.InvariantCulture,
            $"NG 率：基線 {baseline.NgRate:P1} → 近期 {report.RecentNgRate:P1}，變化 {report.NgRateDelta:+0.0%;-0.0%;0.0%}（注意門檻 +{ngRateWarningDelta:P1}、告警門檻 +{ngRateAlertDelta:P1}）。"));
        report.Reasons.Add(string.Create(CultureInfo.InvariantCulture,
            $"平均缺陷分數：基線 {baseline.MeanScore:0.000} → 近期 {report.RecentMeanScore:0.000}，偏移 {report.MeanScoreShift:+0.000;-0.000;0.000}（Z 分數 {report.MeanShiftZScore:+0.00;-0.00;0.00}）。"));
        report.Reasons.Add($"比較範圍：基線 {baseline.SampleCount} 筆、近期 {recent.Count} 筆（視窗上限 {recentWindowSize} 筆）。");

        switch (report.AlertLevel)
        {
            case DriftAlertLevel.Alert:
                report.Reasons.Add("建議：立即檢查光源亮度與角度、鏡頭髒污或焦距、工件擺放與來料批次，並檢視近期誤報樣本確認是否為環境造成的假缺陷。");
                break;
            case DriftAlertLevel.Warning:
                report.Reasons.Add("建議：留意光源與鏡頭狀態是否逐漸改變，並抽查近期 NG 與誤報樣本。");
                break;
            default:
                report.Reasons.Add("近期分數分布與 NG 率與基線一致，暫不需要處理。");
                break;
        }
        AppendFeedbackReason(report);

        report.SummaryText = string.Create(CultureInfo.InvariantCulture,
            $"{AlertLevelText(report.AlertLevel)}：PSI {report.Psi:0.000}，NG 率 基線 {baseline.NgRate:P1} → 近期 {report.RecentNgRate:P1}（{report.NgRateDelta:+0.0%;-0.0%;0.0%}），平均分數偏移 {report.MeanScoreShift:+0.000;-0.000;0.000}，近期 {recent.Count} 筆。");
        if (skipped > 0)
            report.Reasons.Add($"紀錄檔中有 {skipped} 行損毀，已略過不列入計算。");
        return report;
    }

    private static void AppendFeedbackReason(ProductionDriftReport report)
    {
        report.Reasons.Add($"回饋統計：誤報 {report.FalsePositiveCount} 筆、漏報 {report.FalseNegativeCount} 筆，已回流訓練集 {report.AddedToTrainingCount} 筆。");
    }

    // ───────────────────────── 回饋 ─────────────────────────

    /// <summary>標記某筆紀錄為誤報（實際 OK）或漏報（實際 NG）並持久化。</summary>
    public ProductionInferenceRecord SubmitFeedback(string recordId, ProductionFeedbackKind kind, string? note = null)
    {
        if (string.IsNullOrWhiteSpace(recordId))
            throw new StudioException("請先選取一筆產線推論紀錄。");
        if (kind is not (ProductionFeedbackKind.None or ProductionFeedbackKind.FalsePositiveActualOk or ProductionFeedbackKind.FalseNegativeActualNg))
            throw new StudioException("不支援的回饋種類。");

        lock (_gate)
        {
            var all = LoadRecordsUnlocked();
            var target = all.LastOrDefault(r => string.Equals(r.RecordId, recordId.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new StudioException($"找不到產線推論紀錄：{recordId}");
            target.FeedbackKind = kind;
            target.FeedbackNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
            target.FeedbackAtUtc = kind == ProductionFeedbackKind.None ? null : DateTimeOffset.UtcNow;
            RewriteRecords(all);
            return target.Clone();
        }
    }

    private List<ProductionInferenceRecord> LoadRecordsUnlocked()
    {
        // 呼叫端已持有 _gate；Monitor 可重入。
        return LoadRecords();
    }

    /// <summary>
    /// 將誤報／漏報樣本回流到專案：以既有影像匯入機制複製來源影像到專案 images/，
    /// 套用「回流待覆核」圖像 Tag 並寫入備註，再加入該節點的訓練集劃分。
    /// 已回流過不重複匯入；來源影像遺失或紀錄不存在時丟出繁體中文錯誤。
    /// </summary>
    public ProductionFeedbackImportResult AddFeedbackSampleToTrainingSet(OpenProjectState project, string recordId)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (!string.Equals(Path.GetFullPath(project.RootPath).TrimEnd(Path.DirectorySeparatorChar), _projectDir.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new StudioException("回流目標專案與監控紀錄所屬專案不一致。");
        return AddFeedbackSampleToTrainingSetCore(project, recordId);
    }

    /// <summary>以專案目錄回流（會重新開啟專案讀取最新影像清單）。</summary>
    public ProductionFeedbackImportResult AddFeedbackSampleToTrainingSet(string projectDir, string recordId)
    {
        if (string.IsNullOrWhiteSpace(projectDir) || !Directory.Exists(projectDir))
            throw new StudioException($"找不到專案目錄：{projectDir}");
        var project = new ProjectService().Open(projectDir);
        return AddFeedbackSampleToTrainingSetCore(project, recordId);
    }

    private ProductionFeedbackImportResult AddFeedbackSampleToTrainingSetCore(OpenProjectState project, string recordId)
    {
        if (string.IsNullOrWhiteSpace(recordId))
            throw new StudioException("請先選取一筆產線推論紀錄。");

        lock (_gate)
        {
            var all = LoadRecordsUnlocked();
            var target = all.LastOrDefault(r => string.Equals(r.RecordId, recordId.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new StudioException($"找不到產線推論紀錄：{recordId}");

            if (target.AddedToTrainingSet)
            {
                var existing = project.Catalog.Images.FirstOrDefault(i => string.Equals(i.Id, target.ImportedProjectImageId, StringComparison.OrdinalIgnoreCase));
                return new ProductionFeedbackImportResult
                {
                    Success = true,
                    AlreadyAdded = true,
                    ProjectImageId = target.ImportedProjectImageId ?? "",
                    ProjectRelativePath = target.ImportedProjectRelativePath ?? existing?.RelativePath ?? "",
                    TagName = FeedbackTagName,
                    Message = existing is null
                        ? "此筆紀錄先前已回流訓練集，但對應的專案影像已不在影像清單中；為避免重複匯入，本次未再次匯入。"
                        : $"此筆紀錄已回流訓練集（專案影像「{existing.FileName}」），不重複匯入。"
                };
            }

            if (target.FeedbackKind == ProductionFeedbackKind.None)
                throw new StudioException("此筆紀錄尚未標記誤報或漏報，請先標記回饋再回流訓練集。");

            string source = target.SourceImagePath ?? "";
            if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
                throw new StudioException($"來源影像檔遺失，無法回流訓練集：{(string.IsNullOrWhiteSpace(source) ? "（未記錄來源路徑）" : source)}");

            var imports = new ImageImportService();
            var imported = imports.ImportFiles(project, [source], ImportConflictPolicy.Rename);
            ProjectImageRecord? image = imported.ImportedImages.FirstOrDefault();
            bool newly = image is not null;
            if (image is null)
            {
                // 內容或來源已存在於專案時，匯入服務會略過；改沿用既有專案影像。
                string fullSource = Path.GetFullPath(source);
                string hash = FileHash.ComputeSha256(fullSource);
                image = project.Catalog.Images.FirstOrDefault(i => string.Equals(i.ContentHash, hash, StringComparison.OrdinalIgnoreCase))
                    ?? project.Catalog.Images.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.OriginalSourcePath) &&
                        string.Equals(SafeFull(i.OriginalSourcePath!), fullSource, StringComparison.OrdinalIgnoreCase));
            }
            if (image is null)
                throw new StudioException("無法將來源影像匯入專案：" + string.Join("；", imported.Messages));

            // 套用「回流待覆核」圖像 Tag 與備註。
            var tags = new TagService();
            project.Tags = tags.Load(project.RootPath);
            var tag = project.Tags.Tags.FirstOrDefault(t => t.Kind == TagKind.Image && string.Equals(t.Name, FeedbackTagName, StringComparison.Ordinal));
            tag ??= tags.Add(project, TagKind.Image, FeedbackTagName);
            tags.ApplyImageTags(project, [image.Id], [tag.Id]);
            string feedbackText = FeedbackKindText(target.FeedbackKind);
            string noteLine = $"產線回流：{feedbackText}，紀錄 {target.RecordId}" + (string.IsNullOrWhiteSpace(target.FeedbackNote) ? "" : $"，備註：{target.FeedbackNote}");
            if (!image.Notes.Contains(noteLine, StringComparison.Ordinal))
            {
                image.Notes = string.IsNullOrWhiteSpace(image.Notes) ? noteLine : image.Notes + "；" + noteLine;
                new ProjectService().SaveCatalog(project.RootPath, project.Catalog);
            }

            bool splitAdded = AddToNodeTrainSplit(project.RootPath, target.NodeId, target.ModuleType, image.Id);

            target.AddedToTrainingSet = true;
            target.ImportedProjectImageId = image.Id;
            target.ImportedProjectRelativePath = image.RelativePath;
            RewriteRecords(all);

            return new ProductionFeedbackImportResult
            {
                Success = true,
                NewlyImported = newly,
                ProjectImageId = image.Id,
                ProjectRelativePath = image.RelativePath,
                AddedToTrainSplit = splitAdded,
                TagName = FeedbackTagName,
                Message = (newly
                    ? $"已將{feedbackText}樣本複製匯入專案影像「{image.FileName}」"
                    : $"來源影像已存在於專案，沿用既有專案影像「{image.FileName}」")
                    + $"，並標記「{FeedbackTagName}」"
                    + (splitAdded ? "，已加入該節點訓練集。" : "，此模組沒有訓練集劃分檔，請於標注後確認。")
            };
        }
    }

    private static bool AddToNodeTrainSplit(string root, string nodeId, string moduleType, string imageId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            return false;
        DatasetSplitDocument split;
        Action<DatasetSplitDocument> save;
        switch (moduleType)
        {
            case "segment":
            {
                var svc = new SegmentationTrainingService();
                split = svc.LoadSplitOrDefault(root, nodeId);
                save = d => svc.SaveSplit(root, d);
                break;
            }
            case "detection":
            {
                var svc = new DetectionTrainingService();
                split = svc.LoadSplitOrDefault(root, nodeId);
                save = d => svc.SaveSplit(root, d);
                break;
            }
            case "classify":
            {
                var svc = new ClassificationTrainingService();
                split = svc.LoadSplitOrDefault(root, nodeId);
                save = d => svc.SaveSplit(root, d);
                break;
            }
            case "unsuper-segment":
            {
                var svc = new UnsupervisedSegTrainingService();
                split = svc.LoadSplitOrDefault(root, nodeId);
                save = d => svc.SaveSplit(root, d);
                break;
            }
            case "unsuper-classify":
            {
                var dir = UnsupervisedClsTrainingService.NodeDir(root, nodeId);
                var path = Path.Combine(dir, StudioFormat.SplitFileName);
                split = File.Exists(path) ? JsonFileStore.Read<DatasetSplitDocument>(path, "資料劃分檔") : new DatasetSplitDocument { NodeId = nodeId };
                save = d =>
                {
                    d.Format = StudioFormat.SplitFormatId;
                    d.FormatVersion = StudioFormat.CurrentFormatVersion;
                    Directory.CreateDirectory(dir);
                    JsonFileStore.Write(path, d);
                };
                break;
            }
            default:
                return false;
        }

        split.NodeId = nodeId;
        SegmentationEvaluationEngine.AddImagesToTrainSet(split, [imageId]);
        save(split);
        return true;
    }

    private static string SafeFull(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    private static double Clamp01(double v) => double.IsFinite(v) ? Math.Clamp(v, 0, 1) : 0;
}
