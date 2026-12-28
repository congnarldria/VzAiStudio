namespace VzAiStudio.Core.Deployment;

/// <summary>產線後處理：腐蝕／膨脹與填孔。極速判定模式可略過。</summary>
public static class VzMaskPostProcessor
{
    /// <summary>依 runtime 設定處理類別遮罩。背景 0 不參與形態學目標類別以外的運算，改為對所有非零像素處理。</summary>
    public static byte[] Apply(byte[] mask, int width, int height, VzModelRuntimeConfig config)
    {
        ArgumentNullException.ThrowIfNull(mask);
        ArgumentNullException.ThrowIfNull(config);
        var current = (byte[])mask.Clone();
        if (config.FastDecisionMode)
            return current;

        int radius = Math.Max(0, config.MorphologyRadius);
        if (radius > 0)
        {
            if (config.MorphologyErodeFirst)
            {
                current = Morph(current, width, height, radius, erode: true);
                current = Morph(current, width, height, radius, erode: false);
            }
            else
            {
                current = Morph(current, width, height, radius, erode: false);
            }
        }

        if (config.FillHoles)
            FillHoles(current, width, height);
        return current;
    }

    private static byte[] Morph(byte[] mask, int width, int height, int radius, bool erode)
    {
        var dest = new byte[mask.Length];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool any = false;
                bool all = true;
                byte sample = 0;
                for (int dy = -radius; dy <= radius; dy++)
                {
                    int yy = y + dy;
                    if ((uint)yy >= (uint)height)
                    {
                        if (erode)
                            all = false;
                        continue;
                    }

                    for (int dx = -radius; dx <= radius; dx++)
                    {
                        int xx = x + dx;
                        if ((uint)xx >= (uint)width)
                        {
                            if (erode)
                                all = false;
                            continue;
                        }

                        byte v = mask[yy * width + xx];
                        if (erode)
                        {
                            if (v == 0)
                                all = false;
                            else
                                sample = v;
                        }
                        else if (v != 0)
                        {
                            any = true;
                            sample = v;
                        }
                    }
                }

                if (erode)
                    dest[y * width + x] = all ? sample : (byte)0;
                else
                    dest[y * width + x] = any ? sample : (byte)0;
            }
        }

        return dest;
    }

    private static void FillHoles(byte[] mask, int width, int height)
    {
        var reachable = new bool[mask.Length];
        var queue = new Queue<int>();

        void TryEnqueue(int x, int y)
        {
            if ((uint)x >= (uint)width || (uint)y >= (uint)height)
                return;
            int i = y * width + x;
            if (reachable[i] || mask[i] != 0)
                return;
            reachable[i] = true;
            queue.Enqueue(i);
        }

        for (int x = 0; x < width; x++)
        {
            TryEnqueue(x, 0);
            TryEnqueue(x, height - 1);
        }

        for (int y = 0; y < height; y++)
        {
            TryEnqueue(0, y);
            TryEnqueue(width - 1, y);
        }

        int[] dx = [1, -1, 0, 0];
        int[] dy = [0, 0, 1, -1];
        while (queue.Count > 0)
        {
            int i = queue.Dequeue();
            int x = i % width;
            int y = i / width;
            for (int k = 0; k < 4; k++)
                TryEnqueue(x + dx[k], y + dy[k]);
        }

        byte fill = 1;
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] != 0)
            {
                fill = mask[i];
                break;
            }
        }

        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] == 0 && !reachable[i])
                mask[i] = fill;
        }
    }
}
