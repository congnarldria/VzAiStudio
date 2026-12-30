using System.Globalization;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.IO;
using VzAiStudio.Runtime;

namespace VzAiStudio.Core.ExternalData;

public enum ExternalDatasetFormat { Auto, YoloSeg, Coco, MaskFolder }

/// <summary>資料集資料夾內的 vz-dataset.json：來源、授權與建議的類別對照。</summary>
public sealed class ExternalDatasetDescriptor
{
    public const string FileName = "vz-dataset.json";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Version { get; set; } = "";
    public string License { get; set; } = "";
    public string LicenseUrl { get; set; } = "";
    public string LicenseTier { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Note { get; set; } = "";
    public ExternalDatasetFormat Format { get; set; } = ExternalDatasetFormat.Auto;
    /// <summary>遮罩資料夾格式的配置。</summary>
    public MaskFolderLayout? MaskLayout { get; set; }
    /// <summary>建議對照：來源類別 → 目標類別名稱；空字串表示略過。</summary>
    public Dictionary<string, string> SuggestedMapping { get; set; } = new();

    public VzTrainingDataSource ToSource() => new()
    {
        SourceId = Id, Name = Name, Kind = "Public", Url = Url, Version = Version, License = License, LicenseUrl = LicenseUrl,
        LicenseTier = DataLicense.Resolve(LicenseTier, License), Sha256 = Sha256, Note = Note
    };

    /// <summary>在資料夾與往上兩層尋找描述檔。</summary>
    public static ExternalDatasetDescriptor? Find(string path)
    {
        var dir = File.Exists(path) ? Path.GetDirectoryName(Path.GetFullPath(path)) : Path.GetFullPath(path);
        for (int i = 0; i < 3 && !string.IsNullOrEmpty(dir); i++, dir = Path.GetDirectoryName(dir))
        {
            var f = Path.Combine(dir, FileName);
            if (File.Exists(f)) return JsonFileStore.Read<ExternalDatasetDescriptor>(f, "資料集描述檔");
        }
        return null;
    }
}

/// <summary>
/// 遮罩資料夾配置。ImageRoot 底下每個子資料夾或每張影像對應 MaskRoot 的同相對路徑遮罩。
/// 例：ImageRoot=test、MaskRoot=ground_truth、MaskSuffix=_mask、OkFolders=[good]、ExtraOkRoots=[train/good]。
/// </summary>
public sealed class MaskFolderLayout
{
    public string ImageRoot { get; set; } = "images";
    public string MaskRoot { get; set; } = "masks";
    public string MaskSuffix { get; set; } = "";
    public string MaskExtension { get; set; } = ".png";
    /// <summary>這些子資料夾裡的影像視為沒有缺陷。</summary>
    public List<string> OkFolders { get; set; } = [];
    public List<string> ExtraOkRoots { get; set; } = [];
    /// <summary>true：以子資料夾名稱當類別；false：全部歸為 ClassName，或在 MultiClass=true 時以像素值當類別。</summary>
    public bool ClassFromFolder { get; set; }
    public bool MultiClass { get; set; }
    public string ClassName { get; set; } = "defect";
    public Dictionary<int, string> PixelClasses { get; set; } = new();
}

public sealed class ExternalShape
{
    public int ClassIndex { get; init; }
    /// <summary>多邊形，x0,y0,x1,y1…。Normalized 時為 0～1。</summary>
    public List<double[]> Polygons { get; } = [];
    public bool Normalized { get; init; }
    /// <summary>COCO RLE（直行優先）。</summary>
    public int[]? RleCounts { get; init; }
    public int RleWidth { get; init; }
    public int RleHeight { get; init; }
    public string? MaskPath { get; init; }
    public int MaskValue { get; init; }
}

public sealed class ExternalImage
{
    public string Path { get; init; } = "";
    public string Split { get; set; } = "";
    public int DeclaredWidth { get; init; }
    public int DeclaredHeight { get; init; }
    public bool HasAnnotationFile { get; set; } = true;
    public List<ExternalShape> Shapes { get; } = [];
}

public sealed class ExternalDataset
{
    public ExternalDatasetFormat Format { get; init; }
    public string Root { get; init; } = "";
    public List<string> Classes { get; } = [];
    public List<ExternalImage> Images { get; } = [];
    public List<string> Warnings { get; } = [];
    /// <summary>資料集內附的授權名稱（例如 COCO licenses）。</summary>
    public string EmbeddedLicense { get; set; } = "";
    public ExternalDatasetDescriptor? Descriptor { get; set; }

    public int ClassIndex(string name)
    {
        int i = Classes.FindIndex(c => string.Equals(c, name, StringComparison.Ordinal));
        if (i >= 0) return i;
        Classes.Add(name);
        return Classes.Count - 1;
    }

    public int[] ShapeCounts()
    {
        var c = new int[Classes.Count];
        foreach (var s in Images.SelectMany(i => i.Shapes)) c[s.ClassIndex]++;
        return c;
    }

    internal static string NormalizeSplit(string name) => name.ToLowerInvariant() switch
    {
        "train" or "training" => "train",
        "val" or "valid" or "validation" => "val",
        "test" or "testing" => "test",
        _ => ""
    };
}

/// <summary>把多邊形、RLE 與遮罩畫成類別遮罩。</summary>
public static class ExternalRasterizer
{
    /// <summary>畫到暫存，回傳被覆蓋的範圍。依面積由大到小繪製，小的缺陷會蓋在大的個體上。</summary>
    public static int Draw(ushort[] canvas, int w, int h, IEnumerable<(ExternalShape Shape, byte Value)> shapes)
    {
        var layers = new List<(byte Value, List<(int Start, int Len)> Runs, long Area)>();
        foreach (var (shape, value) in shapes)
        {
            var runs = Runs(shape, w, h);
            long area = 0;
            foreach (var r in runs) area += r.Len;
            if (area > 0) layers.Add((value, runs, area));
        }
        foreach (var l in layers.OrderByDescending(l => l.Area))
            foreach (var (s, n) in l.Runs) Array.Fill(canvas, (ushort)l.Value, s, n);
        return layers.Count;
    }

    public static List<(int Start, int Len)> Runs(ExternalShape s, int w, int h)
    {
        var runs = new List<(int, int)>();
        foreach (var poly in s.Polygons) FillPolygon(poly, s.Normalized ? w : 1, s.Normalized ? h : 1, w, h, runs);
        if (s.RleCounts is not null)
        {
            if (s.RleWidth != w || s.RleHeight != h) throw new StudioException($"RLE 尺寸 {s.RleWidth}×{s.RleHeight} 與影像 {w}×{h} 不一致。");
            long pos = 0, total = (long)w * h;
            for (int i = 0; i < s.RleCounts.Length && pos < total; i++)
            {
                long end = Math.Min(total, pos + s.RleCounts[i]);
                if ((i & 1) == 1) for (long k = pos; k < end; k++) runs.Add(((int)(k % h * w + k / h), 1));
                pos = end;
            }
        }
        if (s.MaskPath is not null)
        {
            var m = MaskPixels(s.MaskPath);
            if (m.W != w || m.H != h) throw new StudioException($"遮罩 {Path.GetFileName(s.MaskPath)} 尺寸 {m.W}×{m.H} 與影像 {w}×{h} 不一致。");
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w;)
                {
                    if (!Hit(m.V[y * w + x], s.MaskValue)) { x++; continue; }
                    int x0 = x;
                    while (x < w && Hit(m.V[y * w + x], s.MaskValue)) x++;
                    runs.Add((y * w + x0, x - x0));
                }
        }
        return runs;
    }

    private static bool Hit(byte v, int want) => want == 0 ? v != 0 : v == want;

    public static (int W, int H, byte[] V) MaskPixels(string path)
    {
        var d = VzAiStudio.Core.Imaging.StudioImageCodec.DecodeFile(path);
        // 以各通道最大值判斷，避免彩色編碼的遮罩經灰階換算後改變數值。
        var v = new byte[d.Width * d.Height];
        int ch = d.Rgb.Length / Math.Max(1, v.Length);
        for (int i = 0; i < v.Length; i++)
            for (int c = 0; c < Math.Min(ch, 3); c++) v[i] = Math.Max(v[i], d.Rgb[i * ch + c]);
        return (d.Width, d.Height, v);
    }

    /// <summary>以像素中心判斷是否在多邊形內（奇偶規則）。過小而沒蓋到任何中心時保留中心點。</summary>
    private static void FillPolygon(double[] p, double sx, double sy, int w, int h, List<(int, int)> runs)
    {
        int n = p.Length / 2;
        if (n < 3) return;
        var xs = new double[n]; var ys = new double[n];
        double minY = double.MaxValue, maxY = double.MinValue, cx = 0, cy = 0;
        for (int i = 0; i < n; i++)
        {
            xs[i] = p[2 * i] * sx; ys[i] = p[2 * i + 1] * sy;
            minY = Math.Min(minY, ys[i]); maxY = Math.Max(maxY, ys[i]);
            cx += xs[i]; cy += ys[i];
        }
        int before = runs.Count;
        int y0 = (int)Math.Max(0, Math.Floor(minY)), y1 = (int)Math.Min(h - 1, Math.Ceiling(maxY));
        var cross = new List<double>();
        for (int y = y0; y <= y1; y++)
        {
            double yy = y + 0.5;
            cross.Clear();
            for (int i = 0, j = n - 1; i < n; j = i++)
                if ((ys[i] > yy) != (ys[j] > yy))
                    cross.Add(xs[i] + (yy - ys[i]) * (xs[j] - xs[i]) / (ys[j] - ys[i]));
            cross.Sort();
            for (int k = 0; k + 1 < cross.Count; k += 2)
            {
                int a = (int)Math.Clamp(Math.Ceiling(cross[k] - 0.5), 0, w);
                int b = (int)Math.Clamp(Math.Ceiling(cross[k + 1] - 0.5), 0, w);
                if (b > a) runs.Add((y * w + a, b - a));
            }
        }
        if (runs.Count == before)
        {
            cx /= n; cy /= n;
            if (cx >= 0 && cy >= 0 && cx < w && cy < h) runs.Add(((int)cy * w + (int)cx, 1));
        }
    }

    /// <summary>解開 COCO 壓縮 RLE 字串。</summary>
    public static int[] DecodeCompressedRle(string s)
    {
        var counts = new List<int>();
        int p = 0;
        while (p < s.Length)
        {
            long x = 0; int k = 0; bool more = true;
            while (more)
            {
                if (p >= s.Length || k > 7) throw new StudioException("COCO RLE 內容損毀。");
                int c = s[p++] - 48;
                if (c < 0 || c > 63) throw new StudioException("COCO RLE 內容損毀。");
                x |= (long)(c & 0x1f) << (5 * k);
                more = (c & 0x20) != 0;
                k++;
                if (!more && (c & 0x10) != 0) x |= -1L << (5 * k);
            }
            if (counts.Count > 2) x += counts[^2];
            if (x < 0 || x > int.MaxValue) throw new StudioException("COCO RLE 內容損毀。");
            counts.Add((int)x);
        }
        return counts.ToArray();
    }

    internal static bool TryNum(string s, out double v) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && double.IsFinite(v);
}
