using VzAiStudio.Runtime.Shared.Pipeline;

namespace VzAiStudio.Runtime.Pipeline
{
    /// <summary>交給共用裁切規劃器的一個上游區塊（座標相對於該區塊所在視圖）。</summary>
    public sealed class VzComponent
    {
        public int ClassId { get; set; }
        public int MinX { get; set; }
        public int MinY { get; set; }
        /// <summary>右邊界（含）。</summary>
        public int MaxX { get; set; }
        /// <summary>下邊界（含）。</summary>
        public int MaxY { get; set; }
        public int Area { get; set; }
        /// <summary>區塊像素索引（y * 視圖寬 + x）；沒有像素遮罩（例如檢測框）時為 null。</summary>
        public IReadOnlyList<int>? Pixels { get; set; }
    }

    /// <summary>規劃好的一個裁切視圖。</summary>
    public sealed class VzPlannedCrop
    {
        /// <summary>對應輸入清單中的位置。</summary>
        public int ComponentIndex { get; internal set; }
        /// <summary>在來源視圖內的中心。</summary>
        public double CenterX { get; internal set; }
        public double CenterY { get; internal set; }
        public int Width { get; internal set; }
        public int Height { get; internal set; }
        /// <summary>相對來源視圖的旋轉角度。</summary>
        public double AngleDeg { get; internal set; }
        /// <summary>此裁切視圖到原圖的轉換。</summary>
        public VzViewTransform Transform { get; internal set; } = VzViewTransform.Identity(1, 1);
    }

    /// <summary>
    /// 工作站與產線 SDK 共用的動態裁切規劃：挑選上游區塊並算出每個區塊的裁切視圖。
    /// 兩邊都只呼叫這裡，裁切結果才會一致。
    /// </summary>
    public static class VzCropPlanner
    {
        public const int MaxCropSide = 8192;

        public static List<VzPlannedCrop> Plan(VzViewTransform source, IReadOnlyList<VzComponent> components, VzCropSpec? spec, VzFlowStageConfig? config)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (components == null) throw new ArgumentNullException(nameof(components));
            int pad = Math.Max(0, config?.CropPadding ?? 0);
            int minArea = Math.Max(1, config?.MinComponentArea ?? 1);
            bool deskew = config?.EnableRotationDeskew ?? false;
            int fixedW = config?.FixedCropWidth ?? 0, fixedH = config?.FixedCropHeight ?? 0;
            var classes = spec?.ClassIds;

            var chosen = new List<int>();
            for (int i = 0; i < components.Count; i++)
            {
                var c = components[i];
                if (c.Area < minArea) continue;
                if (classes != null && classes.Count > 0 && !classes.Contains(c.ClassId)) continue;
                chosen.Add(i);
            }
            int limit = config?.LargestComponentOnly == true ? 1 : (config?.MaxComponents ?? 0);
            if (limit > 0 && chosen.Count > limit)
                chosen = chosen.OrderByDescending(i => components[i].Area).ThenBy(i => i).Take(limit).OrderBy(i => i).ToList();

            var result = new List<VzPlannedCrop>(chosen.Count);
            foreach (int i in chosen)
            {
                var c = components[i];
                VzPlannedCrop plan;
                if (deskew && c.Pixels != null && c.Pixels.Count > 1)
                {
                    var r = CropMaskGeometry.MinAreaRect(RowExtremes(c.Pixels, source.Width, c.MinY, c.MaxY));
                    int w = Side(fixedW > 0 ? fixedW : (int)Math.Ceiling(r.Width - 1e-6) + 2 * pad);
                    int h = Side(fixedH > 0 ? fixedH : (int)Math.Ceiling(r.Height - 1e-6) + 2 * pad);
                    double angle = Math.Abs(r.AngleDeg) < 1e-6 ? 0 : r.AngleDeg;
                    plan = Make(source, r.CenterX, r.CenterY, w, h, angle);
                    if (angle == 0)
                        plan = Make(source, Math.Round(r.CenterX - w / 2.0) + w / 2.0, Math.Round(r.CenterY - h / 2.0) + h / 2.0, w, h, 0);
                }
                else
                {
                    Axis(c.MinX, c.MaxX + 1, pad, fixedW, source.Width, out int x, out int w);
                    Axis(c.MinY, c.MaxY + 1, pad, fixedH, source.Height, out int y, out int h);
                    plan = Make(source, x + w / 2.0, y + h / 2.0, w, h, 0);
                }
                plan.ComponentIndex = i;
                result.Add(plan);
            }
            return result;
        }

        /// <summary>建立裁切視圖；只供規劃器與固定視圖使用。</summary>
        public static VzPlannedCrop Make(VzViewTransform source, double cx, double cy, int width, int height, double angleDeg)
        {
            width = Side(width); height = Side(height);
            return new VzPlannedCrop
            {
                CenterX = cx, CenterY = cy, Width = width, Height = height, AngleDeg = angleDeg,
                Transform = source.Child(cx, cy, width, height, angleDeg)
            };
        }

        /// <summary>從原圖取出指定視圖的像素（與 SDK 內部相同的取樣）。</summary>
        public static byte[] Extract(byte[] pixels, int width, int height, int channels, VzViewTransform transform) =>
            VzImageOps.Extract(new VzImageOps.Frame(width, height, channels, pixels), transform).Data;

        private static int Side(int v) => Math.Max(1, Math.Min(MaxCropSide, v));

        // 單一軸：外擴餘量後限制在來源範圍內；指定固定長度時以中心對齊並盡量平移回範圍內。
        private static void Axis(int lo, int hi, int pad, int fixedSize, int limit, out int start, out int size)
        {
            if (fixedSize > 0)
            {
                size = Side(fixedSize);
                start = (int)Math.Floor((lo + hi) / 2.0 - size / 2.0 + 0.5);
                if (size <= limit) start = Math.Max(0, Math.Min(limit - size, start));
                return;
            }
            start = Math.Max(0, Math.Min(limit - 1, lo - pad));
            int end = Math.Max(start + 1, Math.Min(limit, hi + pad));
            size = Side(end - start);
        }

        // 每列只取最左與最右像素就能得到相同凸包，大幅省下計算。
        private static List<CropPoint> RowExtremes(IReadOnlyList<int> pixels, int width, int minY, int maxY)
        {
            int rows = maxY - minY + 1;
            var left = new int[rows]; var right = new int[rows];
            for (int r = 0; r < rows; r++) { left[r] = int.MaxValue; right[r] = -1; }
            for (int k = 0; k < pixels.Count; k++)
            {
                int y = pixels[k] / width, x = pixels[k] - y * width, r = y - minY;
                if (x < left[r]) left[r] = x;
                if (x > right[r]) right[r] = x;
            }
            var pts = new List<CropPoint>(rows * 2);
            for (int r = 0; r < rows; r++)
            {
                if (right[r] < 0) continue;
                pts.Add(new CropPoint(left[r], r + minY));
                if (right[r] != left[r]) pts.Add(new CropPoint(right[r], r + minY));
            }
            return pts;
        }
    }
}
