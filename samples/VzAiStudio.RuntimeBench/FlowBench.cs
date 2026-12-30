using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Newtonsoft.Json;
using VzAiStudio.Runtime;
using VzAiStudio.Runtime.Pipeline;

namespace VzAiStudio.RuntimeBench
{
    internal static partial class Program
    {
        // 情境 D：整條流程單次 Run（輸出完整機率圖並計算矩形）。為了讓工作量固定，4 張 ROI 用固定視圖。
        private static void RunFlowScenarios(string dir, string color, string gray, bool cuda)
        {
            Console.WriteLine();
            Console.WriteLine("=== [情境 D] 整條流程 Run（格式版本 2，含矩形計算）目標 GPU ≤ 50 ms、CPU ≤ 150 ms ===");
            var cases = new[]
            {
                ("彩色 256x256 3ch 單段", PackFlow(dir, "d1.vzmodel", color, 3, 256, 256, 0), MakeTestImage(256, 256, 3, 42)),
                ("灰階 4×(1024x256) 1ch 批次", PackFlow(dir, "d2.vzmodel", gray, 1, 1024, 256, 4), MakeTestImage(1024, 1024, 1, 100))
            };
            foreach (var (name, path, img) in cases)
            {
                if (cuda) MeasureFlow(name + " GPU FP16", path, img, VzDeviceMode.Cuda, 1, 30, 50);
                MeasureFlow(name + " CPU intra=1", path, img, VzDeviceMode.Cpu, 1, 10, 150);
                MeasureFlow(name + " CPU intra=4", path, img, VzDeviceMode.Cpu, 4, 10, 150);
            }
        }

        private static void MeasureFlow(string label, string path, VzCameraImage img, VzDeviceMode dev, int intra, int iters, double limit)
        {
            VzNativeBridge.SetCpuThreads(intra, 1);
            using (var s = VzModelSession.Open(path, dev, dev == VzDeviceMode.Cuda, intra))
            {
                s.Warmup(2);
                s.Run(img);
                var t = new List<double>();
                for (int i = 0; i < iters; i++) { var sw = Stopwatch.StartNew(); s.Run(img); t.Add(sw.Elapsed.TotalMilliseconds); }
                t.Sort();
                double med = t[t.Count / 2];
                Console.WriteLine($"  {label,-40} | avg={t.Average(),7:F2} ms | med={med,7:F2} ms | p90={t[(int)(t.Count * 0.9)],7:F2} ms | {(med <= limit ? "達標" : "未達標")}");
            }
        }

        private static string PackFlow(string dir, string name, string pt, int ch, int w, int h, int rois)
        {
            var m = new VzModelManifest { FormatVersion = VzModelManifest.FlowFormatVersion, Backbone = "repvgg_narrow", InputChannels = ch, ClassCount = 2, Flow = new VzFlowSpec() };
            var c = new VzRuntimeConfig { StageConfigs = new List<VzFlowStageConfig>() };
            if (rois > 0)
            {
                var crop = new VzCropSpec { Mode = VzCropMode.Fixed };
                for (int i = 0; i < rois; i++) crop.FixedViews.Add(new VzFixedView { CenterX = w / 2.0, CenterY = h * i + h / 2.0, Width = w, Height = h });
                m.Stages.Add(new VzPipelineStageSpec { Id = "crop", Name = "裁切", Kind = VzPipelineStageKind.Crop, Flow = new VzFlowStageSpec { TypeId = "view-converter", Crop = crop } });
            }
            m.Stages.Add(new VzPipelineStageSpec
            {
                Id = "seg", Name = "分割", Kind = VzPipelineStageKind.Segmentation, WeightsFile = "model.vzseg.pt", Backbone = "repvgg_narrow", InputChannels = ch,
                Classes = new List<VzModelClassSpec> { new VzModelClassSpec { Id = 1, Name = "缺陷" } },
                Flow = new VzFlowStageSpec { TypeId = "segment", InputStageId = rois > 0 ? "crop" : "", Architecture = "repvgg_narrow", WidthMultiplier = 0.5, ClassCount = 2, TrainInputWidth = w, TrainInputHeight = h, InferMode = "FastStart" }
            });
            c.StageConfigs.Add(new VzFlowStageConfig { StageId = "seg", BatchSize = Math.Max(1, rois) });
            string dst = Path.Combine(dir, name);
            using (var zip = ZipFile.Open(dst, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "manifest.json", JsonConvert.SerializeObject(m, JsonOpts));
                WriteEntry(zip, "runtime_config.json", JsonConvert.SerializeObject(c, JsonOpts));
                zip.CreateEntryFromFile(pt, "weights/model.vzseg.pt", CompressionLevel.NoCompression);
            }
            return dst;
        }
    }
}
