namespace VzAiStudio.Core.Training;

/// <summary>
/// 訓練完成後保留最佳檢查點。
/// 若原生層已寫出 *.best.pt 則沿用；否則把本次成功寫入的權重複製為最佳檢查點，推論時優先載入。
/// </summary>
public static class BestCheckpointStore
{
    /// <summary>由權重檔名推得最佳檢查點檔名，例如 model.vzcls.pt → model.vzcls.best.pt。</summary>
    public static string BestFileName(string weightsFileName)
    {
        if (string.IsNullOrWhiteSpace(weightsFileName))
            throw new ArgumentException("權重檔名不可空白。", nameof(weightsFileName));
        string name = Path.GetFileNameWithoutExtension(weightsFileName);
        return name + ".best.pt";
    }

    /// <summary>訓練成功後保留最佳權重。來源檔不存在時誠實略過。</summary>
    public static string? RetainAfterTrain(string nodeDir, string weightsFileName)
    {
        if (string.IsNullOrWhiteSpace(nodeDir) || !Directory.Exists(nodeDir))
            return null;
        string source = Path.Combine(nodeDir, weightsFileName);
        string best = Path.Combine(nodeDir, BestFileName(weightsFileName));
        if (File.Exists(best) && new FileInfo(best).Length > 0)
            return best;
        if (!File.Exists(source) || new FileInfo(source).Length <= 0)
            return null;
        File.Copy(source, best, overwrite: true);
        return best;
    }

    /// <summary>推論時優先使用最佳檢查點，否則回退最後一次權重。</summary>
    public static string ResolveInferWeights(string nodeDir, string weightsFileName)
    {
        string best = Path.Combine(nodeDir, BestFileName(weightsFileName));
        if (File.Exists(best) && new FileInfo(best).Length > 0)
            return best;
        return weightsFileName == Format.StudioFormat.ModelWeightsFileName ? ExternalData.TrainingProvenanceStore.SegmentWeightsIn(nodeDir) : Path.Combine(nodeDir, weightsFileName);
    }
}
