using VzAiStudio.Core.IO;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Segmentation;

/// <summary>P0-6 監督分割輸入色彩前處理模式。</summary>
public enum SegmentationColorPreprocessMode
{
    /// <summary>標準 RGB（預設）：維持原始輸入，舊專案行為完全不變。</summary>
    StandardRgb = 0,

    /// <summary>銹水色度強化（CIE Lab）：局部對比強化亮度 ＋ 強化後的 a*／b* 色度，輸出仍為 3 通道 8-bit。</summary>
    RustLabChroma = 1,

    /// <summary>螺牙週期紋理抑制（P1-4）：原灰階＋週期差分殘差＋局部對比，抑制正常重複牙紋、凸顯崩牙／壓傷，輸出仍為 3 通道 8-bit。</summary>
    ThreadPeriodicResidual = 2
}

/// <summary>
/// P0-6 銹水色彩強化前處理（純 CPU、純 C#，不改動原生 DLL C ABI）。
/// 輸出三通道：
///   通道 0＝局部對比強化後的亮度 L*（原亮度加上「亮度 − 大範圍局部平均」的殘差，去除局部照明不均）；
///   通道 1＝強化後的 a*（紅綠軸）；通道 2＝強化後的 b*（黃藍軸）。
/// 淡黃色銹水在亮度上不明顯，但在 b* 色度上偏黃，強化後與中性灰金屬的差距會被拉大。
/// 暗背景（亮度低於門檻）的三個通道一律輸出 0，避免中性色度 128 在黑底上形成假訊號。
/// 以查表（sRGB 線性化、Lab 非線性函數）與整數運算實作，訓練與推論共用同一函式以確保對稱一致。
/// </summary>
public static class SegmentationColorPreprocess
{
    /// <summary>專案設定檔檔名（放在節點模型目錄，重新開啟專案時還原 UI 選項）。</summary>
    public const string ProjectSettingsFileName = "color-preprocess-config.json";

    /// <summary>暗背景亮度門檻（0～255 亮度）：低於此值的像素視為黑底，輸出全 0。</summary>
    public const int DarkBackgroundLuma = 16;

    /// <summary>局部對比殘差增益。</summary>
    private const float LocalContrastGain = 1.5f;

    /// <summary>色度增益（a*、b* 相對中性點 0 的放大倍率）。</summary>
    private const int ChromaGainInt = 4;

    // sRGB 線性化查表（0～255 → 線性值 × 1e6 的整數，避免逐像素浮點 pow）。
    private static readonly int[] LinearLut = BuildLinearLut();
    // Lab 非線性函數查表：索引為 XYZ 比例 × 4096（0～1.2），值為 f(t) × 65536。
    private const int LabLutScale = 4096;
    private static readonly int[] LabFLut = BuildLabFLut();

    private static int[] BuildLinearLut()
    {
        var lut = new int[256];
        for (int i = 0; i < 256; i++)
        {
            double c = i / 255.0;
            double lin = c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            lut[i] = (int)Math.Round(lin * 1_000_000);
        }

        return lut;
    }

    private static int[] BuildLabFLut()
    {
        int n = (int)(1.2 * LabLutScale) + 2;
        var lut = new int[n];
        for (int i = 0; i < n; i++)
        {
            double t = i / (double)LabLutScale;
            double f = t > 0.008856 ? Math.Cbrt(t) : 7.787 * t + 16.0 / 116.0;
            lut[i] = (int)Math.Round(f * 65536);
        }

        return lut;
    }

    /// <summary>將未知或未定義的模式正規化為標準 RGB。</summary>
    public static SegmentationColorPreprocessMode Normalize(SegmentationColorPreprocessMode mode) =>
        Enum.IsDefined(mode) ? mode : SegmentationColorPreprocessMode.StandardRgb;

    /// <summary>模式的繁體中文名稱。</summary>
    public static string DisplayName(SegmentationColorPreprocessMode mode) =>
        Normalize(mode) switch
    {
        SegmentationColorPreprocessMode.RustLabChroma => "銹水色度強化（CIE Lab）",
        SegmentationColorPreprocessMode.ThreadPeriodicResidual => "螺牙週期紋理抑制（去正常牙紋）",
        _ => "標準 RGB（預設）"
    };

    /// <summary>
    /// 依模式套用前處理。標準 RGB 直接回傳原陣列（零複製、零成本）；銹水模式回傳新的緩衝，不修改輸入。
    /// channels 為 1 時只做局部對比強化亮度並複製到三通道；channels 為 3 時輸出 Lab 局部對比＋色度。
    /// </summary>
    public static byte[] Apply(byte[] image, int width, int height, int channels, SegmentationColorPreprocessMode mode)
    {
        ArgumentNullException.ThrowIfNull(image);
        var normalized = Normalize(mode);
        if (normalized == SegmentationColorPreprocessMode.StandardRgb)
            return image;
        if (width <= 0 || height <= 0 || (channels != 1 && channels != 3) || image.Length < width * height * channels)
            return image;
        if (normalized == SegmentationColorPreprocessMode.ThreadPeriodicResidual)
            return ApplyThreadPeriodicResidual(image, width, height, channels);
        return ApplyRustLabChroma(image, width, height, channels);
    }

    // 6-bit／通道的 RGB→Lab 查表（64³ 筆）：L* 映射 0～255、a*×16、b*×16。建立一次後逐像素只需一次查表。
    private const int LutBits = 6;
    private const int LutSize = 1 << LutBits;
    private static readonly byte[] LutL;
    private static readonly short[] LutA;
    private static readonly short[] LutB;

    static SegmentationColorPreprocess()
    {
        int count = LutSize * LutSize * LutSize;
        LutL = new byte[count];
        LutA = new short[count];
        LutB = new short[count];
        var lin = LinearLut;
        var labF = LabFLut;
        int lutMax = labF.Length - 1;
        for (int ri = 0; ri < LutSize; ri++)
        {
            // 以每個 6-bit 區間的中心值代表該區間。
            int lr = lin[Math.Min(255, (ri << 2) + 2)];
            for (int gi = 0; gi < LutSize; gi++)
            {
                int lg = lin[Math.Min(255, (gi << 2) + 2)];
                for (int bi = 0; bi < LutSize; bi++)
                {
                    int lb = lin[Math.Min(255, (bi << 2) + 2)];
                    long x = (412456L * lr + 357576L * lg + 180438L * lb) / 1_000_000;
                    long y = (212673L * lr + 715152L * lg + 72180L * lb) / 1_000_000;
                    long z = (19334L * lr + 119192L * lg + 950304L * lb) / 1_000_000;
                    int fx = labF[Math.Min(lutMax, (int)(x * LabLutScale / 950470))];
                    int fy = labF[Math.Min(lutMax, (int)(y * LabLutScale / 1_000_000))];
                    int fz = labF[Math.Min(lutMax, (int)(z * LabLutScale / 1_088_830))];
                    int l255 = (int)(((116L * fy - 16L * 65536) * 255) / (100L * 65536));
                    int idx = (ri << 12) | (gi << 6) | bi;
                    LutL[idx] = (byte)Math.Clamp(l255, 0, 255);
                    LutA[idx] = (short)Math.Clamp((500L * (fx - fy) * 16) / 65536, short.MinValue, short.MaxValue);
                    LutB[idx] = (short)Math.Clamp((200L * (fy - fz) * 16) / 65536, short.MinValue, short.MaxValue);
                }
            }
        }
    }

    /// <summary>銹水色度強化主流程。</summary>
    public static byte[] ApplyRustLabChroma(byte[] image, int width, int height, int channels)
    {
        int n = width * height;
        // 暫存改走陣列池，避免每次推論都把大型緩衝丟進 LOH 觸發完整 GC。
        var lStar = System.Buffers.ArrayPool<byte>.Shared.Rent(n);      // L*（0～100）映射到 0～255
        var aStar = channels == 3 ? System.Buffers.ArrayPool<short>.Shared.Rent(n) : Array.Empty<short>();
        var bStar = channels == 3 ? System.Buffers.ArrayPool<short>.Shared.Rent(n) : Array.Empty<short>();
        var dark = System.Buffers.ArrayPool<byte>.Shared.Rent(n);
        byte[]? localMean = null;

        if (channels == 3)
        {
            var lutL = LutL;
            var lutA = LutA;
            var lutB = LutB;
            ParallelRows(height, (y0, y1) =>
            {
                for (int i = y0 * width, p = i * 3, end = y1 * width; i < end; i++, p += 3)
                {
                    int r = image[p], g = image[p + 1], b = image[p + 2];
                    int idx = ((r >> 2) << 12) | ((g >> 2) << 6) | (b >> 2);
                    lStar[i] = lutL[idx];
                    aStar[i] = lutA[idx];
                    bStar[i] = lutB[idx];
                    dark[i] = ((r * 77 + g * 150 + b * 29) >> 8) < DarkBackgroundLuma ? (byte)1 : (byte)0;
                }
            });
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
                lStar[i] = image[i];
                dark[i] = image[i] < DarkBackgroundLuma ? (byte)1 : (byte)0;
            }
        }

        try
        {
        // 局部平均：可分離盒濾波，半徑約為短邊的 1/16（至少 8）。
        int radius = Math.Max(8, Math.Min(width, height) / 16);
        localMean = BoxMean(lStar, width, height, radius);

        var output = new byte[n * 3];
        ParallelRows(height, (y0, y1) =>
        {
        for (int i = y0 * width, p = i * 3, end = y1 * width; i < end; i++, p += 3)
        {
            if (dark[i] != 0)
                continue; // 黑底維持 0
            int l = lStar[i];
            int detail = l - localMean[i];
            // 1.5 倍殘差以整數表示：(detail * 3) / 2
            int enhancedL = l + (detail * 3) / 2;
            output[p] = (byte)Math.Clamp(enhancedL, 0, 255);
            if (channels == 3)
            {
                // 色度增益 3：淡色銹水與中性金屬的 a*／b* 差距放大三倍。
                int a = 128 + (ChromaGainInt * aStar[i]) / 16;
                int bb = 128 + (ChromaGainInt * bStar[i]) / 16;
                output[p + 1] = (byte)Math.Clamp(a, 0, 255);
                output[p + 2] = (byte)Math.Clamp(bb, 0, 255);
            }
            else
            {
                output[p + 1] = output[p];
                output[p + 2] = output[p];
            }
        }
        });

        return output;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(lStar);
            System.Buffers.ArrayPool<byte>.Shared.Return(dark);
            if (channels == 3)
            {
                System.Buffers.ArrayPool<short>.Shared.Return(aStar);
                System.Buffers.ArrayPool<short>.Shared.Return(bStar);
            }
            if (localMean != null)
                System.Buffers.ArrayPool<byte>.Shared.Return(localMean);
        }
    }

    /// <summary>把列範圍切給少量工作執行緒平行處理（小圖或單核時直接序列執行，避免執行緒排程成本）。</summary>
    #if VZ_SHARED_RUNTIME
    [ThreadStatic] internal static bool SingleThreaded;
#endif
    private static void ParallelRows(int height, Action<int, int> body)
    {
        int workers = Math.Min(Environment.ProcessorCount, 8);
#if VZ_SHARED_RUNTIME
        // 多個 .vzmodel 在 CPU 並行時不再內部開執行緒，避免互搶。
        if (SingleThreaded)
            workers = 1;
#endif
        if (workers <= 1 || height < 64)
        {
            body(0, height);
            return;
        }

        int chunk = (height + workers - 1) / workers;
        Parallel.For(0, workers, w =>
        {
            int y0 = w * chunk;
            int y1 = Math.Min(height, y0 + chunk);
            if (y0 < y1)
                body(y0, y1);
        });
    }

    /// <summary>可分離盒濾波局部平均（邊界以實際涵蓋像素數正規化；內部使用固定倒數乘法避免逐像素除法）。</summary>
    private static byte[] BoxMean(byte[] src, int width, int height, int radius)
    {
        int n = width * height;
        var tmp = System.Buffers.ArrayPool<ushort>.Shared.Rent(n);
        int win = 2 * radius + 1;
        // 倒數：(sum * recip) >> 16 ≈ sum / win，對 sum ≤ 255*win 足夠精確（加上小偏移避免截斷誤差）。
        int recip = (1 << 16) / win + 1;
        ParallelRows(height, (y0, y1) =>
        {
        for (int y = y0; y < y1; y++)
        {
            int row = y * width;
            int sum = 0;
            int init = Math.Min(radius, width - 1);
            for (int x = 0; x <= init; x++)
                sum += src[row + x];
            for (int x = 0; x < width; x++)
            {
                int left = x - radius, right = x + radius;
                if (x > 0)
                {
                    if (right < width) sum += src[row + right];
                    if (left - 1 >= 0) sum -= src[row + left - 1];
                }

                if (left >= 0 && right < width)
                    tmp[row + x] = (ushort)((sum * recip + 32768) >> 16);
                else
                {
                    int lo = Math.Max(0, left), hi = Math.Min(width - 1, right);
                    tmp[row + x] = (ushort)(sum / (hi - lo + 1));
                }
            }
        }
        });

        var dst = System.Buffers.ArrayPool<byte>.Shared.Rent(n);
        var colSum = System.Buffers.ArrayPool<int>.Shared.Rent(width);
        Array.Clear(colSum, 0, width);
        try
        {
        int initV = Math.Min(radius, height - 1);
        for (int y = 0; y <= initV; y++)
        {
            int row = y * width;
            for (int x = 0; x < width; x++)
                colSum[x] += tmp[row + x];
        }

        int recipV = (1 << 16) / win + 1;
        for (int y = 0; y < height; y++)
        {
            if (y > 0)
            {
                int add = y + radius, rem = y - radius - 1;
                if (add < height)
                {
                    int row = add * width;
                    for (int x = 0; x < width; x++) colSum[x] += tmp[row + x];
                }

                if (rem >= 0)
                {
                    int row = rem * width;
                    for (int x = 0; x < width; x++) colSum[x] -= tmp[row + x];
                }
            }

            int outRow = y * width;
            if (y - radius >= 0 && y + radius < height)
            {
                for (int x = 0; x < width; x++)
                    dst[outRow + x] = (byte)((colSum[x] * recipV + 32768) >> 16);
            }
            else
            {
                int lo = Math.Max(0, y - radius), hi = Math.Min(height - 1, y + radius);
                int cnt = hi - lo + 1;
                for (int x = 0; x < width; x++)
                    dst[outRow + x] = (byte)(colSum[x] / cnt);
            }
        }

        return dst;
        }
        finally
        {
            System.Buffers.ArrayPool<ushort>.Shared.Return(tmp);
            System.Buffers.ArrayPool<int>.Shared.Return(colSum);
        }
    }

    /// <summary>對訓練樣本套用前處理（回傳新樣本，不修改原樣本；參考圖同步處理）。標準 RGB 直接回傳原清單。</summary>
    public static IReadOnlyList<SegmentationTrainSample> ApplyToSamples(IReadOnlyList<SegmentationTrainSample> samples, SegmentationColorPreprocessMode mode)
    {
        if (Normalize(mode) == SegmentationColorPreprocessMode.StandardRgb)
            return samples;
        var list = new List<SegmentationTrainSample>(samples.Count);
        foreach (var s in samples)
        {
            list.Add(new SegmentationTrainSample
            {
                ImageId = s.ImageId,
                Width = s.Width,
                Height = s.Height,
                Channels = s.Channels,
                Image = Apply(s.Image, s.Width, s.Height, s.Channels, mode),
                Label = s.Label,
                Focus = s.Focus,
                Ignore = s.Ignore,
                ReferenceImage = s.ReferenceImage is { Length: > 0 } r ? Apply(r, s.Width, s.Height, s.Channels, mode) : s.ReferenceImage
            });
        }

        return list;
    }

    // =====================================================================
    // P1-4 螺牙週期紋理抑制前處理（ThreadPeriodicResidual）
    // =====================================================================

    /// <summary>螺牙週期主軸方向。</summary>
    public enum ThreadPeriodAxis
    {
        /// <summary>沒有明顯週期（回退局部高頻殘差）。</summary>
        None = 0,

        /// <summary>週期沿 X 方向（垂直走向的螺牙條紋）。</summary>
        AlongX = 1,

        /// <summary>週期沿 Y 方向（水平走向的螺牙條紋）。</summary>
        AlongY = 2
    }

    /// <summary>螺牙主軸與節距估測結果。</summary>
    public readonly record struct ThreadPeriodEstimate(ThreadPeriodAxis Axis, int Pitch, double Peak, double PeakX, double PeakY)
    {
        /// <summary>是否找到可信的週期。</summary>
        public bool HasPeriod => Axis != ThreadPeriodAxis.None && Pitch > 0;
    }

    /// <summary>可估測的最小螺牙節距（像素）。</summary>
    public const int ThreadMinPitch = 6;

    /// <summary>可估測的最大螺牙節距（像素）。</summary>
    public const int ThreadMaxPitch = 48;

    /// <summary>判定具有明顯週期性的最低歸一化自相關峰值。</summary>
    private const double ThreadMinPeak = 0.35;

    /// <summary>週期殘差放大倍率（正常牙紋殘差小，放大後仍低；崩牙殘差大，放大後明顯亮起）。</summary>
    private const int ThreadResidualGain = 4;

    /// <summary>局部對比殘差放大倍率。</summary>
    private const int ThreadLocalContrastGain = 3;

    /// <summary>轉灰階並標記有效前景（亮度 ≥ 暗背景門檻）。</summary>
    private static (byte[] Gray, byte[] Foreground) ToGrayAndForeground(byte[] image, int width, int height, int channels)
    {
        int n = width * height;
        var gray = System.Buffers.ArrayPool<byte>.Shared.Rent(n);
        var fg = System.Buffers.ArrayPool<byte>.Shared.Rent(n);
        if (channels == 3)
        {
            ParallelRows(height, (y0, y1) =>
            {
                for (int i = y0 * width, p = i * 3, end = y1 * width; i < end; i++, p += 3)
                {
                    int g = (image[p] * 77 + image[p + 1] * 150 + image[p + 2] * 29) >> 8;
                    gray[i] = (byte)g;
                    fg[i] = g >= DarkBackgroundLuma ? (byte)1 : (byte)0;
                }
            });
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
                gray[i] = image[i];
                fg[i] = image[i] >= DarkBackgroundLuma ? (byte)1 : (byte)0;
            }
        }

        return (gray, fg);
    }

    /// <summary>
    /// 步驟 B：自動估測螺牙主軸與節距。
    /// 分別對 X、Y 方向建立 1D 投影（只平均有效前景像素，黑底不參與），扣除局部均值後計算
    /// 6～48 px 範圍內的歸一化自相關，取峰值較高且超過門檻的方向；節距取「接近最高峰的第一個局部峰」，避免誤取 2 倍節距。
    /// </summary>
    public static ThreadPeriodEstimate EstimateThreadPeriod(byte[] image, int width, int height, int channels)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (width <= 0 || height <= 0 || (channels != 1 && channels != 3) || image.Length < width * height * channels)
            return new ThreadPeriodEstimate(ThreadPeriodAxis.None, 0, 0, 0, 0);
        var (gray, fg) = ToGrayAndForeground(image, width, height, channels);
        try
        {
            return EstimateThreadPeriodFromGray(gray, fg, width, height);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(gray);
            System.Buffers.ArrayPool<byte>.Shared.Return(fg);
        }
    }

    private static ThreadPeriodEstimate EstimateThreadPeriodFromGray(byte[] gray, byte[] fg, int width, int height)
    {
        var (pitchX, peakX) = EstimateAxisPitch(gray, fg, width, height, alongX: true);
        var (pitchY, peakY) = EstimateAxisPitch(gray, fg, width, height, alongX: false);
        double best = Math.Max(peakX, peakY);
        if (!double.IsFinite(best) || best < ThreadMinPeak)
            return new ThreadPeriodEstimate(ThreadPeriodAxis.None, 0, Math.Max(0, double.IsFinite(best) ? best : 0), peakX, peakY);
        return peakX >= peakY
            ? new ThreadPeriodEstimate(ThreadPeriodAxis.AlongX, pitchX, peakX, peakX, peakY)
            : new ThreadPeriodEstimate(ThreadPeriodAxis.AlongY, pitchY, peakY, peakX, peakY);
    }

    private static (int Pitch, double Peak) EstimateAxisPitch(byte[] gray, byte[] fg, int width, int height, bool alongX)
    {
        int len = alongX ? width : height;
        int lines = alongX ? height : width;
        if (len < ThreadMinPitch * 3)
            return (0, 0);

        // 1D 投影：每個位置只平均有效前景像素。
        var sum = new double[len];
        var cnt = new int[len];
        for (int b = 0; b < lines; b++)
        {
            for (int a = 0; a < len; a++)
            {
                int i = alongX ? b * width + a : a * width + b;
                if (fg[i] == 0) continue;
                sum[a] += gray[i];
                cnt[a]++;
            }
        }

        int minCount = Math.Max(2, lines / 16);
        var valid = new bool[len];
        var prof = new double[len];
        int validCount = 0;
        for (int a = 0; a < len; a++)
        {
            if (cnt[a] >= minCount)
            {
                valid[a] = true;
                prof[a] = sum[a] / cnt[a];
                validCount++;
            }
        }

        if (validCount < ThreadMinPitch * 3)
            return (0, 0);

        // 扣除局部均值（半徑＝最大節距），去除照明漸層與整體亮度。
        int radius = ThreadMaxPitch;
        var detr = new double[len];
        for (int a = 0; a < len; a++)
        {
            if (!valid[a]) continue;
            double s = 0;
            int c = 0;
            int lo = Math.Max(0, a - radius), hi = Math.Min(len - 1, a + radius);
            for (int k = lo; k <= hi; k++)
            {
                if (!valid[k]) continue;
                s += prof[k];
                c++;
            }

            detr[a] = c > 0 ? prof[a] - s / c : 0;
        }

        int maxLag = Math.Min(ThreadMaxPitch, len / 3);
        if (maxLag < ThreadMinPitch)
            return (0, 0);

        // 多算前後各 1 個 lag 以便判斷局部峰。
        var corr = new double[maxLag + 3];
        for (int lag = ThreadMinPitch - 1; lag <= maxLag + 1; lag++)
        {
            double sab = 0, saa = 0, sbb = 0;
            int pairs = 0;
            for (int a = 0; a + lag < len; a++)
            {
                if (!valid[a] || !valid[a + lag]) continue;
                double u = detr[a], v = detr[a + lag];
                sab += u * v;
                saa += u * u;
                sbb += v * v;
                pairs++;
            }

            double denom = Math.Sqrt(saa * sbb);
            corr[lag] = pairs >= ThreadMinPitch * 2 && denom > 1e-9 ? sab / denom : 0;
            if (!double.IsFinite(corr[lag])) corr[lag] = 0;
        }

        int bestLag = 0;
        double bestVal = double.NegativeInfinity;
        for (int lag = ThreadMinPitch; lag <= maxLag; lag++)
        {
            if (corr[lag] > bestVal)
            {
                bestVal = corr[lag];
                bestLag = lag;
            }
        }

        if (bestLag == 0 || bestVal <= 0)
            return (0, 0);

        // 取接近最高峰（≥ 85%）的第一個局部峰作為基頻節距，避免選到 2P、3P。
        int chosen = bestLag;
        for (int lag = ThreadMinPitch; lag <= maxLag; lag++)
        {
            bool localPeak = corr[lag] >= corr[lag - 1] && corr[lag] >= corr[lag + 1];
            if (localPeak && corr[lag] >= 0.85 * bestVal)
            {
                chosen = lag;
                break;
            }
        }

        return (chosen, corr[chosen]);
    }

    /// <summary>
    /// P1-4 螺牙週期紋理抑制主流程。輸出 3 通道 8-bit：
    ///   通道 0＝原灰階（保留螺絲輪廓與結構上下文）；
    ///   通道 1＝放大後的週期差分殘差（正常重複牙紋被抑制，崩牙／壓傷／缺口亮起）；
    ///   通道 2＝局部對比殘差（輔助細小裂痕與壓痕）。
    /// 亮度低於暗背景門檻的黑底三通道一律輸出 0。
    /// </summary>
    public static byte[] ApplyThreadPeriodicResidual(byte[] image, int width, int height, int channels)
    {
        ArgumentNullException.ThrowIfNull(image);
        int n = width * height;
        var output = new byte[n * 3];
        if (width <= 0 || height <= 0 || (channels != 1 && channels != 3) || image.Length < n * channels)
            return output;

        var (gray, fg) = ToGrayAndForeground(image, width, height, channels);
        byte[]? fallbackMean = null;
        byte[]? localMean = null;
        try
        {
        var est = EstimateThreadPeriodFromGray(gray, fg, width, height);

        // 無明顯週期時回退：以小半徑盒濾波局部平均的高頻殘差取代週期差分。
        fallbackMean = est.HasPeriod ? null : BoxMean(gray, width, height, 3);
        // 通道 2：局部對比（半徑約短邊 1/32，至少 4）。
        localMean = BoxMean(gray, width, height, Math.Max(4, Math.Min(width, height) / 32));

        bool alongX = est.Axis == ThreadPeriodAxis.AlongX;
        int pitch = est.Pitch;
        ParallelRows(height, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int i = y * width + x;
                    if (fg[i] == 0)
                        continue; // 黑底維持 0
                    int p = i * 3;
                    int g = gray[i];
                    int residual;
                    if (fallbackMean is not null)
                    {
                        residual = Math.Abs(g - fallbackMean[i]);
                    }
                    else
                    {
                        // 步驟 C：與前後一個週期位置比較，取較小差值；
                        // 螺牙最邊端一牙只有一側可比時只用該側，兩側都落在黑底或影像外時歸零。
                        int dPrev = -1, dNext = -1;
                        if (alongX)
                        {
                            int xp = x - pitch, xn = x + pitch;
                            if (xp >= 0 && fg[i - pitch] != 0) dPrev = Math.Abs(g - gray[i - pitch]);
                            if (xn < width && fg[i + pitch] != 0) dNext = Math.Abs(g - gray[i + pitch]);
                        }
                        else
                        {
                            int yp = y - pitch, yn = y + pitch;
                            if (yp >= 0 && fg[i - pitch * width] != 0) dPrev = Math.Abs(g - gray[i - pitch * width]);
                            if (yn < height && fg[i + pitch * width] != 0) dNext = Math.Abs(g - gray[i + pitch * width]);
                        }

                        if (dPrev < 0 && dNext < 0) residual = 0;
                        else if (dPrev < 0) residual = dNext;
                        else if (dNext < 0) residual = dPrev;
                        else residual = Math.Min(dPrev, dNext);
                    }

                    int local = Math.Abs(g - localMean[i]);
                    output[p] = (byte)g;
                    output[p + 1] = (byte)Math.Min(255, residual * ThreadResidualGain);
                    output[p + 2] = (byte)Math.Min(255, local * ThreadLocalContrastGain);
                }
            }
        });

        return output;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(gray);
            System.Buffers.ArrayPool<byte>.Shared.Return(fg);
            if (fallbackMean != null)
                System.Buffers.ArrayPool<byte>.Shared.Return(fallbackMean);
            if (localMean != null)
                System.Buffers.ArrayPool<byte>.Shared.Return(localMean);
        }
    }

    /// <summary>專案設定檔內容。</summary>
    public sealed class ProjectSettings
    {
        /// <summary>輸入色彩前處理模式。</summary>
        public SegmentationColorPreprocessMode ColorPreprocessMode { get; set; } = SegmentationColorPreprocessMode.StandardRgb;
    }

    /// <summary>讀取專案色彩前處理設定；沒有設定檔時回傳 null。</summary>
#if !VZ_SHARED_RUNTIME // 以下只在工作站使用，產線 SDK 不編入
    public static ProjectSettings? TryLoadProjectSettings(string nodeDir)
    {
        var path = Path.Combine(nodeDir, ProjectSettingsFileName);
        if (!File.Exists(path))
            return null;
        var s = JsonFileStore.TryRead<ProjectSettings>(path, "色彩前處理設定檔", out _);
        if (s is not null)
            s.ColorPreprocessMode = Normalize(s.ColorPreprocessMode);
        return s;
    }

    /// <summary>把色彩前處理設定寫入專案設定檔。</summary>
    public static void SaveProjectSettings(string nodeDir, SegmentationColorPreprocessMode mode)
    {
        Directory.CreateDirectory(nodeDir);
        JsonFileStore.Write(Path.Combine(nodeDir, ProjectSettingsFileName), new ProjectSettings { ColorPreprocessMode = Normalize(mode) });
    }
#endif
}
