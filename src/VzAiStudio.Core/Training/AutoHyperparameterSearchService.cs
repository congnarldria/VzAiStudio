using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Training;

/// <summary>P2-3：單一試驗的執行狀態。</summary>
public enum AutoHyperparameterTrialStatus
{
    /// <summary>已完成真實訓練與驗證集評估。</summary>
    Success = 0,
    /// <summary>因總時間上限或使用者取消而未執行。</summary>
    Skipped = 1,
    /// <summary>訓練或驗證失敗。</summary>
    Failed = 2
}

/// <summary>
/// P2-3：自動參數小範圍搜尋請求。
/// 訓練樣本與驗證樣本由呼叫端依目前資料切分準備，搜尋期間固定不變，確保各組比較公平。
/// </summary>
public sealed class AutoHyperparameterSearchRequest
{
    /// <summary>目前開啟的專案（只用來確認分割節點存在；訓練與推論一律在暫存專案根目錄進行）。</summary>
    public required OpenProjectState Project { get; init; }

    /// <summary>分割節點識別碼。</summary>
    public required string NodeId { get; init; }

    /// <summary>基礎訓練設定（沿用目前訓練參數頁的架構、批次、種子、損失、切片等設定）。</summary>
    public SegmentationTrainConfig BaseTrainConfig { get; init; } = new();

    /// <summary>基礎推論設定（像素閾值以外的區域閾值與後處理沿用，確保評估條件一致）。</summary>
    public SegmentationInferConfig BaseInferConfig { get; init; } = new();

    /// <summary>訓練集樣本。</summary>
    public IReadOnlyList<SegmentationTrainSample> TrainSamples { get; init; } = [];

    /// <summary>驗證集樣本（必須非空，否則無法依驗證集挑選最佳組合）。</summary>
    public IReadOnlyList<SegmentationTrainSample> ValidationSamples { get; init; } = [];

    /// <summary>候選學習率清單；null 或空表示自動展開為 [基礎學習率 × 0.5、基礎學習率、基礎學習率 × 2]。</summary>
    public IReadOnlyList<double>? LearningRates { get; init; }

    /// <summary>候選輪數清單；null 或空表示自動展開為 [max(2, 基礎輪數 / 2)、基礎輪數]。</summary>
    public IReadOnlyList<int>? Epochs { get; init; }

    /// <summary>總時間上限（秒），必須大於 0。預設 180 秒。</summary>
    public double MaxTotalSeconds { get; init; } = 180;

    /// <summary>最大試驗組數，必須大於 0。預設 6 組。</summary>
    public int MaxTrials { get; init; } = 6;
}

/// <summary>P2-3：單一試驗結果（所有指標皆由真實訓練後的驗證集推理結果計算）。</summary>
public sealed class AutoHyperparameterTrialResult
{
    public int TrialIndex { get; set; }
    public double LearningRate { get; set; }
    public int Epochs { get; set; }
    /// <summary>驗證集 19 點閾值掃描中，像素 Dice 最高的像素閾值。</summary>
    public double BestPixelThreshold { get; set; }
    /// <summary>實際掃描的閾值點數（正常為 19）。</summary>
    public int ThresholdScanPoints { get; set; }
    /// <summary>驗證集像素 F1（即 Dice）。</summary>
    public double ValidationPixelF1 { get; set; }
    public double ValidationPixelIoU { get; set; }
    public double ValidationImageF1 { get; set; }
    /// <summary>驗證集圖級誤檢率（過殺率）。</summary>
    public double ValidationOverkillRate { get; set; }
    /// <summary>驗證集圖級漏檢率。</summary>
    public double ValidationMissRate { get; set; }
    public int ValidationImageCount { get; set; }
    /// <summary>訓練＋驗證耗時（秒）。</summary>
    public double ElapsedSeconds { get; set; }
    public AutoHyperparameterTrialStatus Status { get; set; }
    public string StatusText { get; set; } = "";
    public string Message { get; set; } = "";
    public bool IsBest { get; set; }

    /// <summary>供介面列表顯示的單行摘要。</summary>
    public string DisplayText
    {
        get
        {
            string best = IsBest ? "★最佳  " : "";
            if (Status != AutoHyperparameterTrialStatus.Success)
                return $"{best}第 {TrialIndex} 組  學習率 {LearningRate.ToString("0.######", CultureInfo.InvariantCulture)}  輪數 {Epochs}  {StatusText}：{Message}";
            return string.Create(CultureInfo.InvariantCulture,
                $"{best}第 {TrialIndex} 組  學習率 {LearningRate:0.######}  輪數 {Epochs}  最佳閾值 {BestPixelThreshold:0.00}  驗證像素 F1 {ValidationPixelF1 * 100:0.00}%  IoU {ValidationPixelIoU * 100:0.00}%  圖級 F1 {ValidationImageF1 * 100:0.00}%  耗時 {ElapsedSeconds:0.00} 秒");
        }
    }
}

/// <summary>P2-3：自動參數搜尋進度回報。</summary>
public sealed class AutoHyperparameterSearchProgress
{
    public int CurrentTrial { get; set; }
    public int TotalTrials { get; set; }
    public double LearningRate { get; set; }
    public int Epochs { get; set; }
    public double ElapsedSeconds { get; set; }
    public string LatestTrialSummary { get; set; } = "";
    public string Message { get; set; } = "";
}

/// <summary>P2-3：自動參數搜尋結果。</summary>
public sealed class AutoHyperparameterSearchResult
{
    /// <summary>是否至少完成一組真實試驗並選出最佳組合。</summary>
    public bool Completed { get; set; }
    /// <summary>輸入或資料不合法時為 false。</summary>
    public bool Success { get; set; }
    public bool StoppedByTimeBudget { get; set; }
    public bool Cancelled { get; set; }
    public double ElapsedSeconds { get; set; }
    public int ExecutedTrials { get; set; }
    public int TotalCandidates { get; set; }
    public List<AutoHyperparameterTrialResult> Trials { get; set; } = new();
    public AutoHyperparameterTrialResult? BestTrial { get; set; }
    public string SummaryText { get; set; } = "";
    public string ErrorMessage { get; set; } = "";
}

/// <summary>
/// P2-3：自動參數小範圍搜尋（學習率、輪數、像素閾值）。
/// 每一組候選參數都在 Path.GetTempPath() 下的獨立暫存專案根目錄中，真正呼叫既有的監督分割訓練流程，
/// 再對驗證集逐張真實推論，並以既有評估升級的 19 點閾值掃描挑出該組最佳像素閾值；
/// 絕不覆寫專案目前的正式模型權重、版本紀錄或推論快取，暫存目錄在 finally 中完整刪除。
/// </summary>
public sealed class AutoHyperparameterSearchService
{
    /// <summary>暫存目錄前綴，方便測試確認沒有殘留。</summary>
    public const string TempFolderPrefix = "vz-hparam-search-";

    private readonly SegmentationTrainingService _training;

    public AutoHyperparameterSearchService(SegmentationTrainingService? training = null)
    {
        _training = training ?? new SegmentationTrainingService();
    }

    /// <summary>依基礎學習率展開預設候選學習率（×0.5、×1、×2）。</summary>
    public static List<double> DefaultLearningRates(double baseLearningRate)
    {
        double b = double.IsFinite(baseLearningRate) && baseLearningRate > 0 ? baseLearningRate : 0.001;
        return NormalizeLearningRates([b * 0.5, b, b * 2.0]);
    }

    /// <summary>依基礎輪數展開預設候選輪數（max(2, 基礎輪數 / 2)、基礎輪數）。</summary>
    public static List<int> DefaultEpochs(int baseEpochs)
    {
        int b = Math.Clamp(baseEpochs, 1, 20000);
        return NormalizeEpochs([Math.Max(2, b / 2), b]);
    }

    /// <summary>過濾非法學習率（非有限值、非正數），夾限到 1e-6～1.0，四捨五入到 9 位後去重並由小到大排序。</summary>
    public static List<double> NormalizeLearningRates(IEnumerable<double>? values)
    {
        var list = new List<double>();
        if (values is null)
            return list;
        foreach (double v in values)
        {
            if (!double.IsFinite(v) || v <= 0)
                continue;
            double c = Math.Round(Math.Clamp(v, 1e-6, 1.0), 9);
            if (!list.Contains(c))
                list.Add(c);
        }
        list.Sort();
        return list;
    }

    /// <summary>過濾非法輪數（小於 1），夾限到 1～20000，去重並由小到大排序。</summary>
    public static List<int> NormalizeEpochs(IEnumerable<int>? values)
    {
        var list = new List<int>();
        if (values is null)
            return list;
        foreach (int v in values)
        {
            if (v < 1)
                continue;
            int c = Math.Clamp(v, 1, 20000);
            if (!list.Contains(c))
                list.Add(c);
        }
        list.Sort();
        return list;
    }

    /// <summary>
    /// 解析介面輸入的候選清單文字（以逗號、空白或分號分隔）。空白字串回傳 null 表示使用預設展開。
    /// 無法解析的片段會被忽略。
    /// </summary>
    public static List<double>? ParseNumberList(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var list = new List<double>();
        foreach (var part in text.Split([',', '，', ';', '；', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (double.TryParse(part.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                list.Add(v);
        }
        return list;
    }

    /// <summary>執行自動參數搜尋（同步、耗時，請在背景執行緒呼叫）。</summary>
    public AutoHyperparameterSearchResult Search(
        AutoHyperparameterSearchRequest request,
        CancellationToken cancellationToken = default,
        IProgress<AutoHyperparameterSearchProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = new AutoHyperparameterSearchResult();
        var sw = Stopwatch.StartNew();

        // ===== 輸入驗證：不合法時誠實回報繁體中文錯誤，不執行任何訓練 =====
        string? invalid = Validate(request);
        if (invalid is not null)
        {
            result.Success = false;
            result.ErrorMessage = invalid;
            result.SummaryText = "自動參數搜尋未執行：" + invalid;
            result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
            return result;
        }

        var baseCfg = CloneTrain(request.BaseTrainConfig);
        baseCfg.Clamp();
        var lrs = request.LearningRates is { Count: > 0 }
            ? NormalizeLearningRates(request.LearningRates)
            : DefaultLearningRates(baseCfg.LearningRate);
        var epochsList = request.Epochs is { Count: > 0 }
            ? NormalizeEpochs(request.Epochs)
            : DefaultEpochs(baseCfg.Epochs);
        if (lrs.Count == 0 || epochsList.Count == 0)
        {
            result.Success = false;
            result.ErrorMessage = lrs.Count == 0
                ? "候選學習率清單沒有任何合法值（學習率必須是大於 0 的數字）。"
                : "候選輪數清單沒有任何合法值（輪數必須是大於等於 1 的整數）。";
            result.SummaryText = "自動參數搜尋未執行：" + result.ErrorMessage;
            result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
            return result;
        }

        // 候選組合：輪數由小到大、學習率由小到大，順序固定以確保可重現。
        var candidates = new List<(double Lr, int Epochs)>();
        foreach (int e in epochsList)
            foreach (double lr in lrs)
                candidates.Add((lr, e));
        int total = Math.Min(candidates.Count, request.MaxTrials);
        result.TotalCandidates = total;

        string tempRoot = Path.Combine(Path.GetTempPath(), TempFolderPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempRoot);
            for (int i = 0; i < total; i++)
            {
                var (lr, epochs) = candidates[i];
                int index = i + 1;

                if (cancellationToken.IsCancellationRequested)
                {
                    result.Cancelled = true;
                    AddSkipped(result, candidates, i, total, "使用者已停止自動參數搜尋，未執行。");
                    break;
                }

                if (sw.Elapsed.TotalSeconds >= request.MaxTotalSeconds)
                {
                    result.StoppedByTimeBudget = true;
                    AddSkipped(result, candidates, i, total, "已達總時間上限，未執行。");
                    break;
                }

                progress?.Report(new AutoHyperparameterSearchProgress
                {
                    CurrentTrial = index,
                    TotalTrials = total,
                    LearningRate = lr,
                    Epochs = epochs,
                    ElapsedSeconds = sw.Elapsed.TotalSeconds,
                    Message = string.Create(CultureInfo.InvariantCulture,
                        $"正在執行第 {index}/{total} 組：學習率 {lr:0.######}、輪數 {epochs}（已耗時 {sw.Elapsed.TotalSeconds:0.0} 秒）")
                });

                var trial = RunTrial(request, baseCfg, tempRoot, index, lr, epochs, cancellationToken);
                result.Trials.Add(trial);
                if (trial.Status != AutoHyperparameterTrialStatus.Skipped)
                    result.ExecutedTrials++;

                progress?.Report(new AutoHyperparameterSearchProgress
                {
                    CurrentTrial = index,
                    TotalTrials = total,
                    LearningRate = lr,
                    Epochs = epochs,
                    ElapsedSeconds = sw.Elapsed.TotalSeconds,
                    LatestTrialSummary = trial.DisplayText,
                    Message = $"第 {index}/{total} 組結束：{trial.DisplayText}"
                });

                if (trial.Status == AutoHyperparameterTrialStatus.Skipped && cancellationToken.IsCancellationRequested)
                {
                    result.Cancelled = true;
                    AddSkipped(result, candidates, i + 1, total, "使用者已停止自動參數搜尋，未執行。");
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            result.ErrorMessage = "自動參數搜尋發生錯誤：" + ex.Message;
        }
        finally
        {
            // 無論成功、失敗或取消，都完整刪除暫存專案根目錄。
            TryDeleteDirectory(tempRoot);
            sw.Stop();
        }

        result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
        result.BestTrial = SelectBest(result.Trials);
        if (result.BestTrial is not null)
            result.BestTrial.IsBest = true;
        result.Completed = result.BestTrial is not null;
        result.Success = string.IsNullOrEmpty(result.ErrorMessage) || result.Completed;
        result.SummaryText = BuildSummary(result, request);
        return result;
    }

    private static string? Validate(AutoHyperparameterSearchRequest request)
    {
        if (request.Project is null)
            return "尚未開啟專案。";
        if (string.IsNullOrWhiteSpace(request.NodeId))
            return "缺少分割節點識別碼。";
        if (!double.IsFinite(request.MaxTotalSeconds) || request.MaxTotalSeconds <= 0)
            return "總時間上限必須大於 0 秒。";
        if (request.MaxTrials <= 0)
            return "最大嘗試組數必須大於 0。";
        if (request.TrainSamples is null || request.TrainSamples.Count == 0)
            return "沒有可用的訓練樣本，無法進行自動參數搜尋。請先完成資料劃分與標注。";
        if (request.ValidationSamples is null || request.ValidationSamples.Count == 0)
            return "驗證集為空，無法依驗證集挑選最佳參數。請先在資料劃分中保留驗證（測試）影像。";
        if (request.BaseTrainConfig.Architecture == SegmentationArchitecture.Contrast)
            return "對比模型需要雙圖參考，目前不支援自動參數搜尋。";
        bool anyLabel = request.TrainSamples.Concat(request.ValidationSamples)
            .Any(s => s.Label is { Length: > 0 } && s.Label.Any(v => v != 0));
        if (!anyLabel)
            return "訓練集與驗證集都沒有任何缺陷標注，無法計算驗證集指標。請先標注缺陷。";
        return null;
    }

    private AutoHyperparameterTrialResult RunTrial(
        AutoHyperparameterSearchRequest request,
        SegmentationTrainConfig baseCfg,
        string tempRoot,
        int index,
        double lr,
        int epochs,
        CancellationToken cancellationToken)
    {
        var trial = new AutoHyperparameterTrialResult { TrialIndex = index, LearningRate = lr, Epochs = epochs };
        var sw = Stopwatch.StartNew();
        // 每組試驗使用獨立的暫存專案根目錄，模型、曲線、版本快照與推論快取都只寫在這裡。
        string trialRoot = Path.Combine(tempRoot, "trial-" + index.ToString(CultureInfo.InvariantCulture));
        try
        {
            Directory.CreateDirectory(trialRoot);
            var extRegistry = ExternalData.ExternalDataRegistry.PathOf(request.Project.RootPath);
            if (File.Exists(extRegistry)) File.Copy(extRegistry, ExternalData.ExternalDataRegistry.PathOf(trialRoot), true);
            var isolated = new OpenProjectState
            {
                RootPath = trialRoot,
                Document = request.Project.Document,
                Catalog = request.Project.Catalog,
                Tags = request.Project.Tags,
                Flow = request.Project.Flow
            };

            var cfg = CloneTrain(baseCfg);
            cfg.LearningRate = lr;
            cfg.Epochs = epochs;
            // 搜尋一律從頭訓練，避免續訓模式依賴正式模型的檢查點而造成各組起點不一致。
            cfg.TrainMode = TrainMode.Regular;
            cfg.ExtraEpochs = 0;
            cfg.Clamp();

            var trained = _training.Train(
                isolated, request.NodeId, cfg,
                request.TrainSamples,
                shouldStop: () => cancellationToken.IsCancellationRequested,
                progress: null,
                validationSamples: request.ValidationSamples);
            if (cancellationToken.IsCancellationRequested)
            {
                trial.Status = AutoHyperparameterTrialStatus.Skipped;
                trial.StatusText = "已取消";
                trial.Message = "訓練期間收到停止要求，本組結果不列入比較。";
                return trial;
            }
            if (!trained.Success)
            {
                trial.Status = AutoHyperparameterTrialStatus.Failed;
                trial.StatusText = "失敗";
                trial.Message = "訓練失敗：" + trained.Message;
                return trial;
            }

            // 驗證集逐張真實推論，機率圖只寫入暫存專案。
            var infer = CloneInfer(request.BaseInferConfig);
            infer.DeviceMode = cfg.DeviceMode;
            infer.PreferCuda = cfg.PreferCuda;
            infer.CpuThreads = cfg.CpuThreads;
            var evalSamples = new List<EvaluationImageSample>();
            foreach (var s in request.ValidationSamples)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string imageId = string.IsNullOrWhiteSpace(s.ImageId) ? "val" + evalSamples.Count.ToString(CultureInfo.InvariantCulture) : s.ImageId;
                var inferred = _training.InferImage(isolated, request.NodeId, imageId, s.Image, s.Width, s.Height, s.Channels, infer);
                if (!inferred.Success)
                {
                    trial.Status = AutoHyperparameterTrialStatus.Failed;
                    trial.StatusText = "失敗";
                    trial.Message = "驗證集推論失敗：" + inferred.Message;
                    return trial;
                }
                var map = _training.TryLoadPrediction(trialRoot, request.NodeId, imageId);
                if (map is null)
                {
                    trial.Status = AutoHyperparameterTrialStatus.Failed;
                    trial.StatusText = "失敗";
                    trial.Message = "驗證集推論後找不到真實機率圖。";
                    return trial;
                }
                evalSamples.Add(new EvaluationImageSample
                {
                    ImageId = imageId,
                    FileName = imageId,
                    Width = s.Width,
                    Height = s.Height,
                    GroundTruth = s.Label,
                    Ignore = s.Ignore is { Length: > 0 } ? s.Ignore : null,
                    Probability = map
                });
            }

            // 驗證集 19 點閾值掃描（0.05～0.95，步進 0.05），逐點以真實機率圖重算像素 Dice，挑出最佳像素閾值。
            var thresholds = SegmentationEvaluationEngine.ScanThresholds();
            SegmentationDetailedEvaluation? bestEval = null;
            double bestThreshold = thresholds[0];
            foreach (double t in thresholds)
            {
                var cfgT = CloneInfer(infer);
                cfgT.PixelThreshold = t;
                var eval = SegmentationEvaluationEngine.EvaluateDetailed(evalSamples, cfgT);
                if (!eval.HasData)
                    continue;
                trial.ThresholdScanPoints++;
                if (bestEval is null ||
                    eval.PixelLevel.Dice > bestEval.PixelLevel.Dice + 1e-12 ||
                    (Math.Abs(eval.PixelLevel.Dice - bestEval.PixelLevel.Dice) <= 1e-12 &&
                     (eval.ImageLevel.F1 > bestEval.ImageLevel.F1 + 1e-12 ||
                      (Math.Abs(eval.ImageLevel.F1 - bestEval.ImageLevel.F1) <= 1e-12 && t > bestThreshold))))
                {
                    bestEval = eval;
                    bestThreshold = t;
                }
            }

            if (bestEval is null)
            {
                trial.Status = AutoHyperparameterTrialStatus.Failed;
                trial.StatusText = "失敗";
                trial.Message = "驗證集沒有可用的評估資料。";
                return trial;
            }

            trial.BestPixelThreshold = bestThreshold;
            trial.ValidationPixelF1 = bestEval.PixelLevel.Dice;
            trial.ValidationPixelIoU = bestEval.PixelLevel.IoU;
            trial.ValidationImageF1 = bestEval.ImageLevel.F1;
            trial.ValidationOverkillRate = bestEval.ImageLevel.OverkillRate;
            trial.ValidationMissRate = bestEval.ImageLevel.MissRate;
            trial.ValidationImageCount = bestEval.EvaluatedImages;
            trial.Status = AutoHyperparameterTrialStatus.Success;
            trial.StatusText = "成功";
            trial.Message = "已完成真實訓練與驗證集 19 點閾值掃描。";
            return trial;
        }
        catch (OperationCanceledException)
        {
            trial.Status = AutoHyperparameterTrialStatus.Skipped;
            trial.StatusText = "已取消";
            trial.Message = "驗證期間收到停止要求，本組結果不列入比較。";
            return trial;
        }
        catch (Exception ex)
        {
            trial.Status = AutoHyperparameterTrialStatus.Failed;
            trial.StatusText = "失敗";
            trial.Message = ex.Message;
            return trial;
        }
        finally
        {
            sw.Stop();
            trial.ElapsedSeconds = sw.Elapsed.TotalSeconds;
            TryDeleteDirectory(trialRoot);
        }
    }

    private static void AddSkipped(
        AutoHyperparameterSearchResult result,
        List<(double Lr, int Epochs)> candidates,
        int from,
        int total,
        string reason)
    {
        for (int j = from; j < total; j++)
        {
            result.Trials.Add(new AutoHyperparameterTrialResult
            {
                TrialIndex = j + 1,
                LearningRate = candidates[j].Lr,
                Epochs = candidates[j].Epochs,
                Status = AutoHyperparameterTrialStatus.Skipped,
                StatusText = reason.StartsWith("使用者", StringComparison.Ordinal) ? "已取消略過" : "超時略過",
                Message = reason
            });
        }
    }

    /// <summary>最佳組合：驗證集像素 F1（Dice）最高；平手比圖級 F1 高者；再平手比耗時短者。</summary>
    private static AutoHyperparameterTrialResult? SelectBest(IEnumerable<AutoHyperparameterTrialResult> trials) =>
        trials.Where(t => t.Status == AutoHyperparameterTrialStatus.Success)
            .OrderByDescending(t => t.ValidationPixelF1)
            .ThenByDescending(t => t.ValidationImageF1)
            .ThenBy(t => t.ElapsedSeconds)
            .ThenBy(t => t.TrialIndex)
            .FirstOrDefault();

    private static string BuildSummary(AutoHyperparameterSearchResult r, AutoHyperparameterSearchRequest req)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(r.ErrorMessage) && r.Trials.Count == 0)
        {
            sb.Append(r.ErrorMessage);
            return sb.ToString();
        }

        if (r.Cancelled)
            sb.Append("自動參數搜尋已被停止。");
        else if (r.StoppedByTimeBudget)
            sb.Append(string.Create(CultureInfo.InvariantCulture, $"已達總時間上限 {req.MaxTotalSeconds:0.##} 秒，提前結束搜尋。"));
        else
            sb.Append("自動參數搜尋完成。");

        sb.Append(string.Create(CultureInfo.InvariantCulture,
            $" 已執行 {r.ExecutedTrials}/{r.TotalCandidates} 組，總耗時 {r.ElapsedSeconds:0.00} 秒。"));

        if (r.BestTrial is { } b)
        {
            sb.Append(string.Create(CultureInfo.InvariantCulture,
                $" 最佳組合：第 {b.TrialIndex} 組，學習率 {b.LearningRate:0.######}、輪數 {b.Epochs}、最佳像素閾值 {b.BestPixelThreshold:0.00}，驗證集像素 F1 {b.ValidationPixelF1 * 100:0.00}%、IoU {b.ValidationPixelIoU * 100:0.00}%、圖級 F1 {b.ValidationImageF1 * 100:0.00}%。"));
        }
        else
        {
            int failed = r.Trials.Count(t => t.Status == AutoHyperparameterTrialStatus.Failed);
            if (r.StoppedByTimeBudget && r.ExecutedTrials == 0)
                sb.Append(" 時間上限不足，連第 1 組都尚未完成，沒有可建議的最佳組合。");
            else if (failed > 0)
                sb.Append($" 沒有任何一組成功完成（失敗 {failed} 組），沒有可建議的最佳組合。");
            else
                sb.Append(" 尚未完成任何一組試驗，沒有可建議的最佳組合。");
        }

        sb.Append(" 搜尋全程在暫存目錄進行，未變更目前專案的正式模型。");
        return sb.ToString();
    }

    private static SegmentationTrainConfig CloneTrain(SegmentationTrainConfig src)
    {
        var json = JsonSerializer.Serialize(src);
        return JsonSerializer.Deserialize<SegmentationTrainConfig>(json) ?? new SegmentationTrainConfig();
    }

    private static SegmentationInferConfig CloneInfer(SegmentationInferConfig src)
    {
        var json = JsonSerializer.Serialize(src);
        return JsonSerializer.Deserialize<SegmentationInferConfig>(json) ?? new SegmentationInferConfig();
    }

    private static void TryDeleteDirectory(string dir)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!Directory.Exists(dir))
                    return;
                Directory.Delete(dir, recursive: true);
                return;
            }
            catch
            {
                Thread.Sleep(100);
            }
        }
    }
}
