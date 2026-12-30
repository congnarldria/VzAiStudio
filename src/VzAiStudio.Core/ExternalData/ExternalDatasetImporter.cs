using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Runtime;

namespace VzAiStudio.Core.ExternalData;

public enum EmptyImagePolicy { Skip, AsOk }
public enum ExternalSplitPolicy { KeepSourceSplit, TrainOnlyWhenMixing, None }

public sealed class ExternalImportOptions
{
    public required VzTrainingDataSource Source { get; init; }
    /// <summary>來源類別 → 目標類別名稱。沒列出或空白的來源類別不匯入。</summary>
    public Dictionary<string, string> ClassMap { get; init; } = new();
    /// <summary>對照後沒有任何前景的影像怎麼處理。</summary>
    public EmptyImagePolicy EmptyImages { get; init; } = EmptyImagePolicy.Skip;
    /// <summary>含有「未匯入類別」的影像整張略過，避免其他缺陷被當成正常背景。</summary>
    public bool SkipImagesWithExcludedClasses { get; init; }
    public bool ConvertToGrayscale { get; init; }
    public bool CreateGalleryTag { get; init; } = true;
    public ExternalSplitPolicy SplitPolicy { get; init; } = ExternalSplitPolicy.TrainOnlyWhenMixing;
    /// <summary>最多匯入幾張；0 為全部。</summary>
    public int MaxImages { get; init; }
    /// <summary>false 時不直接改流程，由呼叫端套用 <see cref="ExternalImportResult.PendingScope"/>。</summary>
    public bool ApplyScopeChange { get; init; } = true;
}

public sealed class ExternalImportResult
{
    public List<string> ImageIds { get; } = [];
    public int LabeledImages { get; set; }
    public int OkImages { get; set; }
    public int Shapes { get; set; }
    public int SkippedEmpty { get; set; }
    public int SkippedUnlabeled { get; set; }
    public int SkippedExcluded { get; set; }
    public int SkippedDuplicate { get; set; }
    public int Failed { get; set; }
    public int AddedToTrain { get; set; }
    public int AddedToTest { get; set; }
    public bool Cancelled { get; set; }
    public FlowNodeImageScope? PendingScope { get; set; }
    public Dictionary<string, byte> ClassIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Messages { get; } = [];

    public string Summary =>
        (Cancelled ? "匯入已停止，已完成的部分保留。" : "") +
        $"匯入公開資料 {ImageIds.Count} 張（有標注 {LabeledImages}、OK {OkImages}，共 {Shapes} 個區域）。" +
        (SkippedEmpty > 0 ? $"略過無對應標註 {SkippedEmpty} 張。" : "") +
        (SkippedUnlabeled > 0 ? $"略過標註檔缺少或不完整 {SkippedUnlabeled} 張。" : "") +
        (SkippedExcluded > 0 ? $"略過含排除類別 {SkippedExcluded} 張。" : "") +
        (SkippedDuplicate > 0 ? $"略過重複 {SkippedDuplicate} 張。" : "") +
        (Failed > 0 ? $"失敗 {Failed} 張。" : "") +
        (AddedToTrain + AddedToTest > 0 ? $"加入訓練集 {AddedToTrain} 張、測試集 {AddedToTest} 張。" : "") +
        (Messages.Count > 0 ? "\n" + string.Join("\n", Messages.Take(8)) : "");
}

/// <summary>把外部資料集的影像與分割標注匯入工程，並留下來源與授權。</summary>
public static class ExternalDatasetImporter
{
    /// <summary>預設對照：描述檔建議 → 同名類別 → 沿用原名。</summary>
    public static Dictionary<string, string> SuggestMapping(ExternalDataset ds, IEnumerable<string> existing)
    {
        var names = existing.ToList();
        var map = new Dictionary<string, string>();
        foreach (var c in ds.Classes)
        {
            if (ds.Descriptor?.SuggestedMapping is { } s && s.TryGetValue(c, out var v)) map[c] = v ?? "";
            else map[c] = names.FirstOrDefault(n => string.Equals(n, c, StringComparison.OrdinalIgnoreCase)) ?? c;
        }
        return map;
    }

    public static VzTrainingDataSource SuggestSource(ExternalDataset ds)
    {
        if (ds.Descriptor is not null) return ds.Descriptor.ToSource();
        var name = Path.GetFileName(ds.Root.TrimEnd('/', '\\'));
        return new VzTrainingDataSource { SourceId = name, Name = name, Kind = "Public", License = ds.EmbeddedLicense, LicenseTier = DataLicense.Guess(ds.EmbeddedLicense) };
    }

    public static ExternalImportResult Import(StudioSession session, OpenProjectState project, string nodeId, ExternalDataset ds,
        ExternalImportOptions opt, Action<int, int, string>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var registry = ExternalDataRegistry.Load(project.RootPath);
        var source = ExternalDataRegistry.Normalize(opt.Source);
        if (registry.Sources.TryGetValue(source.SourceId, out var prior) && DataLicense.Severity(prior.LicenseTier) > DataLicense.Severity(source.LicenseTier)) source = prior;
        // 資料集自帶的描述檔若宣告受限，不能在匯入時改成可商用。
        if (ds.Descriptor is not null && DataLicense.IsRestricted(ds.Descriptor.ToSource()) && !DataLicense.IsRestricted(source))
            throw new StudioException($"{ExternalDatasetDescriptor.FileName} 宣告此資料為「{DataLicense.DisplayName(ds.Descriptor.ToSource().LicenseTier)}」，不能以可商用匯入。若已取得商用授權，請先更新描述檔。");
        DataLicense.RequireEvaluationMode([source], registry.EvaluationMode, "匯入");

        var map = new Dictionary<int, string>();
        for (int i = 0; i < ds.Classes.Count; i++)
            if (opt.ClassMap.TryGetValue(ds.Classes[i], out var t) && !string.IsNullOrWhiteSpace(t)) map[i] = t.Trim();
        if (map.Count == 0) throw new StudioException("至少要選擇一個要匯入的類別。");

        var labels = session.Segmentations;
        var doc = labels.LoadOrCreate(project, nodeId);
        var training = session.Training;
        var split = training.LoadSplitOrDefault(project.RootPath, nodeId);
        bool hasSplit = split.TrainImageIds.Count + split.TestImageIds.Count > 0;
        bool mixing = FlowNodeImageScopes.ImagesFor(project, nodeId).Any(i => registry.SourceOf(i) is null);
        var res = new ExternalImportResult();

        // 建立或對應類別。
        bool untouched = doc.Images.Count == 0 && doc.Palette.Classes.Count == 1 && doc.Palette.Classes[0].Name == "缺陷";
        foreach (var target in map.Values.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var cls = doc.Palette.Classes.FirstOrDefault(c => string.Equals(c.Name, target, StringComparison.OrdinalIgnoreCase));
            if (cls is null && untouched && !map.Values.Contains("缺陷"))
            {
                // 全新節點沿用 1 號，讓類別數與自家工程一致，微調時結構才相同。
                cls = doc.Palette.Classes[0];
                LabelPaletteService.Rename(doc.Palette, cls.Id, target);
            }
            cls ??= LabelPaletteService.Add(doc.Palette, target);
            untouched = false;
            res.ClassIds[target] = cls.Id;
        }
        doc.Images ??= [];
        source = registry.Register(source);
        registry.Save(project.RootPath);
        labels.SaveDocument(project.RootPath, doc);

        string? tagId = null;
        if (opt.CreateGalleryTag)
        {
            var tagName = $"{ExternalImageTag.Label}-{(DataLicense.IsRestricted(source) ? DataLicense.EvaluationOnlyLabel + "-" : "")}{source.Name}";
            if (tagName.Length > StudioFormat.MaxNameLength) tagName = tagName[..StudioFormat.MaxNameLength];
            try
            {
                tagId = (session.Tags.List(project.Tags, TagKind.Image).FirstOrDefault(t => string.Equals(t.Name, tagName, StringComparison.OrdinalIgnoreCase))
                    ?? session.Tags.Add(project, TagKind.Image, tagName)).Id;
            }
            catch (StudioException ex) { res.Messages.Add("未建立圖庫 Tag：" + ex.Message); }
        }

        var scope = FlowNodeImageScopes.Effective(project.Flow, nodeId);
        var root = project.RootPath;
        var temp = Path.Combine(ProjectLayout.TempDir(root), "ext-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var existingHashes = project.Catalog.Images.Where(i => !string.IsNullOrEmpty(i.ContentHash)).GroupBy(i => i.ContentHash, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var existingSources = project.Catalog.Images.Where(i => !string.IsNullOrEmpty(i.OriginalSourcePath)).Select(i => i.OriginalSourcePath!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<(string Id, string Split)>();
        var todo = ds.Images;
        try
        {
            for (int n = 0; n < todo.Count; n++)
            {
                if (ct.IsCancellationRequested) { res.Cancelled = true; break; }
                if (opt.MaxImages > 0 && res.ImageIds.Count >= opt.MaxImages) break;
                var img = todo[n];
                var fileName = Path.GetFileName(img.Path);
                progress?.Invoke(n, todo.Count, $"正在匯入公開資料 {n + 1}/{todo.Count}：{fileName}");
                if (!img.HasAnnotationFile) { res.SkippedUnlabeled++; continue; }
                var use = img.Shapes.Where(s => map.ContainsKey(s.ClassIndex)).ToList();
                if (opt.SkipImagesWithExcludedClasses && use.Count < img.Shapes.Count) { res.SkippedExcluded++; continue; }
                if (use.Count == 0 && opt.EmptyImages == EmptyImagePolicy.Skip) { res.SkippedEmpty++; continue; }
                if (existingSources.Contains(PathGuard.NormalizeRoot(img.Path, "來源影像"))) { res.SkippedDuplicate++; continue; }

                ProjectImageRecord? rec = null;
                string? staged = null;
                try
                {
                    DecodedImage? decoded = null;
                    if (!ImageDimensionReader.TryRead(img.Path, out int w, out int h) || w <= 0 || h <= 0)
                    {
                        decoded = StudioImageCodec.DecodeFile(img.Path);
                        w = decoded.Width; h = decoded.Height;
                    }
                    if (img.DeclaredWidth > 0 && img.DeclaredHeight > 0 && (img.DeclaredWidth != w || img.DeclaredHeight != h))
                        throw new StudioException($"標註記載尺寸 {img.DeclaredWidth}×{img.DeclaredHeight} 與影像 {w}×{h} 不一致。");
                    MaskLimits.EnsureSize(w, h);
                    var canvas = new MaskCanvas(w, h);
                    int drawn = ExternalRasterizer.Draw(canvas.Defect, w, h, use.Select(s => (s, res.ClassIds[map[s.ClassIndex]])));
                    if (drawn == 0 && opt.EmptyImages == EmptyImagePolicy.Skip) { res.SkippedEmpty++; continue; }

                    string stageName = fileName;
                    if (!string.IsNullOrEmpty(scope?.FileNamePrefix) && !scope.ExcludePrefix && !stageName.StartsWith(scope.FileNamePrefix, StringComparison.OrdinalIgnoreCase))
                        stageName = scope.FileNamePrefix + stageName;
                    bool gray = false;
                    if (opt.ConvertToGrayscale) { decoded ??= StudioImageCodec.DecodeFile(img.Path); gray = !decoded.IsGrayscale; }
                    var src = img.Path;
                    if (gray || stageName != fileName)
                    {
                        // 轉灰階或改檔名會產生衍生檔。不可改原始資料集，也不可在匯入後刪掉專案仍要讀的位址。
                        staged = Path.Combine(temp, gray ? Path.ChangeExtension(stageName, ".png") : stageName);
                        if (gray) AtomicFileWriter.WriteAllBytes(staged, GrayPngCodec.Encode(w, h, decoded!.Buffer.ToGrayscaleBytes()));
                        else File.Copy(img.Path, staged, true);
                        var derivedDir = Path.Combine(root, "derived", "images");
                        Directory.CreateDirectory(derivedDir);
                        var persisted = Path.Combine(derivedDir, Guid.NewGuid().ToString("N") + Path.GetExtension(staged));
                        File.Copy(staged, persisted, true);
                        src = persisted;
                    }
                    var hash = FileHash.ComputeSha256(src);
                    if (existingHashes.TryGetValue(hash, out var dup))
                    {
                        res.SkippedDuplicate++;
                        continue;
                    }
                    // 先登記雜湊再複製，中途中斷也不會留下沒有來源的影像。
                    registry.ImageHashes[hash] = source.SourceId;
                    registry.Save(root);

                    var imported = session.Imports.ImportFiles(project, [src]);
                    rec = imported.ImportedImages.FirstOrDefault();
                    if (rec is null) { res.Failed++; Note(res, $"{fileName}：{string.Join(" ", imported.Messages)}"); continue; }
                    rec.OriginalSourcePath = PathGuard.NormalizeRoot(img.Path, "來源影像");
                    rec.Width = w; rec.Height = h;
                    rec.ExternalSource = new ExternalImageTag { SourceId = source.SourceId, SourceName = source.Name, LicenseTier = source.LicenseTier, SourceSplit = img.Split };
                    rec.Notes = $"{ExternalImageTag.Label}：{DataLicense.Describe(source)}";
                    if (tagId is not null) rec.TagIds.Add(tagId);
                    if (!string.IsNullOrEmpty(scope?.TagId) && !rec.TagIds.Contains(scope.TagId)) rec.TagIds.Add(scope.TagId);
                    existingHashes[hash] = rec;

                    labels.SaveCanvas(root, doc, rec.Id, ViewClipBuilder.FullViewId, canvas, drawn > 0 ? SegmentationImageStatus.Ng : SegmentationImageStatus.Ok);
                    if (n % 100 == 99) session.Projects.SaveCatalog(root, project.Catalog);
                    if (drawn > 0) res.LabeledImages++; else res.OkImages++;
                    res.Shapes += drawn;
                    res.ImageIds.Add(rec.Id);
                    added.Add((rec.Id, img.Split));
                }
                catch (Exception ex) when (ex is StudioException or InvalidOperationException or IOException or ArgumentException or UnauthorizedAccessException)
                {
                    res.Failed++;
                    Note(res, $"{fileName}：{ex.Message}");
                }
                finally { if (staged is not null) try { File.Delete(staged); } catch (IOException) { } }
            }
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (res.ImageIds.Count > 0 || project.Catalog.Images.Any(i => i.ExternalSource is not null)) session.Projects.SaveCatalog(root, project.Catalog);
            FinishScopeAndSplit(session, project, nodeId, scope, split, hasSplit, mixing, opt, added, res);
        }
        progress?.Invoke(todo.Count, todo.Count, "匯入結束");
        return res;
    }

    private static void Note(ExternalImportResult r, string m) { if (r.Messages.Count < 50) r.Messages.Add(m); }

    private static void FinishScopeAndSplit(StudioSession session, OpenProjectState project, string nodeId, FlowNodeImageScope? scope,
        DatasetSplitDocument split, bool hasSplit, bool mixing, ExternalImportOptions opt, List<(string Id, string Split)> added, ExternalImportResult res)
    {
        if (added.Count == 0) return;
        var policy = opt.SplitPolicy;
        var keep = scope?.Clone();
        keep?.ImageIds?.AddRange(added.Select(a => a.Id));
        if (scope?.ImageIds is not null)
        {
            if (opt.ApplyScopeChange) { FlowGraph.FindNode(project.Flow, nodeId)!.ImageScope = keep; session.Flows.Save(project.RootPath, project.Flow); }
            else res.PendingScope = keep;
        }
        var probe = new OpenProjectState { RootPath = project.RootPath, Document = project.Document, Catalog = project.Catalog, Tags = project.Tags, Flow = FlowGraph.Clone(project.Flow) };
        if (keep is not null) FlowGraph.FindNode(probe.Flow, nodeId)!.ImageScope = keep;
        var outside = added.Count - FlowNodeImageScopes.Filter(probe, nodeId, added.Select(a => a.Id).ToList()).Count;
        if (outside > 0) res.Messages.Add($"有 {outside} 張不在此節點的影像範圍內，請調整節點右鍵「此節點使用的影像」。");

        if (policy == ExternalSplitPolicy.None) return;
        if (policy == ExternalSplitPolicy.TrainOnlyWhenMixing && mixing)
        {
            // 混入時只放進訓練集，原有劃分完全不動。
            if (!hasSplit) { res.Messages.Add("此節點尚未劃分資料集，公開影像會和其他影像一起使用。"); return; }
            split.TrainImageIds.AddRange(added.Select(a => a.Id));
            res.AddedToTrain = added.Count;
        }
        else
        {
            if (added.All(a => a.Split.Length == 0))
            {
                if (hasSplit) { split.TrainImageIds.AddRange(added.Select(a => a.Id)); res.AddedToTrain = added.Count; }
                else return;
            }
            else foreach (var (id, s) in added)
            {
                if (s is "val" or "test") { split.TestImageIds.Add(id); res.AddedToTest++; }
                else { split.TrainImageIds.Add(id); res.AddedToTrain++; }
            }
        }
        if (!hasSplit) { split.Mode = DatasetSplitMode.Count; split.TrainRatio = res.AddedToTrain / (double)added.Count; }
        split.TrainCount = split.TrainImageIds.Count;
        session.Training.SaveSplit(project.RootPath, split);
    }
}
