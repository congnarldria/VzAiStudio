using System.Diagnostics;

namespace VzAiStudio.Core.Segmentation;

/// <summary>半自動貼邊標注的互動模式。</summary>
public enum EdgeSnapMode
{
    /// <summary>貼邊框選：在瑕疵周圍拖曳一個矩形框。</summary>
    Box = 0,

    /// <summary>貼邊點選：在瑕疵內部點一下。</summary>
    Point = 1
}

/// <summary>半自動貼邊標注的可調參數。</summary>
public sealed class EdgeSnapOptions
{
    /// <summary>靈敏度／容差，0～100。數值越大，越多與背景略有差異的像素會被納入。</summary>
    public double Sensitivity { get; set; } = 50;

    /// <summary>是否排除純黑／暗背景（例如螺絲外圍黑底）。</summary>
    public bool ExcludeDarkBackground { get; set; } = true;

    /// <summary>暗背景亮度閾值（0～255，以 CIE Lab L* 換算成 0～255 的亮度比較）。低於此值視為暗背景。</summary>
    public double DarkThreshold { get; set; } = 28;

    /// <summary>邊緣平滑半徑（0～5）。0 表示不平滑。</summary>
    public int SmoothRadius { get; set; } = 1;

    /// <summary>是否填補結果內部的封閉孔洞。</summary>
    public bool FillHoles { get; set; } = true;

    public EdgeSnapOptions Clone() => new()
    {
        Sensitivity = Sensitivity,
        ExcludeDarkBackground = ExcludeDarkBackground,
        DarkThreshold = DarkThreshold,
        SmoothRadius = SmoothRadius,
        FillHoles = FillHoles
    };
}

/// <summary>半自動貼邊標注結果：整張影像尺寸的二值遮罩與簡化多邊形輪廓。</summary>
public sealed class EdgeSnapResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public EdgeSnapMode Mode { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }

    /// <summary>整張影像尺寸的二值遮罩（1＝貼邊選取）。</summary>
    public byte[] Mask { get; init; } = [];
    public int SelectedPixels { get; init; }
    public MaskRect Bounds { get; init; }

    /// <summary>每個保留連通域的外輪廓（Douglas–Peucker 簡化後）。</summary>
    public List<List<MaskPoint>> Contours { get; init; } = new();

    /// <summary>本次純 CPU 運算耗時（毫秒）。</summary>
    public double ElapsedMilliseconds { get; init; }

    public static EdgeSnapResult Empty(EdgeSnapMode mode, int width, int height, string message, double ms = 0) => new()
    {
        Success = false,
        Message = message,
        Mode = mode,
        Width = Math.Max(0, width),
        Height = Math.Max(0, height),
        Mask = new byte[Math.Max(0, width) * Math.Max(0, height)],
        ElapsedMilliseconds = ms
    };
}

/// <summary>
/// 監督分割「半自動貼邊標注」純 CPU 引擎（最新演算法升級 P0-2）。
/// <para>
/// 貼邊框選：以框邊界外環（加上框內最外圈）統計背景顏色，框內中心作為前景候選；
/// 以 CIE Lab 色差建立前景／背景模型，反覆迭代重新估計（類似 GrabCut 的迭代式前背景分離，但不做圖割），
/// 並以 Sobel 梯度作為相鄰像素連通的邊界阻擋，最後取與中心區域相連的連通域並做形態學平滑。
/// </para>
/// <para>
/// 貼邊點選：從種子點以「與種子的 Lab 色差＋相鄰像素色差＋Sobel 梯度阻擋」做局部連通區域成長，
/// 停在瑕疵邊緣；成長範圍限制在種子附近的局部視窗，避免外溢到正常金屬底色。
/// </para>
/// 兩種模式都可排除純黑／暗背景，輸出整張影像尺寸的二值遮罩與簡化多邊形輪廓。
/// </summary>
public static class EdgeSnapEngine
{
    public const double DefaultSensitivity = 50;

    /// <summary>貼邊框選。</summary>
    public static EdgeSnapResult SnapBox(RgbImageBuffer? image, MaskRect box, EdgeSnapOptions? options = null)
    {
        var sw = Stopwatch.StartNew();
        options ??= new EdgeSnapOptions();
        if (image is null)
            return EdgeSnapResult.Empty(EdgeSnapMode.Box, 0, 0, "尚未載入影像像素，無法執行貼邊框選。");

        int W = image.Width, H = image.Height;
        // 先把框裁切到影像範圍內；負寬高視為無效。
        if (box.Width <= 0 || box.Height <= 0)
            return EdgeSnapResult.Empty(EdgeSnapMode.Box, W, H, "貼邊框選的矩形無效（寬或高不大於 0），未產生預覽。");
        long x0 = box.X, y0 = box.Y, x1 = (long)box.X + box.Width, y1 = (long)box.Y + box.Height;
        int bx0 = (int)Math.Clamp(x0, 0, W), by0 = (int)Math.Clamp(y0, 0, H);
        int bx1 = (int)Math.Clamp(x1, 0, W), by1 = (int)Math.Clamp(y1, 0, H);
        int bw = bx1 - bx0, bh = by1 - by0;
        if (bw < 3 || bh < 3)
            return EdgeSnapResult.Empty(EdgeSnapMode.Box, W, H, "貼邊框選的矩形太小或落在影像外，請在瑕疵周圍拖曳較大的框。");

        var lab = LabImage.Build(image);
        double sens = Math.Clamp(options.Sensitivity, 0, 100) / 100.0;

        // 工作範圍：框加上外環，外環厚度依框大小決定。
        int ring = Math.Clamp(Math.Min(bw, bh) / 6, 2, 12);
        int wx0 = Math.Max(0, bx0 - ring), wy0 = Math.Max(0, by0 - ring);
        int wx1 = Math.Min(W, bx1 + ring), wy1 = Math.Min(H, by1 + ring);
        int ww = wx1 - wx0, wh = wy1 - wy0;
        int wn = ww * wh;

        // 區域標記：0＝框外（外環），1＝框內，2＝框內最外圈，3＝中心區。
        var zone = new byte[wn];
        int band = Math.Clamp(Math.Min(bw, bh) / 12, 1, 3);
        double ccx = (bx0 + bx1) / 2.0, ccy = (by0 + by1) / 2.0;
        double coreRx = Math.Max(1.0, bw * 0.22), coreRy = Math.Max(1.0, bh * 0.22);
        for (int y = wy0; y < wy1; y++)
        {
            for (int x = wx0; x < wx1; x++)
            {
                int li = (y - wy0) * ww + (x - wx0);
                if (x < bx0 || x >= bx1 || y < by0 || y >= by1)
                {
                    zone[li] = 0;
                    continue;
                }

                bool border = x < bx0 + band || x >= bx1 - band || y < by0 + band || y >= by1 - band;
                double nx = (x + 0.5 - ccx) / coreRx, ny = (y + 0.5 - ccy) / coreRy;
                zone[li] = border ? (byte)2 : (nx * nx + ny * ny <= 1.0 ? (byte)3 : (byte)1);
            }
        }

        bool Dark(int gi) => options.ExcludeDarkBackground && lab.Lightness255[gi] < options.DarkThreshold;
        int Global(int li) => (li / ww + wy0) * W + (li % ww + wx0);

        // 1) 背景樣本：外環＋框內最外圈。
        var bgSamples = new List<int>();
        var borderSamples = new List<int>();
        var coreSamples = new List<int>();
        int outerTotal = 0, outerDark = 0;
        for (int li = 0; li < wn; li++)
        {
            int gi = Global(li);
            if (zone[li] == 0)
            {
                outerTotal++;
                if (Dark(gi)) { outerDark++; continue; }
            }

            if (Dark(gi))
                continue;
            if (zone[li] == 0) bgSamples.Add(li);
            else if (zone[li] == 2) { bgSamples.Add(li); borderSamples.Add(li); }
            else if (zone[li] == 3) coreSamples.Add(li);
        }

        // 外環幾乎全是暗背景（例如框貼著黑底）時，改用框內最外圈當背景參考。
        if (bgSamples.Count < 8)
        {
            for (int li = 0; li < wn; li++)
            {
                int gi = Global(li);
                if (zone[li] != 0 && !Dark(gi))
                    bgSamples.Add(li);
            }
        }

        if (coreSamples.Count == 0)
        {
            for (int li = 0; li < wn; li++)
                if (zone[li] == 3) coreSamples.Add(li);
        }

        var bg = ColorModel.Fit(lab, bgSamples, li => Global(li), 3);
        var core = ColorModel.Fit(lab, coreSamples, li => Global(li), 2);
        if (bg.Count == 0 || core.Count == 0)
            return EdgeSnapResult.Empty(EdgeSnapMode.Box, W, H, "貼邊框選無法取得足夠的顏色樣本，未產生預覽。", sw.Elapsed.TotalMilliseconds);

        // 背景模型可信度：框內最外圈若大多不像外環背景，代表瑕疵碰到框邊，框內最外圈不可當背景。
        bool borderReliable = true;
        if (borderSamples.Count > 0 && outerTotal - outerDark >= 8)
        {
            var outerModel = ColorModel.Fit(lab, bgSamples.Where(li => zone[li] == 0).ToList(), li => Global(li), 3);
            if (outerModel.Count > 0)
            {
                var d = borderSamples.Select(li => outerModel.Distance(lab, Global(li))).OrderBy(v => v).ToArray();
                double med = d[d.Length / 2];
                borderReliable = med < 14.0;
            }
        }

        // 2) 前景種子：中心區內「與背景模型差異明顯」的像素；若中心區和背景幾乎一樣，改以中心區整體為種子。
        var coreDist = coreSamples.Select(li => bg.Distance(lab, Global(li))).ToArray();
        double coreMedian = Median(coreDist);
        double seedGate = Math.Max(6.0, coreMedian * 0.6);
        var fgSeeds = new List<int>();
        for (int k = 0; k < coreSamples.Count; k++)
            if (coreDist[k] >= seedGate) fgSeeds.Add(coreSamples[k]);
        if (fgSeeds.Count < Math.Max(3, coreSamples.Count / 10))
            fgSeeds = new List<int>(coreSamples);
        var fg = ColorModel.Fit(lab, fgSeeds, li => Global(li), 2);

        // 3) 迭代式前背景分離。
        var label = new sbyte[wn]; // -1 背景、1 前景、0 未定
        double bias = (sens - 0.5) * 1.2; // 靈敏度越高，越偏向前景
        for (int iter = 0; iter < 4; iter++)
        {
            for (int li = 0; li < wn; li++)
            {
                int gi = Global(li);
                bool inside = zone[li] != 0;
                if (!inside)
                {
                    label[li] = -1;
                    continue;
                }

                if (Dark(gi))
                {
                    label[li] = -1;
                    continue;
                }

                double dBg = bg.Distance(lab, gi);
                double dFg = fg.Distance(lab, gi);
                // 以對數距離比較，讓分散的背景（例如金屬反光）不會因為單一平均色而誤判。
                double score = Math.Log(dBg + 1.0) - Math.Log(dFg + 1.0) + bias;
                label[li] = score > 0 ? (sbyte)1 : (sbyte)-1;
            }

            // 重新估計前景模型：目前前景像素；背景模型：外環＋（可信時）框內最外圈＋框內背景像素。
            var newFg = new List<int>();
            var newBg = new List<int>(bgSamples);
            for (int li = 0; li < wn; li++)
            {
                if (zone[li] == 0) continue;
                int gi = Global(li);
                if (Dark(gi)) continue;
                if (label[li] > 0) newFg.Add(li);
                else if (iter >= 1 && zone[li] != 3) newBg.Add(li);
            }

            if (newFg.Count >= 3)
                fg = ColorModel.Fit(lab, newFg, li => Global(li), 2);
            if (newBg.Count >= 8)
                bg = ColorModel.Fit(lab, newBg, li => Global(li), 3);
        }

        _ = borderReliable;

        // 4) 候選前景：框內、非暗背景、且判定為前景。
        var candidate = new bool[wn];
        for (int li = 0; li < wn; li++)
            candidate[li] = zone[li] != 0 && label[li] > 0;

        // 5) 連通域選取：保留與中心區重疊的連通域；若沒有，保留最靠近中心的連通域。
        var selectedLocal = SelectComponents(candidate, wn, ww, wh, li => zone[li] == 3, li =>
        {
            double x = li % ww + 0.5 + wx0 - ccx, y = li / ww + 0.5 + wy0 - ccy;
            return x * x + y * y;
        }, lab, Global, options, sens, allowFallbackNearest: true);

        var mask = new byte[W * H];
        for (int li = 0; li < wn; li++)
            if (selectedLocal[li]) mask[Global(li)] = 1;

        var boxRect = new MaskRect(bx0, by0, bw, bh);
        PostProcess(mask, W, H, boxRect, lab, options, Dark);
        return BuildResult(EdgeSnapMode.Box, mask, W, H, sw, "貼邊框選");
    }

    /// <summary>貼邊點選。</summary>
    public static EdgeSnapResult SnapPoint(RgbImageBuffer? image, int seedX, int seedY, EdgeSnapOptions? options = null)
    {
        var sw = Stopwatch.StartNew();
        options ??= new EdgeSnapOptions();
        if (image is null)
            return EdgeSnapResult.Empty(EdgeSnapMode.Point, 0, 0, "尚未載入影像像素，無法執行貼邊點選。");
        int W = image.Width, H = image.Height;
        if ((uint)seedX >= (uint)W || (uint)seedY >= (uint)H)
            return EdgeSnapResult.Empty(EdgeSnapMode.Point, W, H, "貼邊點選的位置在影像外，未產生預覽。");

        var lab = LabImage.Build(image);
        if (lab.IsNearlyUniform)
            return EdgeSnapResult.Empty(EdgeSnapMode.Point, W, H, "整張影像幾乎是純色，沒有可貼齊的邊緣，未產生預覽。", sw.Elapsed.TotalMilliseconds);
        double sens = Math.Clamp(options.Sensitivity, 0, 100) / 100.0;
        bool Dark(int gi) => options.ExcludeDarkBackground && lab.Lightness255[gi] < options.DarkThreshold;
        int seed = seedY * W + seedX;
        if (Dark(seed))
            return EdgeSnapResult.Empty(EdgeSnapMode.Point, W, H, "點選位置是暗背景，已排除；請點在瑕疵內部。", sw.Elapsed.TotalMilliseconds);

        // 種子顏色：種子周圍 5×5 的中位數，降低雜訊影響。
        float sL = MedianAround(lab.L, W, H, seedX, seedY, 2);
        float sA = MedianAround(lab.A, W, H, seedX, seedY, 2);
        float sB = MedianAround(lab.B, W, H, seedX, seedY, 2);

        // 局部視窗：點選沒有框，限制在種子附近，避免一路長到整顆工件。
        int radius = (int)Math.Round(Math.Min(W, H) * (0.10 + 0.12 * sens));
        radius = Math.Clamp(radius, 12, Math.Max(12, Math.Min(W, H) / 2));
        int wx0 = Math.Max(0, seedX - radius), wy0 = Math.Max(0, seedY - radius);
        int wx1 = Math.Min(W, seedX + radius + 1), wy1 = Math.Min(H, seedY + radius + 1);

        // 容差：靈敏度越高，容許的色差越大。
        double seedTol = 7.0 + 26.0 * sens;
        double localTol = 3.0 + 9.0 * sens;
        double edgeTol = 10.0 + 30.0 * sens;

        var visited = new bool[W * H];
        var grown = new bool[W * H];
        var queue = new Queue<int>();
        queue.Enqueue(seed);
        visited[seed] = true;
        int[] dx = [1, -1, 0, 0, 1, 1, -1, -1];
        int[] dy = [0, 0, 1, -1, 1, -1, 1, -1];
        while (queue.Count > 0)
        {
            int i = queue.Dequeue();
            int x = i % W, y = i / W;
            grown[i] = true;
            for (int k = 0; k < 8; k++)
            {
                int nx = x + dx[k], ny = y + dy[k];
                if (nx < wx0 || nx >= wx1 || ny < wy0 || ny >= wy1)
                    continue;
                int ni = ny * W + nx;
                if (visited[ni])
                    continue;
                visited[ni] = true;
                if (Dark(ni))
                    continue;
                double dSeed = lab.Delta(ni, sL, sA, sB);
                if (dSeed > seedTol)
                    continue;
                double dLocal = lab.Delta(ni, lab.L[i], lab.A[i], lab.B[i]);
                if (dLocal > localTol && dSeed > seedTol * 0.5)
                    continue;
                // 梯度邊界阻擋：跨越強邊緣且顏色有明顯跳動時停止。
                double g = Math.Max(lab.Gradient[ni], lab.Gradient[i]);
                if (g > edgeTol && dLocal > localTol * 0.6)
                    continue;
                queue.Enqueue(ni);
            }
        }

        var mask = new byte[W * H];
        for (int i = 0; i < grown.Length; i++)
            if (grown[i]) mask[i] = 1;

        var bounds = new MaskRect(wx0, wy0, wx1 - wx0, wy1 - wy0);
        PostProcess(mask, W, H, bounds, lab, options, Dark);
        // 平滑後仍只保留包含種子的連通域，避免平滑把旁邊的雜點併進來。
        KeepComponentContaining(mask, W, H, seedX, seedY);
        return BuildResult(EdgeSnapMode.Point, mask, W, H, sw, "貼邊點選");
    }

    // ---------- 後處理 ----------

    private static void PostProcess(byte[] mask, int W, int H, MaskRect bounds, LabImage lab, EdgeSnapOptions options, Func<int, bool> dark)
    {
        if (options.FillHoles)
            FillHolesWithin(mask, W, H, bounds);

        int r = Math.Clamp(options.SmoothRadius, 0, 5);
        if (r > 0)
        {
            var bits = new bool[mask.Length];
            for (int i = 0; i < mask.Length; i++) bits[i] = mask[i] != 0;
            // 先閉運算補縫，再開運算去毛邊。
            var closed = MorphologyEngine.Erode(MorphologyEngine.Dilate(bits, W, H, r, StructuringElementShape.Circle), W, H, r, StructuringElementShape.Circle);
            var opened = MorphologyEngine.Dilate(MorphologyEngine.Erode(closed, W, H, r, StructuringElementShape.Circle), W, H, r, StructuringElementShape.Circle);
            for (int y = 0; y < H; y++)
            {
                for (int x = 0; x < W; x++)
                {
                    int i = y * W + x;
                    bool inside = bounds.Contains(x, y);
                    mask[i] = inside && opened[i] ? (byte)1 : (byte)0;
                }
            }

            if (options.FillHoles)
                FillHolesWithin(mask, W, H, bounds);
        }
        else
        {
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                    if (!bounds.Contains(x, y)) mask[y * W + x] = 0;
        }

        // 平滑可能把暗背景像素併入，最後再強制排除一次。
        for (int i = 0; i < mask.Length; i++)
            if (mask[i] != 0 && dark(i)) mask[i] = 0;
        _ = lab;
    }

    /// <summary>只在 bounds 內填補孔洞；碰到 bounds 邊界的背景不算孔洞。</summary>
    private static void FillHolesWithin(byte[] mask, int W, int H, MaskRect bounds)
    {
        var b = MaskRect.ClampTo(bounds.X, bounds.Y, bounds.Width, bounds.Height, W, H);
        if (b.Width <= 0 || b.Height <= 0) return;
        MagicWandEngine.FillHoles(mask, W, H, b);
    }

    private static void KeepComponentContaining(byte[] mask, int W, int H, int sx, int sy)
    {
        int seed = sy * W + sx;
        if (mask[seed] == 0)
        {
            // 種子可能被平滑移除；找附近最近的結果像素。
            int best = -1, bestD = int.MaxValue;
            for (int y = Math.Max(0, sy - 3); y <= Math.Min(H - 1, sy + 3); y++)
                for (int x = Math.Max(0, sx - 3); x <= Math.Min(W - 1, sx + 3); x++)
                {
                    int i = y * W + x;
                    if (mask[i] == 0) continue;
                    int d = (x - sx) * (x - sx) + (y - sy) * (y - sy);
                    if (d < bestD) { bestD = d; best = i; }
                }
            if (best < 0)
            {
                Array.Clear(mask);
                return;
            }

            seed = best;
        }

        var keep = new bool[mask.Length];
        var stack = new Stack<int>();
        stack.Push(seed);
        keep[seed] = true;
        while (stack.Count > 0)
        {
            int i = stack.Pop();
            int x = i % W, y = i / W;
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if ((uint)nx >= (uint)W || (uint)ny >= (uint)H) continue;
                    int ni = ny * W + nx;
                    if (keep[ni] || mask[ni] == 0) continue;
                    keep[ni] = true;
                    stack.Push(ni);
                }
        }

        for (int i = 0; i < mask.Length; i++)
            if (!keep[i]) mask[i] = 0;
    }

    private static bool[] SelectComponents(
        bool[] candidate, int wn, int ww, int wh,
        Func<int, bool> isCore, Func<int, double> distToCenter,
        LabImage lab, Func<int, int> global, EdgeSnapOptions options, double sens, bool allowFallbackNearest)
    {
        var comp = new int[wn];
        Array.Fill(comp, -1);
        var selected = new bool[wn];
        var infos = new List<(int Area, int CoreHits, double MinDist)>();
        var stack = new Stack<int>();
        for (int start = 0; start < wn; start++)
        {
            if (!candidate[start] || comp[start] >= 0) continue;
            int id = infos.Count;
            int area = 0, core = 0;
            double minDist = double.MaxValue;
            comp[start] = id;
            stack.Push(start);
            while (stack.Count > 0)
            {
                int li = stack.Pop();
                area++;
                if (isCore(li)) core++;
                minDist = Math.Min(minDist, distToCenter(li));
                int x = li % ww, y = li / ww;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if ((uint)nx >= (uint)ww || (uint)ny >= (uint)wh) continue;
                        int ni = ny * ww + nx;
                        if (!candidate[ni] || comp[ni] >= 0) continue;
                        comp[ni] = id;
                        stack.Push(ni);
                    }
            }

            infos.Add((area, core, minDist));
        }

        _ = lab; _ = global; _ = options; _ = sens;
        if (infos.Count == 0) return selected;
        var keep = new bool[infos.Count];
        bool anyCore = false;
        for (int i = 0; i < infos.Count; i++)
        {
            if (infos[i].CoreHits > 0)
            {
                keep[i] = true;
                anyCore = true;
            }
        }

        if (!anyCore && allowFallbackNearest)
        {
            int best = 0;
            for (int i = 1; i < infos.Count; i++)
            {
                if (infos[i].MinDist < infos[best].MinDist ||
                    (infos[i].MinDist == infos[best].MinDist && infos[i].Area > infos[best].Area))
                    best = i;
            }

            keep[best] = true;
        }

        for (int li = 0; li < wn; li++)
            if (comp[li] >= 0 && keep[comp[li]]) selected[li] = true;
        return selected;
    }

    private static EdgeSnapResult BuildResult(EdgeSnapMode mode, byte[] mask, int W, int H, Stopwatch sw, string name)
    {
        int count = 0;
        int minX = W, minY = H, maxX = -1, maxY = -1;
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                if (mask[y * W + x] != 0)
                {
                    count++;
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }

        if (count == 0)
            return EdgeSnapResult.Empty(mode, W, H, $"{name}沒有找到可貼邊的區域，未產生預覽。", sw.Elapsed.TotalMilliseconds);

        var contours = TraceContours(mask, W, H, epsilon: 1.2);
        sw.Stop();
        return new EdgeSnapResult
        {
            Success = true,
            Message = $"{name}預覽：選取 {count} 像素、{contours.Count} 個輪廓，耗時 {sw.Elapsed.TotalMilliseconds:0.#} ms。按「套用貼邊（Enter）」寫入，或按「取消預覽（Esc）」。",
            Mode = mode,
            Width = W,
            Height = H,
            Mask = mask,
            SelectedPixels = count,
            Bounds = new MaskRect(minX, minY, maxX - minX + 1, maxY - minY + 1),
            Contours = contours,
            ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds
        };
    }

    // ---------- 輪廓追蹤與簡化 ----------

    /// <summary>追蹤每個 8 連通前景區域的外輪廓，並以 Douglas–Peucker 簡化。</summary>
    public static List<List<MaskPoint>> TraceContours(byte[] mask, int W, int H, double epsilon)
    {
        var contours = new List<List<MaskPoint>>();
        var visited = new bool[W * H];
        // 只從「區域最左上像素」開始追蹤外輪廓。
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int i = y * W + x;
                if (mask[i] == 0 || visited[i]) continue;
                bool leftOutside = x == 0 || mask[i - 1] == 0;
                if (!leftOutside) { visited[i] = true; continue; }
                // 若左側是同一區域已處理過的外部？左側為背景才是外邊界起點；但孔洞內的背景也會觸發，需確認此背景與外界相連或屬外側。
                if (x > 0 && !IsOuterBackground(mask, W, H, i - 1)) { visited[i] = true; continue; }

                var contour = MooreTrace(mask, W, H, x, y);
                // 標記此連通域
                MarkComponent(mask, W, H, i, visited);
                if (contour.Count >= 3)
                    contour = SimplifyClosed(contour, epsilon);
                contours.Add(contour);
            }
        }

        return contours;
    }

    private static bool IsOuterBackground(byte[] mask, int W, int H, int start)
    {
        // 從背景像素往左走到影像邊界或前景：若直接碰到左邊界則為外部背景；
        // 否則以泛洪判斷是否能到達影像邊界（僅在需要時，限制成本：沿列掃描簡化）。
        int x = start % W;
        int y = start / W;
        // 快速路徑：向左掃描
        bool blocked = false;
        for (int xx = x; xx >= 0; xx--)
        {
            if (mask[y * W + xx] != 0) { blocked = true; break; }
        }

        if (!blocked) return true;
        // 泛洪
        var seen = new HashSet<int>();
        var q = new Queue<int>();
        q.Enqueue(start);
        seen.Add(start);
        while (q.Count > 0)
        {
            int i = q.Dequeue();
            int cx = i % W, cy = i / W;
            if (cx == 0 || cy == 0 || cx == W - 1 || cy == H - 1) return true;
            foreach (var (nx, ny) in new[] { (cx + 1, cy), (cx - 1, cy), (cx, cy + 1), (cx, cy - 1) })
            {
                if ((uint)nx >= (uint)W || (uint)ny >= (uint)H) continue;
                int ni = ny * W + nx;
                if (mask[ni] != 0 || !seen.Add(ni)) continue;
                q.Enqueue(ni);
            }
        }

        return false;
    }

    private static void MarkComponent(byte[] mask, int W, int H, int start, bool[] visited)
    {
        var stack = new Stack<int>();
        stack.Push(start);
        visited[start] = true;
        while (stack.Count > 0)
        {
            int i = stack.Pop();
            int x = i % W, y = i / W;
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if ((uint)nx >= (uint)W || (uint)ny >= (uint)H) continue;
                    int ni = ny * W + nx;
                    if (visited[ni] || mask[ni] == 0) continue;
                    visited[ni] = true;
                    stack.Push(ni);
                }
        }
    }

    private static List<MaskPoint> MooreTrace(byte[] mask, int W, int H, int sx, int sy)
    {
        // Moore 鄰域追蹤，順時針，從左側背景進入。
        int[] dx = [-1, -1, 0, 1, 1, 1, 0, -1];
        int[] dy = [0, -1, -1, -1, 0, 1, 1, 1];
        var contour = new List<MaskPoint>();
        int cx = sx, cy = sy;
        int backtrack = 0; // 進入方向：從左方背景
        contour.Add(new MaskPoint(cx, cy));
        int steps = 0, maxSteps = 4 * W * H + 10;
        int startDir = 0;
        bool first = true;
        while (steps++ < maxSteps)
        {
            int found = -1;
            for (int k = 0; k < 8; k++)
            {
                int dir = (backtrack + k) % 8;
                int nx = cx + dx[dir], ny = cy + dy[dir];
                if ((uint)nx >= (uint)W || (uint)ny >= (uint)H) continue;
                if (mask[ny * W + nx] != 0) { found = dir; break; }
            }

            if (found < 0) break; // 孤立點
            int px = cx + dx[found], py = cy + dy[found];
            // 下一次從「進入方向的前一個」開始
            backtrack = (found + 5) % 8;
            cx = px; cy = py;
            if (first)
            {
                startDir = found;
                first = false;
            }
            else if (cx == sx && cy == sy)
            {
                break;
            }

            contour.Add(new MaskPoint(cx, cy));
            _ = startDir;
        }

        if (contour.Count > 1 && contour[^1].X == sx && contour[^1].Y == sy)
            contour.RemoveAt(contour.Count - 1);
        return contour;
    }

    private static List<MaskPoint> SimplifyClosed(List<MaskPoint> pts, double epsilon)
    {
        if (pts.Count <= 4 || epsilon <= 0) return pts;
        // 封閉輪廓：以最遠點切成兩段分別簡化。
        int far = 0;
        double best = -1;
        for (int i = 1; i < pts.Count; i++)
        {
            double d = (pts[i].X - pts[0].X) * (double)(pts[i].X - pts[0].X) + (pts[i].Y - pts[0].Y) * (double)(pts[i].Y - pts[0].Y);
            if (d > best) { best = d; far = i; }
        }

        var a = DouglasPeucker(pts.GetRange(0, far + 1), epsilon);
        var second = pts.GetRange(far, pts.Count - far);
        second.Add(pts[0]);
        var b = DouglasPeucker(second, epsilon);
        var result = new List<MaskPoint>(a);
        for (int i = 1; i < b.Count - 1; i++) result.Add(b[i]);
        return result.Count >= 3 ? result : pts;
    }

    private static List<MaskPoint> DouglasPeucker(List<MaskPoint> pts, double epsilon)
    {
        if (pts.Count < 3) return new List<MaskPoint>(pts);
        var keep = new bool[pts.Count];
        keep[0] = keep[^1] = true;
        var stack = new Stack<(int, int)>();
        stack.Push((0, pts.Count - 1));
        while (stack.Count > 0)
        {
            var (s, e) = stack.Pop();
            double maxD = -1;
            int idx = -1;
            for (int i = s + 1; i < e; i++)
            {
                double d = PerpDistance(pts[i], pts[s], pts[e]);
                if (d > maxD) { maxD = d; idx = i; }
            }

            if (idx >= 0 && maxD > epsilon)
            {
                keep[idx] = true;
                stack.Push((s, idx));
                stack.Push((idx, e));
            }
        }

        var result = new List<MaskPoint>();
        for (int i = 0; i < pts.Count; i++) if (keep[i]) result.Add(pts[i]);
        return result;
    }

    private static double PerpDistance(MaskPoint p, MaskPoint a, MaskPoint b)
    {
        double vx = b.X - a.X, vy = b.Y - a.Y;
        double len = Math.Sqrt(vx * vx + vy * vy);
        if (len < 1e-9) return Math.Sqrt((p.X - a.X) * (double)(p.X - a.X) + (p.Y - a.Y) * (double)(p.Y - a.Y));
        return Math.Abs(vy * p.X - vx * p.Y + (double)b.X * a.Y - (double)b.Y * a.X) / len;
    }

    // ---------- 小工具 ----------

    private static double Median(double[] values)
    {
        if (values.Length == 0) return 0;
        var copy = (double[])values.Clone();
        Array.Sort(copy);
        return copy[copy.Length / 2];
    }

    private static float MedianAround(float[] plane, int W, int H, int cx, int cy, int r)
    {
        Span<float> buf = stackalloc float[(2 * r + 1) * (2 * r + 1)];
        int n = 0;
        for (int y = Math.Max(0, cy - r); y <= Math.Min(H - 1, cy + r); y++)
            for (int x = Math.Max(0, cx - r); x <= Math.Min(W - 1, cx + r); x++)
                buf[n++] = plane[y * W + x];
        var s = buf[..n].ToArray();
        Array.Sort(s);
        return s[n / 2];
    }

    /// <summary>整張影像的 CIE Lab 與 Sobel 梯度（以 L* 計算）。</summary>
    internal sealed class LabImage
    {
        public int Width;
        public int Height;
        public float[] L = [];
        public float[] A = [];
        public float[] B = [];
        public float[] Lightness255 = [];
        public float[] Gradient = [];

        /// <summary>整張影像的 Lab 變化是否小到可視為純色。</summary>
        public bool IsNearlyUniform;

        public double Delta(int i, float l, float a, float b)
        {
            double dl = L[i] - l, da = A[i] - a, db = B[i] - b;
            return Math.Sqrt(dl * dl + da * da + db * db);
        }

        public static LabImage Build(RgbImageBuffer image)
        {
            int W = image.Width, H = image.Height, n = W * H;
            var img = new LabImage { Width = W, Height = H, L = new float[n], A = new float[n], B = new float[n], Lightness255 = new float[n], Gradient = new float[n] };
            var lut = LinearLut;
            var rgb = image.Rgb;
            for (int i = 0; i < n; i++)
            {
                double r = lut[rgb[i * 3]], g = lut[rgb[i * 3 + 1]], b = lut[rgb[i * 3 + 2]];
                double X = (0.4124564 * r + 0.3575761 * g + 0.1804375 * b) / 0.95047;
                double Y = 0.2126729 * r + 0.7151522 * g + 0.0721750 * b;
                double Z = (0.0193339 * r + 0.1191920 * g + 0.9503041 * b) / 1.08883;
                double fx = F(X), fy = F(Y), fz = F(Z);
                img.L[i] = (float)(116.0 * fy - 16.0);
                img.A[i] = (float)(500.0 * (fx - fy));
                img.B[i] = (float)(200.0 * (fy - fz));
                img.Lightness255[i] = (float)(Y * 255.0 > 0 ? Math.Pow(Y, 1 / 3.0) * 255.0 : 0); // 近似感知亮度
            }

            double ml = 0, ma = 0, mb = 0;
        for (int i = 0; i < n; i++) { ml += img.L[i]; ma += img.A[i]; mb += img.B[i]; }
        ml /= n; ma /= n; mb /= n;
        double varSum = 0;
        for (int i = 0; i < n; i++)
        {
            double dl = img.L[i] - ml, da = img.A[i] - ma, db = img.B[i] - mb;
            varSum += dl * dl + da * da + db * db;
        }

        img.IsNearlyUniform = Math.Sqrt(varSum / n) < 1.5;

        // 亮度改用一般灰階，讓「暗背景亮度閾值」符合使用者對 0～255 的直覺。
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                    img.Lightness255[y * W + x] = image.Gray(x, y);

            for (int y = 0; y < H; y++)
            {
                int ym = Math.Max(0, y - 1), yp = Math.Min(H - 1, y + 1);
                for (int x = 0; x < W; x++)
                {
                    int xm = Math.Max(0, x - 1), xp = Math.Min(W - 1, x + 1);
                    float gx = (img.L[ym * W + xp] + 2 * img.L[y * W + xp] + img.L[yp * W + xp]) - (img.L[ym * W + xm] + 2 * img.L[y * W + xm] + img.L[yp * W + xm]);
                    float gy = (img.L[yp * W + xm] + 2 * img.L[yp * W + x] + img.L[yp * W + xp]) - (img.L[ym * W + xm] + 2 * img.L[ym * W + x] + img.L[ym * W + xp]);
                    img.Gradient[y * W + x] = MathF.Sqrt(gx * gx + gy * gy) / 4f;
                }
            }

            return img;
        }

        private static double F(double t) => t > 0.008856 ? Math.Cbrt(t) : 7.787 * t + 16.0 / 116.0;

        private static readonly double[] LinearLut = BuildLut();

        private static double[] BuildLut()
        {
            var lut = new double[256];
            for (int i = 0; i < 256; i++)
            {
                double c = i / 255.0;
                lut[i] = c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }

            return lut;
        }
    }

    /// <summary>以 k-means 建立的多中心 Lab 顏色模型。</summary>
    internal sealed class ColorModel
    {
        private readonly List<(float L, float A, float B, double Spread)> _centers = new();
        public int Count => _centers.Count;

        public static ColorModel Fit(LabImage lab, List<int> samplesLocal, Func<int, int> global, int k)
        {
            var model = new ColorModel();
            if (samplesLocal.Count == 0) return model;
            // 取樣上限，確保大框也維持速度。
            int step = Math.Max(1, samplesLocal.Count / 3000);
            var pts = new List<int>();
            for (int i = 0; i < samplesLocal.Count; i += step) pts.Add(global(samplesLocal[i]));
            k = Math.Clamp(k, 1, Math.Min(4, pts.Count));

            // 初始中心：第一個取平均，之後取離既有中心最遠的點。
            var centers = new List<(double L, double A, double B)>();
            double ml = 0, ma = 0, mb = 0;
            foreach (var p in pts) { ml += lab.L[p]; ma += lab.A[p]; mb += lab.B[p]; }
            centers.Add((ml / pts.Count, ma / pts.Count, mb / pts.Count));
            while (centers.Count < k)
            {
                double bestD = -1;
                int bestP = pts[0];
                foreach (var p in pts)
                {
                    double d = double.MaxValue;
                    foreach (var c in centers)
                    {
                        double dd = Sq(lab.L[p] - c.L) + Sq(lab.A[p] - c.A) + Sq(lab.B[p] - c.B);
                        d = Math.Min(d, dd);
                    }

                    if (d > bestD) { bestD = d; bestP = p; }
                }

                if (bestD < 9.0) break; // 顏色很集中，不需要更多中心
                centers.Add((lab.L[bestP], lab.A[bestP], lab.B[bestP]));
            }

            var assign = new int[pts.Count];
            for (int iter = 0; iter < 8; iter++)
            {
                for (int i = 0; i < pts.Count; i++)
                {
                    int p = pts[i];
                    int best = 0;
                    double bestD = double.MaxValue;
                    for (int c = 0; c < centers.Count; c++)
                    {
                        double d = Sq(lab.L[p] - centers[c].L) + Sq(lab.A[p] - centers[c].A) + Sq(lab.B[p] - centers[c].B);
                        if (d < bestD) { bestD = d; best = c; }
                    }

                    assign[i] = best;
                }

                var sum = new (double L, double A, double B, int N)[centers.Count];
                for (int i = 0; i < pts.Count; i++)
                {
                    int p = pts[i];
                    sum[assign[i]].L += lab.L[p];
                    sum[assign[i]].A += lab.A[p];
                    sum[assign[i]].B += lab.B[p];
                    sum[assign[i]].N++;
                }

                for (int c = 0; c < centers.Count; c++)
                    if (sum[c].N > 0) centers[c] = (sum[c].L / sum[c].N, sum[c].A / sum[c].N, sum[c].B / sum[c].N);
            }

            var counts = new int[centers.Count];
            var spread = new double[centers.Count];
            for (int i = 0; i < pts.Count; i++)
            {
                int p = pts[i], c = assign[i];
                counts[c]++;
                spread[c] += Math.Sqrt(Sq(lab.L[p] - centers[c].L) + Sq(lab.A[p] - centers[c].A) + Sq(lab.B[p] - centers[c].B));
            }

            for (int c = 0; c < centers.Count; c++)
            {
                if (counts[c] < Math.Max(2, pts.Count / 50)) continue; // 忽略極小群
                model._centers.Add(((float)centers[c].L, (float)centers[c].A, (float)centers[c].B, spread[c] / counts[c]));
            }

            if (model._centers.Count == 0 && centers.Count > 0)
                model._centers.Add(((float)centers[0].L, (float)centers[0].A, (float)centers[0].B, 0));
            return model;
        }

        /// <summary>到最近中心的 Lab 距離，並依該中心的分散程度正規化（分散大的背景容許較大距離）。</summary>
        public double Distance(LabImage lab, int gi)
        {
            double best = double.MaxValue;
            foreach (var c in _centers)
            {
                double d = lab.Delta(gi, c.L, c.A, c.B);
                double norm = d / (1.0 + c.Spread * 0.35);
                if (norm < best) best = norm;
            }

            return best == double.MaxValue ? 0 : best;
        }

        private static double Sq(double v) => v * v;
    }
}
