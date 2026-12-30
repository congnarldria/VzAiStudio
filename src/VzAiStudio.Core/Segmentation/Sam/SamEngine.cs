using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

namespace VzAiStudio.Core.Segmentation.Sam;

/// <summary>原圖與模型輸入之間的幾何對應。</summary>
public readonly record struct SamGeometry(int Width, int Height, int ResizedWidth, int ResizedHeight, int InputSize, int MaskSize)
{
    public static SamGeometry For(SamModelSpec spec, int width, int height)
    {
        int s = spec.InputSize;
        if (!spec.KeepAspectRatio) return new(width, height, s, s, s, spec.MaskSize);
        double scale = (double)s / Math.Max(width, height);
        // 與 SAM 的 ResizeLongestSide 相同：四捨五入進位。
        int rw = Math.Clamp((int)(width * scale + 0.5), 1, s);
        int rh = Math.Clamp((int)(height * scale + 0.5), 1, s);
        return new(width, height, rw, rh, s, spec.MaskSize);
    }

    public float ToModelX(double x) => (float)(x * ResizedWidth / Width);
    public float ToModelY(double y) => (float)(y * ResizedHeight / Height);
}

/// <summary>一張影像的 encoder 特徵。</summary>
public sealed class SamEmbedding
{
    public required SamGeometry Geometry { get; init; }
    public required IReadOnlyList<SamTensor> Features { get; init; }
    public double EncodeMilliseconds { get; init; }
}

/// <summary>解碼結果，候選依模型預估 IoU 排序，第 0 個是預設選擇。</summary>
public sealed class SamPrediction
{
    public required SamGeometry Geometry { get; init; }
    public required IReadOnlyList<SamCandidate> Candidates { get; init; }
    public double DecodeMilliseconds { get; init; }

    /// <summary>把低解析度 logits 以雙線性取樣回原圖大小，大於 0 為前景。</summary>
    public byte[] ToMask(int candidate = 0)
    {
        var g = Geometry;
        var logits = Candidates[candidate].Logits;
        int m = g.MaskSize;
        double validW = (double)g.ResizedWidth * m / g.InputSize, validH = (double)g.ResizedHeight * m / g.InputSize;
        var xs = Axis(g.Width, validW, m);
        var ys = Axis(g.Height, validH, m);
        var mask = new byte[g.Width * g.Height];
        Parallel.For(0, g.Height, y =>
        {
            var (y0, y1, fy) = ys[y];
            int r0 = y0 * m, r1 = y1 * m, o = y * g.Width;
            for (int x = 0; x < g.Width; x++)
            {
                var (x0, x1, fx) = xs[x];
                float top = logits[r0 + x0] + (logits[r0 + x1] - logits[r0 + x0]) * fx;
                float bottom = logits[r1 + x0] + (logits[r1 + x1] - logits[r1 + x0]) * fx;
                if (top + (bottom - top) * fy > 0f) mask[o + x] = 1;
            }
        });
        return mask;
    }

    private static (int, int, float)[] Axis(int n, double valid, int m)
    {
        var a = new (int, int, float)[n];
        for (int i = 0; i < n; i++)
        {
            double p = Math.Clamp((i + 0.5) * valid / n - 0.5, 0, m - 1);
            int i0 = (int)p;
            a[i] = (i0, Math.Min(i0 + 1, m - 1), (float)(p - i0));
        }
        return a;
    }
}

/// <summary>SAM 前處理、提示編碼、候選挑選與每張影像的 encoder 特徵快取。同一個實例的推論會依序執行。</summary>
public sealed class SamEngine : IDisposable
{
    public const int DefaultCacheCapacity = 8;

    private readonly ISamBackend _backend;
    private readonly object _runGate = new();
    private readonly object _cacheGate = new();
    private readonly LinkedList<(string Key, SamEmbedding Value)> _cache = new();
    private readonly int _capacity;
    private bool _disposed;

    public SamEngine(ISamBackend backend, int cacheCapacity = DefaultCacheCapacity)
    {
        _backend = backend;
        _capacity = Math.Max(1, cacheCapacity);
    }

    public SamModelSpec Spec => _backend.Spec;
    public string DeviceStatus => _backend.DeviceStatus;
    public int CachedCount { get { lock (_cacheGate) return _cache.Count; } }

    /// <summary>以像素內容當快取鍵，切換影像或視圖、內容相同時都能命中。</summary>
    public static string CacheKey(RgbImageBuffer image)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var head = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(head, image.Width);
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(4), image.Height);
        sha.AppendData(head);
        sha.AppendData(image.Rgb, 0, image.Width * image.Height * 3);
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    /// <summary>只查快取，不會等待進行中的推論。</summary>
    public SamEmbedding? TryGetCached(string key)
    {
        lock (_cacheGate)
        {
            for (var n = _cache.First; n is not null; n = n.Next)
            {
                if (n.Value.Key != key) continue;
                _cache.Remove(n);
                _cache.AddFirst(n);
                return n.Value.Value;
            }
            return null;
        }
    }

    public SamEmbedding GetEmbedding(RgbImageBuffer image, CancellationToken ct = default)
    {
        string key = CacheKey(image);
        if (TryGetCached(key) is { } hit) return hit;
        lock (_runGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (TryGetCached(key) is { } again) return again;
            ct.ThrowIfCancellationRequested();
            var watch = Stopwatch.StartNew();
            var geometry = SamGeometry.For(Spec, image.Width, image.Height);
            var input = Preprocess(image, geometry, Spec.PadColor);
            ct.ThrowIfCancellationRequested();
            if (Spec.EncoderExpectsNormalized)
                NormalizeInPlace(input, Spec);
            var features = _backend.Encode(input, ct);
            ct.ThrowIfCancellationRequested();
            var embedding = new SamEmbedding { Geometry = geometry, Features = features, EncodeMilliseconds = watch.Elapsed.TotalMilliseconds };
            lock (_cacheGate)
            {
                _cache.AddFirst((key, embedding));
                while (_cache.Count > _capacity) _cache.RemoveLast();
            }
            return embedding;
        }
    }

    public SamPrediction Predict(SamEmbedding embedding, SamPromptSnapshot prompts, CancellationToken ct = default)
    {
        if (!prompts.HasForeground) throw new SamException("請先在目標上點一個正點或拉一個框。");
        var (coords, labels) = BuildPrompts(Spec, embedding.Geometry, prompts);
        SamDecoderOutput output;
        var watch = Stopwatch.StartNew();
        lock (_runGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            watch.Restart();
            output = _backend.Decode(embedding.Features, coords, labels, ct);
        }
        ct.ThrowIfCancellationRequested();

        int plane = Spec.MaskSize * Spec.MaskSize, count = output.Scores.Length;
        if (count == 0 || output.LowResMasks.Length != count * plane)
            throw new SamException("SAM decoder 輸出的遮罩尺寸與 sam.json 不符。");
        SamCandidate Make(int i) => new(output.LowResMasks.AsSpan(i * plane, plane).ToArray(), output.Scores[i]);

        // 只有單一個點時取多候選中預估 IoU 最高者；有框或多個點時用單遮罩輸出，與 SAM 官方範例一致。
        var order = new List<int>();
        int first = Spec.HasSingleMaskOutput && count > 1 ? 1 : 0;
        bool single = first == 1 && (prompts.Box is not null || prompts.Points.Count > 1);
        if (single) order.Add(0);
        order.AddRange(Enumerable.Range(first, count - first).OrderByDescending(i => output.Scores[i]));
        if (first == 1 && !single) order.Add(0);

        return new SamPrediction { Geometry = embedding.Geometry, Candidates = order.Select(Make).ToList(), DecodeMilliseconds = watch.Elapsed.TotalMilliseconds };
    }

    /// <summary>
    /// 以框提示產生原圖尺寸的二值遮罩；當框屬於微小缺陷且啟用局部裁切放大時，
    /// 先向外擴框裁切 ROI 再跑 SAM，最後將遮罩貼回原圖座標，避免 256×256 低解析度格點遺漏 5px 細小缺陷。
    /// </summary>
    public byte[] PredictBoxMask(
        RgbImageBuffer image,
        MaskRect box,
        SamCropRefinementOptions? cropOptions = null,
        SamEmbedding? fullImageEmbedding = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        var clamped = MaskRect.ClampTo(box.X, box.Y, box.Width, box.Height, image.Width, image.Height);
        if (clamped.Width < 1 || clamped.Height < 1)
            return new byte[image.Width * image.Height];

        if (SamLocalCropper.ShouldUseLocalCrop(image.Width, image.Height, clamped, cropOptions))
        {
            var cropRect = SamLocalCropper.ComputeCropRegion(image.Width, image.Height, clamped, cropOptions!);
            var croppedImage = SamLocalCropper.CropImage(image, cropRect);
            var localBox = SamLocalCropper.TranslateBoxToCrop(clamped, cropRect);
            var cropEmbedding = GetEmbedding(croppedImage, ct);
            var cropPred = Predict(cropEmbedding, new SamPromptSnapshot([], localBox), ct);
            var cropMask = cropPred.ToMask();
            var fullMask = new byte[image.Width * image.Height];
            SamLocalCropper.PasteMaskToFullImage(cropMask, cropRect, fullMask, image.Width, image.Height);
            return fullMask;
        }

        var embedding = fullImageEmbedding ?? GetEmbedding(image, ct);
        var pred = Predict(embedding, new SamPromptSnapshot([], clamped), ct);
        return pred.ToMask();
    }

    public static (float[] Coords, float[] Labels) BuildPrompts(SamModelSpec spec, SamGeometry g, SamPromptSnapshot prompts)
    {
        var coords = new List<float>();
        var labels = new List<float>();
        void Add(double x, double y, float label) { coords.Add(g.ToModelX(x)); coords.Add(g.ToModelY(y)); labels.Add(label); }
        foreach (var p in prompts.Points) Add(p.X + 0.5, p.Y + 0.5, p.Positive ? 1f : 0f);
        if (prompts.Box is { } b) { Add(b.X, b.Y, 2f); Add(b.Right, b.Bottom, 3f); }
        else if (spec.PadWithNotAPoint) Add(0, 0, -1f);
        return ([.. coords], [.. labels]);
    }

    /// <summary>縮放成 [1,3,S,S] 的 0～255 RGB，右下補邊。縮小時加大取樣範圍以避免鋸齒。</summary>
    public static float[] Preprocess(RgbImageBuffer image, SamGeometry g, float[] pad)
    {
        int s = g.InputSize, rw = g.ResizedWidth, rh = g.ResizedHeight, w = g.Width, h = g.Height;
        var fx = Taps(w, rw);
        var fy = Taps(h, rh);
        var src = image.Rgb;
        var tmp = new float[h * rw * 3];
        Parallel.For(0, h, y =>
        {
            int row = y * w * 3, o = y * rw * 3;
            for (int x = 0; x < rw; x++)
            {
                var (start, wt) = fx[x];
                float r = 0, gg = 0, b = 0;
                for (int k = 0; k < wt.Length; k++)
                {
                    int i = row + (start + k) * 3;
                    r += src[i] * wt[k]; gg += src[i + 1] * wt[k]; b += src[i + 2] * wt[k];
                }
                tmp[o + x * 3] = r; tmp[o + x * 3 + 1] = gg; tmp[o + x * 3 + 2] = b;
            }
        });

        int plane = s * s;
        var dst = new float[3 * plane];
        for (int c = 0; c < 3; c++) Array.Fill(dst, pad[c], c * plane, plane);
        Parallel.For(0, rh, y =>
        {
            var (start, wt) = fy[y];
            for (int x = 0; x < rw; x++)
            {
                float r = 0, gg = 0, b = 0;
                for (int k = 0; k < wt.Length; k++)
                {
                    int i = ((start + k) * rw + x) * 3;
                    r += tmp[i] * wt[k]; gg += tmp[i + 1] * wt[k]; b += tmp[i + 2] * wt[k];
                }
                int o = y * s + x;
                dst[o] = r; dst[plane + o] = gg; dst[2 * plane + o] = b;
            }
        });
        return dst;
    }

    /// <summary>把 0～255 的 NCHW 張量改成 (x-mean)/std。補邊若已填 mean，正規化後會變成 0。</summary>
    public static void NormalizeInPlace(float[] nchw, SamModelSpec spec)
    {
        ArgumentNullException.ThrowIfNull(nchw);
        ArgumentNullException.ThrowIfNull(spec);
        int plane = spec.InputSize * spec.InputSize;
        if (nchw.Length < plane * 3)
            throw new SamException("SAM 前處理張量尺寸不足，無法正規化。");
        var mean = spec.PixelMean;
        var std = spec.PixelStd;
        for (int c = 0; c < 3; c++)
        {
            float m = mean[c], s = std[c] == 0 ? 1f : std[c];
            int offset = c * plane;
            for (int i = 0; i < plane; i++)
                nchw[offset + i] = (nchw[offset + i] - m) / s;
        }
    }

    private static (int Start, float[] Weights)[] Taps(int from, int to)
    {
        var taps = new (int, float[])[to];
        double scale = (double)from / to, support = Math.Max(1.0, scale);
        for (int i = 0; i < to; i++)
        {
            double center = (i + 0.5) * scale;
            int lo = Math.Max(0, (int)(center - support + 0.5)), hi = Math.Min(from, (int)(center + support + 0.5));
            hi = Math.Max(hi, lo + 1);
            var wt = new float[hi - lo];
            double sum = 0;
            for (int k = 0; k < wt.Length; k++) sum += wt[k] = (float)Math.Max(0, 1 - Math.Abs((lo + k + 0.5 - center) / support));
            if (sum <= 0) { wt[0] = 1; sum = 1; }
            for (int k = 0; k < wt.Length; k++) wt[k] = (float)(wt[k] / sum);
            taps[i] = (lo, wt);
        }
        return taps;
    }

    public void Dispose()
    {
        lock (_runGate)
        {
            if (_disposed) return;
            _disposed = true;
            lock (_cacheGate) _cache.Clear();
            _backend.Dispose();
        }
    }
}
