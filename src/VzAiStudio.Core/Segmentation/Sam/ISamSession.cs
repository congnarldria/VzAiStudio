namespace VzAiStudio.Core.Segmentation.Sam;

/// <summary>一次 SAM 標注推論的結果：原圖大小的 0／1 遮罩與分數、耗時。</summary>
public sealed class SamSessionPrediction
{
    public required byte[] Mask { get; init; }
    public float Score { get; init; }
    public double EncodeMilliseconds { get; init; }
    public double DecodeMilliseconds { get; init; }
    public double TotalMilliseconds { get; init; }
}

/// <summary>
/// 標注畫面使用的 SAM 工作階段。
/// 行程內 CPU 引擎與獨立 worker 都走這個介面，畫面不必知道實際裝置。
/// </summary>
public interface ISamSession : IDisposable
{
    SamModelSpec Spec { get; }

    /// <summary>目前運算裝置與退回原因，直接顯示在狀態列。</summary>
    string DeviceStatus { get; }

    /// <summary>true 表示這次工作階段實際走獨立 worker 的 CUDA。</summary>
    bool UsedWorkerCuda { get; }

    SamSessionPrediction Predict(RgbImageBuffer image, SamPromptSnapshot prompts, CancellationToken ct = default);
}
