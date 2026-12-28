using VzAiStudio.Core.Deployment;

namespace VzAiStudio.Tests.TestSupport;

/// <summary>
/// 確定性分割後端：不呼叫原生 DLL，依階段識別碼畫出固定遮罩，供多段管線單元測試使用。
/// </summary>
internal sealed class DeterministicStageBackend : IVzStageInferenceBackend
{
    public int InferCount { get; private set; }

    public VzStageInferenceOutput Infer(VzStageInferenceRequest request)
    {
        InferCount++;
        int w = request.Image.Width;
        int h = request.Image.Height;
        var mask = new byte[w * h];
        var scores = new float[w * h];

        if (string.Equals(request.StageId, "upstream", StringComparison.OrdinalIgnoreCase))
        {
            // 在原圖固定位置畫出「工件」類別 1。
            Fill(mask, scores, w, h, 20, 16, 24, 16, 1, 0.95f);
        }
        else if (string.Equals(request.StageId, "downstream", StringComparison.OrdinalIgnoreCase))
        {
            // 在裁切小圖中央畫出「刮痕」類別 2。
            int x = Math.Max(0, w / 2 - 2);
            int y = Math.Max(0, h / 2 - 2);
            Fill(mask, scores, w, h, x, y, 4, 4, 2, 0.87f);
        }

        return new VzStageInferenceOutput
        {
            Success = true,
            Message = "確定性後端推論完成。",
            ClassMask = mask,
            Scores = scores,
            Width = w,
            Height = h,
            ElapsedMs = 1.25
        };
    }

    private static void Fill(byte[] mask, float[] scores, int width, int height, int x, int y, int rw, int rh, byte classId, float score)
    {
        int x1 = Math.Min(width, x + rw);
        int y1 = Math.Min(height, y + rh);
        for (int yy = Math.Max(0, y); yy < y1; yy++)
        {
            for (int xx = Math.Max(0, x); xx < x1; xx++)
            {
                int i = yy * width + xx;
                mask[i] = classId;
                scores[i] = score;
            }
        }
    }
}
