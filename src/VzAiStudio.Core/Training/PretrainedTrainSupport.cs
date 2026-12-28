namespace VzAiStudio.Core.Training;

/// <summary>各模組共用的預訓練微調解析、權重落地與學習率縮放。</summary>
public static class PretrainedTrainSupport
{
    /// <summary>解析 .vzmodel／.pt 預訓練路徑。未指定時回傳 null。</summary>
    public static PretrainedWeightsResolution? TryResolve(string? pretrainedModelPath, string tempDirectory, string? stageId = null)
    {
        if (string.IsNullOrWhiteSpace(pretrainedModelPath))
            return null;
        return PretrainedWeightsLoader.Resolve(pretrainedModelPath, tempDirectory, stageId);
    }

    /// <summary>
    /// 若指定預訓練路徑，把權重複製到本節點輸出檔並改走 Incremental。
    /// 失敗時 Success=false，呼叫端必須誠實中止訓練。
    /// </summary>
    public static PretrainedPrepareResult PrepareIncremental(
        TrainMode trainMode,
        string? pretrainedModelPath,
        string destinationWeightsPath,
        string tempDirectory,
        string? stageId = null)
    {
        if (trainMode == TrainMode.Resume || string.IsNullOrWhiteSpace(pretrainedModelPath))
            return PretrainedPrepareResult.Skip();

        var resolved = PretrainedWeightsLoader.Resolve(pretrainedModelPath, tempDirectory, stageId);
        if (!resolved.Success)
            return PretrainedPrepareResult.Fail(resolved.Message, resolved);

        try
        {
            string? dir = Path.GetDirectoryName(destinationWeightsPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            File.Copy(resolved.ExtractedWeightsPath, destinationWeightsPath, overwrite: true);
        }
        catch (Exception ex)
        {
            PretrainedWeightsLoader.CleanupIfTemporary(resolved);
            return PretrainedPrepareResult.Fail("複製預訓練權重失敗：" + ex.Message, resolved);
        }

        return new PretrainedPrepareResult
        {
            Success = true,
            UsedPretrained = true,
            EffectiveTrainMode = TrainMode.Incremental,
            Message = resolved.Message,
            Resolution = resolved
        };
    }

    /// <summary>微調時套用學習率倍率；未指定預訓練則維持原學習率。</summary>
    public static double EffectiveLearningRate(double baseLearningRate, string? pretrainedModelPath, double fineTuneLrScale) =>
        PretrainedWeightsLoader.ComputeEffectiveLearningRate(baseLearningRate, pretrainedModelPath, fineTuneLrScale);

    /// <summary>訓練 JSON 使用的 trainMode 字串。</summary>
    public static string TrainModeName(TrainMode mode, bool usedPretrained) =>
        usedPretrained && mode != TrainMode.Resume ? nameof(TrainMode.Incremental) : mode.ToString();
}

/// <summary>預訓練微調準備結果。</summary>
public sealed class PretrainedPrepareResult
{
    /// <summary>是否成功（未指定預訓練也視為成功略過）。</summary>
    public bool Success { get; init; } = true;

    /// <summary>是否實際載入預訓練權重。</summary>
    public bool UsedPretrained { get; init; }

    /// <summary>實際傳給原生引擎的訓練模式。</summary>
    public TrainMode EffectiveTrainMode { get; init; } = TrainMode.Regular;

    /// <summary>繁中說明。</summary>
    public string Message { get; init; } = "";

    /// <summary>解析結果，供訓練結束後清理暫存檔。</summary>
    public PretrainedWeightsResolution? Resolution { get; init; }

    /// <summary>未指定預訓練。</summary>
    public static PretrainedPrepareResult Skip() => new();

    /// <summary>解析或複製失敗。</summary>
    public static PretrainedPrepareResult Fail(string message, PretrainedWeightsResolution? resolution = null) => new()
    {
        Success = false,
        Message = message,
        Resolution = resolution
    };
}
