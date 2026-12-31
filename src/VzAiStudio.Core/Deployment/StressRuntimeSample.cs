using System.Globalization;
using System.Text;

namespace VzAiStudio.Core.Deployment;

/// <summary>單次推論前後的 GC 與執行緒取樣，用來判斷超過 1 秒是否為行程停頓。</summary>
public sealed class StressRuntimeSample
{
    public int Gc0 { get; init; }
    public int Gc1 { get; init; }
    public int Gc2 { get; init; }
    public int Gc0Delta { get; init; }
    public int Gc1Delta { get; init; }
    public int Gc2Delta { get; init; }
    public double PauseMs { get; init; }
    public double PauseDeltaMs { get; init; }
    public int ThreadCount { get; init; }
    public long HeapBytes { get; init; }
    public long PrivateBytes { get; init; }
    public string NativeDiagJson { get; init; } = "";
}

/// <summary>把超過硬性上限的推論寫成可獨立判讀的文字。</summary>
public static class StressSpikeLog
{
    /// <summary>組成超過 1000 ms 的詳細紀錄。下次可直接對照 GC 次數、暫停與執行緒數。</summary>
    public static string Format(
        DateTime utc,
        string model,
        string image,
        double totalMs,
        string stages,
        StressRuntimeSample sample,
        string gcMemory)
    {
        var sb = new StringBuilder();
        sb.AppendLine("超過 1000 ms 詳細紀錄");
        sb.Append("utc=").AppendLine(utc.ToString("o", CultureInfo.InvariantCulture));
        sb.Append("model=").AppendLine(model ?? "");
        sb.Append("image=").AppendLine(image ?? "");
        sb.Append("total_ms=").AppendLine(totalMs.ToString("0.###", CultureInfo.InvariantCulture));
        sb.Append("stages=").AppendLine(stages ?? "");
        sb.Append("gc0=").Append(sample.Gc0).Append(" delta=").AppendLine(sample.Gc0Delta.ToString(CultureInfo.InvariantCulture));
        sb.Append("gc1=").Append(sample.Gc1).Append(" delta=").AppendLine(sample.Gc1Delta.ToString(CultureInfo.InvariantCulture));
        sb.Append("gc2=").Append(sample.Gc2).Append(" delta=").AppendLine(sample.Gc2Delta.ToString(CultureInfo.InvariantCulture));
        sb.Append("gc_pause_ms=").Append(sample.PauseMs.ToString("0.###", CultureInfo.InvariantCulture));
        sb.Append(" delta=").AppendLine(sample.PauseDeltaMs.ToString("0.###", CultureInfo.InvariantCulture));
        sb.Append("threads=").AppendLine(sample.ThreadCount.ToString(CultureInfo.InvariantCulture));
        sb.Append("heap_bytes=").AppendLine(sample.HeapBytes.ToString(CultureInfo.InvariantCulture));
        sb.Append("private_bytes=").AppendLine(sample.PrivateBytes.ToString(CultureInfo.InvariantCulture));
        sb.Append("gc_memory=").AppendLine(gcMemory ?? "");
        sb.Append("native_diag=").AppendLine(string.IsNullOrWhiteSpace(sample.NativeDiagJson) ? "{}" : sample.NativeDiagJson);
        if (sample.PauseDeltaMs >= 200 || sample.Gc2Delta > 0)
            sb.AppendLine("判讀：這次推論期間觀察到 gen2 或長 GC 暫停；仍須對照 native_diag 的牆鐘、CPU 時間與等鎖時間，不能只憑 GC 下結論。");
        else if (sample.Gc0Delta > 0 || sample.Gc1Delta > 0)
            sb.AppendLine("判讀：這次推論期間有 gen0／gen1 回收，但沒有 gen2；請再對照 native_diag。");
        else
            sb.AppendLine("判讀：這次推論期間沒有觀察到 GC 次數增加；請看 native_diag 的原生牆鐘、執行緒 CPU 時間、快取鎖等待、檔案戳記與並發數。");
        return sb.ToString();
    }
}
