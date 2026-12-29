using VzAiStudio.Core.Segmentation.Sam;

namespace VzAiStudio.Core.Segmentation;

/// <summary>SAM 智能標注：提示 → 預覽 → 加入或扣除目前類別。</summary>
public sealed partial class SegmentationEditorState
{
    public const string SamUsageHint = "左鍵點正點（綠＋）、右鍵或 Shift＋左鍵點負點（紅－）、左鍵拖曳拉框；Enter 加入，Shift＋Enter 扣除，Ctrl＋Z 撤回上一個提示，Esc 取消。";

    private byte[]? _samPreview;

    public SamPromptSet SamPrompts { get; } = new();
    public byte[]? SamPreviewMask => _samPreview;

    public void SetSamPreview(byte[]? mask)
    {
        if (mask is not null && mask.Length != Canvas.PixelCount)
            throw new SamException("SAM 遮罩尺寸與目前畫布不符。");
        _samPreview = mask;
    }

    public void ClearSam()
    {
        SamPrompts.Clear();
        _samPreview = null;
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
}
