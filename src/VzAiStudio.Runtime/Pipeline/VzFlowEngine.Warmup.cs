using System.Diagnostics;
using Frame = VzAiStudio.Runtime.Pipeline.VzImageOps.Frame;

namespace VzAiStudio.Runtime.Pipeline
{
    internal sealed partial class VzFlowEngine
    {
        /// <summary>
        /// 逐段預熱。第一段用模型輸入尺寸的黑圖；後段跳過上游，直接用代表性裁切尺寸與批次的黑圖。
        /// 黑圖在第一段找不到工件，若整條流程只跑黑圖，第二段不會執行。
        /// </summary>
        public VzWarmupResult Warmup(int cpuThreads, VzWarmupOptions options)
        {
            options = (options ?? new VzWarmupOptions()).Clone();
            options.Clamp();
            var result = new VzWarmupResult();
            if (!options.Enabled)
            {
                result.Skipped = true;
                result.Message = "已依設定略過預熱。";
                return result;
            }

            var total = Stopwatch.StartNew();
            string cpu = cpuThreads.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var st in _stages)
            {
                if (!IsModel(st.Spec.Kind)) continue;
                foreach (var plan in WarmupPlans(st))
                {
                    var one = WarmupOne(st, plan.Width, plan.Height, plan.Batch, cpu, options);
                    result.Stages.Add(one);
                    result.TotalRuns += one.Runs;
                    result.LastMs = one.LastMs;
                }
            }
            total.Stop();
            result.Ran = true;
            result.ElapsedMs = total.Elapsed.TotalMilliseconds;
            result.Message = "預熱完成：次數 " + result.TotalRuns +
                "，總耗時 " + result.ElapsedMs.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) +
                " ms，最後一次 " + result.LastMs.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " ms。";
            return result;
        }

        private List<(int Width, int Height, int Batch)> WarmupPlans(Stage st)
        {
            int trainW = st.Config.InputWidth ?? Math.Max(32, st.Flow.TrainInputWidth);
            int trainH = st.Config.InputHeight ?? Math.Max(32, st.Flow.TrainInputHeight);
            int batch = Math.Max(1, st.Batch);
            var sizes = new List<(int W, int H)>();
            void AddSize(int w, int h)
            {
                w = Math.Max(8, w); h = Math.Max(8, h);
                if (_config.CropPadMultiple > 1)
                    VzCropBucket.PadSize(w, h, _config.CropPadMultiple, out w, out h);
                if (!sizes.Contains((w, h))) sizes.Add((w, h));
            }

            AddSize(trainW, trainH);
            var crop = UpstreamCrop(st);
            if (crop != null)
            {
                int fw = crop.Config.FixedCropWidth ?? 0, fh = crop.Config.FixedCropHeight ?? 0;
                if (fw > 0 && fh > 0) AddSize(fw, fh);
                // 裁切尺寸幾乎每張都不同，無法窮舉。預熱訓練尺寸、略大與略小的代表尺寸，
                // 真正避免新尺寸尖峰靠關閉 cudnn benchmark 與 JIT profiling。
                AddSize(trainW + 17, trainH + 9);
                AddSize(Math.Max(32, trainW - 13), Math.Max(32, trainH - 7));
            }
            if (_config.WarmupCropSizes != null)
            {
                foreach (var s in _config.WarmupCropSizes)
                    if (s != null && s.Width > 0 && s.Height > 0) AddSize(s.Width, s.Height);
            }

            var plans = new List<(int Width, int Height, int Batch)>();
            foreach (var sz in sizes)
            {
                plans.Add((sz.W, sz.H, 1));
                if (batch > 1) plans.Add((sz.W, sz.H, batch));
            }
            return plans;
        }

        private Stage? UpstreamCrop(Stage st)
        {
            string? id = st.Flow.InputStageId;
            while (!string.IsNullOrEmpty(id))
            {
                var up = _stages.FirstOrDefault(s => string.Equals(s.Spec.Id, id, StringComparison.OrdinalIgnoreCase));
                if (up == null) return null;
                if (up.Spec.Kind == VzPipelineStageKind.Crop) return up;
                id = up.Flow.InputStageId;
            }
            return null;
        }

        private VzWarmupStageResult WarmupOne(Stage st, int width, int height, int batch, string cpu, VzWarmupOptions options)
        {
            int ch = st.Spec.InputChannels == 1 ? 1 : 3;
            var times = new List<double>();
            var swAll = Stopwatch.StartNew();
            bool stable = false;
            int runs = 0;
            for (int i = 0; i < options.MaxRuns; i++)
            {
                var sw = Stopwatch.StartNew();
                var ctx = new Ctx { Image = new Frame(width, height, ch, new byte[width * height * ch]) };
                var o = new StageOut();
                for (int b = 0; b < batch; b++)
                {
                    var frame = new Frame(width, height, ch, new byte[width * height * ch]);
                    o.Views.Add(new View { T = VzViewTransform.Identity(width, height), F = frame });
                }
                RunModel(st, o, st.NativeJson.Replace("\"cpuThreads\":\"__vz_cpu__\"", "\"cpuThreads\":" + cpu), ctx);
                sw.Stop();
                times.Add(sw.Elapsed.TotalMilliseconds);
                runs++;
                if (runs >= options.MinRuns && times.Count >= 2)
                {
                    double a = times[times.Count - 2], c = times[times.Count - 1];
                    double denom = Math.Max(0.001, Math.Max(a, c));
                    if (Math.Abs(a - c) / denom <= options.StableRatio)
                    {
                        stable = true;
                        break;
                    }
                }
            }
            swAll.Stop();
            return new VzWarmupStageResult
            {
                StageId = st.Spec.Id,
                StageName = st.Spec.Name ?? st.Spec.Id,
                Width = width,
                Height = height,
                Batch = batch,
                Runs = runs,
                ElapsedMs = swAll.Elapsed.TotalMilliseconds,
                LastMs = times.Count == 0 ? 0 : times[times.Count - 1],
                Stable = stable
            };
        }
    }
}
