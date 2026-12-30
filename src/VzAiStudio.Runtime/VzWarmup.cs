using System;
using System.Collections.Generic;

namespace VzAiStudio.Runtime
{
    /// <summary>預熱參數。可由 <see cref="VzModelOpenOptions"/> 或 runtime_config.json 覆寫。</summary>
    public sealed class VzWarmupOptions
    {
        /// <summary>是否預熱。預設 true。</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>每一種代表性輸入至少跑幾次。預設 3。</summary>
        public int MinRuns { get; set; } = 3;

        /// <summary>每一種代表性輸入最多跑幾次。預設 5。</summary>
        public int MaxRuns { get; set; } = 5;

        /// <summary>連續兩次耗時相對差小於此比例即視為穩定。預設 0.15。</summary>
        public double StableRatio { get; set; } = 0.15;

        /// <summary>把未填或超出範圍的值夾回合法區間。</summary>
        public void Clamp()
        {
            MinRuns = Math.Max(1, Math.Min(32, MinRuns));
            MaxRuns = Math.Max(MinRuns, Math.Min(64, MaxRuns));
            if (StableRatio < 0.01) StableRatio = 0.01;
            if (StableRatio > 1.0) StableRatio = 1.0;
        }

        /// <summary>複製一份。</summary>
        public VzWarmupOptions Clone() => new VzWarmupOptions
        {
            Enabled = Enabled,
            MinRuns = MinRuns,
            MaxRuns = MaxRuns,
            StableRatio = StableRatio
        };
    }

    /// <summary>單一階段、單一種尺寸／批次的預熱結果。</summary>
    public sealed class VzWarmupStageResult
    {
        /// <summary>階段識別碼。</summary>
        public string StageId { get; set; } = "";
        /// <summary>階段名稱。</summary>
        public string StageName { get; set; } = "";
        /// <summary>預熱寬。</summary>
        public int Width { get; set; }
        /// <summary>預熱高。</summary>
        public int Height { get; set; }
        /// <summary>批次大小。</summary>
        public int Batch { get; set; }
        /// <summary>實際跑的次數。</summary>
        public int Runs { get; set; }
        /// <summary>此組合預熱總耗時（毫秒）。</summary>
        public double ElapsedMs { get; set; }
        /// <summary>最後一次耗時（毫秒）。</summary>
        public double LastMs { get; set; }
        /// <summary>是否在上限次數內達到穩定。</summary>
        public bool Stable { get; set; }
    }

    /// <summary>一次預熱的完整結果，供 API 回傳與寫入 log。</summary>
    public sealed class VzWarmupResult
    {
        /// <summary>是否實際執行了預熱。</summary>
        public bool Ran { get; set; }
        /// <summary>是否因設定而略過。</summary>
        public bool Skipped { get; set; }
        /// <summary>全部階段合計次數。</summary>
        public int TotalRuns { get; set; }
        /// <summary>預熱總耗時（毫秒）。</summary>
        public double ElapsedMs { get; set; }
        /// <summary>最後一次推論耗時（毫秒）。</summary>
        public double LastMs { get; set; }
        /// <summary>各階段明細。</summary>
        public List<VzWarmupStageResult> Stages { get; set; } = new List<VzWarmupStageResult>();
        /// <summary>繁體中文摘要。</summary>
        public string Message { get; set; } = "";
    }

    /// <summary>分桶補邊：只補像素、不縮放，推論後再裁回原尺寸。</summary>
    public static class VzCropBucket
    {
        /// <summary>把長寬補到 multiple 的倍數。multiple ≤ 1 時原樣回傳。</summary>
        public static void PadSize(int width, int height, int multiple, out int paddedWidth, out int paddedHeight)
        {
            paddedWidth = width;
            paddedHeight = height;
            if (multiple <= 1) return;
            paddedWidth = ((width + multiple - 1) / multiple) * multiple;
            paddedHeight = ((height + multiple - 1) / multiple) * multiple;
        }

        /// <summary>右、下補 0，不改變原像素位置，因此不改變後續縮放對應。</summary>
        public static byte[] Pad(byte[] src, int width, int height, int channels, int paddedWidth, int paddedHeight)
        {
            if (paddedWidth == width && paddedHeight == height) return src;
            var dst = new byte[checked(paddedWidth * paddedHeight * channels)];
            int srcStride = width * channels;
            int dstStride = paddedWidth * channels;
            for (int y = 0; y < height; y++)
                Buffer.BlockCopy(src, y * srcStride, dst, y * dstStride, srcStride);
            return dst;
        }

        /// <summary>把 [C,H,W] 機率圖裁回原尺寸。</summary>
        public static float[] CropScores(float[] scores, int classes, int paddedWidth, int paddedHeight, int width, int height)
        {
            if (paddedWidth == width && paddedHeight == height) return scores;
            var dst = new float[checked(classes * width * height)];
            for (int c = 0; c < classes; c++)
            {
                int srcBase = c * paddedWidth * paddedHeight;
                int dstBase = c * width * height;
                for (int y = 0; y < height; y++)
                    Buffer.BlockCopy(scores, (srcBase + y * paddedWidth) * 4, dst, (dstBase + y * width) * 4, width * 4);
            }
            return dst;
        }
    }
}
