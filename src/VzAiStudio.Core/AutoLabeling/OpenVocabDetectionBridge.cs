using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.AutoLabeling;

/// <summary>開放詞彙檢測模型的執行橋接方式。</summary>
public enum OpenVocabRunnerKind
{
    /// <summary>原生 C# ONNX Runtime 直接推論。</summary>
    NativeOnnx = 0,
    /// <summary>透過 repo 外部獨立 Python 環境／子行程橋接執行（不碰 D:VzAiStudio.venv）。</summary>
    ExternalPythonBridge = 1
}

/// <summary>開放詞彙檢測模型規格描述（權重置於 repo 以外，不進版控）。</summary>
public sealed class OpenVocabModelDescriptor
{
    public required string ProviderId { get; init; }
    public required string ModelId { get; init; }
    public required string DisplayName { get; init; }
    public required string License { get; init; }
    public required string ExternalDirectory { get; init; }
    public required string SourceUrl { get; init; }
    public OpenVocabRunnerKind RunnerKind { get; init; } = OpenVocabRunnerKind.ExternalPythonBridge;
    public bool SupportsVisualPrompt { get; init; }
    public string Notes { get; init; } = "";
}

/// <summary>開放詞彙檢測單次執行結果。</summary>
public sealed class OpenVocabDetectionResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public IReadOnlyList<CloudDefectBox> Boxes { get; init; } = [];

    public static OpenVocabDetectionResult Fail(string message) => new()
    {
        Success = false,
        Message = message
    };
}

/// <summary>
/// 開放詞彙檢測橋接介面（MM-Grounding-DINO／YOLOE-26）。
/// 實作可由原生 ONNX 後端或 repo 外部獨立 Python 橋接行程提供，統一輸出缺陷框交由 SAM 轉成像素遮罩。
/// </summary>
public interface IOpenVocabDetector
{
    Task<OpenVocabDetectionResult> DetectAsync(
        string providerId,
        RgbImageBuffer image,
        IReadOnlyList<string> textPrompts,
        CancellationToken ct = default);
}

/// <summary>2026 開放詞彙檢測模型目錄（MM-Grounding-DINO 與 YOLOE-26）。</summary>
public static class OpenVocabModelCatalog
{
    public const string DefaultAutoLabelRoot = @"D:\Models\AutoLabel";

    public static IReadOnlyList<OpenVocabModelDescriptor> GetModels() =>
    [
        new OpenVocabModelDescriptor
        {
            ProviderId = AutoLabelProviderCatalog.LocalMmGroundingDinoId,
            ModelId = "mm-grounding-dino-large",
            DisplayName = "MM-Grounding-DINO Large",
            License = "Apache-2.0",
            ExternalDirectory = @"D:\Models\AutoLabel\MM-Grounding-DINO",
            SourceUrl = "https://github.com/open-mmlab/mmdetection/tree/main/configs/mm_grounding_dino",
            RunnerKind = OpenVocabRunnerKind.ExternalPythonBridge,
            SupportsVisualPrompt = false,
            Notes = "純文字提示零樣本開詞彙檢測；目前透過外部獨立 Python 橋接腳本執行，後續可切換為原生 ONNX。"
        },
        new OpenVocabModelDescriptor
        {
            ProviderId = AutoLabelProviderCatalog.LocalYoloe26Id,
            ModelId = "yoloe-26l-seg",
            DisplayName = "YOLOE-26 Large",
            License = "AGPL-3.0",
            ExternalDirectory = @"D:\Models\AutoLabel\YOLOE-26",
            SourceUrl = "https://docs.ultralytics.com/models/yoloe/",
            RunnerKind = OpenVocabRunnerKind.ExternalPythonBridge,
            SupportsVisualPrompt = true,
            Notes = "同時支援文字提示與視覺範例提示（提供一塊缺陷樣本找出同類缺陷）；授權 AGPL-3.0（廠內自用允許，已記錄授權）。"
        }
    ];

    public static OpenVocabModelDescriptor? FindByProviderId(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
            return null;
        return GetModels().FirstOrDefault(m =>
            string.Equals(m.ProviderId, providerId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>檢查外部權重資料夾是否已存在於磁碟。</summary>
    public static bool IsExternalDirectoryPresent(OpenVocabModelDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return !string.IsNullOrWhiteSpace(descriptor.ExternalDirectory) &&
               Directory.Exists(descriptor.ExternalDirectory);
    }
}
