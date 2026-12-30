using System.Globalization;
using System.Text;

namespace VzAiStudio.Core.Training;

/// <summary>
/// 分割訓練類別權重模式。
/// 舊工程沒有此欄位時回退 <see cref="Legacy"/>，維持原生依資料集頻率自動加權的既有行為。
/// </summary>
public enum SegmentationClassWeightMode
{
    /// <summary>舊版：背景固定 1，前景 alpha_c = clamp(sqrt(n_背景 / n_c), 1, 4)。</summary>
    Legacy = 0,
    /// <summary>手動指定每個類別（含背景）的 loss 權重，預設全部 1.0。</summary>
    Manual = 1,
    /// <summary>中位頻率平衡：w_c = min(cap, median(f) / f_c)。</summary>
    MedianFrequency = 2,
    /// <summary>反平方根頻率：w_c = min(cap, 1 / sqrt(f_c))。</summary>
    InverseSqrt = 3
}

/// <summary>類別權重模式的工程檔字串與顯示名稱。</summary>
public static class SegmentationClassWeightModeHelper
{
    public const string LegacyName = "legacy";
    public const string ManualName = "manual";
    public const string MedianFrequencyName = "median_frequency";
    public const string InverseSqrtName = "inverse_sqrt";

    public static string ToWireName(SegmentationClassWeightMode mode) => mode switch
    {
        SegmentationClassWeightMode.Manual => ManualName,
        SegmentationClassWeightMode.MedianFrequency => MedianFrequencyName,
        SegmentationClassWeightMode.InverseSqrt => InverseSqrtName,
        _ => LegacyName
    };

    public static SegmentationClassWeightMode FromWireName(string? wire)
    {
        if (string.IsNullOrWhiteSpace(wire))
            return SegmentationClassWeightMode.Legacy;
        string s = wire.Trim().ToLowerInvariant();
        return s switch
        {
            "manual" or "explicit" or "user" => SegmentationClassWeightMode.Manual,
            "median_frequency" or "median" or "mfb" => SegmentationClassWeightMode.MedianFrequency,
            "inverse_sqrt" or "inv_sqrt" or "sqrt_inverse" => SegmentationClassWeightMode.InverseSqrt,
            _ => SegmentationClassWeightMode.Legacy
        };
    }

    public static string DisplayName(SegmentationClassWeightMode mode) => mode switch
    {
        SegmentationClassWeightMode.Manual => "手動指定（預設全部 1.0）",
        SegmentationClassWeightMode.MedianFrequency => "依像素頻率自動計算（中位頻率）",
        SegmentationClassWeightMode.InverseSqrt => "依像素頻率自動計算（反平方根）",
        _ => "舊版自動（相容舊工程）"
    };

    /// <summary>
    /// 中位頻率公式（Eigen／SegNet 常用）：
    /// f_c = n_c / N，m = median({f_c | n_c &gt; 0})，w_c = min(cap, m / f_c)；沒有像素的類別權重為 1。
    /// </summary>
    public const string MedianFrequencyFormula =
        "中位頻率：f_c = n_c / N，m = median({f_c | n_c > 0})，w_c = min(上限, m / f_c)；n_c = 0 時 w_c = 1。";

    /// <summary>
    /// 反平方根公式：f_c = n_c / N，w_c = min(cap, 1 / sqrt(f_c))；沒有像素的類別權重為 1。
    /// </summary>
    public const string InverseSqrtFormula =
        "反平方根：f_c = n_c / N，w_c = min(上限, 1 / sqrt(f_c))；n_c = 0 時 w_c = 1。";

    /// <summary>舊版公式：背景固定 1，前景 alpha_c = clamp(sqrt(n_背景 / n_c), 1, 4)。</summary>
    public const string LegacyFormula =
        "舊版自動：背景權重固定 1，前景 alpha_c = clamp(sqrt(n_背景 / n_c), 1, 4)。";
}

/// <summary>依像素計數計算類別權重與佔比。</summary>
public static class SegmentationClassWeightCalculator
{
    public const double DefaultCap = 10.0;
    public const double MinWeight = 0.0;
    public const double MaxWeight = 100.0;

    /// <summary>統計有效像素（忽略 ignore）的各類別計數。</summary>
    public static long[] CountPixels(IEnumerable<SegmentationTrainSample> samples, int numClasses)
    {
        int n = Math.Max(numClasses, 1);
        var counts = new long[n];
        foreach (var sample in samples)
        {
            if (sample.Label is null)
                continue;
            int pixels = sample.Label.Length;
            var ignore = sample.Ignore;
            for (int i = 0; i < pixels; i++)
            {
                if (ignore is { Length: > 0 } && i < ignore.Length && ignore[i] != 0)
                    continue;
                int c = sample.Label[i];
                if (c >= 0 && c < n)
                    counts[c]++;
            }
        }
        return counts;
    }

    /// <summary>各類別像素佔比（0～1）；總像素為 0 時全部為 0。</summary>
    public static double[] PixelRatios(long[] counts)
    {
        double total = 0;
        foreach (var c in counts)
            total += c;
        var ratios = new double[counts.Length];
        if (total <= 0)
            return ratios;
        for (int i = 0; i < counts.Length; i++)
            ratios[i] = counts[i] / total;
        return ratios;
    }

    /// <summary>舊版原生公式，供預覽與測試對照。</summary>
    public static double[] ComputeLegacy(long[] counts)
    {
        int n = Math.Max(counts.Length, 1);
        var weights = new double[n];
        Array.Fill(weights, 1.0);
        double bg = counts.Length > 0 ? counts[0] : 0;
        for (int c = 1; c < n; c++)
        {
            double fg = c < counts.Length ? counts[c] : 0;
            if (fg > 0 && bg > 0)
                weights[c] = Math.Clamp(Math.Sqrt(bg / fg), 1.0, 4.0);
        }
        return weights;
    }

    /// <summary>中位頻率平衡，公式見 <see cref="SegmentationClassWeightModeHelper.MedianFrequencyFormula"/>。</summary>
    public static double[] ComputeMedianFrequency(long[] counts, double cap)
    {
        cap = ClampCap(cap);
        int n = Math.Max(counts.Length, 1);
        var weights = new double[n];
        Array.Fill(weights, 1.0);
        double total = 0;
        foreach (var c in counts)
            total += c;
        if (total <= 0)
            return weights;

        var freqs = new List<double>();
        for (int c = 0; c < n; c++)
        {
            if (c < counts.Length && counts[c] > 0)
                freqs.Add(counts[c] / total);
        }
        if (freqs.Count == 0)
            return weights;
        freqs.Sort();
        double median = freqs.Count % 2 == 1
            ? freqs[freqs.Count / 2]
            : 0.5 * (freqs[freqs.Count / 2 - 1] + freqs[freqs.Count / 2]);

        for (int c = 0; c < n; c++)
        {
            long nc = c < counts.Length ? counts[c] : 0;
            if (nc <= 0)
            {
                weights[c] = 1.0;
                continue;
            }
            double freq = nc / total;
            weights[c] = Math.Min(cap, median / freq);
        }
        return weights;
    }

    /// <summary>反平方根頻率，公式見 <see cref="SegmentationClassWeightModeHelper.InverseSqrtFormula"/>。</summary>
    public static double[] ComputeInverseSqrt(long[] counts, double cap)
    {
        cap = ClampCap(cap);
        int n = Math.Max(counts.Length, 1);
        var weights = new double[n];
        Array.Fill(weights, 1.0);
        double total = 0;
        foreach (var c in counts)
            total += c;
        if (total <= 0)
            return weights;
        for (int c = 0; c < n; c++)
        {
            long nc = c < counts.Length ? counts[c] : 0;
            if (nc <= 0)
            {
                weights[c] = 1.0;
                continue;
            }
            double freq = nc / total;
            weights[c] = Math.Min(cap, 1.0 / Math.Sqrt(freq));
        }
        return weights;
    }

    public static double[] Compute(SegmentationClassWeightMode mode, long[] counts, IReadOnlyList<double>? manual, double cap)
    {
        return mode switch
        {
            SegmentationClassWeightMode.Manual => NormalizeManual(manual, counts.Length),
            SegmentationClassWeightMode.MedianFrequency => ComputeMedianFrequency(counts, cap),
            SegmentationClassWeightMode.InverseSqrt => ComputeInverseSqrt(counts, cap),
            _ => ComputeLegacy(counts)
        };
    }

    /// <summary>手動權重：缺項補 1.0，並夾限到合法範圍。</summary>
    public static double[] NormalizeManual(IReadOnlyList<double>? manual, int numClasses)
    {
        int n = Math.Max(numClasses, 1);
        var weights = new double[n];
        for (int i = 0; i < n; i++)
        {
            double w = 1.0;
            if (manual is not null && i < manual.Count)
                w = manual[i];
            weights[i] = ClampWeight(w);
        }
        return weights;
    }

    public static double ClampWeight(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return 1.0;
        return Math.Clamp(value, MinWeight, MaxWeight);
    }

    public static double ClampCap(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0)
            return DefaultCap;
        return Math.Clamp(value, 1.0, MaxWeight);
    }

    public static string FormatWeights(IReadOnlyList<double> weights, IReadOnlyList<string>? names)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < weights.Count; i++)
        {
            if (i > 0)
                sb.Append('，');
            string name = names is not null && i < names.Count && !string.IsNullOrWhiteSpace(names[i])
                ? names[i]
                : (i == 0 ? "背景" : "類別" + i.ToString(CultureInfo.InvariantCulture));
            sb.Append(name).Append('=').Append(weights[i].ToString("0.####", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}

/// <summary>訓練參數頁類別權重表的一列。</summary>
public sealed class SegmentationClassWeightRow : System.ComponentModel.INotifyPropertyChanged
{
    private double _weight = 1.0;
    private double _focalAlpha = 1.0;
    private double _pixelRatio;
    private string _className = "";

    public int ClassId { get; set; }
    public string ClassName
    {
        get => _className;
        set { _className = value ?? ""; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ClassName))); }
    }

    public double Weight
    {
        get => _weight;
        set
        {
            _weight = SegmentationClassWeightCalculator.ClampWeight(value);
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Weight)));
        }
    }

    public double FocalAlpha
    {
        get => _focalAlpha;
        set
        {
            _focalAlpha = SegmentationClassWeightCalculator.ClampWeight(value);
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(FocalAlpha)));
        }
    }

    /// <summary>像素佔比（0～1），唯讀顯示用。</summary>
    public double PixelRatio
    {
        get => _pixelRatio;
        set
        {
            _pixelRatio = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(PixelRatio)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(PixelRatioText)));
        }
    }

    public string PixelRatioText => (PixelRatio * 100.0).ToString("0.##", CultureInfo.InvariantCulture) + "%";

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}
