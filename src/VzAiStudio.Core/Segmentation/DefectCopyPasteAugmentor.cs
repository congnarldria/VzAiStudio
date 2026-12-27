using VzAiStudio.Core.IO;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Segmentation;

/// <summary>P0-4 前景瑕疵貼紙（Copy-Paste）資料增強設定。預設關閉，舊專案行為完全不變。</summary>
public sealed class DefectCopyPasteSettings
{
    /// <summary>每張目標訓練圖增強份數下限。</summary>
    public const int MinCopies = 1;
    /// <summary>每張目標訓練圖增強份數上限。</summary>
    public const int MaxCopies = 4;
    /// <summary>排除黑底亮度閾值上限。</summary>
    public const int MaxForegroundLuma = 128;

    /// <summary>是否啟用瑕疵貼紙增強（預設 false）。</summary>
    public bool EnableDefectCopyPaste { get; set; }

    /// <summary>每張目標訓練圖產生的增強張數（1～4，預設 1）。</summary>
    public int CopyPasteAugmentedCopies { get; set; } = 1;

    /// <summary>排除純黑背景的亮度門檻（0～128，預設 20）：貼紙只能落在亮度不低於此值的前景上。</summary>
    public int CopyPasteMinForegroundLuma { get; set; } = 20;

    /// <summary>夾限到合理範圍。</summary>
    public void Clamp()
    {
        CopyPasteAugmentedCopies = Math.Clamp(CopyPasteAugmentedCopies, MinCopies, MaxCopies);
        CopyPasteMinForegroundLuma = Math.Clamp(CopyPasteMinForegroundLuma, 0, MaxForegroundLuma);
    }

    public DefectCopyPasteSettings Clone() => new()
    {
        EnableDefectCopyPaste = EnableDefectCopyPaste,
        CopyPasteAugmentedCopies = CopyPasteAugmentedCopies,
        CopyPasteMinForegroundLuma = CopyPasteMinForegroundLuma
    };
}

/// <summary>P0-4 瑕疵貼紙增強結果統計（供測試與狀態回報）。</summary>
public sealed class DefectCopyPasteResult
{
    /// <summary>原始訓練樣本加上合成樣本。</summary>
    public List<SegmentationTrainSample> Samples { get; init; } = new();
    /// <summary>從訓練集 NG 標注抽出的瑕疵連通域數量。</summary>
    public int StampCount { get; init; }
    /// <summary>實際產生的合成樣本數。</summary>
    public int GeneratedCount { get; init; }
    /// <summary>成功貼上的瑕疵貼紙數。</summary>
    public int PastedStampCount { get; init; }
    /// <summary>合成樣本中被改寫為瑕疵、且落在純黑背景（亮度低於閾值）的像素數；正確實作應為 0。</summary>
    public int PastedOnDarkBackgroundPixels { get; init; }
}

/// <summary>
/// P0-4 監督分割前景瑕疵貼紙（Copy-Paste）資料增強。純 CPU、純 C#。
/// 只從訓練集（呼叫端只傳入訓練樣本，絕不包含驗證集）的 NG 標注遮罩抽出真實瑕疵連通域，
/// 忽略過小雜訊與 ignore 區；對貼紙做輕微旋轉／翻轉／尺度微調與 2～3 px 邊緣羽化，
/// 貼到其他訓練圖（優先 OK 圖）的有效前景（亮度 ≥ 閾值且非 ignore），同步更新標籤遮罩。
/// 亂數由訓練 Seed 衍生，確保同種子可重現。
/// </summary>
public static class DefectCopyPasteAugmentor
{
    /// <summary>專案設定檔檔名。</summary>
    public const string ProjectSettingsFileName = "copy-paste-config.json";

    /// <summary>小於這個像素數的瑕疵連通域視為雜訊，不作為貼紙。</summary>
    public const int MinStampArea = 6;

    /// <summary>邊緣羽化寬度（像素）。</summary>
    private const float FeatherPixels = 2.5f;

    private sealed class Stamp
    {
        public int SourceIndex;
        public int X0, Y0, Width, Height;
        public byte[] Mask = [];      // 1＝瑕疵
        public ushort[] ClassId = []; // 對應類別
        public byte[] Rgb = [];       // 來源影像（channels 交錯）
        public int Channels;
    }

    /// <summary>
    /// 產生增強後的訓練樣本清單（原始樣本在前，合成樣本在後）。未啟用、沒有 NG 貼紙或沒有可用目標時原樣回傳。
    /// </summary>
    public static DefectCopyPasteResult Augment(IReadOnlyList<SegmentationTrainSample> trainSamples, DefectCopyPasteSettings settings, int seed)
    {
        ArgumentNullException.ThrowIfNull(trainSamples);
        ArgumentNullException.ThrowIfNull(settings);
        var cfg = settings.Clone();
        cfg.Clamp();
        var output = new List<SegmentationTrainSample>(trainSamples);
        if (!cfg.EnableDefectCopyPaste || trainSamples.Count == 0)
            return new DefectCopyPasteResult { Samples = output };

        var stamps = ExtractStamps(trainSamples);
        if (stamps.Count == 0)
            return new DefectCopyPasteResult { Samples = output };

        // 目標圖：優先 OK 圖（沒有任何前景標注），其次其他含前景的訓練圖。
        var okTargets = new List<int>();
        var ngTargets = new List<int>();
        for (int i = 0; i < trainSamples.Count; i++)
        {
            var s = trainSamples[i];
            if (!IsUsable(s))
                continue;
            if (s.Label.Any(v => v != 0))
                ngTargets.Add(i);
            else
                okTargets.Add(i);
        }

        var targets = new List<int>(okTargets);
        targets.AddRange(ngTargets);
        if (targets.Count == 0)
            return new DefectCopyPasteResult { Samples = output, StampCount = stamps.Count };

        var rng = new Random(DeriveSeed(seed));
        int generated = 0, pasted = 0, darkPasted = 0;
        foreach (int t in targets)
        {
            var target = trainSamples[t];
            for (int c = 0; c < cfg.CopyPasteAugmentedCopies; c++)
            {
                var copy = CloneSample(target);
                copy.ImageId = SanitizeId(target.ImageId) + "-cp" + (c + 1);
                int placed = 0;
                // 每張合成圖貼 1 塊貼紙（份數代表增強張數）。
                for (int attempt = 0; attempt < 3 && placed == 0; attempt++)
                {
                    // 優先挑選來自其他影像的貼紙；只有一張 NG 時才允許貼回同圖其他位置。
                    var candidates = stamps.Where(st => st.SourceIndex != t).ToList();
                    if (candidates.Count == 0)
                        candidates = stamps;
                    var stamp = candidates[rng.Next(candidates.Count)];
                    var transformed = TransformStamp(stamp, rng);
                    if (transformed is null)
                        continue;
                    if (TryPaste(copy, transformed, cfg.CopyPasteMinForegroundLuma, rng, ref darkPasted))
                        placed++;
                }

                if (placed > 0)
                {
                    output.Add(copy);
                    generated++;
                    pasted += placed;
                }
            }
        }

        return new DefectCopyPasteResult
        {
            Samples = output,
            StampCount = stamps.Count,
            GeneratedCount = generated,
            PastedStampCount = pasted,
            PastedOnDarkBackgroundPixels = darkPasted
        };
    }

    private static bool IsUsable(SegmentationTrainSample s) =>
        s.Width > 0 && s.Height > 0 && (s.Channels == 1 || s.Channels == 3) &&
        s.Image.Length >= s.Width * s.Height * s.Channels &&
        s.Label.Length >= s.Width * s.Height;

    private static string SanitizeId(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return "sample";
        var chars = id.Select(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '_').ToArray();
        return new string(chars);
    }

    /// <summary>由訓練 Seed 衍生固定亂數種子（避免 Seed 為 0 或負數時退化）。</summary>
    public static int DeriveSeed(int seed)
    {
        unchecked
        {
            uint h = (uint)seed ^ 0x9E3779B9u;
            h ^= h >> 16; h *= 0x7FEB352Du;
            h ^= h >> 15; h *= 0x846CA68Bu;
            h ^= h >> 16;
            return (int)(h & 0x7FFFFFFF);
        }
    }

    private static SegmentationTrainSample CloneSample(SegmentationTrainSample s) => new()
    {
        ImageId = s.ImageId,
        Width = s.Width,
        Height = s.Height,
        Channels = s.Channels,
        Image = (byte[])s.Image.Clone(),
        Label = (ushort[])s.Label.Clone(),
        Focus = s.Focus is null ? [] : (byte[])s.Focus.Clone(),
        Ignore = s.Ignore is null ? [] : (byte[])s.Ignore.Clone(),
        ReferenceImage = s.ReferenceImage is null ? null : (byte[])s.ReferenceImage.Clone()
    };

    /// <summary>抽出訓練集 NG 標注的瑕疵連通域（8 連通；忽略 ignore 區與過小雜訊）。</summary>
    private static List<Stamp> ExtractStamps(IReadOnlyList<SegmentationTrainSample> samples)
    {
        var stamps = new List<Stamp>();
        for (int si = 0; si < samples.Count; si++)
        {
            var s = samples[si];
            if (!IsUsable(s))
                continue;
            int w = s.Width, h = s.Height, n = w * h;
            var visited = new bool[n];
            var stack = new Stack<int>();
            var pixels = new List<int>();
            for (int start = 0; start < n; start++)
            {
                if (visited[start] || s.Label[start] == 0 || IsIgnored(s, start))
                    continue;
                pixels.Clear();
                visited[start] = true;
                stack.Push(start);
                int minX = w, minY = h, maxX = -1, maxY = -1;
                while (stack.Count > 0)
                {
                    int p = stack.Pop();
                    pixels.Add(p);
                    int px = p % w, py = p / w;
                    if (px < minX) minX = px;
                    if (px > maxX) maxX = px;
                    if (py < minY) minY = py;
                    if (py > maxY) maxY = py;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = py + dy;
                        if (ny < 0 || ny >= h) continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = px + dx;
                            if (nx < 0 || nx >= w) continue;
                            int q = ny * w + nx;
                            if (visited[q] || s.Label[q] == 0 || IsIgnored(s, q)) continue;
                            visited[q] = true;
                            stack.Push(q);
                        }
                    }
                }

                if (pixels.Count < MinStampArea)
                    continue;
                int sw = maxX - minX + 1, sh = maxY - minY + 1;
                var stamp = new Stamp
                {
                    SourceIndex = si,
                    X0 = minX,
                    Y0 = minY,
                    Width = sw,
                    Height = sh,
                    Mask = new byte[sw * sh],
                    ClassId = new ushort[sw * sh],
                    Rgb = new byte[sw * sh * s.Channels],
                    Channels = s.Channels
                };
                foreach (int p in pixels)
                {
                    int lx = p % w - minX, ly = p / w - minY;
                    int li = ly * sw + lx;
                    stamp.Mask[li] = 1;
                    stamp.ClassId[li] = s.Label[p];
                }

                for (int ly = 0; ly < sh; ly++)
                {
                    for (int lx = 0; lx < sw; lx++)
                    {
                        int src = ((minY + ly) * w + (minX + lx)) * s.Channels;
                        int dst = (ly * sw + lx) * s.Channels;
                        for (int ch = 0; ch < s.Channels; ch++)
                            stamp.Rgb[dst + ch] = s.Image[src + ch];
                    }
                }

                stamps.Add(stamp);
            }
        }

        return stamps;
    }

    private static bool IsIgnored(SegmentationTrainSample s, int i) =>
        s.Ignore is { Length: > 0 } ig && i < ig.Length && ig[i] != 0;

    private sealed class TransformedStamp
    {
        public int Width, Height;
        public float[] Alpha = [];   // 0～1，含羽化
        public byte[] Rgb = [];
        public ushort[] ClassId = [];
        public int Channels;
    }

    /// <summary>對貼紙做隨機翻轉、輕微旋轉（±20°）與尺度微調（0.85～1.15），並計算 2～3 px 羽化 alpha。</summary>
    private static TransformedStamp? TransformStamp(Stamp stamp, Random rng)
    {
        double scale = 0.85 + rng.NextDouble() * 0.30;
        double angle = (rng.NextDouble() * 40.0 - 20.0) * Math.PI / 180.0;
        bool flipH = rng.Next(2) == 0;
        bool flipV = rng.Next(2) == 0;

        double cos = Math.Cos(angle), sin = Math.Sin(angle);
        double sw = stamp.Width, sh = stamp.Height;
        // 旋轉後外接框
        double rw = Math.Abs(sw * cos) + Math.Abs(sh * sin);
        double rh = Math.Abs(sw * sin) + Math.Abs(sh * cos);
        int ow = Math.Max(1, (int)Math.Ceiling(rw * scale)) + 2;
        int oh = Math.Max(1, (int)Math.Ceiling(rh * scale)) + 2;
        if (ow > 4096 || oh > 4096)
            return null;

        int ch = stamp.Channels;
        var maskF = new float[ow * oh];
        var rgb = new byte[ow * oh * ch];
        var cls = new ushort[ow * oh];
        double ocx = (ow - 1) / 2.0, ocy = (oh - 1) / 2.0;
        double scx = (sw - 1) / 2.0, scy = (sh - 1) / 2.0;

        for (int y = 0; y < oh; y++)
        {
            for (int x = 0; x < ow; x++)
            {
                // 反向映射：輸出 → 來源
                double dx = (x - ocx) / scale, dy = (y - ocy) / scale;
                double sx = cos * dx + sin * dy;
                double sy = -sin * dx + cos * dy;
                if (flipH) sx = -sx;
                if (flipV) sy = -sy;
                sx += scx;
                sy += scy;
                int ix = (int)Math.Round(sx), iy = (int)Math.Round(sy);
                if (ix < 0 || iy < 0 || ix >= stamp.Width || iy >= stamp.Height)
                    continue;
                int si = iy * stamp.Width + ix;
                int oi = y * ow + x;
                if (stamp.Mask[si] == 0)
                    continue;
                maskF[oi] = 1f;
                cls[oi] = stamp.ClassId[si];
                for (int c = 0; c < ch; c++)
                    rgb[oi * ch + c] = stamp.Rgb[si * ch + c];
            }
        }

        // 羽化：以到遮罩外部的距離決定 alpha，距離 ≥ 羽化寬度時為 1。
        var dist = DistanceToOutside(maskF, ow, oh);
        var alpha = new float[ow * oh];
        int inside = 0;
        for (int i = 0; i < alpha.Length; i++)
        {
            if (maskF[i] <= 0f)
                continue;
            inside++;
            alpha[i] = Math.Clamp(dist[i] / FeatherPixels, 0f, 1f);
            // 內部至少保留一點可見度，細小瑕疵不會整塊消失。
            alpha[i] = Math.Max(alpha[i], 0.35f);
        }

        if (inside < MinStampArea / 2)
            return null;
        return new TransformedStamp { Width = ow, Height = oh, Alpha = alpha, Rgb = rgb, ClassId = cls, Channels = ch };
    }

    /// <summary>兩遍掃描的近似歐氏距離（到遮罩外或邊界的距離）。</summary>
    private static float[] DistanceToOutside(float[] mask, int w, int h)
    {
        const float inf = 1e6f;
        const float d1 = 1f, d2 = 1.41421356f;
        var dist = new float[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                bool border = x == 0 || y == 0 || x == w - 1 || y == h - 1;
                dist[i] = mask[i] > 0f && !border ? inf : (mask[i] > 0f ? 1f : 0f);
            }
        }

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                if (dist[i] == 0f) continue;
                float v = dist[i];
                if (x > 0) v = Math.Min(v, dist[i - 1] + d1);
                if (y > 0) v = Math.Min(v, dist[i - w] + d1);
                if (x > 0 && y > 0) v = Math.Min(v, dist[i - w - 1] + d2);
                if (x < w - 1 && y > 0) v = Math.Min(v, dist[i - w + 1] + d2);
                dist[i] = v;
            }
        }

        for (int y = h - 1; y >= 0; y--)
        {
            for (int x = w - 1; x >= 0; x--)
            {
                int i = y * w + x;
                if (dist[i] == 0f) continue;
                float v = dist[i];
                if (x < w - 1) v = Math.Min(v, dist[i + 1] + d1);
                if (y < h - 1) v = Math.Min(v, dist[i + w] + d1);
                if (x < w - 1 && y < h - 1) v = Math.Min(v, dist[i + w + 1] + d2);
                if (x > 0 && y < h - 1) v = Math.Min(v, dist[i + w - 1] + d2);
                dist[i] = v;
            }
        }

        return dist;
    }

    private static int Luma(byte[] img, int channels, int pixel)
    {
        if (channels == 1)
            return img[pixel];
        int p = pixel * 3;
        return (img[p] * 77 + img[p + 1] * 150 + img[p + 2] * 29) >> 8;
    }

    /// <summary>
    /// 在目標圖上尋找有效前景位置並融合貼上。貼紙所有 alpha&gt;0 的像素都必須位於影像內、亮度 ≥ 閾值、非 ignore 區。
    /// </summary>
    private static bool TryPaste(SegmentationTrainSample target, TransformedStamp st, int minLuma, Random rng, ref int darkPasted)
    {
        int w = target.Width, h = target.Height;
        if (st.Width > w || st.Height > h)
            return false;
        if (target.Channels != st.Channels)
            return false;

        // 先蒐集有效的左上角候選：以步進掃描降低成本，再隨機挑選。
        var valid = new List<(int X, int Y)>();
        int step = Math.Max(1, Math.Min(st.Width, st.Height) / 4);
        for (int oy = 0; oy + st.Height <= h; oy += step)
        {
            for (int ox = 0; ox + st.Width <= w; ox += step)
            {
                if (IsValidPlacement(target, st, ox, oy, minLuma))
                    valid.Add((ox, oy));
            }
        }

        if (valid.Count == 0)
            return false;
        var (px, py) = valid[rng.Next(valid.Count)];
        int ch = target.Channels;
        for (int y = 0; y < st.Height; y++)
        {
            for (int x = 0; x < st.Width; x++)
            {
                int si = y * st.Width + x;
                float a = st.Alpha[si];
                if (a <= 0f)
                    continue;
                int tp = (py + y) * w + (px + x);
                if (Luma(target.Image, ch, tp) < minLuma)
                    darkPasted++;
                for (int c = 0; c < ch; c++)
                {
                    int ti = tp * ch + c;
                    float v = target.Image[ti] * (1f - a) + st.Rgb[si * ch + c] * a;
                    target.Image[ti] = (byte)Math.Clamp((int)MathF.Round(v), 0, 255);
                }

                // 標籤同步：alpha ≥ 0.5 的像素寫入貼紙類別。
                if (a >= 0.5f && st.ClassId[si] != 0)
                    target.Label[tp] = st.ClassId[si];
            }
        }

        return true;
    }

    private static bool IsValidPlacement(SegmentationTrainSample target, TransformedStamp st, int ox, int oy, int minLuma)
    {
        int w = target.Width;
        for (int y = 0; y < st.Height; y++)
        {
            for (int x = 0; x < st.Width; x++)
            {
                if (st.Alpha[y * st.Width + x] <= 0f)
                    continue;
                int tp = (oy + y) * w + (ox + x);
                if (IsIgnored(target, tp))
                    return false;
                if (Luma(target.Image, target.Channels, tp) < minLuma)
                    return false;
            }
        }

        return true;
    }

    /// <summary>讀取專案瑕疵貼紙設定；沒有設定檔時回傳 null。</summary>
    public static DefectCopyPasteSettings? TryLoadProjectSettings(string nodeDir)
    {
        var path = Path.Combine(nodeDir, ProjectSettingsFileName);
        if (!File.Exists(path))
            return null;
        var s = JsonFileStore.TryRead<DefectCopyPasteSettings>(path, "瑕疵貼紙增強設定檔", out _);
        s?.Clamp();
        return s;
    }

    /// <summary>把瑕疵貼紙設定寫入專案設定檔。</summary>
    public static void SaveProjectSettings(string nodeDir, DefectCopyPasteSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var copy = settings.Clone();
        copy.Clamp();
        Directory.CreateDirectory(nodeDir);
        JsonFileStore.Write(Path.Combine(nodeDir, ProjectSettingsFileName), copy);
    }
}
