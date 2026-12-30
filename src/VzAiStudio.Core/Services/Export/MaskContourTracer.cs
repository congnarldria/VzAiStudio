namespace VzAiStudio.Core.Services.Export;

/// <summary>COCO 未壓縮 RLE 結構（欄優先／Fortran 順序，相容 pycocotools）。</summary>
public sealed class CocoUncompressedRle
{
    /// <summary>[高度, 寬度]。</summary>
    public int[] Size { get; set; } = [];

    /// <summary>從背景 0 開始交替紀錄的游程長度。</summary>
    public int[] Counts { get; set; } = [];
}

/// <summary>單一連通區域轉出的 COCO 分割表示結果。</summary>
public sealed class MaskComponentSegmentation
{
    public byte ClassId { get; init; }
    public int PixelArea { get; init; }
    public double BboxX { get; init; }
    public double BboxY { get; init; }
    public double BboxWidth { get; init; }
    public double BboxHeight { get; init; }

    /// <summary>外輪廓多邊形清單，每條為 [x0, y0, x1, y1, ...]（像素格線座標）。</summary>
    public List<double[]> OuterPolygons { get; init; } = [];

    /// <summary>內孔輪廓多邊形清單（若區域含孔洞）。</summary>
    public List<double[]> HolePolygons { get; init; } = [];

    /// <summary>是否改用 COCO RLE（例如區域含孔洞或反柵格化 IoU 低於門檻）。</summary>
    public bool UseRleFallback { get; init; }

    /// <summary>若 <see cref="UseRleFallback"/> 為 true，保存精確未壓縮 RLE。</summary>
    public CocoUncompressedRle? Rle { get; init; }

    /// <summary>多邊形反柵格化後與原遮罩的 IoU（若使用 RLE 則為 1.0）。</summary>
    public double VerifiedIoU { get; init; }
}

/// <summary>
/// 遮罩轉輪廓引擎：以像素格線邊界追蹤（Grid-Edge Boundary Tracing）產生零失真多邊形，
/// 確保 1x1 像素或細線小缺陷不退化；含孔洞或反柵格化 IoU 不足時自動降級為精確 COCO RLE。
/// </summary>
public static class MaskContourTracer
{
    /// <summary>預設反柵格化保真 IoU 門檻。</summary>
    public const double DefaultMinPolygonIoU = 0.999;

    /// <summary>
    /// 從類別遮罩（像素值＝類別 ID，0 為背景）萃取每個 8 連通缺陷區域的輪廓與 COCO RLE。
    /// </summary>
    public static List<MaskComponentSegmentation> TraceLabelMask(
        ReadOnlySpan<byte> labelMask,
        int width,
        int height,
        double minPolygonIoU = DefaultMinPolygonIoU)
    {
        if (width <= 0 || height <= 0)
            return [];
        if (labelMask.Length < width * height)
            throw new ArgumentException("遮罩長度小於寬高乘積。", nameof(labelMask));

        var results = new List<MaskComponentSegmentation>();
        var visited = new bool[width * height];
        var queue = new Queue<int>();
        var compPixels = new List<(int X, int Y)>();

        // 8 連通方向（與 ConnectedComponentEngine 一致）
        ReadOnlySpan<int> dx8 = [1, -1, 0, 0, 1, 1, -1, -1];
        ReadOnlySpan<int> dy8 = [0, 0, 1, -1, 1, -1, 1, -1];

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int startIdx = y * width + x;
                byte classId = labelMask[startIdx];
                if (classId == 0 || visited[startIdx])
                    continue;

                compPixels.Clear();
                visited[startIdx] = true;
                queue.Enqueue(startIdx);

                int minX = x, maxX = x, minY = y, maxY = y;
                while (queue.Count > 0)
                {
                    int cur = queue.Dequeue();
                    int cx = cur % width;
                    int cy = cur / width;
                    compPixels.Add((cx, cy));
                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;

                    for (int k = 0; k < 8; k++)
                    {
                        int nx = cx + dx8[k];
                        int ny = cy + dy8[k];
                        if ((uint)nx >= (uint)width || (uint)ny >= (uint)height)
                            continue;
                        int nIdx = ny * width + nx;
                        if (visited[nIdx] || labelMask[nIdx] != classId)
                            continue;
                        visited[nIdx] = true;
                        queue.Enqueue(nIdx);
                    }
                }

                results.Add(TraceSingleComponent(
                    classId,
                    compPixels,
                    width,
                    height,
                    minX,
                    minY,
                    maxX,
                    maxY,
                    minPolygonIoU));
            }
        }

        return results;
    }

    /// <summary>從單一二值遮罩萃取所有 8 連通區域。</summary>
    public static List<MaskComponentSegmentation> TraceBinaryMask(
        ReadOnlySpan<bool> binaryMask,
        int width,
        int height,
        byte classId = 1,
        double minPolygonIoU = DefaultMinPolygonIoU)
    {
        var bytes = new byte[width * height];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = binaryMask[i] ? classId : (byte)0;
        return TraceLabelMask(bytes, width, height, minPolygonIoU);
    }

    private static MaskComponentSegmentation TraceSingleComponent(
        byte classId,
        List<(int X, int Y)> pixels,
        int fullWidth,
        int fullHeight,
        int minX,
        int minY,
        int maxX,
        int maxY,
        double minPolygonIoU)
    {
        int bw = maxX - minX + 1;
        int bh = maxY - minY + 1;
        var localMask = new bool[bw * bh];
        foreach (var (px, py) in pixels)
            localMask[(py - minY) * bw + (px - minX)] = true;

        var loops = TraceGridBoundaryLoops(localMask, bw, bh, minX, minY);
        var outerPolys = new List<double[]>();
        var holePolys = new List<double[]>();

        foreach (var loop in loops)
        {
            var simplified = RemoveCollinearVertices(loop);
            if (simplified.Count < 3)
                continue;

            double signedArea2 = ComputeSignedArea2(simplified);
            var flat = new double[simplified.Count * 2];
            for (int i = 0; i < simplified.Count; i++)
            {
                flat[i * 2] = simplified[i].X;
                flat[i * 2 + 1] = simplified[i].Y;
            }

            // 影像座標 +Y 向下：順時針外輪廓 signedArea2 > 0，逆時針孔洞 signedArea2 < 0
            if (signedArea2 >= 0)
                outerPolys.Add(flat);
            else
                holePolys.Add(flat);
        }

        // 以 pycocotools 語意（多邊形聯集）反柵格化外輪廓並計算 IoU
        var rasterized = RasterizePolygonsUnion(outerPolys, bw, bh, minX, minY);
        double polyIoU = ComputeBinaryIoU(localMask, rasterized);

        // pycocotools 對 list[polygon] 做聯集而非 XOR，因此有孔洞或反柵格化 IoU 不足時改用精確 COCO RLE
        bool needRle = holePolys.Count > 0 || outerPolys.Count == 0 || polyIoU < minPolygonIoU;
        CocoUncompressedRle? rle = null;
        if (needRle)
        {
            rle = EncodeUncompressedRle(pixels, fullWidth, fullHeight);
        }

        return new MaskComponentSegmentation
        {
            ClassId = classId,
            PixelArea = pixels.Count,
            BboxX = minX,
            BboxY = minY,
            BboxWidth = bw,
            BboxHeight = bh,
            OuterPolygons = outerPolys,
            HolePolygons = holePolys,
            UseRleFallback = needRle,
            Rle = rle,
            VerifiedIoU = needRle ? 1.0 : polyIoU
        };
    }

    /// <summary>
    /// 在 (bw+1)x(bh+1) 像素角點格線上建立前景／背景有向邊，並沿右轉規則串接成不自交封閉迴圈。
    /// </summary>
    private static List<List<(int X, int Y)>> TraceGridBoundaryLoops(
        bool[] localMask,
        int bw,
        int bh,
        int offsetX,
        int offsetY)
    {
        // 方向編號：0=右(+1,0), 1=下(0,+1), 2=左(-1,0), 3=上(0,-1)
        // 每條邊都保持前景在「右側」
        int stride = bw + 1;
        var outEdges = new Dictionary<int, List<(int ToX, int ToY, int Dir)>>();

        void AddEdge(int x0, int y0, int x1, int y1, int dir)
        {
            int key = y0 * stride + x0;
            if (!outEdges.TryGetValue(key, out var list))
            {
                list = new List<(int, int, int)>(2);
                outEdges[key] = list;
            }
            list.Add((x1, y1, dir));
        }

        for (int y = 0; y < bh; y++)
        {
            for (int x = 0; x < bw; x++)
            {
                if (!localMask[y * bw + x])
                    continue;

                // 上鄰為背景 -> 上邊向右
                if (y == 0 || !localMask[(y - 1) * bw + x])
                    AddEdge(x, y, x + 1, y, 0);
                // 右鄰為背景 -> 右邊向下
                if (x == bw - 1 || !localMask[y * bw + (x + 1)])
                    AddEdge(x + 1, y, x + 1, y + 1, 1);
                // 下鄰為背景 -> 下邊向左
                if (y == bh - 1 || !localMask[(y + 1) * bw + x])
                    AddEdge(x + 1, y + 1, x, y + 1, 2);
                // 左鄰為背景 -> 左邊向上
                if (x == 0 || !localMask[y * bw + (x - 1)])
                    AddEdge(x, y + 1, x, y, 3);
            }
        }

        var loops = new List<List<(int X, int Y)>>();
        var startKeys = outEdges.Keys.OrderBy(k => k).ToList();

        foreach (int startKey in startKeys)
        {
            while (outEdges.TryGetValue(startKey, out var startList) && startList.Count > 0)
            {
                var first = startList[0];
                startList.RemoveAt(0);

                int sx = startKey % stride;
                int sy = startKey / stride;
                var loop = new List<(int X, int Y)> { (sx + offsetX, sy + offsetY) };

                int cx = first.ToX;
                int cy = first.ToY;
                int inDir = first.Dir;

                while (cx != sx || cy != sy)
                {
                    loop.Add((cx + offsetX, cy + offsetY));
                    int curKey = cy * stride + cx;
                    var candidates = outEdges[curKey];

                    // 若遇到對角相接點（out-degree == 2），優先選擇右轉（(inDir + 1) & 3），確保迴圈不自交
                    int pickIdx = 0;
                    if (candidates.Count > 1)
                    {
                        int rightTurnDir = (inDir + 1) & 3;
                        for (int i = 0; i < candidates.Count; i++)
                        {
                            if (candidates[i].Dir == rightTurnDir)
                            {
                                pickIdx = i;
                                break;
                            }
                        }
                    }

                    var next = candidates[pickIdx];
                    candidates.RemoveAt(pickIdx);
                    cx = next.ToX;
                    cy = next.ToY;
                    inDir = next.Dir;
                }

                loops.Add(loop);
            }
        }

        return loops;
    }

    /// <summary>僅移除嚴格共線的中間點（零幾何誤差，像素完全不失真）。</summary>
    private static List<(int X, int Y)> RemoveCollinearVertices(List<(int X, int Y)> loop)
    {
        if (loop.Count <= 3)
            return loop;

        var result = new List<(int X, int Y)>(loop.Count);
        int n = loop.Count;
        for (int i = 0; i < n; i++)
        {
            var prev = loop[(i - 1 + n) % n];
            var curr = loop[i];
            var next = loop[(i + 1) % n];
            long cross = (long)(curr.X - prev.X) * (next.Y - curr.Y) - (long)(curr.Y - prev.Y) * (next.X - curr.X);
            if (cross != 0)
                result.Add(curr);
        }

        return result;
    }

    /// <summary>鞋帶公式計算 2 倍有號面積（+Y 向下時順時針 > 0，逆時針 < 0）。</summary>
    private static double ComputeSignedArea2(List<(int X, int Y)> poly)
    {
        double sum = 0;
        int n = poly.Count;
        for (int i = 0; i < n; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % n];
            sum += (double)a.X * b.Y - (double)b.X * a.Y;
        }
        return sum;
    }

    /// <summary>
    /// 以像素中心點 (x + 0.5, y + 0.5) 反柵格化多邊形聯集，供保真驗證使用。
    /// </summary>
    public static bool[] RasterizePolygonsUnion(
        IReadOnlyList<double[]> polygons,
        int width,
        int height,
        int offsetX = 0,
        int offsetY = 0)
    {
        var mask = new bool[width * height];
        if (polygons.Count == 0 || width <= 0 || height <= 0)
            return mask;

        foreach (var poly in polygons)
        {
            int n = poly.Length / 2;
            if (n < 3)
                continue;

            for (int y = 0; y < height; y++)
            {
                double py = y + offsetY + 0.5;
                for (int x = 0; x < width; x++)
                {
                    int idx = y * width + x;
                    if (mask[idx])
                        continue;

                    double px = x + offsetX + 0.5;
                    if (PointInPolygon(px, py, poly, n))
                        mask[idx] = true;
                }
            }
        }

        return mask;
    }

    private static bool PointInPolygon(double px, double py, double[] poly, int n)
    {
        bool inside = false;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            double xi = poly[i * 2], yi = poly[i * 2 + 1];
            double xj = poly[j * 2], yj = poly[j * 2 + 1];

            bool intersect = ((yi > py) != (yj > py))
                && (px < (xj - xi) * (py - yi) / (yj - yi) + xi);
            if (intersect)
                inside = !inside;
        }
        return inside;
    }

    /// <summary>計算兩個等長二值遮罩的 IoU。</summary>
    public static double ComputeBinaryIoU(ReadOnlySpan<bool> a, ReadOnlySpan<bool> b)
    {
        int len = Math.Min(a.Length, b.Length);
        int inter = 0, union = 0;
        for (int i = 0; i < len; i++)
        {
            if (a[i] && b[i]) inter++;
            if (a[i] || b[i]) union++;
        }
        return union == 0 ? 1.0 : (double)inter / union;
    }

    /// <summary>
    /// 編碼為 COCO 未壓縮 RLE（欄優先／Fortran order，從 0 的游程長度開始）。
    /// </summary>
    public static CocoUncompressedRle EncodeUncompressedRle(
        IReadOnlyList<(int X, int Y)> pixels,
        int width,
        int height)
    {
        // 轉成欄優先索引 idx = x * height + y，排序後做游程編碼
        var colIndices = new int[pixels.Count];
        for (int i = 0; i < pixels.Count; i++)
            colIndices[i] = pixels[i].X * height + pixels[i].Y;
        Array.Sort(colIndices);

        int total = width * height;
        var counts = new List<int>();
        int pos = 0;
        int iIdx = 0;

        while (iIdx < colIndices.Length)
        {
            int start = colIndices[iIdx];
            // 前方背景 0 的數量（若是緊接在前一段之後不會發生，因為連續 1 會被合併）
            counts.Add(start - pos);

            int end = start;
            while (iIdx + 1 < colIndices.Length && colIndices[iIdx + 1] == end + 1)
            {
                iIdx++;
                end = colIndices[iIdx];
            }

            int runOnes = end - start + 1;
            counts.Add(runOnes);
            pos = end + 1;
            iIdx++;
        }

        if (pos < total || counts.Count == 0)
            counts.Add(total - pos);

        return new CocoUncompressedRle
        {
            Size = [height, width],
            Counts = counts.ToArray()
        };
    }

    /// <summary>解碼 COCO 未壓縮 RLE 為列優先二值遮罩，供測試驗證精確度使用。</summary>
    public static bool[] DecodeUncompressedRle(CocoUncompressedRle rle)
    {
        if (rle.Size.Length < 2)
            throw new ArgumentException("RLE Size 必須包含 [height, width]。", nameof(rle));
        int height = rle.Size[0];
        int width = rle.Size[1];
        var mask = new bool[width * height];

        int colPos = 0;
        bool val = false;
        foreach (int run in rle.Counts)
        {
            if (val)
            {
                for (int k = 0; k < run; k++)
                {
                    int idx = colPos + k;
                    int x = idx / height;
                    int y = idx % height;
                    if ((uint)x < (uint)width && (uint)y < (uint)height)
                        mask[y * width + x] = true;
                }
            }
            colPos += run;
            val = !val;
        }

        return mask;
    }
}
