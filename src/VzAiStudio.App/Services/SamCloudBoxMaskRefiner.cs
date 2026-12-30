using VzAiStudio.Core.AutoLabeling;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Segmentation.Sam;
using VzAiStudio.Sam;

namespace VzAiStudio.App.Services;

/// <summary>雲端缺陷框轉遮罩：SAM 權重就緒時，對每個框做一次框提示。</summary>
public sealed class SamCloudBoxMaskRefiner : ICloudBoxMaskRefiner
{
    private SamEngine? _engine;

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
            var embedding = _engine.GetEmbedding(image, ct);
            mask = new byte[image.Width * image.Height];
            foreach (var box in boxes)
            {
                ct.ThrowIfCancellationRequested();
                if (box.Width < 2 || box.Height < 2)
                    continue;
                var rect = MaskRect.ClampTo(box.X, box.Y, box.Width, box.Height, image.Width, image.Height);
                if (rect.Width < 2 || rect.Height < 2)
                    continue;
                var prediction = _engine.Predict(embedding, new SamPromptSnapshot([], rect), ct);
                var part = prediction.ToMask();
                int n = Math.Min(mask.Length, part.Length);
                for (int i = 0; i < n; i++)
                {
                    if (part[i] != 0)
                        mask[i] = 1;
                }
            }

            note = "遮罩來自 SAM 框提示";
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            note = "SAM 框提示失敗，改用框內特徵貼邊：" + ex.Message;
            mask = [];
            return false;
        }
    }
}
