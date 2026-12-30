using System.Text.Json;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Imaging;

namespace VzAiStudio.Core.ExternalData;

/// <summary>讀取 YOLO-seg、COCO 分割與遮罩資料夾格式。</summary>
public static class ExternalDatasetReader
{
    public static ExternalDataset Read(string path, ExternalDatasetFormat format = ExternalDatasetFormat.Auto, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || (!Directory.Exists(path) && !File.Exists(path)))
            throw new StudioException($"找不到資料集：{path}");
        path = Path.GetFullPath(path);
        var desc = ExternalDatasetDescriptor.Find(path);
        var ext = File.Exists(path) ? Path.GetExtension(path).ToLowerInvariant() : "";
        if (format == ExternalDatasetFormat.Auto)
        {
            if (ext == ".json" && Path.GetFileName(path) != ExternalDatasetDescriptor.FileName) format = ExternalDatasetFormat.Coco;
            else if (ext == ".json" && Path.GetFileName(path) == ExternalDatasetDescriptor.FileName) return Read(Path.GetDirectoryName(path)!, format, ct);
            else if (ext is ".yaml" or ".yml") format = ExternalDatasetFormat.YoloSeg;
            else if (desc is not null && desc.Format != ExternalDatasetFormat.Auto) format = desc.Format;
            else if (FindCocoFiles(path).Count > 0 && !Directory.Exists(Path.Combine(path, "labels"))) format = ExternalDatasetFormat.Coco;
            else if (Directory.Exists(Path.Combine(path, "masks")) && Directory.Exists(Path.Combine(path, "images")) && !Directory.Exists(Path.Combine(path, "labels"))) format = ExternalDatasetFormat.MaskFolder;
            else format = ExternalDatasetFormat.YoloSeg;
        }
        ExternalDataset ds;
        try
        {
            ds = format switch
            {
                ExternalDatasetFormat.Coco => ReadCoco(path, ct),
                ExternalDatasetFormat.MaskFolder => ReadMasks(path, desc?.MaskLayout ?? new MaskFolderLayout(), ct),
                _ => ReadYolo(path, ct)
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException && ex is not OperationCanceledException)
        {
            throw new StudioException($"資料集格式無法解析：{ex.Message}", ex);
        }
        if (ds.Images.Count == 0) throw new StudioException($"在 {path} 找不到可匯入的影像。" + string.Join(" ", ds.Warnings.Take(3)));
        ds.Descriptor = desc;
        return ds;
    }

    private static IEnumerable<string> ImageFiles(string dir) => Directory.Exists(dir)
        ? Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
            .Where(SupportedImageFormats.IsSupportedFile).OrderBy(f => f, StringComparer.Ordinal)
        : [];

    private static string SplitOf(string root, string file)
    {
        foreach (var part in Path.GetRelativePath(root, Path.GetDirectoryName(file)!).Split('/', '\\').Reverse())
            if (ExternalDataset.NormalizeSplit(part) is { Length: > 0 } s) return s;
        // Roboflow／COCO 常見命名 train2017、val2017。
        var last = Path.GetFileName(Path.GetDirectoryName(file))!.ToLowerInvariant().TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        return ExternalDataset.NormalizeSplit(last);
    }

    // ---------------- YOLO ----------------

    public static ExternalDataset ReadYolo(string path, CancellationToken ct = default)
    {
        string root = File.Exists(path) ? Path.GetDirectoryName(path)! : path;
        string? yaml = File.Exists(path) ? path : new[] { "data.yaml", "dataset.yaml", "data.yml" }.Select(f => Path.Combine(root, f)).FirstOrDefault(File.Exists)
            ?? Directory.EnumerateFiles(root, "*.yaml").OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
        var ds = new ExternalDataset { Format = ExternalDatasetFormat.YoloSeg, Root = root };
        var names = new SortedDictionary<int, string>();
        var splitRoots = new List<(string Split, string Dir)>();
        if (yaml is not null) ParseYaml(File.ReadAllLines(yaml), root, names, splitRoots);
        if (names.Count == 0)
        {
            var cls = new[] { "classes.txt", "obj.names" }.Select(f => Path.Combine(root, f)).FirstOrDefault(File.Exists);
            if (cls is not null)
            {
                var lines = File.ReadAllLines(cls).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
                for (int i = 0; i < lines.Count; i++) names[i] = lines[i];
            }
        }

        // (影像, 資料夾內劃分, 標註檔)
        var found = new List<(string Img, string Label, string Split)>();
        void Scan(string imgDir, string labelDir, string split)
        {
            foreach (var f in ImageFiles(imgDir))
            {
                ct.ThrowIfCancellationRequested();
                var rel = Path.ChangeExtension(Path.GetRelativePath(imgDir, f), ".txt");
                found.Add((f, Path.Combine(labelDir, rel), split.Length > 0 ? split : SplitOf(imgDir, f)));
            }
        }
        if (Directory.Exists(Path.Combine(root, "images"))) Scan(Path.Combine(root, "images"), Path.Combine(root, "labels"), "");
        else
        {
            var subs = Directory.GetDirectories(root).Where(d => Directory.Exists(Path.Combine(d, "images"))).OrderBy(d => d, StringComparer.Ordinal).ToList();
            foreach (var d in subs) Scan(Path.Combine(d, "images"), Path.Combine(d, "labels"), ExternalDataset.NormalizeSplit(Path.GetFileName(d)));
            if (subs.Count == 0)
            {
                if (splitRoots.Count > 0) foreach (var (s, d) in splitRoots) Scan(d, SwapImages(d), s);
                else Scan(root, root, "");
            }
        }

        var parsed = new List<(string Img, string Split, bool Has, List<(int C, double[] P)> Shapes)>();
        int boxes = 0, bad = 0, missing = 0;
        foreach (var (img, label, split) in found.DistinctBy(x => x.Img))
        {
            ct.ThrowIfCancellationRequested();
            bool has = File.Exists(label);
            int droppedBefore = boxes + bad;
            if (!has) missing++;
            var shapes = new List<(int, double[])>();
            if (has)
                foreach (var line in File.ReadLines(label))
                {
                    var t = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (t.Length == 0) continue;
                    if (t.Length == 5) { boxes++; continue; }
                    if (!int.TryParse(t[0], out int c) || c < 0 || c > 10000 || t.Length < 7 || t.Length % 2 == 0) { bad++; continue; }
                    var p = new double[t.Length - 1];
                    bool ok = true;
                    for (int i = 0; i < p.Length && ok; i++)
                    {
                        ok = ExternalRasterizer.TryNum(t[i + 1], out p[i]) && p[i] > -0.05 && p[i] < 1.05;
                        p[i] = Math.Clamp(p[i], 0, 1);
                    }
                    if (ok) shapes.Add((c, p)); else bad++;
                }
            // 標註列被略過的影像內容不完整，整張不匯入，避免缺陷被當成背景。
            if (boxes + bad > droppedBefore) has = false;
            parsed.Add((img, split, has, shapes));
        }
        if (boxes > 0) ds.Warnings.Add($"有 {boxes} 筆只有外框、沒有多邊形的標註，所屬影像不匯入。");
        if (bad > 0) ds.Warnings.Add($"有 {bad} 行格式錯誤的標註，所屬影像不匯入。");
        if (found.Count > 0 && missing == found.Count) throw new StudioException("找不到任何 YOLO 標註檔（應放在與 images 對應的 labels 資料夾）。");
        if (missing > 0) ds.Warnings.Add($"{missing} 張影像沒有標註檔。");

        var map = new Dictionary<int, int>();
        foreach (var id in names.Keys.Concat(parsed.SelectMany(x => x.Shapes).Select(s => s.C)).Distinct().OrderBy(i => i))
            map[id] = ds.ClassIndex(names.TryGetValue(id, out var n) ? n : $"class_{id}");
        foreach (var (img, split, has, shapes) in parsed)
        {
            var e = new ExternalImage { Path = img, Split = split, HasAnnotationFile = has };
            foreach (var (c, p) in shapes) e.Shapes.Add(new ExternalShape { ClassIndex = map[c], Normalized = true, Polygons = { p } });
            ds.Images.Add(e);
        }
        return ds;
    }

    private static string SwapImages(string dir)
    {
        var parts = dir.Split(Path.DirectorySeparatorChar);
        int i = Array.FindLastIndex(parts, x => x.Equals("images", StringComparison.OrdinalIgnoreCase));
        if (i >= 0) parts[i] = "labels";
        return string.Join(Path.DirectorySeparatorChar, parts);
    }

    private static string Unquote(string s) => s.Trim().Trim('"', '\'').Trim();

    /// <summary>只解析 YOLO data.yaml 會用到的子集。</summary>
    private static void ParseYaml(string[] lines, string root, SortedDictionary<int, string> names, List<(string, string)> splits)
    {
        bool inNames = false;
        string inline = "";
        void Inline(string body)
        {
            body = body.Trim();
            bool dict = body.StartsWith('{');
            var items = body.Trim('[', ']', '{', '}').Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (int i = 0; i < items.Length; i++)
            {
                int colon = items[i].IndexOf(':');
                if (dict) { if (colon > 0 && int.TryParse(Unquote(items[i][..colon]), out int id)) names[id] = Unquote(items[i][(colon + 1)..]); }
                else names[i] = Unquote(items[i]);
            }
        }
        foreach (var raw in lines)
        {
            int hash = raw.IndexOf(" #", StringComparison.Ordinal);
            var line = (hash >= 0 ? raw[..hash] : raw).TrimEnd();
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith('#')) continue;
            if (inline.Length > 0)
            {
                inline += " " + t;
                if (t.EndsWith(']') || t.EndsWith('}')) { Inline(inline); inline = ""; }
                continue;
            }
            bool indented = char.IsWhiteSpace(line[0]) || t.StartsWith('-');
            int k = t.IndexOf(':');
            if (inNames && indented)
            {
                if (t.StartsWith('-')) names[names.Count == 0 ? 0 : names.Keys.Max() + 1] = Unquote(t[1..]);
                else if (k > 0 && int.TryParse(Unquote(t[..k]), out int id)) names[id] = Unquote(t[(k + 1)..]);
                continue;
            }
            inNames = false;
            if (k <= 0 || char.IsWhiteSpace(line[0])) continue;
            var key = t[..k].Trim(); var val = t[(k + 1)..].Trim();
            if (key == "names")
            {
                if (val.Length == 0) inNames = true;
                else if (val.EndsWith(']') || val.EndsWith('}')) Inline(val);
                else if (val.StartsWith('[') || val.StartsWith('{')) inline = val;
            }
            else if (ExternalDataset.NormalizeSplit(key) is { Length: > 0 } s && val.Length > 0)
            {
                var v = Unquote(val).Replace('\\', '/');
                foreach (var cand in new[] { v, v.StartsWith("../") ? v[3..] : v })
                {
                    var full = Path.GetFullPath(Path.Combine(root, cand));
                    if (!Path.IsPathRooted(cand) && Directory.Exists(full) && VzAiStudio.Core.IO.PathGuard.IsInside(root, full)) { splits.Add((s, full)); break; }
                }
            }
        }
    }

    // ---------------- COCO ----------------

    private static List<string> FindCocoFiles(string root)
    {
        var list = new List<string>();
        foreach (var f in Directory.EnumerateFiles(root, "*.json", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true }).OrderBy(f => f, StringComparer.Ordinal))
        {
            if (Path.GetFileName(f) is ExternalDatasetDescriptor.FileName or "notes.json") continue;
            using var fs = File.OpenRead(f);
            var buf = new byte[Math.Min(fs.Length, 4 << 20)];
            fs.ReadExactly(buf);
            var head = System.Text.Encoding.UTF8.GetString(buf);
            string tail = "";
            if (fs.Length > buf.Length)
            {
                fs.Seek(-(1 << 20), SeekOrigin.End);
                var b2 = new byte[1 << 20]; fs.ReadExactly(b2); tail = System.Text.Encoding.UTF8.GetString(b2);
            }
            var all = head + tail;
            if (all.Contains("\"annotations\"") && (all.Contains("\"images\"") || all.Contains("\"categories\""))) list.Add(f);
        }
        return list;
    }

    public static ExternalDataset ReadCoco(string path, CancellationToken ct = default)
    {
        string root = File.Exists(path) ? Path.GetDirectoryName(path)! : path;
        var files = File.Exists(path) ? [path] : FindCocoFiles(root);
        if (files.Count == 0) throw new StudioException("找不到 COCO 標註 JSON。");
        var ds = new ExternalDataset { Format = ExternalDatasetFormat.Coco, Root = root };
        int noSeg = 0, missing = 0;
        var seen = new HashSet<string>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var dir = Path.GetDirectoryName(file)!;
            using var fs = File.OpenRead(file);
            using var doc = JsonDocument.Parse(fs);
            var r = doc.RootElement;
            if (!r.TryGetProperty("images", out var images) || !r.TryGetProperty("annotations", out var anns))
                throw new StudioException($"{Path.GetFileName(file)} 缺少 images 或 annotations，不是 COCO 格式。");

            if (r.TryGetProperty("licenses", out var lics) && lics.ValueKind == JsonValueKind.Array)
            {
                var ln = lics.EnumerateArray().Select(l => l.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null)
                    .Where(l => !string.IsNullOrWhiteSpace(l)).Distinct().ToList();
                ds.EmbeddedLicense = PickLicense(ds.EmbeddedLicense, ln!);
            }
            var cats = new Dictionary<long, int>();
            var catList = r.TryGetProperty("categories", out var cs) ? cs.EnumerateArray().Select(c => (Id: c.GetProperty("id").GetInt64(), Name: c.TryGetProperty("name", out var n) ? n.ToString() : "")).OrderBy(c => c.Id).ToList() : [];

            string stem = Path.GetFileNameWithoutExtension(file);
            string sub = stem.Contains('_') ? stem[(stem.LastIndexOf('_') + 1)..] : stem;
            var parent = Path.GetDirectoryName(dir) ?? dir;
            var searchDirs = new[] { dir, Path.Combine(dir, "images"), Path.Combine(root, "images"), Path.Combine(parent, "images"), Path.Combine(parent, sub), Path.Combine(dir, sub), Path.Combine(parent, "images", sub), Path.Combine(root, "images", sub), parent }.Distinct().Where(Directory.Exists).ToList();
            string fileSplit = ExternalDataset.NormalizeSplit(Path.GetFileName(dir));
            if (fileSplit.Length == 0) fileSplit = ExternalDataset.NormalizeSplit(sub.TrimEnd("0123456789".ToCharArray()));

            var byId = new Dictionary<long, ExternalImage>();
            foreach (var im in images.EnumerateArray())
            {
                var fn = (im.GetProperty("file_name").GetString() ?? "").Replace('\\', '/');
                string? hit = null;
                if (!Path.IsPathRooted(fn) && !fn.Split('/').Contains(".."))
                    hit = searchDirs.Select(d => Path.GetFullPath(Path.Combine(d, fn))).FirstOrDefault(File.Exists);
                if (hit is null || !SupportedImageFormats.IsSupportedFile(hit)) { missing++; continue; }
                if (!seen.Add(hit)) continue;
                var e = new ExternalImage
                {
                    Path = hit, Split = fileSplit.Length > 0 ? fileSplit : SplitOf(root, hit),
                    DeclaredWidth = im.TryGetProperty("width", out var w) && w.ValueKind == JsonValueKind.Number ? w.GetInt32() : 0,
                    DeclaredHeight = im.TryGetProperty("height", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetInt32() : 0
                };
                byId[im.GetProperty("id").GetInt64()] = e;
                ds.Images.Add(e);
            }

            var catNames = catList.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First().Name);
            var used = anns.EnumerateArray().Select(a => a.GetProperty("category_id").GetInt64()).ToHashSet();
            // 只列有標註的類別，略過上層空類別（Roboflow 的第 0 類）。
            foreach (var id in used.OrderBy(i => i))
                cats[id] = ds.ClassIndex(catNames.TryGetValue(id, out var n) && n.Length > 0 ? n : $"class_{id}");

            foreach (var a in anns.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (!byId.TryGetValue(a.GetProperty("image_id").GetInt64(), out var e)) continue;
                int cls = cats[a.GetProperty("category_id").GetInt64()];
                if (a.TryGetProperty("segmentation", out var seg))
                {
                    if (seg.ValueKind == JsonValueKind.Array)
                    {
                        var shape = new ExternalShape { ClassIndex = cls };
                        foreach (var poly in seg.EnumerateArray())
                            if (poly.ValueKind == JsonValueKind.Array && poly.GetArrayLength() >= 6 && poly.GetArrayLength() % 2 == 0)
                                shape.Polygons.Add(poly.EnumerateArray().Select(v => v.GetDouble()).ToArray());
                        if (shape.Polygons.Count > 0) { e.Shapes.Add(shape); continue; }
                    }
                    else if (seg.ValueKind == JsonValueKind.Object && seg.TryGetProperty("counts", out var cnt) && seg.TryGetProperty("size", out var size) && size.GetArrayLength() == 2)
                    {
                        var counts = cnt.ValueKind == JsonValueKind.String ? ExternalRasterizer.DecodeCompressedRle(cnt.GetString() ?? "") : cnt.EnumerateArray().Select(v => Math.Max(0, v.GetInt32())).ToArray();
                        e.Shapes.Add(new ExternalShape { ClassIndex = cls, RleCounts = counts, RleHeight = size[0].GetInt32(), RleWidth = size[1].GetInt32() });
                        continue;
                    }
                }
                noSeg++;
                    e.HasAnnotationFile = false;
            }
        }
        if (noSeg > 0) ds.Warnings.Add($"有 {noSeg} 筆沒有分割標註的 COCO 物件，所屬影像不匯入。");
        if (missing > 0) ds.Warnings.Add($"有 {missing} 張 COCO 影像找不到檔案或格式不支援。");
        return ds;
    }

    /// <summary>多份授權時保留最嚴格的一份。</summary>
    private static string PickLicense(string current, IEnumerable<string> more) =>
        more.Prepend(current).Where(s => !string.IsNullOrWhiteSpace(s)).OrderByDescending(s => DataLicense.Severity(DataLicense.Guess(s))).FirstOrDefault() ?? "";

    // ---------------- 遮罩資料夾 ----------------

    public static ExternalDataset ReadMasks(string root, MaskFolderLayout layout, CancellationToken ct = default)
    {
        var ds = new ExternalDataset { Format = ExternalDatasetFormat.MaskFolder, Root = root };
        string In(string rel) => VzAiStudio.Core.IO.PathGuard.ResolveInside(root, rel, "遮罩資料集路徑");
        string imgRoot = In(layout.ImageRoot), maskRoot = In(layout.MaskRoot);
        if (!Directory.Exists(imgRoot)) throw new StudioException($"找不到影像資料夾：{imgRoot}");
        int missing = 0;
        if (layout.MultiClass) foreach (var kv in layout.PixelClasses.OrderBy(k => k.Key)) ds.ClassIndex(kv.Value);
        foreach (var extra in layout.ExtraOkRoots)
            foreach (var f in ImageFiles(In(extra))) ds.Images.Add(new ExternalImage { Path = f, Split = SplitOf(root, f) });
        foreach (var f in ImageFiles(imgRoot))
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(imgRoot, f);
            var folder = Path.GetDirectoryName(rel) ?? "";
            var leaf = Path.GetFileName(folder);
            var e = new ExternalImage { Path = f, Split = SplitOf(root, f) };
            if (layout.OkFolders.Contains(leaf, StringComparer.OrdinalIgnoreCase)) { ds.Images.Add(e); continue; }
            var m = Path.Combine(maskRoot, folder, Path.GetFileNameWithoutExtension(f) + layout.MaskSuffix + layout.MaskExtension);
            if (!File.Exists(m)) { missing++; continue; }
            if (layout.MultiClass)
            {
                foreach (var v in ExternalRasterizer.MaskPixels(m).V.Distinct().Where(v => v != 0 && v < 255).Order())
                    e.Shapes.Add(new ExternalShape { ClassIndex = ds.ClassIndex(layout.PixelClasses.GetValueOrDefault(v) ?? $"class_{v}"), MaskPath = m, MaskValue = v });
            }
            else e.Shapes.Add(new ExternalShape { ClassIndex = ds.ClassIndex(layout.ClassFromFolder && leaf.Length > 0 ? leaf : layout.ClassName), MaskPath = m });
            ds.Images.Add(e);
        }
        if (missing > 0) ds.Warnings.Add($"略過 {missing} 張找不到遮罩的影像。");
        return ds;
    }
}
