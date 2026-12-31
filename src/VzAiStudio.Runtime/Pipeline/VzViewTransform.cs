namespace VzAiStudio.Runtime.Pipeline
{
    /// <summary>
    /// 裁切視圖到原圖的座標轉換（可疊加多層仿射）。座標以像素邊緣為準：(0,0) 是左上角，像素 (i,j) 的中心是 (i+0.5, j+0.5)。
    /// </summary>
    public sealed class VzViewTransform
    {
        // 原圖 = [A B; C D] * 視圖 + (Tx, Ty)
        private readonly double _a, _b, _c, _d, _tx, _ty;

        private VzViewTransform(int width, int height, double a, double b, double c, double d, double tx, double ty, double angle)
        {
            Width = width; Height = height;
            _a = a; _b = b; _c = c; _d = d; _tx = tx; _ty = ty;
            AngleDeg = angle;
            IsAxisAligned = Math.Abs(a - 1) < 1e-9 && Math.Abs(d - 1) < 1e-9 && Math.Abs(b) < 1e-9 && Math.Abs(c) < 1e-9
                && Math.Abs(tx - Math.Round(tx)) < 1e-6 && Math.Abs(ty - Math.Round(ty)) < 1e-6;
        }

        public int Width { get; }
        public int Height { get; }
        public double AngleDeg { get; }
        /// <summary>true 表示只有整數平移。</summary>
        public bool IsAxisAligned { get; }
        internal int OffsetX => (int)Math.Round(_tx);
        internal int OffsetY => (int)Math.Round(_ty);

        /// <summary>整張原圖。</summary>
        public static VzViewTransform Identity(int width, int height) => new VzViewTransform(width, height, 1, 0, 0, 1, 0, 0, 0);

        /// <summary>在此視圖內再取一個平移子視圖。</summary>
        public VzViewTransform Translate(int x, int y, int width, int height)
        {
            ToOriginal(x, y, out double ox, out double oy);
            return new VzViewTransform(width, height, _a, _b, _c, _d, ox, oy, AngleDeg);
        }

        /// <summary>在此視圖內以 (cx, cy) 為中心、旋轉 angleDeg 度取子視圖。</summary>
        public VzViewTransform Child(double cx, double cy, int width, int height, double angleDeg)
        {
            double rad = angleDeg * Math.PI / 180.0;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            double lx = cx - (width * 0.5 * cos - height * 0.5 * sin);
            double ly = cy - (width * 0.5 * sin + height * 0.5 * cos);
            ToOriginal(lx, ly, out double ox, out double oy);
            return new VzViewTransform(width, height,
                _a * cos + _b * sin, -_a * sin + _b * cos,
                _c * cos + _d * sin, -_c * sin + _d * cos,
                ox, oy, AngleDeg + angleDeg);
        }

        public void ToOriginal(double x, double y, out double ox, out double oy)
        {
            ox = _a * x + _b * y + _tx;
            oy = _c * x + _d * y + _ty;
        }

        public void ToView(double ox, double oy, out double x, out double y)
        {
            double dx = ox - _tx, dy = oy - _ty;
            double det = _a * _d - _b * _c;
            x = (_d * dx - _b * dy) / det;
            y = (-_c * dx + _a * dy) / det;
        }

        /// <summary>把視圖內的矩形換成原圖上的軸對齊整數外框，並限制在原圖範圍內。</summary>
        public VzRect MapRect(double x, double y, double width, double height, int imageWidth, int imageHeight)
        {
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            for (int i = 0; i < 4; i++)
            {
                ToOriginal(x + ((i & 1) == 0 ? 0 : width), y + ((i & 2) == 0 ? 0 : height), out double ox, out double oy);
                if (ox < minX) minX = ox;
                if (ox > maxX) maxX = ox;
                if (oy < minY) minY = oy;
                if (oy > maxY) maxY = oy;
            }
            return Enclose(minX, minY, maxX, maxY, imageWidth, imageHeight);
        }

        internal static VzRect Enclose(double minX, double minY, double maxX, double maxY, int imageWidth, int imageHeight)
        {
            int x0 = Math.Max(0, Math.Min(imageWidth - 1, (int)Math.Floor(minX + 1e-6)));
            int y0 = Math.Max(0, Math.Min(imageHeight - 1, (int)Math.Floor(minY + 1e-6)));
            int x1 = Math.Max(x0 + 1, Math.Min(imageWidth, (int)Math.Ceiling(maxX - 1e-6)));
            int y1 = Math.Max(y0 + 1, Math.Min(imageHeight, (int)Math.Ceiling(maxY - 1e-6)));
            return new VzRect(x0, y0, x1 - x0, y1 - y0);
        }
    }

    /// <summary>影像緩衝運算：裁切、灰階轉換。灰階影像全程維持 1 通道。</summary>
    internal static class VzImageOps
    {
        /// <summary>緊密排列且不再複製的視圖。</summary>
        internal sealed class Frame
        {
            public Frame(int w, int h, int c, byte[] data) { Width = w; Height = h; Channels = c; Data = data; }
            public readonly int Width, Height, Channels;
            public readonly byte[] Data;
            private byte[]? _gray, _rgb;

            public byte[] Gray()
            {
                if (Channels == 1) return Data;
                if (_gray != null) return _gray;
                int n = Width * Height;
                var g = VzInferBufferPool.RentBytes(n);
                for (int i = 0, p = 0; i < n; i++, p += 3)
                    g[i] = (byte)((Data[p] * 77 + Data[p + 1] * 150 + Data[p + 2] * 29) >> 8);
                return _gray = g;
            }

            public byte[] Rgb()
            {
                if (Channels == 3) return Data;
                if (_rgb != null) return _rgb;
                var r = VzInferBufferPool.RentBytes(checked(Width * Height * 3));
                for (int i = 0, p = 0; i < Width * Height; i++, p += 3)
                    r[p] = r[p + 1] = r[p + 2] = Data[i];
                return _rgb = r;
            }
        }

        internal static Frame FromImage(VzCameraImage img) => new Frame(img.Width, img.Height, img.Channels, img.Pixels);

        internal static VzCameraImage ToImage(Frame f) => new VzCameraImage(f.Width, f.Height, f.Channels, f.Data);

        /// <summary>從原圖取出 transform 所描述的視圖；超出原圖的部分補 0。</summary>
        internal static Frame Extract(Frame src, VzViewTransform t) => Extract(src, t, null);

        internal static Frame Extract(Frame src, VzViewTransform t, System.Func<int, byte[]>? rent)
        {
            int w = t.Width, h = t.Height, c = src.Channels;
            if (t.IsAxisAligned)
            {
                int ox = t.OffsetX, oy = t.OffsetY;
                if (ox == 0 && oy == 0 && w == src.Width && h == src.Height) return src;
                int need = checked(w * h * c);
                var dst = rent != null ? rent(need) : new byte[need];
                if (rent != null) System.Array.Clear(dst, 0, need);
                int x0 = Math.Max(0, -ox), x1 = Math.Min(w, src.Width - ox);
                if (x1 > x0)
                    for (int y = Math.Max(0, -oy); y < h && y + oy < src.Height; y++)
                        Buffer.BlockCopy(src.Data, ((y + oy) * src.Width + x0 + ox) * c, dst, (y * w + x0) * c, (x1 - x0) * c);
                return new Frame(w, h, c, dst);
            }

            // 與工作站 ViewImageCropper 相同的雙線性取樣。
            int outNeed = checked(w * h * c);
            var outBuf = rent != null ? rent(outNeed) : new byte[outNeed];
            if (outBuf.Length > outNeed) System.Array.Clear(outBuf, 0, outNeed);
            else if (rent != null) System.Array.Clear(outBuf, 0, outNeed);
            int sw = src.Width, sh = src.Height;
            var s = src.Data;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    t.ToOriginal(x + 0.5, y + 0.5, out double fx, out double fy);
                    double sx = fx - 0.5, sy = fy - 0.5;
                    if (sx < -0.5 || sy < -0.5 || sx > sw - 0.5 || sy > sh - 0.5) continue;
                    sx = sx < 0 ? 0 : sx > sw - 1 ? sw - 1 : sx;
                    sy = sy < 0 ? 0 : sy > sh - 1 ? sh - 1 : sy;
                    int ix = (int)sx, iy = (int)sy;
                    int jx = Math.Min(ix + 1, sw - 1), jy = Math.Min(iy + 1, sh - 1);
                    double ax = sx - ix, ay = sy - iy;
                    int i00 = (iy * sw + ix) * c, i10 = (iy * sw + jx) * c, i01 = (jy * sw + ix) * c, i11 = (jy * sw + jx) * c;
                    int di = (y * w + x) * c;
                    double w00 = (1 - ax) * (1 - ay), w10 = ax * (1 - ay), w01 = (1 - ax) * ay, w11 = ax * ay;
                    if (c == 1)
                    {
                        double v = s[i00] * w00 + s[i10] * w10 + s[i01] * w01 + s[i11] * w11;
                        outBuf[di] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(v)));
                    }
                    else
                    {
                        for (int k = 0; k < c; k++)
                        {
                            double v = s[i00 + k] * w00 + s[i10 + k] * w10 + s[i01 + k] * w01 + s[i11 + k] * w11;
                            outBuf[di + k] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(v)));
                        }
                    }
                }
            return new Frame(w, h, c, outBuf);
        }
    }
}
