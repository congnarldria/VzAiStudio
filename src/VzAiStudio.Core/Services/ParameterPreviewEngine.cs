namespace VzAiStudio.Core.Services;

public sealed class ParameterPreviewRequest
{
    public int ImageWidth { get; set; } = 640;
    public int ImageHeight { get; set; } = 480;
    public double RotateMinDeg { get; set; } = -15;
    public double RotateMaxDeg { get; set; } = 15;
    public double Scale { get; set; } = 1.0;
    public double RoiX { get; set; }
    public double RoiY { get; set; }
    public double RoiWidth { get; set; } = 640;
    public double RoiHeight { get; set; } = 480;
}

public sealed class ParameterPreviewResult
{
    public double PreviewAngleDeg { get; set; }
    public double PreviewScale { get; set; }
    public double RoiX { get; set; }
    public double RoiY { get; set; }
    public double RoiWidth { get; set; }
    public double RoiHeight { get; set; }
    public List<(double X, double Y)> RotatedCorners { get; set; } = new();
    public string Summary { get; set; } = "";
}

/// <summary>參數預覽：把旋轉、ROI、縮放即時換成可視化幾何。</summary>
public static class ParameterPreviewEngine
{
    public static ParameterPreviewResult Preview(ParameterPreviewRequest request, double previewAngleDeg)
    {
        request ??= new ParameterPreviewRequest();
        double angle = Math.Clamp(previewAngleDeg, request.RotateMinDeg, request.RotateMaxDeg);
        double scale = Math.Clamp(request.Scale, 0.1, 8);
        double roiX = Math.Clamp(request.RoiX, 0, request.ImageWidth);
        double roiY = Math.Clamp(request.RoiY, 0, request.ImageHeight);
        double roiW = Math.Clamp(request.RoiWidth, 1, Math.Max(1, request.ImageWidth - roiX));
        double roiH = Math.Clamp(request.RoiHeight, 1, Math.Max(1, request.ImageHeight - roiY));

        double cx = roiX + roiW * 0.5;
        double cy = roiY + roiH * 0.5;
        var corners = new (double X, double Y)[]
        {
            (roiX, roiY),
            (roiX + roiW, roiY),
            (roiX + roiW, roiY + roiH),
            (roiX, roiY + roiH)
        };

        double rad = angle * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        var rotated = new List<(double X, double Y)>();
        foreach (var (x, y) in corners)
        {
            double dx = (x - cx) * scale;
            double dy = (y - cy) * scale;
            double rx = cx + dx * cos - dy * sin;
            double ry = cy + dx * sin + dy * cos;
            rx = Math.Clamp(rx, 0, request.ImageWidth);
            ry = Math.Clamp(ry, 0, request.ImageHeight);
            rotated.Add((rx, ry));
        }

        return new ParameterPreviewResult
        {
            PreviewAngleDeg = angle,
            PreviewScale = scale,
            RoiX = roiX,
            RoiY = roiY,
            RoiWidth = roiW,
            RoiHeight = roiH,
            RotatedCorners = rotated,
            Summary = $"旋轉 {angle:0.##}°（範圍 {request.RotateMinDeg:0.##}～{request.RotateMaxDeg:0.##}），縮放 {scale:0.###}，ROI ({roiX:0.#},{roiY:0.#},{roiW:0.#}×{roiH:0.#})"
        };
    }
}
