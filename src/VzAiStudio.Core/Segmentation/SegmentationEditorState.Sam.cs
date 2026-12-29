using VzAiStudio.Core.Segmentation.Sam;

namespace VzAiStudio.Core.Segmentation;

/// <summary>SAM 智能標注：提示 → 預覽 → 加入或扣除目前類別。</summary>
public sealed partial class SegmentationEditorState
{
    public const string SamUsageHint = "左鍵點正點（綠＋）、右鍵或 Shift＋左鍵點負點（紅－）、左鍵拖曳拉框；Enter 加入，Shift＋Enter 扣除，Ctrl＋Z 撤回上一個提示，Esc 取消。產生草稿後可用筆刷／橡皮擦修正，再按接受寫入標注。";

    private byte[]? _samPreview;

    public SamPromptSet SamPrompts { get; } = new();
    public byte[]? SamPreviewMask => _samPreview;
    public bool HasSamPreview => _samPreview is not null;

    public void SetSamPreview(byte[]? mask)
    {
        if (mask is not null && mask.Length != Canvas.PixelCount)
            throw new SamException("SAM 遮罩尺寸與目前畫布不符。");
        // 複製一份，避免筆刷修正草稿時改到呼叫端持有的原始遮罩。
        _samPreview = mask is null ? null : (byte[])mask.Clone();
    }

    public void ClearSam()
    {
        SamPrompts.Clear();
        _samPreview = null;
    }

    /// <summary>捨棄草稿與提示，不改動正式標注。</summary>
    public void DiscardSam() => ClearSam();

    /// <summary>在 SAM 草稿上蓋印。erase 為 true 時擦成背景。不寫入正式標注。</summary>
    public void StampSamDraft(int x, int y, bool erase)
    {
        if (_samPreview is null)
            return;
        StampDraft(x, y, erase);
    }

    /// <summary>在 SAM 草稿上畫線，供筆刷／橡皮擦修正草稿。</summary>
    public void StampSamDraftLine(int x0, int y0, int x1, int y1, bool erase)
    {
        if (_samPreview is null)
            return;
        int dx = Math.Abs(x1 - x0), sx = x0 < x1 ? 1 : -1;
        int dy = -Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1;
        int err = dx + dy;
        int x = x0, y = y0;
        while (true)
        {
            StampDraft(x, y, erase);
            if (x == x1 && y == y1)
                break;
            int e2 = 2 * err;
            if (e2 >= dy) { err += dy; x += sx; }
            if (e2 <= dx) { err += dx; y += sy; }
        }
    }

    /// <summary>把預覽加入目前圖層的目前類別，或只從目前類別扣除。記入一步復原並觸發自動儲存。</summary>
    public SegmentationOperationResult ApplySamPreview(bool subtract)
    {
        if (_samPreview is not { } preview)
            return SegmentationOperationResult.Fail("目前沒有 SAM 預覽，請先點選目標或拉框。");

        ushort value = PaintValue();
        bool defect = Layer == AnnotationLayerType.Defect;
        byte[]? plane = defect ? null : Layer == AnnotationLayerType.FocusLearning ? Canvas.Focus : Canvas.Ignore;
        var target = new byte[preview.Length];
        int changed = 0;
        for (int i = 0; i < preview.Length; i++)
        {
            if (preview[i] == 0 || !Clip.Allows(i % Canvas.Width, i / Canvas.Width)) continue;
            bool same = defect ? Canvas.Defect[i] == value : plane![i] != 0;
            if (same != subtract) continue;
            target[i] = 1;
            changed++;
        }

        if (changed == 0)
            return SegmentationOperationResult.Fail(subtract ? "SAM 預覽範圍內沒有目前類別的標注可扣除。" : "SAM 預覽範圍內沒有可加入的像素。");

        Mutate(() =>
        {
            for (int i = 0; i < target.Length; i++)
            {
                if (target[i] == 0) continue;
                if (defect) Canvas.Defect[i] = subtract ? (ushort)0 : value;
                else plane![i] = subtract ? (byte)0 : (byte)1;
            }
            return new MaskRect(0, 0, Canvas.Width, Canvas.Height);
        });
        ClearSam();
        string what = defect ? $"類別「{Document.Palette.Classes.FirstOrDefault(c => c.Id == value)?.Name ?? value.ToString()}」" : "目前圖層";
        return SegmentationOperationResult.Ok((subtract ? $"已從{what}扣除 " : $"已加入{what} ") + $"{changed} 像素，可用 Ctrl＋Z 復原。");
    }

    private void StampDraft(int cx, int cy, bool erase)
    {
        var mask = _samPreview!;
        int size = MaskLimits.ClampBrush(BrushSize);
        int halfLow = (size - 1) / 2;
        int halfHigh = size / 2;
        double radius = size / 2.0;
        double radiusSq = radius * radius + 1e-6;
        bool square = erase
            ? EraserShape == EraserShape.Square
            : BrushShape == BrushShape.Square;
        byte value = erase ? (byte)0 : (byte)1;
        for (int y = cy - halfLow; y <= cy + halfHigh; y++)
        {
            for (int x = cx - halfLow; x <= cx + halfHigh; x++)
            {
                if ((uint)x >= (uint)Canvas.Width || (uint)y >= (uint)Canvas.Height)
                    continue;
                if (!Clip.Allows(x, y))
                    continue;
                int dx = x - cx, dy = y - cy;
                if (!square && dx * dx + dy * dy > radiusSq)
                    continue;
                mask[y * Canvas.Width + x] = value;
            }
        }
    }
}
