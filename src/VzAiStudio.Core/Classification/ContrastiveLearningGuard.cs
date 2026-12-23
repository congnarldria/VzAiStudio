namespace VzAiStudio.Core.Classification;

/// <summary>
/// 對比學習防呆：僅適用「樣本圖＋缺陷圖」混合圖。單圖專案啟用時誠實提示並擋下。
/// </summary>
public static class ContrastiveLearningGuard
{
    public const string BlockMessage =
        "對比學習僅適用「樣本圖＋缺陷圖」混合圖。目前是單圖專案，已拒絕啟用對比學習。";

    public static ContrastiveGuardResult Evaluate(bool enabled, IEnumerable<ClassificationImageRecord> images)
    {
        if (!enabled)
            return new ContrastiveGuardResult { Allowed = true, Message = "未啟用對比學習。" };

        bool mixed = images.Any(i => i.HasReferenceImage && !string.IsNullOrWhiteSpace(i.ReferenceImageId));
        if (!mixed)
            return new ContrastiveGuardResult { Allowed = false, Message = BlockMessage };

        return new ContrastiveGuardResult { Allowed = true, Message = "已偵測到樣本圖＋缺陷圖混合資料，允許對比學習。" };
    }
}
