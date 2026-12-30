using System.Diagnostics;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Segmentation.Sam;

namespace VzAiStudio.Sam.Worker;

/// <summary>把行程內 <see cref="SamEngine"/> 包成標注工作階段，供 CPU 退回路徑使用。</summary>
public sealed class SamEngineSession : ISamSession
{
    private readonly SamEngine _engine;
    private bool _disposed;

    public SamEngineSession(SamEngine engine)
    {
        _engine = engine;
    }

    public SamEngine Engine => _engine;
    public SamModelSpec Spec => _engine.Spec;
    public string DeviceStatus => _engine.DeviceStatus;
    public bool UsedWorkerCuda => false;

    public SamSessionPrediction Predict(RgbImageBuffer image, SamPromptSnapshot prompts, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var watch = Stopwatch.StartNew();
        var embedding = _engine.GetEmbedding(image, ct);
        var prediction = _engine.Predict(embedding, prompts, ct);
        var mask = prediction.ToMask();
        return new SamSessionPrediction
        {
            Mask = mask,
            Score = prediction.Candidates[0].Score,
            EncodeMilliseconds = embedding.EncodeMilliseconds,
            DecodeMilliseconds = prediction.DecodeMilliseconds,
            TotalMilliseconds = watch.Elapsed.TotalMilliseconds
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _engine.Dispose();
    }
}
