using System.Globalization;
using System.Text.Json;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.Viewing;

/// <summary>
/// P2-4：多型號 ROI 模板庫（區域建模概念）。
/// 從既有視圖轉換器擷取 ROI 與定位對齊規則建立模板，保存於模板庫資料夾，
/// 支援可攜式 .vzroi.json 匯出／匯入，並可依比例縮放、維持原像素尺寸或定位對齊三種模式套用到其他視圖。
/// 全程純 C#、純 CPU，不修改既有專案檔格式。
/// </summary>
public sealed class RoiTemplateLibraryService
{
    public const string FileExtension = ".vzroi.json";

    private readonly string _libraryDirectory;

    /// <summary>建立模板庫服務。未指定資料夾時使用使用者本機 AppData\VzAiStudio\roi-templates。</summary>
    public RoiTemplateLibraryService(string? libraryDirectory = null)
    {
        _libraryDirectory = string.IsNullOrWhiteSpace(libraryDirectory)
            ? DefaultLibraryDirectory
            : Path.GetFullPath(libraryDirectory);
    }

    public static string DefaultLibraryDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VzAiStudio",
        "roi-templates");

    public string LibraryDirectory => _libraryDirectory;

    // ---------------------------------------------------------------- 建立

    /// <summary>
    /// 從既有視圖轉換器文件與來源影像擷取 ROI（視圖與遮罩）及定位對齊規則，建立 ROI 模板。
    /// 名稱為空、來源影像尺寸無效或來源沒有任何 ROI 時，丟出繁體中文錯誤。
    /// </summary>
    /// <param name="document">來源視圖轉換器文件。</param>
    /// <param name="imageId">來源影像識別碼。</param>
    /// <param name="sourceImageWidth">來源影像寬（像素）。</param>
    /// <param name="sourceImageHeight">來源影像高（像素）。</param>
    /// <param name="name">模板名稱（必填）。</param>
    /// <param name="modelSeries">適用型號／系列。</param>
    /// <param name="description">區域建模說明。</param>
    /// <param name="viewTagNames">視圖 Tag 識別碼對名稱的對照，用於產生語義標籤（可省略）。</param>
    /// <param name="regionLabels">區域識別碼（視圖 ViewId 或遮罩 Id）對自訂語義標籤的對照（可省略）。</param>
    /// <param name="sourcePose">來源工件姿態（可省略；定位對齊套用時需要）。</param>
    public RoiTemplate CreateFromView(
        ViewConverterDocument document,
        string imageId,
        int sourceImageWidth,
        int sourceImageHeight,
        string name,
        string? modelSeries = null,
        string? description = null,
        IReadOnlyDictionary<string, string>? viewTagNames = null,
        IReadOnlyDictionary<string, string>? regionLabels = null,
        RoiTemplatePose? sourcePose = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (string.IsNullOrWhiteSpace(name))
            throw new StudioException("模板名稱不可為空，請輸入模板名稱。");
        if (string.IsNullOrWhiteSpace(imageId))
            throw new StudioException("請先選取來源影像。");
        if (sourceImageWidth <= 0 || sourceImageHeight <= 0)
            throw new StudioException($"來源影像尺寸無效：{sourceImageWidth}×{sourceImageHeight}，無法建立 ROI 模板。");
        if (document.Images is null || !document.Images.TryGetValue(imageId, out var state) || state is null)
            throw new StudioException("來源視圖轉換器中找不到這張影像的視圖資料，無法建立 ROI 模板。");

        double sw = sourceImageWidth;
        double sh = sourceImageHeight;
        var regions = new List<RoiTemplateRegion>();

        var views = state.Views ?? [];
        int viewIndex = 0;
        foreach (var view in views)
        {
            if (view is null)
                continue;
            // 系統自動建立的「整張圖預設視圖」不算使用者定義的 ROI。
            if (IsFullImageDefaultView(view, sw, sh) && views.Count >= 1 && (views.Count > 1 || (state.Masks?.Count ?? 0) > 0))
                continue;
            if (IsFullImageDefaultView(view, sw, sh))
                continue;

            viewIndex++;
            string label = ResolveLabel(regionLabels, view.ViewId, null);
            if (label.Length == 0 && viewTagNames is not null && view.ViewTagIds is { Count: > 0 })
            {
                label = string.Join("、", view.ViewTagIds
                    .Select(id => viewTagNames.TryGetValue(id, out var n) ? n : null)
                    .Where(n => !string.IsNullOrWhiteSpace(n)));
            }
            if (label.Length == 0)
                label = $"視圖{viewIndex}";

            regions.Add(new RoiTemplateRegion
            {
                RegionId = string.IsNullOrWhiteSpace(view.ViewId) ? Guid.NewGuid().ToString("N") : view.ViewId,
                Label = label,
                Kind = RoiTemplateRegionKind.View,
                RelCx = view.Cx / sw,
                RelCy = view.Cy / sh,
                RelWidth = view.Width / sw,
                RelHeight = view.Height / sh,
                AngleDeg = view.AngleDeg,
                ErodeDilate = view.ErodeDilate,
                RefCx = view.Cx,
                RefCy = view.Cy,
                RefWidth = view.Width,
                RefHeight = view.Height,
                ViewTagIds = view.ViewTagIds?.ToList() ?? [],
                ViewSource = view.Source
            });
        }

        int maskIndex = 0;
        foreach (var mask in state.Masks ?? [])
        {
            if (mask is null || mask.Points is null || mask.Points.Count == 0)
                continue;
            maskIndex++;
            string label = ResolveLabel(regionLabels, mask.Id, mask.Label);
            if (label.Length == 0)
                label = $"遮罩{maskIndex}";

            var bounds = ViewGeometry.BoundsOf(mask.Points);
            regions.Add(new RoiTemplateRegion
            {
                RegionId = string.IsNullOrWhiteSpace(mask.Id) ? Guid.NewGuid().ToString("N") : mask.Id,
                Label = label,
                Kind = RoiTemplateRegionKind.Mask,
                RelCx = (bounds.MinX + bounds.MaxX) / 2.0 / sw,
                RelCy = (bounds.MinY + bounds.MaxY) / 2.0 / sh,
                RelWidth = bounds.Width / sw,
                RelHeight = bounds.Height / sh,
                RefCx = (bounds.MinX + bounds.MaxX) / 2.0,
                RefCy = (bounds.MinY + bounds.MaxY) / 2.0,
                RefWidth = bounds.Width,
                RefHeight = bounds.Height,
                RelPoints = mask.Points.Select(p => new RoiTemplatePoint(p.X / sw, p.Y / sh)).ToList(),
                RefPoints = mask.Points.Select(p => new RoiTemplatePoint(p.X, p.Y)).ToList(),
                MaskShape = mask.Shape,
                MaskMode = mask.Mode,
                MaskSource = mask.Source
            });
        }

        if (regions.Count == 0)
            throw new StudioException("來源視圖沒有任何 ROI（只有整張圖預設視圖或完全沒有視圖與遮罩），請先繪製視圖或遮罩再存為模板。");

        var now = DateTime.UtcNow;
        var template = new RoiTemplate
        {
            TemplateId = Guid.NewGuid().ToString("N"),
            Name = name.Trim(),
            ModelSeries = modelSeries?.Trim() ?? "",
            Description = description?.Trim() ?? "",
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            SourceImageWidth = sourceImageWidth,
            SourceImageHeight = sourceImageHeight,
            SourceImageId = imageId,
            Regions = regions,
            AlignmentConfig = document.LocationAlign?.Clone(),
            SourcePose = sourcePose?.Clone()
        };
        ValidateTemplate(template);
        return template;
    }

    private static string ResolveLabel(IReadOnlyDictionary<string, string>? labels, string? id, string? fallback)
    {
        if (labels is not null && !string.IsNullOrWhiteSpace(id) && labels.TryGetValue(id, out var custom) && !string.IsNullOrWhiteSpace(custom))
            return custom.Trim();
        return string.IsNullOrWhiteSpace(fallback) ? "" : fallback.Trim();
    }

    private static bool IsFullImageDefaultView(ViewItem view, double width, double height)
    {
        if (view.Source != ViewSourceKind.Default)
            return false;
        const double eps = 1e-6;
        return Math.Abs(view.AngleDeg) < eps
            && Math.Abs(view.Cx - width / 2.0) < 0.5 + eps
            && Math.Abs(view.Cy - height / 2.0) < 0.5 + eps
            && Math.Abs(view.Width - width) < 0.5 + eps
            && Math.Abs(view.Height - height) < 0.5 + eps;
    }

    // ---------------------------------------------------------------- 模板庫

    /// <summary>儲存模板到模板庫。同名或同識別碼已存在且未允許覆蓋時，誠實回報錯誤。</summary>
    public string SaveTemplate(RoiTemplate template, bool overwrite = false, bool preserveTimestamps = false)
    {
        ArgumentNullException.ThrowIfNull(template);
        ValidateTemplate(template);
        Directory.CreateDirectory(_libraryDirectory);

        if (string.IsNullOrWhiteSpace(template.TemplateId))
            template.TemplateId = Guid.NewGuid().ToString("N");
        EnsureSafeId(template.TemplateId);

        var existing = LoadAllInternal();
        var conflicts = existing
            .Where(e => !string.Equals(e.Template.TemplateId, template.TemplateId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(e.Template.Name, template.Name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var sameId = existing.FirstOrDefault(e => string.Equals(e.Template.TemplateId, template.TemplateId, StringComparison.OrdinalIgnoreCase));

        if (!overwrite && (conflicts.Count > 0 || sameId.Template is not null))
        {
            string who = sameId.Template is not null ? $"識別碼 {template.TemplateId}" : $"名稱「{template.Name}」";
            throw new StudioException($"模板庫中已存在相同{who}的模板，若要覆蓋請確認覆蓋後再儲存。");
        }

        if (overwrite)
        {
            foreach (var c in conflicts)
                File.Delete(c.Path);
        }

        if (sameId.Template is not null)
            template.CreatedAtUtc = sameId.Template.CreatedAtUtc;
        if (template.CreatedAtUtc == default)
            template.CreatedAtUtc = DateTime.UtcNow;
        // 匯入既有模板時保留原更新時間，確保跨模板庫搬移後欄位完全一致。
        if (!preserveTimestamps || template.UpdatedAtUtc == default)
            template.UpdatedAtUtc = DateTime.UtcNow;

        string path = Path.Combine(_libraryDirectory, template.TemplateId + FileExtension);
        WriteTemplateFile(template, path);
        return path;
    }

    /// <summary>列出模板庫中的模板，可依型號（或名稱）關鍵字篩選。</summary>
    public List<RoiTemplateSummary> ListTemplates(string? modelSeriesKeyword = null)
    {
        var keyword = modelSeriesKeyword?.Trim() ?? "";
        return LoadAllInternal()
            .Where(e => keyword.Length == 0
                        || (e.Template.ModelSeries ?? "").Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        || (e.Template.Name ?? "").Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.Template.UpdatedAtUtc)
            .Select(e => new RoiTemplateSummary
            {
                TemplateId = e.Template.TemplateId,
                Name = e.Template.Name,
                ModelSeries = e.Template.ModelSeries,
                RegionCount = e.Template.Regions.Count,
                SourceImageWidth = e.Template.SourceImageWidth,
                SourceImageHeight = e.Template.SourceImageHeight,
                UpdatedAtUtc = e.Template.UpdatedAtUtc,
                FilePath = e.Path
            })
            .ToList();
    }

    /// <summary>依識別碼讀取模板。</summary>
    public RoiTemplate GetTemplate(string templateId)
    {
        if (string.IsNullOrWhiteSpace(templateId))
            throw new StudioException("請先選擇一個 ROI 模板。");
        var found = LoadAllInternal().FirstOrDefault(e => string.Equals(e.Template.TemplateId, templateId, StringComparison.OrdinalIgnoreCase));
        if (found.Template is null)
            throw new StudioException($"模板庫中找不到識別碼為 {templateId} 的 ROI 模板。");
        return found.Template.Clone();
    }

    /// <summary>依識別碼刪除模板。</summary>
    public void DeleteTemplate(string templateId)
    {
        if (string.IsNullOrWhiteSpace(templateId))
            throw new StudioException("請先選擇要刪除的 ROI 模板。");
        var found = LoadAllInternal().FirstOrDefault(e => string.Equals(e.Template.TemplateId, templateId, StringComparison.OrdinalIgnoreCase));
        if (found.Template is null)
            throw new StudioException($"模板庫中找不到識別碼為 {templateId} 的 ROI 模板，無法刪除。");
        File.Delete(found.Path);
    }

    private List<(string Path, RoiTemplate Template)> LoadAllInternal()
    {
        var list = new List<(string, RoiTemplate)>();
        if (!Directory.Exists(_libraryDirectory))
            return list;
        foreach (var file in Directory.EnumerateFiles(_libraryDirectory, "*" + FileExtension).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            // 損毀檔案不靜默略過，直接回報，避免使用者誤以為模板遺失。
            list.Add((file, ReadTemplateFile(file)));
        }
        return list;
    }

    // ---------------------------------------------------------------- 匯出／匯入

    /// <summary>匯出可攜式 .vzroi.json 單檔。</summary>
    public void ExportTemplateFile(RoiTemplate template, string filePath)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (string.IsNullOrWhiteSpace(filePath))
            throw new StudioException("請指定匯出檔案路徑。");
        ValidateTemplate(template);
        var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        WriteTemplateFile(template, filePath);
    }

    /// <summary>匯入可攜式 .vzroi.json 單檔，嚴格驗證格式、版本與座標合法性。</summary>
    public RoiTemplate ImportTemplateFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new StudioException("請指定要匯入的模板檔案路徑。");
        if (!File.Exists(filePath))
            throw new StudioException($"找不到要匯入的 ROI 模板檔案：{filePath}");
        return ReadTemplateFile(filePath);
    }

    private static void WriteTemplateFile(RoiTemplate template, string path)
    {
        string json = JsonSerializer.Serialize(template, JsonFileStore.Options);
        string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); } catch { /* 暫存檔清除失敗不影響結果 */ }
            }
        }
    }

    private static RoiTemplate ReadTemplateFile(string path)
    {
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            throw new StudioException($"無法讀取 ROI 模板檔案：{path}\n{ex.Message}", ex);
        }

        if (string.IsNullOrWhiteSpace(json))
            throw new StudioException($"ROI 模板檔案是空檔，內容已損毀：{path}");

        RoiTemplate? template;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new StudioException($"ROI 模板檔案格式錯誤（最外層必須是 JSON 物件）：{path}");
            foreach (var required in new[] { "format", "schemaVersion", "templateId", "name", "sourceImageWidth", "sourceImageHeight", "regions" })
            {
                if (!doc.RootElement.EnumerateObject().Any(p => string.Equals(p.Name, required, StringComparison.OrdinalIgnoreCase)))
                    throw new StudioException($"ROI 模板檔案缺少必填欄位「{required}」：{path}");
            }

            template = JsonSerializer.Deserialize<RoiTemplate>(json, JsonFileStore.Options);
        }
        catch (StudioException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw new StudioException($"ROI 模板檔案 JSON 格式損毀，無法解析：{path}\n{ex.Message}", ex);
        }

        if (template is null)
            throw new StudioException($"ROI 模板檔案內容為空：{path}");
        try
        {
            ValidateTemplate(template);
        }
        catch (StudioException ex)
        {
            throw new StudioException($"ROI 模板檔案內容不合法：{ex.Message}（{path}）", ex);
        }
        return template;
    }

    /// <summary>驗證模板格式、版本、必填欄位與座標合法性。</summary>
    public static void ValidateTemplate(RoiTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (!string.Equals(template.Format, RoiTemplate.FileFormat, StringComparison.Ordinal))
            throw new StudioException($"檔案格式標記不是「{RoiTemplate.FileFormat}」，不是 VzAiStudio ROI 模板。");
        if (template.SchemaVersion != RoiTemplate.CurrentSchemaVersion)
            throw new StudioException($"不支援的 ROI 模板版本 {template.SchemaVersion}（目前支援版本 {RoiTemplate.CurrentSchemaVersion}）。");
        if (string.IsNullOrWhiteSpace(template.Name))
            throw new StudioException("模板名稱不可為空。");
        if (string.IsNullOrWhiteSpace(template.TemplateId))
            throw new StudioException("模板缺少識別碼 TemplateId。");
        if (template.SourceImageWidth <= 0 || template.SourceImageHeight <= 0)
            throw new StudioException($"模板來源影像尺寸無效：{template.SourceImageWidth}×{template.SourceImageHeight}。");
        if (template.Regions is null || template.Regions.Count == 0)
            throw new StudioException("模板沒有任何區域。");

        for (int i = 0; i < template.Regions.Count; i++)
        {
            var r = template.Regions[i] ?? throw new StudioException($"模板第 {i + 1} 個區域是空的。");
            string who = $"第 {i + 1} 個區域「{(string.IsNullOrWhiteSpace(r.Label) ? r.RegionId : r.Label)}」";
            foreach (var (v, n) in new[] { (r.RelCx, "相對中心 X"), (r.RelCy, "相對中心 Y"), (r.RelWidth, "相對寬"), (r.RelHeight, "相對高"), (r.AngleDeg, "角度"), (r.RefCx, "參考中心 X"), (r.RefCy, "參考中心 Y"), (r.RefWidth, "參考寬"), (r.RefHeight, "參考高"), (r.ErodeDilate, "腐蝕膨脹") })
            {
                if (!double.IsFinite(v))
                    throw new StudioException($"{who}的{n}不是有效數值。");
            }

            if (r.Kind == RoiTemplateRegionKind.View)
            {
                if (r.RelWidth <= 0 || r.RelHeight <= 0 || r.RefWidth <= 0 || r.RefHeight <= 0)
                    throw new StudioException($"{who}的寬高必須大於 0。");
                if (Math.Abs(r.RelCx) > 10 || Math.Abs(r.RelCy) > 10 || r.RelWidth > 100 || r.RelHeight > 100)
                    throw new StudioException($"{who}的相對座標超出合理範圍。");
            }
            else
            {
                if (r.RefPoints is null || r.RefPoints.Count == 0 || r.RelPoints is null || r.RelPoints.Count != r.RefPoints.Count)
                    throw new StudioException($"{who}的遮罩頂點資料不完整。");
                if (r.MaskShape == ViewMaskShape.Polygon && r.RefPoints.Count < 3)
                    throw new StudioException($"{who}的多邊形遮罩至少需要 3 個頂點。");
                foreach (var p in r.RelPoints.Concat(r.RefPoints))
                {
                    if (p is null || !double.IsFinite(p.X) || !double.IsFinite(p.Y))
                        throw new StudioException($"{who}的遮罩頂點含有無效數值。");
                }
                if (r.RelPoints.Any(p => Math.Abs(p.X) > 10 || Math.Abs(p.Y) > 10))
                    throw new StudioException($"{who}的遮罩相對座標超出合理範圍。");
            }
        }

        if (template.SourcePose is { } pose &&
            (!double.IsFinite(pose.Cx) || !double.IsFinite(pose.Cy) || !double.IsFinite(pose.AngleDeg) || !double.IsFinite(pose.Scale) || pose.Scale <= 0))
            throw new StudioException("模板保存的來源工件姿態含有無效數值。");
    }

    private static void EnsureSafeId(string id)
    {
        if (id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.Contains("..", StringComparison.Ordinal) || id.Contains('/') || id.Contains('\\'))
            throw new StudioException($"模板識別碼「{id}」含有不能作為檔名的字元。");
    }

    // ---------------------------------------------------------------- 套用

    /// <summary>預覽套用結果，不修改目標視圖轉換器。</summary>
    public RoiTemplateApplyResult PreviewApply(
        RoiTemplate template,
        int targetImageWidth,
        int targetImageHeight,
        RoiTemplateApplyMode mode,
        RoiTemplateApplyOptions? options = null,
        string targetImageId = "")
    {
        return Compute(template, targetImageWidth, targetImageHeight, mode, options ?? new RoiTemplateApplyOptions(), targetImageId);
    }

    /// <summary>
    /// 將模板套用到目標視圖轉換器的指定影像。只更新該影像的視圖／遮罩（以及必要時的定位對齊規則），
    /// 其他影像與不相關設定完整保留。失敗時不修改目標文件並回傳繁體中文錯誤。
    /// </summary>
    public RoiTemplateApplyResult ApplyToView(
        RoiTemplate template,
        ViewConverterDocument target,
        string targetImageId,
        int targetImageWidth,
        int targetImageHeight,
        RoiTemplateApplyMode mode,
        RoiTemplateApplyOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        options ??= new RoiTemplateApplyOptions();
        if (string.IsNullOrWhiteSpace(targetImageId))
            return Fail(mode, targetImageId, targetImageWidth, targetImageHeight, "請先選取要套用模板的目標影像。");

        var computed = Compute(template, targetImageWidth, targetImageHeight, mode, options, targetImageId);
        if (!computed.Success)
            return computed;

        target.Images ??= new Dictionary<string, ImageViewState>(StringComparer.OrdinalIgnoreCase);
        target.TransformGroups ??= new Dictionary<string, ViewTransformParams>(StringComparer.OrdinalIgnoreCase);
        if (!target.Images.TryGetValue(targetImageId, out var state) || state is null)
        {
            state = new ImageViewState { ImageId = targetImageId };
            target.Images[targetImageId] = state;
        }
        state.Views ??= [];
        state.Masks ??= [];

        var viewRegions = computed.Regions.Where(r => r.Kind == RoiTemplateRegionKind.View).ToList();
        var maskRegions = computed.Regions.Where(r => r.Kind == RoiTemplateRegionKind.Mask).ToList();
        var sourceRegions = template.Regions.ToDictionary(r => r.RegionId, r => r, StringComparer.OrdinalIgnoreCase);

        int writtenViews = 0;
        int writtenMasks = 0;
        var notes = new List<string>();

        if (viewRegions.Count > 0)
        {
            if (options.ReplaceExistingViews)
                state.Views.Clear();
            foreach (var r in viewRegions)
            {
                sourceRegions.TryGetValue(r.RegionId, out var src);
                string groupId = Guid.NewGuid().ToString("N");
                var view = new ViewItem
                {
                    ViewId = Guid.NewGuid().ToString("N"),
                    TransformGroupId = groupId,
                    Cx = r.Cx,
                    Cy = r.Cy,
                    Width = r.Width,
                    Height = r.Height,
                    AngleDeg = r.AngleDeg,
                    ErodeDilate = src?.ErodeDilate ?? 0,
                    Source = mode == RoiTemplateApplyMode.LocationAligned ? ViewSourceKind.LocationAligned : ViewSourceKind.Manual,
                    ViewTagIds = src?.ViewTagIds?.ToList() ?? []
                };
                state.Views.Add(view);
                target.TransformGroups[groupId] = new ViewTransformParams
                {
                    Width = view.Width,
                    Height = view.Height,
                    AngleDeg = view.AngleDeg,
                    ErodeDilate = view.ErodeDilate
                };
                writtenViews++;
            }
            notes.Add($"已寫入 {writtenViews} 個視圖");
        }

        if (maskRegions.Count > 0)
        {
            // 只取代同一來源的模板遮罩會難以辨識，因此模板含遮罩時以模板遮罩取代目標影像既有遮罩，並在摘要中說明。
            int previous = state.Masks.Count;
            state.Masks.Clear();
            foreach (var r in maskRegions)
            {
                sourceRegions.TryGetValue(r.RegionId, out var src);
                state.Masks.Add(new ViewMaskRegion
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Shape = src?.MaskShape ?? ViewMaskShape.Polygon,
                    Mode = src?.MaskMode ?? ViewMaskMode.Exclude,
                    Source = ViewMaskSource.Manual,
                    Points = r.Points.ToList(),
                    Label = r.Label
                });
                writtenMasks++;
            }
            notes.Add(previous > 0
                ? $"已寫入 {writtenMasks} 個遮罩（取代原本 {previous} 個遮罩）"
                : $"已寫入 {writtenMasks} 個遮罩");
        }

        if (options.ReuseAlignmentConfig && template.AlignmentConfig is { } align)
        {
            target.LocationAlign ??= new ViewLocationAlignSettings();
            if (!target.LocationAlign.Enabled && align.Enabled)
            {
                target.LocationAlign = align.Clone();
                notes.Add("已沿用模板的定位對齊規則");
            }
            else if (target.LocationAlign.Enabled)
            {
                notes.Add("目標視圖已啟用定位對齊，保留目標原有的定位對齊設定");
            }
        }

        // 清除不再被任何影像引用的變換群組，避免殘留無用參數。
        var used = new HashSet<string>(target.Images.Values.SelectMany(s => s.Views ?? []).Select(v => v.TransformGroupId), StringComparer.OrdinalIgnoreCase);
        foreach (var key in target.TransformGroups.Keys.Where(k => !used.Contains(k)).ToList())
            target.TransformGroups.Remove(key);

        string summary = computed.Summary + "｜目標視圖轉換器：" + string.Join("，", notes) + "。其他影像與不相關設定保持不變。";
        return new RoiTemplateApplyResult
        {
            Success = true,
            Message = computed.Message,
            Mode = mode,
            TargetImageId = targetImageId,
            TargetImageWidth = targetImageWidth,
            TargetImageHeight = targetImageHeight,
            Regions = computed.Regions,
            WasClamped = computed.WasClamped,
            Warnings = computed.Warnings,
            HasAlignmentTransform = computed.HasAlignmentTransform,
            TranslationX = computed.TranslationX,
            TranslationY = computed.TranslationY,
            RotationDeg = computed.RotationDeg,
            ScaleRatio = computed.ScaleRatio,
            WrittenToTarget = true,
            WrittenViewCount = writtenViews,
            WrittenMaskCount = writtenMasks,
            Summary = summary
        };
    }

    private static RoiTemplateApplyResult Fail(RoiTemplateApplyMode mode, string imageId, int w, int h, string message) => new()
    {
        Success = false,
        Message = message,
        Summary = message,
        Mode = mode,
        TargetImageId = imageId ?? "",
        TargetImageWidth = w,
        TargetImageHeight = h
    };

    private static RoiTemplateApplyResult Compute(
        RoiTemplate template,
        int targetW,
        int targetH,
        RoiTemplateApplyMode mode,
        RoiTemplateApplyOptions options,
        string targetImageId)
    {
        if (template is null)
            return Fail(mode, targetImageId, targetW, targetH, "請先選擇要套用的 ROI 模板。");
        try
        {
            ValidateTemplate(template);
        }
        catch (StudioException ex)
        {
            return Fail(mode, targetImageId, targetW, targetH, "ROI 模板內容不合法：" + ex.Message);
        }
        if (targetW <= 0 || targetH <= 0)
            return Fail(mode, targetImageId, targetW, targetH, $"目標影像尺寸無效：{targetW}×{targetH}，無法套用 ROI 模板。");

        double sw = template.SourceImageWidth;
        double sh = template.SourceImageHeight;
        var warnings = new List<string>();
        var regions = new List<RoiTemplateAppliedRegion>();
        var inv = CultureInfo.InvariantCulture;

        // 每個「座標映射」描述來源像素 → 目標像素的轉換。
        var mappings = new List<Func<double, double, (double X, double Y)>>();
        var sizeScales = new List<(double Sx, double Sy, double AngleDelta)>();
        var targetIndices = new List<int>();
        bool hasTransform = false;
        double tx = 0, ty = 0, rot = 0, scaleRatio = 1;

        switch (mode)
        {
            case RoiTemplateApplyMode.ProportionalScale:
            {
                double sx = targetW / sw;
                double sy = targetH / sh;
                if (Math.Abs(sx - sy) > 1e-9)
                    warnings.Add(string.Create(inv, $"目標影像與來源影像長寬比不同（橫向 ×{sx:0.####}、縱向 ×{sy:0.####}），區域會被非等比拉伸。"));
                if (template.Regions.Any(r => r.Kind == RoiTemplateRegionKind.View && Math.Abs(NormalizeAngle(r.AngleDeg)) > 1e-9) && Math.Abs(sx - sy) > 1e-9)
                    warnings.Add("含旋轉視圖且非等比縮放時，旋轉矩形無法完全保持形狀，已依橫向／縱向比例分別縮放寬高，請人工確認。");
                mappings.Add((x, y) => (x * sx, y * sy));
                sizeScales.Add((sx, sy, 0));
                targetIndices.Add(1);
                scaleRatio = sx;
                tx = 0;
                ty = 0;
                break;
            }
            case RoiTemplateApplyMode.PixelPreserve:
            {
                double dx = (targetW - sw) / 2.0;
                double dy = (targetH - sh) / 2.0;
                string basis = "依相對中心換算";
                if (options.AlignmentOffset is { } off)
                {
                    if (!double.IsFinite(off.Dx) || !double.IsFinite(off.Dy))
                        return Fail(mode, targetImageId, targetW, targetH, "對齊偏移含有無效數值，無法套用 ROI 模板。");
                    dx = off.Dx;
                    dy = off.Dy;
                    basis = "依對齊偏移換算";
                }
                else if (template.SourcePose is { } sp && options.TargetPoses is { Count: > 0 })
                {
                    dx = options.TargetPoses[0].Cx - sp.Cx;
                    dy = options.TargetPoses[0].Cy - sp.Cy;
                    basis = "依來源與目標工件中心差換算";
                }
                double fdx = dx, fdy = dy;
                mappings.Add((x, y) => (x + fdx, y + fdy));
                sizeScales.Add((1, 1, 0));
                targetIndices.Add(1);
                hasTransform = true;
                tx = dx;
                ty = dy;
                warnings.Add(string.Create(inv, $"維持原像素尺寸，{basis}平移 ({dx:0.##}, {dy:0.##}) px。"));
                break;
            }
            case RoiTemplateApplyMode.LocationAligned:
            {
                var src = options.SourcePose ?? template.SourcePose;
                if (src is null)
                    return Fail(mode, targetImageId, targetW, targetH, "依定位對齊套用需要來源工件姿態，但模板未保存來源姿態，且未提供來源定位結果。");
                if (options.TargetPoses is null || options.TargetPoses.Count == 0)
                    return Fail(mode, targetImageId, targetW, targetH, "依定位對齊套用需要目標影像的定位／幾何匹配結果，但目前沒有任何目標工件姿態。");
                if (!IsValidPose(src.Cx, src.Cy, src.AngleDeg, src.Scale))
                    return Fail(mode, targetImageId, targetW, targetH, "來源工件姿態含有無效數值，無法依定位對齊套用。");

                bool compensateRotation = template.AlignmentConfig?.CompensateRotation ?? true;
                bool compensateScale = template.AlignmentConfig?.CompensateScale ?? true;
                for (int i = 0; i < options.TargetPoses.Count; i++)
                {
                    var tp = options.TargetPoses[i];
                    if (tp is null || !IsValidPose(tp.Cx, tp.Cy, tp.AngleDeg, tp.Scale))
                        return Fail(mode, targetImageId, targetW, targetH, $"第 {i + 1} 個目標工件姿態含有無效數值，無法依定位對齊套用。");

                    double delta = compensateRotation ? tp.AngleDeg - src.AngleDeg : 0;
                    double k = compensateScale ? tp.Scale / src.Scale : 1.0;
                    double srcAngle = compensateRotation ? src.AngleDeg : 0;
                    double dstAngle = compensateRotation ? tp.AngleDeg : 0;
                    double rs = -srcAngle * Math.PI / 180.0;
                    double rd = dstAngle * Math.PI / 180.0;
                    double cs = Math.Cos(rs), ss = Math.Sin(rs);
                    double cd = Math.Cos(rd), sd = Math.Sin(rd);
                    double scx = src.Cx, scy = src.Cy, tcx = tp.Cx, tcy = tp.Cy;
                    mappings.Add((x, y) =>
                    {
                        double ox = x - scx;
                        double oy = y - scy;
                        double lx = (ox * cs - oy * ss) / src.Scale * (compensateScale ? tp.Scale : src.Scale);
                        double ly = (ox * ss + oy * cs) / src.Scale * (compensateScale ? tp.Scale : src.Scale);
                        if (!compensateScale)
                        {
                            lx = ox * cs - oy * ss;
                            ly = ox * ss + oy * cs;
                        }
                        return (tcx + lx * cd - ly * sd, tcy + lx * sd + ly * cd);
                    });
                    sizeScales.Add((k, k, delta));
                    targetIndices.Add(i + 1);
                    if (i == 0)
                    {
                        hasTransform = true;
                        tx = tp.Cx - src.Cx;
                        ty = tp.Cy - src.Cy;
                        rot = LocationAlignmentEngine.NormalizeAngleDeg(delta);
                        scaleRatio = k;
                    }
                }
                break;
            }
            default:
                return Fail(mode, targetImageId, targetW, targetH, "不支援的 ROI 模板套用模式。");
        }

        bool anyClamped = false;
        for (int m = 0; m < mappings.Count; m++)
        {
            var map = mappings[m];
            var (sx, sy, angleDelta) = sizeScales[m];
            int targetIndex = targetIndices[m];
            foreach (var region in template.Regions)
            {
                string label = string.IsNullOrWhiteSpace(region.Label) ? "未命名區域" : region.Label;
                string prefix = mappings.Count > 1 ? $"目標工件 {targetIndex} 的" : "";
                if (region.Kind == RoiTemplateRegionKind.View)
                {
                    var c = map(region.RefCx, region.RefCy);
                    double w = region.RefWidth * sx;
                    double h = region.RefHeight * sy;
                    double angle = NormalizeAngle(region.AngleDeg + angleDelta);
                    var clamped = ClampRotatedRect(c.X, c.Y, w, h, angle, targetW, targetH);
                    if (clamped.Clamped)
                    {
                        anyClamped = true;
                        warnings.Add(string.Create(inv,
                            $"{prefix}區域「{label}」超出目標影像範圍（{targetW}×{targetH}），已{clamped.How}：原中心 ({c.X:0.##}, {c.Y:0.##})、寬 {w:0.##} × 高 {h:0.##} → 中心 ({clamped.Cx:0.##}, {clamped.Cy:0.##})、寬 {clamped.W:0.##} × 高 {clamped.H:0.##}。"));
                    }
                    regions.Add(new RoiTemplateAppliedRegion
                    {
                        RegionId = region.RegionId,
                        Label = region.Label,
                        Kind = RoiTemplateRegionKind.View,
                        TargetIndex = targetIndex,
                        Cx = clamped.Cx,
                        Cy = clamped.Cy,
                        Width = clamped.W,
                        Height = clamped.H,
                        AngleDeg = angle,
                        Points = ViewGeometry.GetCorners(clamped.Cx, clamped.Cy, clamped.W, clamped.H, angle).ToList(),
                        WasClamped = clamped.Clamped
                    });
                }
                else
                {
                    var pts = new List<ViewPoint>();
                    bool clamped = false;
                    foreach (var p in region.RefPoints)
                    {
                        var q = map(p.X, p.Y);
                        double qx = Math.Clamp(q.X, 0, targetW);
                        double qy = Math.Clamp(q.Y, 0, targetH);
                        if (Math.Abs(qx - q.X) > 1e-9 || Math.Abs(qy - q.Y) > 1e-9)
                            clamped = true;
                        pts.Add(new ViewPoint(qx, qy));
                    }
                    if (clamped)
                    {
                        anyClamped = true;
                        warnings.Add($"{prefix}遮罩「{label}」有頂點超出目標影像範圍（{targetW}×{targetH}），已將超出的頂點夾限到影像邊界。");
                    }
                    var b = ViewGeometry.BoundsOf(pts);
                    regions.Add(new RoiTemplateAppliedRegion
                    {
                        RegionId = region.RegionId,
                        Label = region.Label,
                        Kind = RoiTemplateRegionKind.Mask,
                        TargetIndex = targetIndex,
                        Cx = (b.MinX + b.MaxX) / 2.0,
                        Cy = (b.MinY + b.MaxY) / 2.0,
                        Width = b.Width,
                        Height = b.Height,
                        AngleDeg = 0,
                        Points = pts,
                        WasClamped = clamped
                    });
                }
            }
        }

        string modeText = mode switch
        {
            RoiTemplateApplyMode.ProportionalScale => "依影像比例縮放",
            RoiTemplateApplyMode.PixelPreserve => "維持原像素尺寸",
            _ => "依定位對齊自動貼合"
        };
        string summary = string.Create(inv,
            $"已依「{modeText}」計算 {regions.Count} 個區域（來源 {template.SourceImageWidth}×{template.SourceImageHeight} → 目標 {targetW}×{targetH}）")
            + (anyClamped ? "，其中有區域超出邊界並已夾限" : "，所有區域皆在目標影像範圍內");
        if (mode == RoiTemplateApplyMode.LocationAligned)
            summary += string.Create(inv, $"；對齊變換：平移 ({tx:0.##}, {ty:0.##}) px、旋轉 {rot:0.##}°、縮放 ×{scaleRatio:0.####}");

        return new RoiTemplateApplyResult
        {
            Success = true,
            Message = summary,
            Mode = mode,
            TargetImageId = targetImageId ?? "",
            TargetImageWidth = targetW,
            TargetImageHeight = targetH,
            Regions = regions,
            WasClamped = anyClamped,
            Warnings = warnings,
            HasAlignmentTransform = hasTransform,
            TranslationX = tx,
            TranslationY = ty,
            RotationDeg = rot,
            ScaleRatio = scaleRatio,
            Summary = summary
        };
    }

    private static bool IsValidPose(double cx, double cy, double angle, double scale) =>
        double.IsFinite(cx) && double.IsFinite(cy) && double.IsFinite(angle) && double.IsFinite(scale) && scale > 1e-6;

    private static double NormalizeAngle(double angleDeg) => LocationAlignmentEngine.NormalizeAngleDeg(angleDeg);

    /// <summary>
    /// 將旋轉矩形安全限制在 [0, W] × [0, H] 內：
    /// 軸對齊矩形直接夾限四邊；旋轉矩形若本身放得進影像，先平移回範圍內，放不進時等比縮小後再平移。
    /// </summary>
    private static (double Cx, double Cy, double W, double H, bool Clamped, string How) ClampRotatedRect(
        double cx, double cy, double w, double h, double angleDeg, double imgW, double imgH)
    {
        const double eps = 1e-9;
        bool axisAligned = Math.Abs(NormalizeAngle(angleDeg) % 180.0) < 1e-9 || Math.Abs(Math.Abs(NormalizeAngle(angleDeg)) - 180.0) < 1e-9;
        // 90 度的倍數也視為軸對齊（寬高互換）。
        double norm = Math.Abs(NormalizeAngle(angleDeg));
        bool swap = Math.Abs(norm - 90.0) < 1e-9;
        axisAligned = axisAligned || swap;

        if (axisAligned)
        {
            double ew = swap ? h : w;
            double eh = swap ? w : h;
            double left = cx - ew / 2.0, right = cx + ew / 2.0;
            double top = cy - eh / 2.0, bottom = cy + eh / 2.0;
            double nl = Math.Clamp(left, 0, imgW), nr = Math.Clamp(right, 0, imgW);
            double nt = Math.Clamp(top, 0, imgH), nb = Math.Clamp(bottom, 0, imgH);
            bool clamped = Math.Abs(nl - left) > eps || Math.Abs(nr - right) > eps || Math.Abs(nt - top) > eps || Math.Abs(nb - bottom) > eps;
            double ncw = nr - nl, nch = nb - nt;
            // 完全落在目標影像之外時，交集為零面積；保留最小尺寸並貼齊最近的影像邊界，避免產生零尺寸視圖。
            if (clamped && (ncw < ViewGeometry.MinViewSize || nch < ViewGeometry.MinViewSize))
            {
                if (ncw < ViewGeometry.MinViewSize)
                {
                    ncw = Math.Min(ViewGeometry.MinViewSize, imgW);
                    nl = Math.Clamp(left, 0, imgW - ncw);
                    nr = nl + ncw;
                }
                if (nch < ViewGeometry.MinViewSize)
                {
                    nch = Math.Min(ViewGeometry.MinViewSize, imgH);
                    nt = Math.Clamp(top, 0, imgH - nch);
                    nb = nt + nch;
                }
            }
            return ((nl + nr) / 2.0, (nt + nb) / 2.0, swap ? nch : ncw, swap ? ncw : nch, clamped, "裁切到影像邊界");
        }

        bool Inside(double ccx, double ccy, double ww, double hh) =>
            ViewGeometry.GetCorners(ccx, ccy, ww, hh, angleDeg).All(p => p.X >= -1e-7 && p.Y >= -1e-7 && p.X <= imgW + 1e-7 && p.Y <= imgH + 1e-7);

        if (Inside(cx, cy, w, h))
            return (cx, cy, w, h, false, "");

        double nw = w, nh = h;
        string how = "平移回影像範圍內";
        var b0 = ViewGeometry.GetAxisAlignedBounds(cx, cy, nw, nh, angleDeg);
        if (b0.Width > imgW + eps || b0.Height > imgH + eps)
        {
            double k = Math.Min(imgW / b0.Width, imgH / b0.Height);
            nw *= k;
            nh *= k;
            how = "等比縮小並平移回影像範圍內";
        }

        var b = ViewGeometry.GetAxisAlignedBounds(cx, cy, nw, nh, angleDeg);
        double shiftX = 0, shiftY = 0;
        if (b.MinX < 0) shiftX = -b.MinX;
        else if (b.MaxX > imgW) shiftX = imgW - b.MaxX;
        if (b.MinY < 0) shiftY = -b.MinY;
        else if (b.MaxY > imgH) shiftY = imgH - b.MaxY;
        double fx = cx + shiftX, fy = cy + shiftY;

        // 數值保護：若仍有角點些微超出，逐次微縮。
        for (int i = 0; i < 50 && !Inside(fx, fy, nw, nh); i++)
        {
            nw *= 0.999;
            nh *= 0.999;
        }
        return (fx, fy, nw, nh, true, how);
    }
}
