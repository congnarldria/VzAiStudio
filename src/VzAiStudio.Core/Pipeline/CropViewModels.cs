using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Pipeline;

/// <summary>裁切檢視的連通區選取方式。</summary>
public enum CropComponentMode
{
    /// <summary>每個符合類別的連通區各自裁一張小圖。</summary>
    AllComponents = 0,

    /// <summary>只取面積最大的連通區。</summary>
    LargestComponent = 1
}

/// <summary>從上游分割遮罩計算裁切檢視的參數。</summary>
public sealed class SegmentationCropOptions
{
    /// <summary>指定類別名稱。與 <see cref="ClassId"/> 至少填一項；兩者都填時需同時符合。</summary>
    public string? ClassName { get; set; }

    /// <summary>指定類別編號。0 代表背景，預設不裁背景。</summary>
    public int? ClassId { get; set; }

    /// <summary>類別編號對名稱。未提供時以「類別{id}」表示。</summary>
    public Dictionary<int, string> ClassNames { get; set; } = new();

    /// <summary>多連通區或最大連通區。</summary>
    public CropComponentMode ComponentMode { get; set; } = CropComponentMode.AllComponents;

    /// <summary>外接矩形四周外擴像素，可為 0。</summary>
    public int Padding { get; set; }

    /// <summary>
    /// 是否啟用旋轉轉正。預設 false：使用水平／垂直軸對齊外接矩形直接裁切，零旋轉插值、速度最快。
    /// true 時改以最小面積外接矩形（旋轉卡尺）把歪斜工件拉直，並以雙線性插值裁出小圖。
    /// </summary>
    public bool EnableRotationDeskew { get; set; }

    /// <summary>忽略小於此面積的連通區。</summary>
    public int MinComponentArea { get; set; } = 1;

    /// <summary>複製一份參數。</summary>
    public SegmentationCropOptions Clone() => new()
    {
        ClassName = ClassName,
        ClassId = ClassId,
        ClassNames = new Dictionary<int, string>(ClassNames),
        ComponentMode = ComponentMode,
        Padding = Padding,
        EnableRotationDeskew = EnableRotationDeskew,
        MinComponentArea = MinComponentArea
    };
}

/// <summary>單一裁切檢視：小圖、來源連通區與座標反算所需變換。</summary>
public sealed class CropView
{
    /// <summary>檢視識別碼。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>來源類別編號。</summary>
    public int ClassId { get; set; }

    /// <summary>來源類別名稱。</summary>
    public string ClassName { get; set; } = "";

    /// <summary>連通區序號（由 1 起算）。</summary>
    public int ComponentIndex { get; set; }

    /// <summary>連通區面積。</summary>
    public int ComponentArea { get; set; }

    /// <summary>是否使用旋轉轉正。</summary>
    public bool RotationDeskewApplied { get; set; }

    /// <summary>裁切小圖。</summary>
    public RgbImageBuffer Image { get; set; } = null!;

    /// <summary>小圖寬。</summary>
    public int Width => Image.Width;

    /// <summary>小圖高。</summary>
    public int Height => Image.Height;

    /// <summary>小圖 ↔ 原圖的座標變換。</summary>
    public CropViewTransform Transform { get; set; } = null!;
}

/// <summary>
/// 裁切座標變換。軸對齊時僅平移；旋轉轉正時為剛體旋轉加平移。
/// 像素索引對應採與既有視圖裁切相同的像素中心定義。
/// </summary>
public sealed class CropViewTransform
{
    /// <summary>是否為軸對齊裁切。</summary>
    public bool AxisAligned { get; set; } = true;

    /// <summary>軸對齊裁切在原圖的左上 X（可為負，代表超出邊界補黑）。</summary>
    public int OriginX { get; set; }

    /// <summary>軸對齊裁切在原圖的左上 Y。</summary>
    public int OriginY { get; set; }

    /// <summary>小圖寬。</summary>
    public int CropWidth { get; set; }

    /// <summary>小圖高。</summary>
    public int CropHeight { get; set; }

    /// <summary>原圖寬。</summary>
    public int OriginalWidth { get; set; }

    /// <summary>原圖高。</summary>
    public int OriginalHeight { get; set; }

    /// <summary>旋轉矩形中心 X（原圖座標）。</summary>
    public double CenterX { get; set; }

    /// <summary>旋轉矩形中心 Y（原圖座標）。</summary>
    public double CenterY { get; set; }

    /// <summary>旋轉矩形寬。</summary>
    public double RectWidth { get; set; }

    /// <summary>旋轉矩形高。</summary>
    public double RectHeight { get; set; }

    /// <summary>旋轉角（度，逆時針為正）。軸對齊時為 0。</summary>
    public double AngleDeg { get; set; }

    /// <summary>把小圖像素座標反算回原圖。</summary>
    public CropPoint MapCropToOriginal(double cropX, double cropY)
    {
        if (AxisAligned)
            return new CropPoint(cropX + OriginX, cropY + OriginY);

        double rad = AngleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        double lx = (cropX + 0.5) - CropWidth * 0.5;
        double ly = (cropY + 0.5) - CropHeight * 0.5;
        double ox = CenterX + lx * cos - ly * sin - 0.5;
        double oy = CenterY + lx * sin + ly * cos - 0.5;
        return new CropPoint(ox, oy);
    }

    /// <summary>把原圖像素座標映射到小圖。</summary>
    public CropPoint MapOriginalToCrop(double originalX, double originalY)
    {
        if (AxisAligned)
            return new CropPoint(originalX - OriginX, originalY - OriginY);

        double rad = AngleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        double dx = (originalX + 0.5) - CenterX;
        double dy = (originalY + 0.5) - CenterY;
        double lx = dx * cos + dy * sin;
        double ly = -dx * sin + dy * cos;
        double vx = lx + CropWidth * 0.5 - 0.5;
        double vy = ly + CropHeight * 0.5 - 0.5;
        return new CropPoint(vx, vy);
    }
}

/// <summary>裁切／反算用二維點。</summary>
public readonly record struct CropPoint(double X, double Y);

/// <summary>軸對齊外接框。</summary>
public readonly record struct CropBox(double X, double Y, double Width, double Height)
{
    /// <summary>中心 X。</summary>
    public double CenterX => X + Width / 2.0;

    /// <summary>中心 Y。</summary>
    public double CenterY => Y + Height / 2.0;
}

/// <summary>下游在小圖上得到的缺陷，準備反算回原圖。</summary>
public sealed class CropDefectSample
{
    /// <summary>缺陷識別碼。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>類別編號。</summary>
    public int ClassId { get; set; }

    /// <summary>類別名稱。</summary>
    public string ClassName { get; set; } = "";

    /// <summary>分數。</summary>
    public double Score { get; set; }

    /// <summary>小圖座標系外接框。</summary>
    public CropBox Box { get; set; }

    /// <summary>小圖座標系中心。</summary>
    public CropPoint Center { get; set; }

    /// <summary>小圖座標系多邊形輪廓。</summary>
    public List<CropPoint> Contour { get; set; } = new();

    /// <summary>小圖尺寸的類別遮罩，可為 null。</summary>
    public byte[]? Mask { get; set; }

    /// <summary>遮罩寬。</summary>
    public int MaskWidth { get; set; }

    /// <summary>遮罩高。</summary>
    public int MaskHeight { get; set; }
}

/// <summary>已反算回原圖座標系的缺陷。</summary>
public sealed class MappedDefect
{
    /// <summary>缺陷識別碼。</summary>
    public string Id { get; set; } = "";

    /// <summary>來源裁切檢視識別碼。</summary>
    public string CropViewId { get; set; } = "";

    /// <summary>類別編號。</summary>
    public int ClassId { get; set; }

    /// <summary>類別名稱。</summary>
    public string ClassName { get; set; } = "";

    /// <summary>分數。</summary>
    public double Score { get; set; }

    /// <summary>原圖面積（像素）。</summary>
    public double Area { get; set; }

    /// <summary>原圖軸對齊外接框。</summary>
    public CropBox Box { get; set; }

    /// <summary>原圖中心。</summary>
    public CropPoint Center { get; set; }

    /// <summary>原圖輪廓。</summary>
    public List<CropPoint> Contour { get; set; } = new();

    /// <summary>原圖尺寸遮罩，可為 null。</summary>
    public byte[]? OriginalMask { get; set; }
}

/// <summary>上游遮罩中的一個連通區。</summary>
public sealed class MaskComponent
{
    /// <summary>類別編號。</summary>
    public int ClassId { get; set; }

    /// <summary>類別名稱。</summary>
    public string ClassName { get; set; } = "";

    /// <summary>連通區序號。</summary>
    public int Index { get; set; }

    /// <summary>像素面積。</summary>
    public int Area { get; set; }

    /// <summary>軸對齊最小 X。</summary>
    public int MinX { get; set; }

    /// <summary>軸對齊最小 Y。</summary>
    public int MinY { get; set; }

    /// <summary>軸對齊最大 X（含）。</summary>
    public int MaxX { get; set; }

    /// <summary>軸對齊最大 Y（含）。</summary>
    public int MaxY { get; set; }

    /// <summary>連通區像素（原圖座標）。</summary>
    public List<CropPoint> Pixels { get; set; } = new();
}
