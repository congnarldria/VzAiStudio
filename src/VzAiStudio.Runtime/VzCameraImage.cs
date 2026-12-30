using System;
using System.Runtime.InteropServices;

namespace VzAiStudio.Runtime
{
    /// <summary>
    /// 產線相機記憶體影像。支援 1 通道灰階與 3 通道 RGB；
    /// 內建零複製緊密檢查，並自動處理 BMP／GDI+ Bitmap.LockBits 非 4 倍數寬度之 4-byte Stride 對齊填充。
    /// </summary>
    public sealed class VzCameraImage
    {
        /// <summary>
        /// 以位元組陣列建立影像。
        /// stride 為 0 時預設緊密排列（width × channels）；
        /// 若緩衝長度剛好等於 4-byte 對齊列長 × height（例如 BMP 或 LockBits），會自動去 Padding 避免斜切錯位。
        /// </summary>
        public VzCameraImage(int width, int height, int channels, byte[] pixels, int stride = 0)
        {
            if (width <= 0 || height <= 0)
                throw new VzRuntimeException("影像寬高必須大於 0。", VzRuntimeErrorCode.InvalidImage);
            if (channels != 1 && channels != 3)
                throw new VzRuntimeException("影像通道數僅支援 1（灰階）或 3（RGB）。", VzRuntimeErrorCode.InvalidImage);
            if (pixels == null)
                throw new ArgumentNullException(nameof(pixels));
            if (stride < 0)
                throw new VzRuntimeException($"影像 stride 不可為負數（實際為 {stride}）。", VzRuntimeErrorCode.InvalidImage);

            int tightRow = checked(width * channels);
            int aligned4Row = checked((tightRow + 3) & ~3);
            long tightTotal = (long)tightRow * height;
            long aligned4Total = (long)aligned4Row * height;

            int rowBytes;
            bool stripPadding;

            if (stride > 0)
            {
                if (stride < tightRow)
                    throw new VzRuntimeException($"影像 stride（{stride}）小於每列最小位元組數（{tightRow}）。", VzRuntimeErrorCode.InvalidImage);
                long needed = (long)stride * (height - 1) + tightRow;
                if (pixels.Length < needed)
                    throw new VzRuntimeException($"影像緩衝長度不足：依 stride={stride} 至少需 {needed} 位元組，實際僅 {pixels.Length} 位元組。", VzRuntimeErrorCode.InvalidImage);
                rowBytes = stride;
                stripPadding = stride > tightRow || pixels.Length != tightTotal;
            }
            else if (pixels.Length == tightTotal)
            {
                // 緊密排列：零複製直接使用原緩衝。
                rowBytes = tightRow;
                stripPadding = false;
            }
            else if (aligned4Row > tightRow && pixels.Length == aligned4Total)
            {
                // 自動偵測 BMP／GDI+ 4-byte 對齊列距並逐列去除尾端填充。
                rowBytes = aligned4Row;
                stripPadding = true;
            }
            else
            {
                string expected = aligned4Row > tightRow
                    ? $"緊密長度 {tightTotal} 或 4-byte 對齊長度 {aligned4Total}"
                    : $"緊密長度 {tightTotal}";
                throw new VzRuntimeException(
                    $"影像緩衝長度（{pixels.Length}）與尺寸 {width}×{height}×{channels} 不符（預期 {expected}；自訂列距請傳入 stride）。",
                    VzRuntimeErrorCode.InvalidImage);
            }

            Width = width;
            Height = height;
            Channels = channels;
            Stride = tightRow;
            SourceStride = rowBytes;
            HadRowPaddingStripped = stripPadding;

            if (!stripPadding)
            {
                Pixels = pixels;
            }
            else
            {
                var packed = new byte[checked(tightRow * height)];
                for (int y = 0; y < height; y++)
                    Buffer.BlockCopy(pixels, y * rowBytes, packed, y * tightRow, tightRow);
                Pixels = packed;
            }
        }

        /// <summary>直接從非受控指標（例如 BitmapData.Scan0、相機 SDK 或 HALCON 指標）建立緊密影像。</summary>
        public static VzCameraImage FromPointer(int width, int height, int channels, IntPtr scan0, int stride = 0)
        {
            if (scan0 == IntPtr.Zero)
                throw new ArgumentNullException(nameof(scan0));
            if (width <= 0 || height <= 0)
                throw new VzRuntimeException("影像寬高必須大於 0。", VzRuntimeErrorCode.InvalidImage);
            if (channels != 1 && channels != 3)
                throw new VzRuntimeException("影像通道數僅支援 1（灰階）或 3（RGB）。", VzRuntimeErrorCode.InvalidImage);

            int tightRow = checked(width * channels);
            int rowBytes = stride > 0 ? stride : tightRow;
            if (rowBytes < tightRow)
                throw new VzRuntimeException($"影像 stride（{rowBytes}）小於每列最小位元組數（{tightRow}）。", VzRuntimeErrorCode.InvalidImage);

            var packed = new byte[checked(tightRow * height)];
            if (rowBytes == tightRow)
            {
                Marshal.Copy(scan0, packed, 0, packed.Length);
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    IntPtr rowPtr = IntPtr.Add(scan0, y * rowBytes);
                    Marshal.Copy(rowPtr, packed, y * tightRow, tightRow);
                }
            }
            return new VzCameraImage(width, height, channels, packed, 0);
        }

        /// <summary>影像寬度（像素）。</summary>
        public int Width { get; }

        /// <summary>影像高度（像素）。</summary>
        public int Height { get; }

        /// <summary>通道數：1（灰階）或 3（RGB）。</summary>
        public int Channels { get; }

        /// <summary>正規化後緊密每列位元組數（Width × Channels）。</summary>
        public int Stride { get; }

        /// <summary>原始輸入緩衝的每列位元組數。</summary>
        public int SourceStride { get; }

        /// <summary>是否曾去除列尾端對齊填充（Padding）。</summary>
        public bool HadRowPaddingStripped { get; }

        /// <summary>緊密排列像素資料（長度＝Width × Height × Channels）。</summary>
        public byte[] Pixels { get; }

        /// <summary>裁切 ROI 子圖並回傳緊密排列的 VzCameraImage。</summary>
        public VzCameraImage CropRoi(int x, int y, int width, int height)
        {
            int rx = Math.Max(0, Math.Min(Width - 1, x));
            int ry = Math.Max(0, Math.Min(Height - 1, y));
            int rw = Math.Max(1, Math.Min(Width - rx, width));
            int rh = Math.Max(1, Math.Min(Height - ry, height));
            if (rx == 0 && ry == 0 && rw == Width && rh == Height)
                return this;

            int dstRow = checked(rw * Channels);
            var buf = new byte[checked(dstRow * rh)];
            for (int row = 0; row < rh; row++)
            {
                int srcOffset = ((ry + row) * Width + rx) * Channels;
                Buffer.BlockCopy(Pixels, srcOffset, buf, row * dstRow, dstRow);
            }
            return new VzCameraImage(rw, rh, Channels, buf, 0);
        }
    }
}
