using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 不依賴 WPF 的分割標注編輯狀態。繪圖、智能標注預覽、Undo／Redo 與保存規則都經過這裡。
/// </summary>
public sealed partial class SegmentationEditorState
{
    private readonly MaskUndoStack _undo = new();
    private MaskCanvas? _strokeBefore;
    private byte[]? _smartPreview;

    public SegmentationEditorState(SegmentationAnnotationDocument document, MaskCanvas canvas)
    {
        Document = document ?? throw new ArgumentNullException(nameof(document));
        Canvas = canvas ?? throw new ArgumentNullException(nameof(canvas));
        LabelPaletteService.Normalize(Document.Palette);
        Clip = MaskClip.Full(canvas.Width, canvas.Height);
    }

    public SegmentationAnnotationDocument Document { get; }
    public MaskCanvas Canvas { get; private set; }
    public MaskClip Clip { get; set; }
    public AnnotationLayerType Layer { get; set; } = AnnotationLayerType.Defect;
    public int BrushSize { get; set; } = 8;
    public BrushShape BrushShape { get; set; } = BrushShape.Circle;
    public EraserShape EraserShape { get; set; } = EraserShape.Circle;
    public byte? EraseOnlyClassId { get; set; }
    public double MagicTolerance { get; set; } = 24;
    public bool MagicFillHoles { get; set; }
    public MaskRect? MagicRoi { get; set; }
    public bool SmartFillHoles { get; set; } = true;
    public bool SmartSmooth { get; set; } = true;
    public List<SmartAnnotationStroke> SmartStrokes { get; } = new();
    public ISmartSegmentationProvider SmartProvider { get; set; } = new SmartSegmentationEngine();
    public string CurrentImageId { get; set; } = "";
    public string CurrentViewId { get; set; } = ViewClipBuilder.FullViewId;
    public RgbImageBuffer? CurrentImage { get; set; }
    public byte[]? SmartPreviewMask => _smartPreview;
    public bool CanUndo => _undo.CanUndo;
    public bool CanRedo => _undo.CanRedo;
    /// <summary>筆刷或橡皮擦已按下、尚未結束這一筆。</summary>
    public bool HasOpenStroke => _strokeBefore is not null;

    public void ReplaceCanvas(MaskCanvas canvas, MaskClip clip)
    {
        Canvas = canvas;
        Clip = clip;
        _undo.Clear();
        _strokeBefore = null;
        _smartPreview = null;
        SmartStrokes.Clear();
        _edgeSnapPreview = null;
        _edgeSnapLastResult = null;
        ClearSam();
    }

    public void BeginStroke()
    {
        _strokeBefore = Canvas.Clone();
    }

    /// <summary>正式標注內容被修改（筆劃結束、填滿、復原、重做等）時觸發，供自動儲存使用。</summary>
    public event Action? AnnotationEdited;

    public void EndStroke()
    {
        if (_strokeBefore is null)
            return;
        _undo.Push(_strokeBefore, Canvas);
        _strokeBefore = null;
        AnnotationEdited?.Invoke();
    }

    /// <summary>取消尚未結束的這一筆，把畫布還原到按下之前，不留下半筆。</summary>
    public void CancelStroke()
    {
        if (_strokeBefore is null)
            return;
        Canvas.CopyFrom(_strokeBefore);
        _strokeBefore = null;
    }

    public void PaintStamp(int x, int y)
    {
        ushort paint = PaintValue();
        BrushStampEngine.Stamp(Canvas, Layer, x, y, BrushSize, BrushShape, paint, Clip, erase: false, eraseOnlyClass: null);
    }

    public void PaintLine(int x0, int y0, int x1, int y1, bool squareLine)
    {
        ushort paint = PaintValue();
        var shape = squareLine ? BrushShape.Square : BrushShape.Circle;
        BrushStampEngine.StampLine(Canvas, Layer, x0, y0, x1, y1, BrushSize, shape, paint, Clip, erase: false, eraseOnlyClass: null);
    }

    public void EraseStamp(int x, int y)
    {
        var shape = EraserShape == EraserShape.Square ? BrushShape.Square : BrushShape.Circle;
        BrushStampEngine.Stamp(Canvas, Layer, x, y, BrushSize, shape, 0, Clip, erase: true, eraseOnlyClass: EraseOnlyClassId);
    }

    public void EraseLine(int x0, int y0, int x1, int y1)
    {
        var shape = EraserShape == EraserShape.Square ? BrushShape.Square : BrushShape.Circle;
        BrushStampEngine.StampLine(Canvas, Layer, x0, y0, x1, y1, BrushSize, shape, 0, Clip, erase: true, eraseOnlyClass: EraseOnlyClassId);
    }

    public void FillPolygon(IReadOnlyList<MaskPoint> points)
    {
        Mutate(() => PolygonFillEngine.Fill(Canvas, Layer, points, PaintValue(), Clip));
    }

    public void FillCircle(int cx, int cy, double radius)
    {
        Mutate(() => PolygonFillEngine.FillCircle(Canvas, Layer, cx, cy, radius, PaintValue(), Clip));
    }

    public SegmentationOperationResult MagicWand(int x, int y)
    {
        if (CurrentImage is null)
            return SegmentationOperationResult.Fail("尚未載入影像像素，無法使用魔術棒。");
        Mutate(() =>
        {
            var selected = MagicWandEngine.Select(CurrentImage, x, y, MagicTolerance, MagicRoi, MagicFillHoles);
            return MagicWandEngine.ApplyToCanvas(Canvas, Layer, selected, PaintValue(), Clip);
        });
        return SegmentationOperationResult.Ok("已套用魔術棒選取。");
    }

    public void Invert()
    {
        Mutate(() =>
        {
            MorphologyEngine.Invert(Canvas, Layer, (byte)PaintValue(), Clip);
            return new MaskRect(0, 0, Canvas.Width, Canvas.Height);
        });
    }

    /// <summary>清空目前畫布（單一影像、單一視圖）目前圖層的全部標注，可復原，並觸發自動儲存。</summary>
    public SegmentationOperationResult ClearCurrentLayer()
    {
        string name = Layer switch
        {
            AnnotationLayerType.FocusLearning => "重點學習",
            AnnotationLayerType.Ignore => "不學習",
            _ => "缺陷"
        };
        bool any = Layer switch
        {
            AnnotationLayerType.FocusLearning => Canvas.HasAny(Canvas.Focus),
            AnnotationLayerType.Ignore => Canvas.HasAny(Canvas.Ignore),
            _ => Canvas.HasAnyDefect()
        };
        if (!any)
            return SegmentationOperationResult.Fail($"目前影像的「{name}」圖層沒有標注可清空。");

        Mutate(() =>
        {
            // 每個視圖有自己獨立的遮罩，所以直接清空這張遮罩的整個圖層。
            switch (Layer)
            {
                case AnnotationLayerType.FocusLearning: Array.Clear(Canvas.Focus); break;
                case AnnotationLayerType.Ignore: Array.Clear(Canvas.Ignore); break;
                default: Array.Clear(Canvas.Defect); break;
            }
            return new MaskRect(0, 0, Canvas.Width, Canvas.Height);
        });
        return SegmentationOperationResult.Ok($"已清空目前影像的「{name}」標注，可按 Ctrl+Z 復原。");
    }

    public SegmentationOperationResult Morphology(byte classId, int signedRadius, StructuringElementShape shape)
    {
        if (Layer == AnnotationLayerType.Defect)
        {
            try { LabelPaletteService.Require(Document.Palette, classId); }
            catch (StudioException ex) { return SegmentationOperationResult.Fail(ex.Message); }
        }

        Mutate(() => MorphologyEngine.ApplyToClass(Canvas, Layer, classId, signedRadius, shape, Clip));
        return SegmentationOperationResult.Ok(signedRadius >= 0 ? "已膨脹標注。" : "已腐蝕標注。");
    }

    public void AddSmartStroke(SmartStrokeKind kind, IReadOnlyList<MaskPoint> points, int radius)
    {
        SmartStrokes.Add(new SmartAnnotationStroke
        {
            Kind = kind,
            Radius = Math.Max(1, radius),
            Points = points.ToList()
        });
        _smartPreview = null;
    }

    public void ClearSmartStrokes()
    {
        SmartStrokes.Clear();
        _smartPreview = null;
    }

    public SmartSegmentationPreview PreviewSmart()
    {
        if (CurrentImage is null)
        {
            return new SmartSegmentationPreview
            {
                Success = false,
                Message = "尚未載入影像像素，無法執行智能標注。",
                Mask = [],
                Width = Canvas.Width,
                Height = Canvas.Height
            };
        }

        var preview = SmartProvider.Preview(CurrentImage, SmartStrokes, SmartFillHoles, SmartSmooth, MagicRoi);
        _smartPreview = preview.Success ? preview.Mask : null;
        return preview;
    }

    public SegmentationOperationResult ApplySmartPreview()
    {
        if (_smartPreview is null)
        {
            var preview = PreviewSmart();
            if (!preview.Success)
                return SegmentationOperationResult.Fail(preview.Message);
        }

        if (_smartPreview is null)
            return SegmentationOperationResult.Fail("沒有可套用的智能標注預覽。");

        Mutate(() => MagicWandEngine.ApplyToCanvas(Canvas, Layer, _smartPreview, PaintValue(), Clip));
        ClearSmartStrokes();
        return SegmentationOperationResult.Ok("已套用智能標注預覽。");
    }

    public void CancelSmartPreview()
    {
        _smartPreview = null;
    }

    public bool Undo()
    {
        _smartPreview = null;
        CancelEdgeSnapPreview();
        bool changed = _undo.Undo(Canvas);
        if (changed)
            AnnotationEdited?.Invoke();
        return changed;
    }

    public bool Redo()
    {
        _smartPreview = null;
        CancelEdgeSnapPreview();
        bool changed = _undo.Redo(Canvas);
        if (changed)
            AnnotationEdited?.Invoke();
        return changed;
    }

    public SegmentationOperationResult DeleteClass(byte classId, bool remapToDefault)
    {
        LabelClass label;
        try { label = LabelPaletteService.Require(Document.Palette, classId); }
        catch (StudioException ex) { return SegmentationOperationResult.Fail(ex.Message); }

        if (Document.Palette.Classes.Count <= 1)
            return SegmentationOperationResult.Fail("至少需要保留一個缺陷類別。");

        Mutate(() =>
        {
            if (remapToDefault)
            {
                byte target = Document.Palette.Classes.First(c => c.Id != classId).Id;
                Canvas.RemapClass(classId, target);
            }
            else
            {
                Canvas.ClearClass(classId);
            }

            return new MaskRect(0, 0, Canvas.Width, Canvas.Height);
        });

        Document.Palette.Classes.RemoveAll(c => c.Id == classId);
        LabelPaletteService.Normalize(Document.Palette);
        return SegmentationOperationResult.Ok($"已刪除類別「{label.Name}」並清理遮罩。");
    }

    /// <summary>把推理遮罩寫入缺陷圖層，並記入 Undo。</summary>
    public void ApplyPredictionMask(ushort[] mask)
    {
        ArgumentNullException.ThrowIfNull(mask);
        if (mask.Length != Canvas.Defect.Length)
            throw new Exceptions.StudioException("推理遮罩尺寸與目前畫布不符。");
        Mutate(() =>
        {
            Array.Copy(mask, Canvas.Defect, mask.Length);
            return new MaskRect(0, 0, Canvas.Width, Canvas.Height);
        });
    }

    public SegmentationOperationResult ValidateFocusSave()
    {
        if (!Canvas.HasAnyDefect())
            return SegmentationOperationResult.Fail("有缺陷標注的情況下才可以保存重點學習區域。目前沒有缺陷標注，已禁止保存重點學習區。");
        return SegmentationOperationResult.Ok("可以保存重點學習區域。");
    }

    public ushort PaintValue()
    {
        if (Layer != AnnotationLayerType.Defect)
            return 1;
        return LabelPaletteService.ResolvePaintId(Document.Palette);
    }

    private void Mutate(Func<MaskRect> action)
    {
        var before = Canvas.Clone();
        action();
        _undo.Push(before, Canvas);
        AnnotationEdited?.Invoke();
    }

    // ---------- 半自動貼邊標注（預覽 → 確認） ----------

    private byte[]? _edgeSnapPreview;
    private EdgeSnapMode _edgeSnapMode;
    private MaskRect _edgeSnapBox;
    private MaskPoint _edgeSnapSeed;
    private EdgeSnapResult? _edgeSnapLastResult;

    /// <summary>貼邊標注參數（靈敏度、排除暗背景、亮度閾值、平滑半徑）。</summary>
    public EdgeSnapOptions EdgeSnapOptions { get; } = new();

    /// <summary>目前的貼邊預覽遮罩；null 表示沒有預覽。預覽不會寫入正式標注。</summary>
    public byte[]? EdgeSnapPreviewMask => _edgeSnapPreview;

    /// <summary>最近一次貼邊運算結果（含輪廓與耗時）。</summary>
    public EdgeSnapResult? EdgeSnapLastResult => _edgeSnapLastResult;

    public bool HasEdgeSnapPreview => _edgeSnapPreview is not null;

    /// <summary>畫布疊加層要顯示的預覽：SAM 草稿優先，其次為智能標注預覽，再次為貼邊預覽。</summary>
    public byte[]? CombinedPreviewMask => _samPreview ?? _smartPreview ?? _edgeSnapPreview;

    /// <summary>貼邊框選：只產生預覽，不修改正式標注。</summary>
    public EdgeSnapResult PreviewEdgeSnapBox(MaskRect box)
    {
        _edgeSnapMode = EdgeSnapMode.Box;
        _edgeSnapBox = box;
        return RunEdgeSnap();
    }

    /// <summary>貼邊點選：只產生預覽，不修改正式標注。</summary>
    public EdgeSnapResult PreviewEdgeSnapPoint(int x, int y)
    {
        _edgeSnapMode = EdgeSnapMode.Point;
        _edgeSnapSeed = new MaskPoint(x, y);
        return RunEdgeSnap();
    }

    /// <summary>調整靈敏度等參數後，依上一次的框或點即時重算預覽。</summary>
    public EdgeSnapResult? RecomputeEdgeSnapPreview()
    {
        if (_edgeSnapLastResult is null && _edgeSnapPreview is null)
            return null;
        return RunEdgeSnap();
    }

    private EdgeSnapResult RunEdgeSnap()
    {
        EdgeSnapResult result;
        if (CurrentImage is null)
        {
            result = EdgeSnapResult.Empty(_edgeSnapMode, Canvas.Width, Canvas.Height, "尚未載入影像像素，無法執行貼邊標注。");
        }
        else if (CurrentImage.Width != Canvas.Width || CurrentImage.Height != Canvas.Height)
        {
            result = EdgeSnapResult.Empty(_edgeSnapMode, Canvas.Width, Canvas.Height, "影像尺寸與標注畫布不一致，無法執行貼邊標注。");
        }
        else
        {
            result = _edgeSnapMode == EdgeSnapMode.Box
                ? EdgeSnapEngine.SnapBox(CurrentImage, _edgeSnapBox, EdgeSnapOptions)
                : EdgeSnapEngine.SnapPoint(CurrentImage, _edgeSnapSeed.X, _edgeSnapSeed.Y, EdgeSnapOptions);
        }

        _edgeSnapLastResult = result;
        _edgeSnapPreview = result.Success ? result.Mask : null;
        return result;
    }

    /// <summary>套用貼邊預覽：寫入目前圖層與目前選中（或鎖定）的標籤，並記入 Undo。</summary>
    public SegmentationOperationResult ApplyEdgeSnapPreview()
    {
        if (_edgeSnapPreview is null)
            return SegmentationOperationResult.Fail("沒有可貼用的貼邊預覽，請先用「貼邊框選」或「貼邊點選」產生預覽。");
        var preview = _edgeSnapPreview;
        Mutate(() => MagicWandEngine.ApplyToCanvas(Canvas, Layer, preview, PaintValue(), Clip));
        _edgeSnapPreview = null;
        _edgeSnapLastResult = null;
        return SegmentationOperationResult.Ok("已套用貼邊預覽到目前標籤，可用「復原」還原；仍需按「保存」才會存檔。");
    }

    /// <summary>取消貼邊預覽：清除預覽，不改動正式標注。</summary>
    public void CancelEdgeSnapPreview()
    {
        _edgeSnapPreview = null;
        _edgeSnapLastResult = null;
    }

    /// <summary>設定外部 AI 不規則預標草稿遮罩（僅供畫布預覽，尚未寫入正式標注）。</summary>
    public void SetExternalPreviewMask(byte[]? mask)
    {
        if (mask is null)
        {
            _smartPreview = null;
            return;
        }
        if (mask.Length != Canvas.Width * Canvas.Height)
            return;
        _smartPreview = (byte[])mask.Clone();
    }

    /// <summary>套用外部 AI 不規則預標草稿遮罩到缺陷圖層指定類別，並記入 Undo 供復原與後續筆刷微調。</summary>
    public SegmentationOperationResult ApplyExternalPreviewMask(byte[] mask, byte targetClassId)
    {
        ArgumentNullException.ThrowIfNull(mask);
        if (mask.Length != Canvas.Width * Canvas.Height)
            return SegmentationOperationResult.Fail("預標草稿尺寸與目前標注畫布不一致，無法套用。");
        ushort paintValue = targetClassId > 0 ? targetClassId : PaintValue();
        Mutate(() => MagicWandEngine.ApplyToCanvas(Canvas, AnnotationLayerType.Defect, mask, paintValue, Clip));
        _smartPreview = null;
        return SegmentationOperationResult.Ok("已將 AI 不規則預標草稿寫入缺陷圖層。");
    }
}
