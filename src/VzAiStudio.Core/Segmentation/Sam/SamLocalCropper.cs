namespace VzAiStudio.Core.Segmentation.Sam;

/// <summary>
/// 微小缺陷的框選局部裁切放大與座標回貼工具。
/// SAM 2 低解析度遮罩為 256×256；針對 5px 紅鏽點或細牙傷，先向外擴框裁切再交給 SAM 推論，
/// 可讓極小缺陷在 256×256 格點上佔據足夠像素，再精準貼回原圖座標。
/// </summary>
public static class SamLocalCropper
{
    /// <summary>判斷此提示框是否應改走局部裁切放大。</summary>
    public static bool ShouldUseLocalCrop(int imageWidth, int imageHeight, MaskRect box, SamCropRefinementOptions? options)
    {
        if (options is null || !options.Enabled)
            return false;
        if (imageWidth <= 0 || imageHeight <= 0 || box.Width <= 0 || box.Height <= 0)
            return false;
        // 原圖本身已不大於最小裁切邊長時不需要再裁
        int minSide = Math.Max(16, options.MinCropSide);
        if (imageWidth <= minSide && imageHeight <= minSide)
            return false;

        double imageArea = (double)imageWidth * imageHeight;
        double boxArea = (double)box.Width * box.Height;
        double areaRatio = imageArea > 0 ? boxArea / imageArea : 1.0;
        int maxBoxSide = Math.Max(box.Width, box.Height);

        bool isSmall = areaRatio <= options.MaxBoxAreaRatio || maxBoxSide <= options.SmallBoxMaxSidePx;
        if (!isSmall)
            return false;

        // 確認裁切後的 ROI 確實小於原圖（避免裁完還是整張圖）
        var crop = ComputeCropRegion(imageWidth, imageHeight, box, options);
        return crop.Width < imageWidth || crop.Height < imageHeight;
    }

    /// <summary>計算向外擴張且夾限於原圖範圍內的局部裁切 ROI。</summary>
    public static MaskRect ComputeCropRegion(int imageWidth, int imageHeight, MaskRect box, SamCropRefinementOptions options)
    {
        var clamped = MaskRect.ClampTo(box.X, box.Y, box.Width, box.Height, imageWidth, imageHeight);
        double expand = Math.Max(0, options.ExpandRatio);
        int padX = (int)Math.Ceiling(clamped.Width * expand);
        int padY = (int)Math.Ceiling(clamped.Height * expand);

        int x0 = clamped.X - padX;
        int y0 = clamped.Y - padY;
        int x1 = clamped.Right + padX;
        int y1 = clamped.Bottom + padY;

        int minSide = Math.Max(16, options.MinCropSide);
        int curW = x1 - x0;
        if (curW < minSide)
        {
            int extra = minSide - curW;
            x0 -= extra / 2;
            x1 += extra - (extra / 2);
        }

        int curH = y1 - y0;
        if (curH < minSide)
        {
            int extra = minSide - curH;
            y0 -= extra / 2;
            y1 += extra - (extra / 2);
        }

        // 若超出邊界則平移回影像內，並最後夾限
        if (x0 < 0) { x1 -= x0; x0 = 0; }
        if (y0 < 0) { y1 -= y0; y0 = 0; }
        if (x1 > imageWidth) { x0 -= (x1 - imageWidth); x1 = imageWidth; }
        if (y1 > imageHeight) { y0 -= (y1 - imageHeight); y1 = imageHeight; }

        x0 = Math.Clamp(x0, 0, Math.Max(0, imageWidth - 1));
        y0 = Math.Clamp(y0, 0, Math.Max(0, imageHeight - 1));
        x1 = Math.Clamp(x1, x0 + 1, imageWidth);
        y1 = Math.Clamp(y1, y0 + 1, imageHeight);

        return new MaskRect(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>從原圖裁出指定 ROI（保留灰階旗標）。</summary>
    public static RgbImageBuffer CropImage(RgbImageBuffer image, MaskRect cropRect)
    {
        ArgumentNullException.ThrowIfNull(image);
        var r = MaskRect.ClampTo(cropRect.X, cropRect.Y, cropRect.Width, cropRect.Height, image.Width, image.Height);
        var dst = new byte[r.Width * r.Height * 3];
        int srcStride = image.Width * 3;
        int dstStride = r.Width * 3;
        for (int y = 0; y < r.Height; y++)
        {
            Buffer.BlockCopy(image.Rgb, (r.Y + y) * srcStride + r.X * 3, dst, y * dstStride, dstStride);
        }

        return new RgbImageBuffer(r.Width, r.Height, dst, image.IsGrayscale);
    }

    /// <summary>將原圖座標的提示框平移為裁切圖內的相對座標。</summary>
    public static MaskRect TranslateBoxToCrop(MaskRect box, MaskRect cropRect)
    {
        int x0 = Math.Clamp(box.X - cropRect.X, 0, Math.Max(0, cropRect.Width - 1));
        int y0 = Math.Clamp(box.Y - cropRect.Y, 0, Math.Max(0, cropRect.Height - 1));
        int x1 = Math.Clamp(box.Right - cropRect.X, x0 + 1, cropRect.Width);
        int y1 = Math.Clamp(box.Bottom - cropRect.Y, y0 + 1, cropRect.Height);
        return new MaskRect(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>將裁切圖內的二值遮罩聯集（OR）貼回原圖大小的目標遮罩。</summary>
    public static void PasteMaskToFullImage(byte[] cropMask, MaskRect cropRect, byte[] fullMask, int fullWidth, int fullHeight)
    {
        ArgumentNullException.ThrowIfNull(cropMask);
        ArgumentNullException.ThrowIfNull(fullMask);
        int copyH = Math.Min(cropRect.Height, Math.Max(0, fullHeight - cropRect.Y));
        int copyW = Math.Min(cropRect.Width, Math.Max(0, fullWidth - cropRect.X));
        for (int y = 0; y < copyH; y++)
        {
            int srcRow = y * cropRect.Width;
            int dstRow = (cropRect.Y + y) * fullWidth + cropRect.X;
            for (int x = 0; x < copyW; x++)
            {
                if (cropMask[srcRow + x] != 0)
                    fullMask[dstRow + x] = 1;
            }
        }
    }
}
