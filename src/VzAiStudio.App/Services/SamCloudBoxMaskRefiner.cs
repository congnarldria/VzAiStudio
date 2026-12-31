using VzAiStudio.Core.AutoLabeling;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Segmentation.Sam;
using VzAiStudio.Sam;

namespace VzAiStudio.App.Services;

/// <summary>缺陷框轉遮罩：SAM 權重就緒時，對每個框做框提示（小缺陷框自動走局部裁切放大以保留微小細節）。</summary>
public sealed class SamCloudBoxMaskRefiner : ICloudBoxMaskRefiner
{
    private readonly SamCropRefinementOptions _cropOptions;
    private SamEngine? _engine;

    public SamCloudBoxMaskRefiner(SamCropRefinementOptions? cropOptions = null)
    {
        _cropOptions = cropOptions ?? SamCropRefinementOptions.Default;
    }

    public bool TryBuildMask(
        RgbImageBuffer image,
        IReadOnlyList<CloudDefectBox> boxes,
        CancellationToken ct,
        out byte[] mask,
        out string note)
    {
        mask = [];
        note = "";
        var status = SamRuntime.ProbeWeights();
        if (!status.Ready || boxes.Count == 0)
            return false;

        try
        {
            _engine ??= SamRuntime.CreateEngine();
            SamEmbedding? fullEmbedding = null;
            mask = new byte[image.Width * image.Height];
            int localCropCount = 0;

            foreach (var box in boxes)
            {
                ct.ThrowIfCancellationRequested();
                if (box.Width < 2 || box.Height < 2)
                    continue;
                var rect = MaskRect.ClampTo(box.X, box.Y, box.Width, box.Height, image.Width, image.Height);
                if (rect.Width < 2 || rect.Height < 2)
                    continue;

                bool useCrop = SamLocalCropper.ShouldUseLocalCrop(image.Width, image.Height, rect, _cropOptions);
                if (useCrop)
                    localCropCount++;
                else
                    fullEmbedding ??= _engine.GetEmbedding(image, ct);

                var part = _engine.PredictBoxMask(image, rect, _cropOptions, fullEmbedding, ct);
                int n = Math.Min(mask.Length, part.Length);
                for (int i = 0; i < n; i++)
                {
                    if (part[i] != 0)
                        mask[i] = 1;
                }
            }

            note = localCropCount > 0
                ? $"遮罩來自 SAM 框提示（{_engine.Spec.Name}，其中 {localCropCount} 個小缺陷框已啟用局部裁切放大）"
                : $"遮罩來自 SAM 框提示（{_engine.Spec.Name}）";
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            note = "SAM 框提示失敗，改在框內自動像素標記：" + ex.Message;
            mask = [];
            return false;
        }
    }
}
