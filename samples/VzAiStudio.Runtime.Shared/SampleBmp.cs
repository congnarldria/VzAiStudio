using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using VzAiStudio.Runtime;

namespace VzAiStudio.RuntimeSamples
{
    /// <summary>把 BMP／一般圖檔轉成 VzCameraImage。灰階保持 1 通道，彩色轉 RGB，並把 BMP 列距交給 SDK 去除補位。</summary>
    internal static class SampleBmp
    {
        public static VzCameraImage Load(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new FileNotFoundException("找不到影像檔。", path);

            using (var bmp = new Bitmap(path))
            {
                bool gray = IsGray(bmp);
                var data = bmp.LockBits(
                    new Rectangle(0, 0, bmp.Width, bmp.Height),
                    ImageLockMode.ReadOnly,
                    gray ? PixelFormat.Format8bppIndexed : PixelFormat.Format24bppRgb);
                try
                {
                    int stride = Math.Abs(data.Stride);
                    var buf = new byte[stride * bmp.Height];
                    if (data.Stride < 0)
                    {
                        for (int y = 0; y < bmp.Height; y++)
                        {
                            IntPtr row = IntPtr.Add(data.Scan0, (bmp.Height - 1 - y) * data.Stride);
                            Marshal.Copy(row, buf, y * stride, stride);
                        }
                    }
                    else
                    {
                        Marshal.Copy(data.Scan0, buf, 0, buf.Length);
                    }

                    if (gray)
                    {
                        var pal = bmp.Palette.Entries;
                        for (int i = 0; i < buf.Length; i++)
                            buf[i] = pal[buf[i]].R;
                        return new VzCameraImage(bmp.Width, bmp.Height, 1, buf, stride);
                    }

                    for (int y = 0; y < bmp.Height; y++)
                    {
                        for (int x = 0, i = y * stride; x < bmp.Width; x++, i += 3)
                        {
                            byte b = buf[i];
                            buf[i] = buf[i + 2];
                            buf[i + 2] = b;
                        }
                    }

                    return new VzCameraImage(bmp.Width, bmp.Height, 3, buf, stride);
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
            }
        }

        public static Bitmap ToBitmap(VzCameraImage image)
        {
            var bmp = new Bitmap(image.Width, image.Height, PixelFormat.Format24bppRgb);
            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            try
            {
                var buf = new byte[data.Stride * bmp.Height];
                for (int y = 0; y < image.Height; y++)
                {
                    for (int x = 0; x < image.Width; x++)
                    {
                        int src = (y * image.Width + x) * image.Channels;
                        int dst = y * data.Stride + x * 3;
                        if (image.Channels == 1)
                        {
                            byte v = image.Pixels[src];
                            buf[dst] = v;
                            buf[dst + 1] = v;
                            buf[dst + 2] = v;
                        }
                        else
                        {
                            buf[dst] = image.Pixels[src + 2];
                            buf[dst + 1] = image.Pixels[src + 1];
                            buf[dst + 2] = image.Pixels[src];
                        }
                    }
                }

                Marshal.Copy(buf, 0, data.Scan0, buf.Length);
            }
            finally
            {
                bmp.UnlockBits(data);
            }

            return bmp;
        }

        public static void DrawBoxes(Bitmap bmp, VzInspectionResult result)
        {
            using (var g = Graphics.FromImage(bmp))
            using (var pen = new Pen(Color.Lime, 2))
            {
                foreach (var inst in result.Instances)
                    DrawRect(g, pen, inst.Rect);
                foreach (var defect in result.Defects)
                    DrawRect(g, pen, defect.Rect);
            }
        }

        private static void DrawRect(Graphics g, Pen pen, VzRect r)
        {
            if (r.Width <= 0 || r.Height <= 0)
                return;
            g.DrawRectangle(pen, r.X, r.Y, Math.Max(1, r.Width - 1), Math.Max(1, r.Height - 1));
        }

        private static bool IsGray(Bitmap bmp)
        {
            if (bmp.PixelFormat != PixelFormat.Format8bppIndexed)
                return false;
            foreach (var c in bmp.Palette.Entries)
            {
                if (c.R != c.G || c.G != c.B)
                    return false;
            }

            return true;
        }
    }
}
