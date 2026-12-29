using System.Globalization;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Training;

/// <summary>
/// 批次進度節流：每個作業最多約每 2 秒一行，且至少間隔 N 個 batch，取較疏者。
/// </summary>
public sealed class NativeProgressThrottle
{
    public static readonly TimeSpan DefaultMinInterval = TimeSpan.FromSeconds(2);
    public const int DefaultBatchStride = 10;

    private readonly TimeSpan _minInterval;
    private readonly int _batchStride;
    private DateTimeOffset? _lastLoggedAt;
    private int _lastLoggedBatch;
    private int _seenBatches;

    public NativeProgressThrottle(TimeSpan? minInterval = null, int batchStride = DefaultBatchStride)
    {
        _minInterval = minInterval ?? DefaultMinInterval;
        _batchStride = batchStride > 0 ? batchStride : DefaultBatchStride;
    }

    public int SeenBatches => _seenBatches;

    /// <summary>是否應寫入這一筆 batch／推論進度。</summary>
    public bool ShouldLog(DateTimeOffset now, int batchIndex = 0)
    {
        _seenBatches++;
        int index = batchIndex > 0 ? batchIndex : _seenBatches;
        if (_lastLoggedAt is null)
        {
            Remember(now, index);
            return true;
        }

        bool intervalOk = now - _lastLoggedAt.Value >= _minInterval;
        bool strideOk = index - _lastLoggedBatch >= _batchStride;
        if (!intervalOk || !strideOk)
            return false;

        Remember(now, index);
        return true;
    }

    public void Reset()
    {
        _lastLoggedAt = null;
        _lastLoggedBatch = 0;
        _seenBatches = 0;
    }

    private void Remember(DateTimeOffset now, int batchIndex)
    {
        _lastLoggedAt = now;
        _lastLoggedBatch = batchIndex;
    }
}

/// <summary>把原生進度組成繁體中文 studio.log 列。</summary>
public static class NativeProgressLogFormatter
{
    public static string FormatEpoch(NativeProgressLogContext context, NativeTrainProgress progress, TimeSpan elapsed, TimeSpan? remaining)
    {
        var parts = new List<string>
        {
            Prefix(context),
            progress.TotalEpochs > 0 && progress.Epoch > 0 && string.IsNullOrWhiteSpace(progress.Stage)
                ? $"第 {progress.Epoch}/{progress.TotalEpochs} 輪結束"
                : (!string.IsNullOrWhiteSpace(progress.Stage) ? progress.Stage : "進度更新")
        };

        if (string.IsNullOrWhiteSpace(progress.Stage))
            parts.Add("Loss=" + FormatNumber(progress.Loss));

        if (progress.Accuracy is double acc)
            parts.Add("準確率=" + FormatNumber(acc));
        else if (progress.ValDice is double dice)
            parts.Add("Dice=" + FormatNumber(dice));
        else if (progress.Recall != 0 || progress.Precision != 0)
        {
            parts.Add("Recall=" + FormatNumber(progress.Recall));
            parts.Add("Precision=" + FormatNumber(progress.Precision));
        }

        if (progress.LearningRate is double lr)
            parts.Add("學習率=" + FormatNumber(lr));

        if (progress.ClassIoU is { Length: > 0 })
        {
            var iouParts = new List<string>();
            for (int i = 0; i < progress.ClassIoU.Length; i++)
                iouParts.Add(ClassLabel(context, i) + "=" + FormatNumber(progress.ClassIoU[i]));
            parts.Add("各類IoU " + string.Join("／", iouParts));
        }
        if (progress.ClassLoss is { Length: > 0 })
        {
            var lossParts = new List<string>();
            for (int i = 0; i < progress.ClassLoss.Length; i++)
                lossParts.Add(ClassLabel(context, i) + "=" + FormatNumber(progress.ClassLoss[i]));
            parts.Add("各類Loss " + string.Join("／", lossParts));
        }
        if (progress.ClassWeights is { Length: > 0 })
        {
            var weightParts = new List<string>();
            for (int i = 0; i < progress.ClassWeights.Length; i++)
                weightParts.Add(ClassLabel(context, i) + "=" + FormatNumber(progress.ClassWeights[i]));
            parts.Add("各類權重 " + string.Join("／", weightParts));
        }

        parts.Add("耗時 " + FormatDuration(progress.ElapsedMs is double ms ? TimeSpan.FromMilliseconds(ms) : elapsed));
        parts.Add("預估剩餘 " + (remaining is TimeSpan left ? FormatDuration(left) : "估算中"));
        parts.Add("裝置 " + context.DeviceText);
        return string.Join("，", parts) + "。";
    }

    public static string FormatBatch(NativeProgressLogContext context, NativeTrainProgress progress, TimeSpan elapsed, TimeSpan? remaining)
    {
        string batchText = progress.Batches > 0
            ? $"第 {progress.Epoch}/{Math.Max(1, progress.TotalEpochs)} 輪，批次 {progress.Batch}/{progress.Batches}"
            : (!string.IsNullOrWhiteSpace(progress.Stage)
                ? $"{progress.Stage} {progress.Epoch}/{Math.Max(1, progress.TotalEpochs)}"
                : $"進度 {progress.Epoch}/{Math.Max(1, progress.TotalEpochs)}");
        return $"{Prefix(context)}：{batchText}，Loss={FormatNumber(progress.Loss)}，耗時 {FormatDuration(elapsed)}，預估剩餘 {(remaining is TimeSpan left ? FormatDuration(left) : "估算中")}，裝置 {context.DeviceText}。";
    }

    public static string FormatInference(NativeProgressLogContext context, int done, int total, string detail, TimeSpan elapsed, TimeSpan? remaining) =>
        $"{Prefix(context)}：已完成 {done}/{Math.Max(1, total)}"
        + (string.IsNullOrWhiteSpace(detail) ? "" : "，" + detail)
        + $"，耗時 {FormatDuration(elapsed)}，預估剩餘 {(remaining is TimeSpan left ? FormatDuration(left) : "估算中")}，裝置 {context.DeviceText}。";

    public static string FormatLifecycle(NativeProgressLogContext context, string message) =>
        $"{Prefix(context)}：{message}";

    public static string Prefix(NativeProgressLogContext context)
    {
        string name = string.IsNullOrWhiteSpace(context.NodeName) ? context.NodeId : context.NodeName;
        if (string.IsNullOrWhiteSpace(name))
            return context.OperationName;
        return $"{context.OperationName}「{name}」";
    }

    public static string DeviceText(ComputeDeviceDecision device) =>
        device.Resolved == ComputeDeviceMode.Cuda ? "CUDA" : "CPU";

    public static bool IsCpuFallback(ComputeDeviceDecision device) =>
        device.Resolved == ComputeDeviceMode.Cpu &&
        (device.Requested == ComputeDeviceMode.Auto ||
         string.Equals(device.Message, ComputeDeviceSelector.AutoFallbackMessage, StringComparison.Ordinal) ||
         string.Equals(device.Message, ComputeDeviceSelector.GpuCountZeroMessage, StringComparison.Ordinal));

    public static TimeSpan? EstimateRemaining(TimeSpan elapsed, double completed, double total)
    {
        if (completed <= 0 || total <= 0 || completed >= total)
            return completed >= total && total > 0 ? TimeSpan.Zero : null;
        double ratio = completed / total;
        if (ratio <= 0)
            return null;
        double remainMs = elapsed.TotalMilliseconds * (1 - ratio) / ratio;
        if (double.IsNaN(remainMs) || double.IsInfinity(remainMs) || remainMs < 0)
            return null;
        return TimeSpan.FromMilliseconds(remainMs);
    }

    public static string FormatDuration(TimeSpan value)
    {
        if (value < TimeSpan.Zero)
            value = TimeSpan.Zero;
        if (value.TotalHours >= 1)
            return $"{(int)value.TotalHours} 小時 {value.Minutes} 分 {value.Seconds} 秒";
        if (value.TotalMinutes >= 1)
            return $"{value.Minutes} 分 {value.Seconds} 秒";
        if (value.TotalSeconds >= 10)
            return $"{value.TotalSeconds:0} 秒";
        return $"{value.TotalSeconds:0.0} 秒";
    }

    private static string FormatNumber(double value) =>
        value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string ClassLabel(NativeProgressLogContext context, int index)
    {
        if (context.ClassNames is { Length: > 0 } names && index < names.Length && !string.IsNullOrWhiteSpace(names[index]))
            return names[index];
        return index == 0 ? "背景" : "類別" + index.ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>一次訓練或批次推論的記錄內容。</summary>
public sealed class NativeProgressLogContext
{
    public string OperationName { get; init; } = "";
    public string NodeId { get; init; } = "";
    public string NodeName { get; init; } = "";
    public string DeviceText { get; init; } = "CPU";
    /// <summary>分割類別名稱（索引 0 為背景），用於每輪各類 IoU／Loss 記錄。</summary>
    public string[] ClassNames { get; init; } = [];
}

/// <summary>
/// 原生訓練進度與批次推論的 studio.log 記錄。
/// 回呼執行緒只做節流判斷與入列，寫檔走 <see cref="StudioLogAsyncQueue"/>。
/// </summary>
public static class NativeProgressLog
{
    private static readonly AsyncLocal<Session?> Current = new();

    /// <summary>測試可覆寫；null 表示讀取使用者偏好設定，預設開啟詳細 batch 記錄。</summary>
    public static bool? DetailedBatchProgressOverride { get; set; }

    /// <summary>測試可改寫入目標；null 表示使用共用非同步佇列。</summary>
    public static Action<string, string>? TestWriter { get; set; }

    public static bool HasActiveSession => Current.Value is not null;

    private static readonly AsyncLocal<string[]?> PendingClassNames = new();

    /// <summary>下一次分割訓練開始時，把類別名稱帶進每輪記錄，方便看出重鏽有沒有在學。</summary>
    public static void PrepareClassNames(IReadOnlyList<string>? names)
    {
        PendingClassNames.Value = names is { Count: > 0 } ? names.ToArray() : null;
    }

    public static bool IsDetailedBatchProgressEnabled()
    {
        if (DetailedBatchProgressOverride is bool forced)
            return forced;
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VzAiStudio");
            return new StudioPreferencesService(dir).LoadPreferences().LogDetailedBatchProgress;
        }
        catch
        {
            return true;
        }
    }

    public static string ResolveNodeName(OpenProjectState project, string nodeId)
    {
        var node = project.Flow.Nodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(node?.DisplayName))
            return node!.DisplayName;
        return nodeId;
    }

    /// <summary>包住一次原生訓練：開始、CPU 回退、停止、失敗與完成都會寫記錄。</summary>
    public static NativeCallResult RunTrain(
        OpenProjectState project,
        string nodeId,
        string operationName,
        ComputeDeviceDecision device,
        Func<bool>? shouldStop,
        Func<NativeCallResult> train)
    {
        ArgumentNullException.ThrowIfNull(train);
        var session = Begin(operationName, nodeId, ResolveNodeName(project, nodeId), device);
        try
        {
            var result = train();
            bool stopped = shouldStop?.Invoke() == true ||
                           (result.Json?.Contains("\"stopped\":true", StringComparison.Ordinal) ?? false);
            if (stopped)
                session.Complete("已停止", "訓練已停止。");
            else if (!result.Success)
                session.Complete("失敗", "訓練失敗：" + result.Message);
            else
                session.Complete("完成", "訓練完成。");
            return result;
        }
        catch (Exception ex)
        {
            session.Complete("失敗", "訓練發生例外：" + ex.Message);
            throw;
        }
        finally
        {
            session.Dispose();
        }
    }

    public static Session Begin(string operationName, string nodeId, string nodeName, ComputeDeviceDecision device)
    {
        var session = new Session(new NativeProgressLogContext
        {
            OperationName = operationName,
            NodeId = nodeId,
            NodeName = nodeName,
            DeviceText = NativeProgressLogFormatter.DeviceText(device),
            ClassNames = PendingClassNames.Value ?? []
        }, IsDetailedBatchProgressEnabled());
        PendingClassNames.Value = null;
        Current.Value = session;
        session.Write("資訊", NativeProgressLogFormatter.FormatLifecycle(session.Context,
            $"開始，裝置 {session.Context.DeviceText}。"));
        if (NativeProgressLogFormatter.IsCpuFallback(device) && !string.IsNullOrWhiteSpace(device.Message))
            session.Write("警告", NativeProgressLogFormatter.FormatLifecycle(session.Context, "回退 CPU：" + device.Message + "。"));
        else if (!string.IsNullOrWhiteSpace(device.Message) && device.Resolved == ComputeDeviceMode.Cpu)
            session.Write("資訊", NativeProgressLogFormatter.FormatLifecycle(session.Context, device.Message));
        return session;
    }

    public static Session BeginInference(string operationName, string nodeId, string nodeName, string deviceText)
    {
        var session = new Session(new NativeProgressLogContext
        {
            OperationName = operationName,
            NodeId = nodeId,
            NodeName = nodeName,
            DeviceText = string.IsNullOrWhiteSpace(deviceText) ? "CPU" : deviceText
        }, detailedBatch: true);
        Current.Value = session;
        session.Write("資訊", NativeProgressLogFormatter.FormatLifecycle(session.Context, "開始批次推論。"));
        return session;
    }

    /// <summary>原生進度回呼進入點。只做輕量解析、節流與入列。</summary>
    public static void ReportNative(int epoch, int total, double loss, double recall, double precision, string? json)
    {
        var session = Current.Value;
        if (session is null)
            return;
        session.Report(NativeTrainProgress.Parse(epoch, total, loss, recall, precision, json));
    }

    public static void ReportInference(int done, int total, string detail)
    {
        Current.Value?.ReportInference(done, total, detail);
    }

    public static void EndInference(string outcome, string message)
    {
        var session = Current.Value;
        if (session is null)
            return;
        session.Complete(outcome, message);
        session.Dispose();
    }

    public static void Write(string level, string message)
    {
        if (TestWriter is not null)
        {
            TestWriter(level, message);
            return;
        }

        StudioLogAsyncQueue.Shared.Enqueue(level, message);
    }

    public sealed class Session : IDisposable
    {
        private readonly NativeProgressThrottle _throttle = new();
        private readonly StopwatchClock _clock = new();
        private readonly bool _detailedBatch;
        private bool _completed;
        private bool _disposed;

        internal Session(NativeProgressLogContext context, bool detailedBatch)
        {
            Context = context;
            _detailedBatch = detailedBatch;
        }

        public NativeProgressLogContext Context { get; }

        public void Report(NativeTrainProgress progress)
        {
            if (_disposed)
                return;

            var elapsed = _clock.Elapsed;
            if (progress.IsBatch || !string.IsNullOrWhiteSpace(progress.Stage))
            {
                if (!_detailedBatch)
                    return;
                if (!_throttle.ShouldLog(DateTimeOffset.UtcNow, progress.IsBatch ? progress.Batch : progress.Epoch))
                    return;
                double done = progress.IsBatch
                    ? Math.Max(0, progress.Epoch - 1) + progress.EpochFraction
                    : progress.Epoch;
                double total = progress.IsBatch ? Math.Max(1, progress.TotalEpochs) : Math.Max(1, progress.TotalEpochs);
                var remain = NativeProgressLogFormatter.EstimateRemaining(elapsed, done, total);
                Write("資訊", NativeProgressLogFormatter.FormatBatch(Context, progress, elapsed, remain));
                return;
            }

            double epochDone = Math.Max(0, progress.Epoch);
            var epochRemain = NativeProgressLogFormatter.EstimateRemaining(elapsed, epochDone, Math.Max(1, progress.TotalEpochs));
            Write("資訊", NativeProgressLogFormatter.FormatEpoch(Context, progress, elapsed, epochRemain));
        }

        public void ReportInference(int done, int total, string detail)
        {
            if (_disposed)
                return;
            if (!_throttle.ShouldLog(DateTimeOffset.UtcNow, done))
                return;
            var elapsed = _clock.Elapsed;
            var remain = NativeProgressLogFormatter.EstimateRemaining(elapsed, done, Math.Max(1, total));
            Write("資訊", NativeProgressLogFormatter.FormatInference(Context, done, total, detail, elapsed, remain));
        }

        public void Complete(string outcome, string message)
        {
            if (_completed)
                return;
            _completed = true;
            string level = outcome is "失敗" ? "錯誤" : outcome is "已停止" ? "警告" : "資訊";
            Write(level, NativeProgressLogFormatter.FormatLifecycle(Context, message));
            if (TestWriter is null)
                StudioLogAsyncQueue.Shared.Flush(TimeSpan.FromSeconds(2));
        }

        internal void Write(string level, string message) => NativeProgressLog.Write(level, message);

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            if (ReferenceEquals(Current.Value, this))
                Current.Value = null;
        }
    }

    private sealed class StopwatchClock
    {
        private readonly System.Diagnostics.Stopwatch _watch = System.Diagnostics.Stopwatch.StartNew();
        public TimeSpan Elapsed => _watch.Elapsed;
    }
}
