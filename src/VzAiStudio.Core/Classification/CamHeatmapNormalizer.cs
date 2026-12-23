namespace VzAiStudio.Core.Classification;

/// <summary>CAM 熱力圖正規化到 0～1，供 WPF 疊層顯示。</summary>
public static class CamHeatmapNormalizer
{
    public static float[] Normalize(IReadOnlyList<float> raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (raw.Count == 0)
            return [];
        float min = raw.Min();
        float max = raw.Max();
        var dest = new float[raw.Count];
        float span = max - min;
        if (span < 1e-12f)
        {
            Array.Fill(dest, 0f);
            return dest;
        }

        for (int i = 0; i < raw.Count; i++)
            dest[i] = (raw[i] - min) / span;
        return dest;
    }

    /// <summary>由特徵圖與類別權重計算 CAM：ReLU(sum_k w_k * F_k)。</summary>
    public static float[] ComputeCam(float[] features, int channels, int height, int width, float[] classWeights)
    {
        if (features.Length < channels * height * width)
            throw new ArgumentException("特徵圖長度不足。");
        if (classWeights.Length < channels)
            throw new ArgumentException("類別權重長度不足。");
        var cam = new float[height * width];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float sum = 0;
                for (int c = 0; c < channels; c++)
                    sum += classWeights[c] * features[(c * height + y) * width + x];
                cam[y * width + x] = Math.Max(0, sum);
            }
        }

        return Normalize(cam);
    }
}
