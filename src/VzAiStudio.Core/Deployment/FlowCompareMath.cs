using VzAiStudio.Core.Inference;
using RtDefect = VzAiStudio.Runtime.VzDefectRegion;
using RtInstance = VzAiStudio.Runtime.VzInstanceResult;
using RtMask = VzAiStudio.Runtime.VzMask;
using RtRect = VzAiStudio.Runtime.VzRect;
using RtResult = VzAiStudio.Runtime.VzInspectionResult;

namespace VzAiStudio.Core.Deployment;

/// <summary>單張影像工作站與 SDK 的比對結果。</summary>
public sealed class FlowCompareImageResult
{
    public string FileName { get; init; } = "";
    public bool Match { get; init; }
    public string WorkstationDecision { get; init; } = "";
    public string SdkDecision { get; init; } = "";
    public int WorkstationInstanceCount { get; init; }
    public int SdkInstanceCount { get; init; }
    public int WorkstationDefectCount { get; init; }
    public int SdkDefectCount { get; init; }
    public double MaxInstanceRectDiff { get; init; }
    public double MaxDefectRectDiff { get; init; }
    public double MinMaskIoU { get; init; } = 1;
    public string Note { get; init; } = "";
}

/// <summary>整批比對摘要。</summary>
public sealed class FlowCompareSummary
{
    public int ImageCount { get; set; }
    public int MismatchCount { get; set; }
    public double MaxInstanceRectDiff { get; set; }
    public double MaxDefectRectDiff { get; set; }
    public double MinMaskIoU { get; set; } = 1;
    public string WorkstationDevice { get; set; } = "";
    public string SdkDevice { get; set; } = "";
    public List<FlowCompareImageResult> Images { get; } = [];
}

/// <summary>工作站與 SDK 結果的矩形／遮罩比對，不依賴真模型即可單元測試。</summary>
public static class FlowCompareMath
{
    public const double RectTolerancePx = 1.0;
    public const double MaskIoUThreshold = 0.99;

    public static FlowCompareImageResult Compare(
        string fileName,
        WorkstationFlowResult workstation,
        RtResult sdk,
        int imageWidth,
        int imageHeight)
    {
        var wsInst = workstation.Instances.OrderBy(b => b.Y).ThenBy(b => b.X).ThenBy(b => b.Width).ThenBy(b => b.Height).ToList();
        var sdkInst = sdk.Instances.OrderBy(i => i.Rect.Y).ThenBy(i => i.Rect.X).ThenBy(i => i.Rect.Width).ThenBy(i => i.Rect.Height).ToList();
        var wsDef = workstation.Defects.OrderBy(b => b.Y).ThenBy(b => b.X).ThenBy(b => b.Width).ThenBy(b => b.Height).ToList();
        var sdkDef = sdk.Defects.OrderBy(d => d.Y).ThenBy(d => d.X).ThenBy(d => d.Width).ThenBy(d => d.Height).ToList();

        double maxInst = MaxPairedRectDiff(wsInst, sdkInst.Select(ToBox).ToList());
        double maxDef = MaxPairedRectDiff(wsDef, sdkDef.Select(ToBox).ToList());
        double minIou = MinPairedMaskIoU(wsDef, sdkDef, imageWidth, imageHeight);

        bool decisionMatch = string.Equals(workstation.IsOk ? "OK" : "NG", sdk.Decision, StringComparison.OrdinalIgnoreCase);
        bool countMatch = wsInst.Count == sdkInst.Count && wsDef.Count == sdkDef.Count;
        bool rectMatch = maxInst <= RectTolerancePx && maxDef <= RectTolerancePx;
        bool maskMatch = wsDef.Count == 0 || minIou + 1e-9 >= MaskIoUThreshold;
        bool match = workstation.Success && decisionMatch && countMatch && rectMatch && maskMatch;

        string note = "";
        if (!workstation.Success) note = workstation.Message;
        else if (!decisionMatch) note = "OK/NG 不一致";
        else if (!countMatch) note = "個體或缺陷數量不一致" +
            StageCounts("個體", wsInst.Select(b => b.StageId), sdkInst.Select(i => i.StageId)) +
            StageCounts("缺陷", wsDef.Select(b => b.StageId), sdkDef.Select(d => d.StageId));
        else if (!rectMatch) note = "矩形差異超過 1 px";
        else if (!maskMatch) note = "缺陷遮罩 IoU 低於 0.99";

        return new FlowCompareImageResult
        {
            FileName = fileName,
            Match = match,
            WorkstationDecision = workstation.IsOk ? "OK" : "NG",
            SdkDecision = sdk.Decision,
            WorkstationInstanceCount = wsInst.Count,
            SdkInstanceCount = sdkInst.Count,
            WorkstationDefectCount = wsDef.Count,
            SdkDefectCount = sdkDef.Count,
            MaxInstanceRectDiff = maxInst,
            MaxDefectRectDiff = maxDef,
            MinMaskIoU = minIou,
            Note = note
        };
    }

    /// <summary>列出數量不同的階段，方便直接看出是哪個節點多或少。</summary>
    private static string StageCounts(string label, IEnumerable<string?> workstation, IEnumerable<string?> sdk)
    {
        var ws = workstation.ToLookup(id => id ?? "", StringComparer.OrdinalIgnoreCase);
        var rt = sdk.ToLookup(id => id ?? "", StringComparer.OrdinalIgnoreCase);
        return string.Concat(ws.Select(g => g.Key).Union(rt.Select(g => g.Key), StringComparer.OrdinalIgnoreCase)
            .Where(id => ws[id].Count() != rt[id].Count())
            .Select(id => $"；{label} {(id.Length == 0 ? "（未標示階段）" : id)} 工作站 {ws[id].Count()}／SDK {rt[id].Count()}"));
    }

    public static double RectDiff(int ax, int ay, int aw, int ah, int bx, int by, int bw, int bh) =>
        Math.Max(Math.Max(Math.Abs(ax - bx), Math.Abs(ay - by)), Math.Max(Math.Abs(aw - bw), Math.Abs(ah - bh)));

    public static double MaskIoU(byte[]? a, byte[]? b, int width, int height)
    {
        if (a is null && b is null) return 1;
        if (a is null || b is null) return 0;
        int n = Math.Min(a.Length, Math.Min(b.Length, checked(width * height)));
        int inter = 0, union = 0;
        for (int i = 0; i < n; i++)
        {
            bool aa = a[i] != 0, bb = b[i] != 0;
            if (aa && bb) inter++;
            if (aa || bb) union++;
        }
        return union == 0 ? 1 : inter / (double)union;
    }

    public static byte[] RasterizeSdkMask(RtMask? mask, int width, int height)
    {
        var data = new byte[checked(width * height)];
        if (mask is null) return data;
        for (int y = 0; y < mask.Bounds.Height; y++)
        for (int x = 0; x < mask.Bounds.Width; x++)
        {
            int sx = mask.Bounds.X + x, sy = mask.Bounds.Y + y;
            if ((uint)sx >= (uint)width || (uint)sy >= (uint)height) continue;
            if (mask.Data[y * mask.Bounds.Width + x] != 0)
                data[sy * width + sx] = 255;
        }
        return data;
    }

    private static WorkstationBox ToBox(RtInstance inst) => new()
    {
        Index = inst.Index,
        X = inst.Rect.X,
        Y = inst.Rect.Y,
        Width = inst.Rect.Width,
        Height = inst.Rect.Height
    };

    private static WorkstationBox ToBox(RtDefect d) => new()
    {
        Index = d.InstanceIndex,
        InstanceIndex = d.InstanceIndex,
        X = d.X,
        Y = d.Y,
        Width = d.Width,
        Height = d.Height
    };

    private static double MaxPairedRectDiff(List<WorkstationBox> a, List<WorkstationBox> b)
    {
        int n = Math.Max(a.Count, b.Count);
        if (n == 0) return 0;
        double max = 0;
        for (int i = 0; i < n; i++)
        {
            if (i >= a.Count || i >= b.Count)
                return double.PositiveInfinity;
            max = Math.Max(max, RectDiff(a[i].X, a[i].Y, a[i].Width, a[i].Height, b[i].X, b[i].Y, b[i].Width, b[i].Height));
        }
        return max;
    }

    private static double MinPairedMaskIoU(List<WorkstationBox> ws, List<RtDefect> sdk, int width, int height)
    {
        if (ws.Count == 0 && sdk.Count == 0) return 1;
        if (ws.Count != sdk.Count) return 0;
        double min = 1;
        for (int i = 0; i < ws.Count; i++)
        {
            var sdkMask = RasterizeSdkMask(sdk[i].Mask, width, height);
            min = Math.Min(min, MaskIoU(ws[i].Mask, sdkMask, width, height));
        }
        return min;
    }
}
