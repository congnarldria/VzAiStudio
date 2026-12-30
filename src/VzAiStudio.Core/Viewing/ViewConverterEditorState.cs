using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Viewing;

/// <summary>
/// 不依賴 WPF 的視圖轉換器編輯狀態。畫框、過濾、遮罩、切分、群組連動與 Undo／Redo 都經過這裡。
/// </summary>
public sealed class ViewConverterEditorState
{
    private const int MaxHistory = 80;
    private readonly List<ViewConverterDocument> _undo = new();
    private readonly List<ViewConverterDocument> _redo = new();
    private ViewConverterDocument _document;
    private readonly Dictionary<string, (double Width, double Height)> _imageSizes = new(StringComparer.OrdinalIgnoreCase);

    public ViewConverterEditorState(ViewConverterDocument document)
    {
        _document = document?.Clone() ?? throw new ArgumentNullException(nameof(document));
        Normalize(_document);
    }

    public ViewConverterDocument Document => _document;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public string? CurrentImageId { get; set; }
    public HashSet<string> SelectedViewIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<UpstreamResultRegion> UpstreamRegions { get; set; } = Array.Empty<UpstreamResultRegion>();
    public IReadOnlyList<ViewFilterSource> FilterSources { get; set; } = Array.Empty<ViewFilterSource>();

    public void SetImageSize(string imageId, double width, double height)
    {
        if (string.IsNullOrWhiteSpace(imageId))
            return;
        _imageSizes[imageId] = (Math.Max(width, ViewGeometry.MinViewSize), Math.Max(height, ViewGeometry.MinViewSize));
    }

    public (double Width, double Height) GetImageSize(string imageId)
    {
        if (_imageSizes.TryGetValue(imageId, out var size))
            return size;
        return (ViewGeometry.MinViewSize, ViewGeometry.MinViewSize);
    }

    public ImageViewState RequireCurrentImage()
    {
        if (string.IsNullOrWhiteSpace(CurrentImageId))
            throw new StudioException("請先選取一張影像。");
        return EnsureImage(CurrentImageId);
    }

    public ImageViewState EnsureImage(string imageId)
    {
        if (!_document.Images.TryGetValue(imageId, out var state))
        {
            state = CreateDefaultImageState(imageId);
            _document.Images[imageId] = state;
        }

        state.Views ??= [];
        state.Masks ??= [];
        if (state.Views.Count == 0)
            state.Views.Add(CreateDefaultView(imageId));
        return state;
    }

    public void EnsureImages(IEnumerable<(string ImageId, double Width, double Height)> images)
    {
        foreach (var image in images)
        {
            SetImageSize(image.ImageId, image.Width, image.Height);
            EnsureImage(image.ImageId);
        }
    }

    public ViewOperationResult Undo()
    {
        if (_undo.Count == 0)
            return ViewOperationResult.Fail("目前沒有可復原的視圖操作。");
        _redo.Add(_document.Clone());
        _document = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        SelectedViewIds.Clear();
        return ViewOperationResult.Ok("已復原上一步視圖操作。");
    }

    public ViewOperationResult Redo()
    {
        if (_redo.Count == 0)
            return ViewOperationResult.Fail("目前沒有可重做的視圖操作。");
        _undo.Add(_document.Clone());
        _document = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        SelectedViewIds.Clear();
        return ViewOperationResult.Ok("已重做視圖操作。");
    }

    public ViewOperationResult AddManualView(double x0, double y0, double x1, double y1)
    {
        return Mutate(() =>
        {
            var image = RequireCurrentImage();
            var minX = Math.Min(x0, x1);
            var minY = Math.Min(y0, y1);
            var width = Math.Abs(x1 - x0);
            var height = Math.Abs(y1 - y0);
            if (width < ViewGeometry.MinViewSize || height < ViewGeometry.MinViewSize)
                return ViewOperationResult.Fail("新視圖寬高必須大於 0。");

            var groupId = Guid.NewGuid().ToString("N");
            var view = new ViewItem
            {
                ViewId = Guid.NewGuid().ToString("N"),
                TransformGroupId = groupId,
                Cx = minX + width / 2.0,
                Cy = minY + height / 2.0,
                Width = width,
                Height = height,
                Source = ViewSourceKind.Manual
            };
            image.Views.Add(view);
            _document.TransformGroups[groupId] = CaptureParams(view);
            SelectedViewIds.Clear();
            SelectedViewIds.Add(view.ViewId);
            return ViewOperationResult.Ok("已新增手繪視圖。");
        });
    }

    public ViewOperationResult DeleteSelectedViews()
    {
        return Mutate(() =>
        {
            var image = RequireCurrentImage();
            int removed = image.Views.RemoveAll(v => SelectedViewIds.Contains(v.ViewId));
            if (removed == 0)
                return ViewOperationResult.Fail("請先選取要刪除的視圖。");
            SelectedViewIds.Clear();
            PruneUnusedGroups();
            return ViewOperationResult.Ok($"已刪除 {removed} 個視圖。");
        });
    }

    public ViewOperationResult DeleteAllViews()
    {
        return Mutate(() =>
        {
            var image = RequireCurrentImage();
            image.Views.Clear();
            SelectedViewIds.Clear();
            PruneUnusedGroups();
            return ViewOperationResult.Ok("已刪除目前影像的全部視圖。");
        });
    }

    public ViewOperationResult ResetToDefault()
    {
        return Mutate(() =>
        {
            var image = RequireCurrentImage();
            image.Views.Clear();
            image.Masks.RemoveAll(m => m.Source == ViewMaskSource.Auto);
            image.Views.Add(CreateDefaultView(image.ImageId));
            SelectedViewIds.Clear();
            PruneUnusedGroups();
            return ViewOperationResult.Ok("已恢復預設整張圖視圖。");
        });
    }

    public ViewOperationResult ApplyGroupParams(ViewTransformParams displayParams)
    {
        ArgumentNullException.ThrowIfNull(displayParams);
        return Mutate(() =>
        {
            var selected = GetSelectedViews();
            if (selected.Count == 0)
                return ViewOperationResult.Fail("請先選取要套用變換參數的視圖。");

            var image = RequireCurrentImage();
            var (imgW, imgH) = GetImageSize(image.ImageId);
            var groupIds = selected.Select(v => v.TransformGroupId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var groupId in groupIds)
            {
                var pixel = ToPixelParams(displayParams, imgW, imgH);
                var clamped = pixel.ErodeDilate;
                try
                {
                    clamped = ViewErodeDilate.ClampAmount(pixel.Width, pixel.Height, pixel.ErodeDilate, ViewCoordUnit.Pixel, imgW, imgH);
                }
                catch (StudioException ex)
                {
                    return ViewOperationResult.Fail(ex.Message);
                }

                pixel.ErodeDilate = clamped;
                var previous = _document.TransformGroups.TryGetValue(groupId, out var stored)
                    ? stored
                    : new ViewTransformParams();
                _document.TransformGroups[groupId] = pixel.Clone();
                foreach (var view in image.Views.Where(v => string.Equals(v.TransformGroupId, groupId, StringComparison.OrdinalIgnoreCase)))
                {
                    view.Width = Math.Max(ViewGeometry.MinViewSize, pixel.Width);
                    view.Height = Math.Max(ViewGeometry.MinViewSize, pixel.Height);
                    view.AngleDeg = ViewGeometry.NormalizeAngleDeg(pixel.AngleDeg);
                    view.ErodeDilate = pixel.ErodeDilate;
                    view.Cx += pixel.OffsetX - previous.OffsetX;
                    view.Cy += pixel.OffsetY - previous.OffsetY;
                }
            }

            return ViewOperationResult.Ok("已更新變換參數，同群組視圖已連動。");
        });
    }

    public ViewOperationResult MakeIndependentGroup()
    {
        return Mutate(() =>
        {
            var selected = GetSelectedViews();
            if (selected.Count == 0)
                return ViewOperationResult.Fail("請先選取要獨立成新群組的視圖。");

            foreach (var view in selected)
            {
                var newId = Guid.NewGuid().ToString("N");
                _document.TransformGroups[newId] = CaptureParams(view);
                view.TransformGroupId = newId;
            }

            PruneUnusedGroups();
            return ViewOperationResult.Ok("已將選取視圖獨立成新群組。");
        });
    }

    public ViewOperationResult SplitSelected(int cols, int rows, double gapX, double gapY)
    {
        return Mutate(() =>
        {
            var selected = GetSelectedViews();
            if (selected.Count != 1)
                return ViewOperationResult.Fail("劃分一次只能作用在一個視圖上。");

            var image = RequireCurrentImage();
            var source = selected[0];
            var groupId = Guid.NewGuid().ToString("N");
            IReadOnlyList<ViewItem> pieces;
            try
            {
                pieces = ViewGridSplitMerge.Split(source, cols, rows, gapX, gapY, groupId);
            }
            catch (StudioException ex)
            {
                return ViewOperationResult.Fail(ex.Message);
            }

            image.Views.RemoveAll(v => v.ViewId == source.ViewId);
            image.Views.AddRange(pieces);
            _document.TransformGroups[groupId] = CaptureParams(pieces[0]);
            SelectedViewIds.Clear();
            foreach (var piece in pieces)
                SelectedViewIds.Add(piece.ViewId);
            PruneUnusedGroups();
            return ViewOperationResult.Ok($"已劃分為 {pieces.Count} 個視圖。");
        });
    }

    public ViewOperationResult MergeSelected()
    {
        return Mutate(() =>
        {
            var selected = GetSelectedViews();
            if (selected.Count < 2)
                return ViewOperationResult.Fail("合併至少需要選取 2 個視圖。");

            var image = RequireCurrentImage();
            var groupId = Guid.NewGuid().ToString("N");
            ViewItem merged;
            try
            {
                merged = ViewGridSplitMerge.Merge(selected, groupId);
            }
            catch (StudioException ex)
            {
                return ViewOperationResult.Fail(ex.Message);
            }

            var ids = selected.Select(v => v.ViewId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            image.Views.RemoveAll(v => ids.Contains(v.ViewId));
            image.Views.Add(merged);
            _document.TransformGroups[groupId] = CaptureParams(merged);
            SelectedViewIds.Clear();
            SelectedViewIds.Add(merged.ViewId);
            PruneUnusedGroups();
            return ViewOperationResult.Ok("已合併為外接矩形視圖。");
        });
    }

    public ViewOperationResult GenerateAutoTiles()
    {
        return Mutate(() =>
        {
            var image = RequireCurrentImage();
            var (w, h) = GetImageSize(image.ImageId);
            IReadOnlyList<AutoSplitTile> tiles;
            try
            {
                tiles = AutoTilingEngine.Generate(w, h, _document.AutoSplit, image.Masks, image.InvertMask);
            }
            catch (StudioException ex)
            {
                return ViewOperationResult.Fail(ex.Message);
            }

            var groupId = Guid.NewGuid().ToString("N");
            image.Views.RemoveAll(v => v.Source == ViewSourceKind.AutoTile);
            foreach (var tile in tiles)
            {
                image.Views.Add(new ViewItem
                {
                    ViewId = Guid.NewGuid().ToString("N"),
                    TransformGroupId = groupId,
                    Cx = tile.X + tile.Width / 2.0,
                    Cy = tile.Y + tile.Height / 2.0,
                    Width = tile.Width,
                    Height = tile.Height,
                    Source = ViewSourceKind.AutoTile,
                    TileRow = tile.Row,
                    TileCol = tile.Col
                });
            }

            if (tiles.Count > 0)
            {
                _document.TransformGroups[groupId] = new ViewTransformParams
                {
                    Width = tiles[0].Width,
                    Height = tiles[0].Height
                };
            }

            _document.AutoSplit.Enabled = true;
            SelectedViewIds.Clear();
            return ViewOperationResult.Ok($"已產生 {tiles.Count} 個可編輯自動切分視圖。");
        });
    }

    public ViewOperationResult SaveAutoSplitSettings(AutoSplitSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Mutate(() =>
        {
            try
            {
                AutoTilingEngine.ResolveOverlap(settings.TileWidth, settings);
                AutoTilingEngine.ResolveOverlap(settings.TileHeight, settings);
            }
            catch (StudioException ex)
            {
                return ViewOperationResult.Fail(ex.Message);
            }

            _document.AutoSplit = settings.Clone();
            return ViewOperationResult.Ok("已儲存自動切分預設組態。");
        });
    }

    public ViewOperationResult GenerateAutoMask()
    {
        return Mutate(() =>
        {
            var image = RequireCurrentImage();
            var (w, h) = GetImageSize(image.ImageId);
            var result = ViewMaskEngine.TryBuildAutoMasks(
                image.ImageId,
                UpstreamRegions,
                image.UseFullImageAsTestMaskSource,
                w,
                h,
                out var masks);
            if (!result.Success)
                return result;

            image.Masks.RemoveAll(m => m.Source == ViewMaskSource.Auto);
            image.Masks.AddRange(masks);
            image.AutoMaskEnabled = true;
            return result;
        });
    }

    public ViewOperationResult AddManualMask(ViewMaskRegion mask)
    {
        ArgumentNullException.ThrowIfNull(mask);
        return Mutate(() =>
        {
            var image = RequireCurrentImage();
            if (string.IsNullOrWhiteSpace(mask.Id))
                mask.Id = Guid.NewGuid().ToString("N");
            mask.Source = ViewMaskSource.Manual;
            image.Masks.Add(mask.Clone());
            return ViewOperationResult.Ok("已新增手動遮罩。");
        });
    }

    public ViewOperationResult DeleteMask(string maskId)
    {
        return Mutate(() =>
        {
            var image = RequireCurrentImage();
            int removed = image.Masks.RemoveAll(m => string.Equals(m.Id, maskId, StringComparison.OrdinalIgnoreCase));
            return removed == 0
                ? ViewOperationResult.Fail("找不到要刪除的遮罩。")
                : ViewOperationResult.Ok("已刪除遮罩。");
        });
    }

    public ViewOperationResult SetInvertMask(bool invert)
    {
        return Mutate(() =>
        {
            RequireCurrentImage().InvertMask = invert;
            return ViewOperationResult.Ok(invert ? "已開啟反選遮罩。" : "已關閉反選遮罩。");
        });
    }

    public ViewOperationResult SetUseFullImageTestMask(bool enabled)
    {
        return Mutate(() =>
        {
            RequireCurrentImage().UseFullImageAsTestMaskSource = enabled;
            return ViewOperationResult.Ok(enabled ? "已允許用整張圖作為測試遮罩來源。" : "已關閉整張圖測試遮罩來源。");
        });
    }

    public ViewOperationResult UpdateFilter(ViewFilterSettings filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return Mutate(() =>
        {
            _document.Filter = filter.Clone();
            return ViewOperationResult.Ok("已更新視圖過濾條件。");
        });
    }

    public ViewOperationResult ApplyViewTags(IEnumerable<string> viewIds, IEnumerable<string> tagIds, TagCatalogDocument tags)
    {
        return MutateViewTags(viewIds, tagIds, tags, add: true, toggle: false);
    }

    public ViewOperationResult RemoveViewTags(IEnumerable<string> viewIds, IEnumerable<string> tagIds, TagCatalogDocument tags)
    {
        return MutateViewTags(viewIds, tagIds, tags, add: false, toggle: false);
    }

    public ViewOperationResult ToggleViewTag(IEnumerable<string> viewIds, string tagId, TagCatalogDocument tags)
    {
        return MutateViewTags(viewIds, [tagId], tags, add: true, toggle: true);
    }

    public int RemoveViewTagReferences(string tagId)
    {
        int affected = 0;
        foreach (var image in _document.Images.Values)
        {
            foreach (var view in image.Views)
            {
                int removed = view.ViewTagIds.RemoveAll(id => string.Equals(id, tagId, StringComparison.OrdinalIgnoreCase));
                if (removed > 0)
                    affected++;
            }
        }

        return affected;
    }

    public ViewChangeDetectionResult DetectLargeChange(ViewChangeThresholds? thresholds = null) =>
        ViewChangeDetector.DetectDocument(_document, thresholds);

    public ViewOperationResult Apply(bool confirmLargeChange, bool downstreamIsClassifyLike)
    {
        var detection = DetectLargeChange();
        if (downstreamIsClassifyLike && detection.IsLargeChange && _document.LastApplied.Count > 0 && !confirmLargeChange)
            return ViewOperationResult.Fail(ViewChangeDetector.WarningMessage);

        return Mutate(() =>
        {
            _document.LastApplied = _document.Images.Select(p => new AppliedViewSnapshot
            {
                ImageId = p.Key,
                Views = p.Value.Views.Select(v => v.Clone()).ToList()
            }).ToList();
            _document.Applied = true;
            return ViewOperationResult.Ok("已套用視圖轉換器。");
        });
    }

    public bool IsImageKept(string imageId)
    {
        var source = FilterSources.FirstOrDefault(s => string.Equals(s.ImageId, imageId, StringComparison.OrdinalIgnoreCase))
                     ?? new ViewFilterSource { ImageId = imageId, Judgment = JudgmentStatus.Unknown };
        return ViewFilterEngine.ShouldKeep(source, _document.Filter);
    }

    public ViewTransformParams? GetSelectedGroupParamsForDisplay()
    {
        var selected = GetSelectedViews();
        if (selected.Count == 0)
            return null;
        var view = selected[0];
        var pixel = CaptureParams(view);
        var image = RequireCurrentImage();
        var (w, h) = GetImageSize(image.ImageId);
        if (!_document.TransformGroups.TryGetValue(view.TransformGroupId, out var stored))
            stored = pixel;
        var unit = stored.Unit;
        return new ViewTransformParams
        {
            Width = ViewUnitConverter.ToDisplay(view.Width, unit, w),
            Height = ViewUnitConverter.ToDisplay(view.Height, unit, h),
            OffsetX = ViewUnitConverter.ToDisplay(stored.OffsetX, unit, w),
            OffsetY = ViewUnitConverter.ToDisplay(stored.OffsetY, unit, h),
            AngleDeg = view.AngleDeg,
            ErodeDilate = unit == ViewCoordUnit.Percent
                ? ViewUnitConverter.PixelToPercentX(view.ErodeDilate, w)
                : view.ErodeDilate,
            Unit = unit
        };
    }

    public void SelectView(string? viewId, bool additive)
    {
        if (!additive)
            SelectedViewIds.Clear();
        if (!string.IsNullOrWhiteSpace(viewId))
        {
            if (additive && SelectedViewIds.Contains(viewId))
                SelectedViewIds.Remove(viewId);
            else
                SelectedViewIds.Add(viewId);
        }
    }

    public ViewItem? HitView(double x, double y)
    {
        if (string.IsNullOrWhiteSpace(CurrentImageId) || !_document.Images.TryGetValue(CurrentImageId, out var image))
            return null;
        for (int i = image.Views.Count - 1; i >= 0; i--)
        {
            if (ViewGeometry.ContainsPoint(image.Views[i], x, y))
                return image.Views[i];
        }

        return null;
    }

    public void MoveSelected(double dx, double dy, bool recordHistory)
    {
        if (recordHistory)
            PushHistory();
        foreach (var view in GetSelectedViews())
        {
            view.Cx += dx;
            view.Cy += dy;
        }
    }

    public void ReplaceDocument(ViewConverterDocument document)
    {
        _document = document.Clone();
        Normalize(_document);
        _undo.Clear();
        _redo.Clear();
        SelectedViewIds.Clear();
    }

    private ViewOperationResult MutateViewTags(
        IEnumerable<string> viewIds,
        IEnumerable<string> tagIds,
        TagCatalogDocument tags,
        bool add,
        bool toggle)
    {
        return Mutate(() =>
        {
            var viewTagIds = RequireViewTags(tags, tagIds);
            var views = ResolveViews(viewIds);
            if (views.Count == 0)
                return ViewOperationResult.Fail("請先選取至少一個視圖。");

            if (toggle)
            {
                bool allHave = views.All(v => v.ViewTagIds.Any(id => string.Equals(id, viewTagIds[0], StringComparison.OrdinalIgnoreCase)));
                foreach (var view in views)
                {
                    if (allHave)
                        view.ViewTagIds.RemoveAll(id => string.Equals(id, viewTagIds[0], StringComparison.OrdinalIgnoreCase));
                    else if (!view.ViewTagIds.Any(id => string.Equals(id, viewTagIds[0], StringComparison.OrdinalIgnoreCase)))
                        view.ViewTagIds.Add(viewTagIds[0]);
                }

                return ViewOperationResult.Ok(allHave ? "已從選取視圖移除視圖 Tag。" : "已為選取視圖加上視圖 Tag。");
            }

            foreach (var view in views)
            {
                foreach (var tagId in viewTagIds)
                {
                    if (add)
                    {
                        if (!view.ViewTagIds.Any(id => string.Equals(id, tagId, StringComparison.OrdinalIgnoreCase)))
                            view.ViewTagIds.Add(tagId);
                    }
                    else
                    {
                        view.ViewTagIds.RemoveAll(id => string.Equals(id, tagId, StringComparison.OrdinalIgnoreCase));
                    }
                }
            }

            return ViewOperationResult.Ok(add ? "已為選取視圖加上視圖 Tag。" : "已從選取視圖移除視圖 Tag。");
        });
    }

    private List<ViewItem> GetSelectedViews()
    {
        if (string.IsNullOrWhiteSpace(CurrentImageId) || !_document.Images.TryGetValue(CurrentImageId, out var image))
            return [];
        return image.Views.Where(v => SelectedViewIds.Contains(v.ViewId)).ToList();
    }

    private List<ViewItem> ResolveViews(IEnumerable<string> viewIds)
    {
        var ids = viewIds?.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.OrdinalIgnoreCase)
                  ?? [];
        var result = new List<ViewItem>();
        foreach (var image in _document.Images.Values)
            result.AddRange(image.Views.Where(v => ids.Contains(v.ViewId)));
        return result;
    }

    private static List<string> RequireViewTags(TagCatalogDocument tags, IEnumerable<string> tagIds)
    {
        var result = new List<string>();
        foreach (var tagId in tagIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var tag = tags.Tags.FirstOrDefault(t => string.Equals(t.Id, tagId, StringComparison.OrdinalIgnoreCase));
            if (tag is null)
                throw new StudioException("找不到指定的 Tag。");
            if (tag.Kind != TagKind.View)
                throw new StudioException("只能把視圖 Tag 指派到個別視圖。");
            result.Add(tag.Id);
        }

        if (result.Count == 0)
            throw new StudioException("請至少指定一個視圖 Tag。");
        return result;
    }

    private ViewItem CreateDefaultView(string imageId)
    {
        var (w, h) = GetImageSize(imageId);
        var groupId = Guid.NewGuid().ToString("N");
        var view = new ViewItem
        {
            ViewId = Guid.NewGuid().ToString("N"),
            TransformGroupId = groupId,
            Cx = w / 2.0,
            Cy = h / 2.0,
            Width = w,
            Height = h,
            Source = ViewSourceKind.Default
        };
        _document.TransformGroups[groupId] = CaptureParams(view);
        return view;
    }

    private ImageViewState CreateDefaultImageState(string imageId) => new()
    {
        ImageId = imageId,
        Views = [CreateDefaultView(imageId)]
    };

    private static ViewTransformParams CaptureParams(ViewItem view) => new()
    {
        Width = view.Width,
        Height = view.Height,
        OffsetX = 0,
        OffsetY = 0,
        AngleDeg = view.AngleDeg,
        ErodeDilate = view.ErodeDilate,
        Unit = ViewCoordUnit.Pixel
    };

    private static ViewTransformParams ToPixelParams(ViewTransformParams display, double imgW, double imgH)
    {
        return new ViewTransformParams
        {
            Width = ViewUnitConverter.ToPixel(display.Width, display.Unit, imgW),
            Height = ViewUnitConverter.ToPixel(display.Height, display.Unit, imgH),
            OffsetX = ViewUnitConverter.ToPixel(display.OffsetX, display.Unit, imgW),
            OffsetY = ViewUnitConverter.ToPixel(display.OffsetY, display.Unit, imgH),
            AngleDeg = display.AngleDeg,
            ErodeDilate = display.Unit == ViewCoordUnit.Percent
                ? ViewUnitConverter.PercentToPixelX(display.ErodeDilate, imgW)
                : display.ErodeDilate,
            Unit = display.Unit
        };
    }

    private void PruneUnusedGroups()
    {
        var used = _document.Images.Values.SelectMany(i => i.Views).Select(v => v.TransformGroupId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _document.TransformGroups.Keys.ToList())
        {
            if (!used.Contains(key))
                _document.TransformGroups.Remove(key);
        }
    }

    private ViewOperationResult Mutate(Func<ViewOperationResult> action)
    {
        var snapshot = _document.Clone();
        PushHistory();
        try
        {
            var result = action();
            if (!result.Success)
            {
                _document = snapshot;
                if (_undo.Count > 0)
                    _undo.RemoveAt(_undo.Count - 1);
            }

            return result;
        }
        catch (StudioException ex)
        {
            _document = snapshot;
            if (_undo.Count > 0)
                _undo.RemoveAt(_undo.Count - 1);
            return ViewOperationResult.Fail(ex.Message);
        }
    }

    private void PushHistory()
    {
        _undo.Add(_document.Clone());
        if (_undo.Count > MaxHistory)
            _undo.RemoveAt(0);
        _redo.Clear();
    }

    public static void Normalize(ViewConverterDocument document)
    {
        document.TransformGroups ??= new Dictionary<string, ViewTransformParams>(StringComparer.OrdinalIgnoreCase);
        document.Images ??= new Dictionary<string, ImageViewState>(StringComparer.OrdinalIgnoreCase);
        document.Filter ??= new ViewFilterSettings();
        document.Filter.KeepNgClassIds ??= [];
        document.AutoSplit ??= new AutoSplitSettings();
        document.DynamicCrop ??= new ViewDynamicCropSettings();
        document.DynamicCrop.Clamp();
        document.LastApplied ??= [];
        foreach (var image in document.Images.Values)
        {
            image.Views ??= [];
            image.Masks ??= [];
            foreach (var view in image.Views)
            {
                view.ViewTagIds ??= [];
                if (string.IsNullOrWhiteSpace(view.ViewId))
                    view.ViewId = Guid.NewGuid().ToString("N");
                if (string.IsNullOrWhiteSpace(view.TransformGroupId))
                    view.TransformGroupId = Guid.NewGuid().ToString("N");
                if (view.Width <= 0)
                    view.Width = ViewGeometry.MinViewSize;
                if (view.Height <= 0)
                    view.Height = ViewGeometry.MinViewSize;
            }
        }
    }
}
