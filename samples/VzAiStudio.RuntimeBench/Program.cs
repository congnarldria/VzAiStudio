using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Serialization;
using VzAiStudio.Runtime;

namespace VzAiStudio.RuntimeBench
{
    /// <summary>
    /// .NET Framework 4.7.2 (x64) 真實原生推論速度與多模型 CPU% 無頭壓測工具。
    /// 使用真實 VzAiStudio.Native.dll + LibTorch C++（RepVGG-Narrow 0.5x），絕無假資料。
    /// </summary>
    internal static partial class Program
    {
        [DllImport("VzAiStudio.Native.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_train_segmentation(
            IntPtr configJson,
            IntPtr samplesJson,
            IntPtr outputDir,
            ref int stopFlag,
            IntPtr progressCb,
            IntPtr user,
            out IntPtr outJson);

        [DllImport("VzAiStudio.Native.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void vz_free_string(IntPtr s);

        [DllImport("VzAiStudio.Native.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr vz_get_last_error();

        private static readonly JsonSerializerSettings JsonOpts = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Ignore
        };

        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.WriteLine("=== VzAiStudio.Runtime (.NET Framework 4.7.2 x64) 真實硬體壓測 ===");
            Console.WriteLine($"執行期：{RuntimeInformation.FrameworkDescription} | 64-bit={Environment.Is64BitProcess}");
            int physCores = VzCpuTopology.GetPhysicalCoreCount();
            int logCores = VzCpuTopology.LogicalCoreCount;
            int recWorkers = VzCpuTopology.ComputeRecommendedWorkers(physCores);
            Console.WriteLine($"CPU 拓樸：實體核心={physCores}，邏輯核心={logCores}，建議 Worker 上限={recWorkers}");

            var probe = VzNativeBridge.ProbeDevice();
            Console.WriteLine($"原生探測：DllLoaded={probe.DllLoaded}, HasLibTorch={probe.HasLibTorch}, Torch={probe.TorchVersion}, CUDA={probe.CudaAvailable} ({probe.DeviceName}), VRAM={probe.VramTotalMb:F0}MB");
            if (!probe.DllLoaded || !probe.HasLibTorch)
            {
                Console.Error.WriteLine("無法執行壓測：缺少 VzAiStudio.Native.dll 或 LibTorch。");
                return 1;
            }

            string workDir = VzNativeBridge.CreateAsciiTempDirectory("vzbench");
            try
            {
                Console.WriteLine($"暫存目錄（純 ASCII）：{workDir}");
                string colorWeights = TrainRealWeights(workDir, "color3ch", channels: 3);
                string grayWeights = TrainRealWeights(workDir, "gray1ch", channels: 1);

                // 只量整條流程：VzAiStudio.RuntimeBench --flow
                if (args.Contains("--flow")) { RunFlowScenarios(workDir, colorWeights, grayWeights, probe.CudaAvailable); return 0; }

                string colorModelPath = PackVzModel(workDir, "repvgg_color_256.vzmodel", colorWeights, channels: 3, w: 256, h: 256);
                string grayModelPath = PackVzModel(workDir, "repvgg_gray_1024x256.vzmodel", grayWeights, channels: 1, w: 1024, h: 256);

                // 建立 8 份獨立 .vzmodel 檔案（模擬 8 站／8 相機多模型場景）
                var multiColorPaths = new List<string>();
                for (int i = 0; i < 8; i++)
                {
                    string p = Path.Combine(workDir, $"cam{i + 1}_color_256.vzmodel");
                    File.Copy(colorModelPath, p, true);
                    multiColorPaths.Add(p);
                }

                // 準備測試影像（確定性圖樣）
                var colorImg = MakeTestImage(256, 256, 3, seed: 42);
                var grayRois = Enumerable.Range(0, 4).Select(i => MakeTestImage(1024, 256, 1, seed: 100 + i)).ToArray();

                // =========================================================================
                // 情境 A：彩色 256x256 (3ch) 單張推論（GPU FP16 / GPU FP32 / CPU FP32）
                // =========================================================================
                Console.WriteLine();
                Console.WriteLine("=== [情境 A] 彩色 256x256 (3ch) RepVGG-Narrow 0.5x 單張推論 ===");
                if (probe.CudaAvailable)
                {
                    RunSingleScenario("GPU CUDA FP16 (FastDecision=true)", colorModelPath, colorImg, VzDeviceMode.Cuda, fp16: true, fast: true, intra: 1, warmup: 5, iters: 40);
                    RunSingleScenario("GPU CUDA FP16 (FullProbMap)", colorModelPath, colorImg, VzDeviceMode.Cuda, fp16: true, fast: false, intra: 1, warmup: 5, iters: 40);
                    RunSingleScenario("GPU CUDA FP32 (FastDecision=true)", colorModelPath, colorImg, VzDeviceMode.Cuda, fp16: false, fast: true, intra: 1, warmup: 5, iters: 40);
                }
                RunSingleScenario("CPU FP32 (intra=1 無OpenMP, FastDecision=true)", colorModelPath, colorImg, VzDeviceMode.Cpu, fp16: false, fast: true, intra: 1, warmup: 3, iters: 20);
                RunSingleScenario("CPU FP32 (intra=8 傳統OpenMP, FastDecision=true)", colorModelPath, colorImg, VzDeviceMode.Cpu, fp16: false, fast: true, intra: 8, warmup: 3, iters: 20);
                RunSingleScenario("CPU FP32 (intra=4 折衷OpenMP, FastDecision=true)", colorModelPath, colorImg, VzDeviceMode.Cpu, fp16: false, fast: true, intra: 4, warmup: 3, iters: 20);

                // =========================================================================
                // 情境 B：單色 1024x256 (1ch) x 4 ROI — Batch=4 vs 4 執行緒獨立單張
                // =========================================================================
                Console.WriteLine();
                Console.WriteLine("=== [情境 B] 單色 1024x256 (1ch) x 4 ROI — Batch=4 vs 4 執行緒獨立單張 ===");
                if (probe.CudaAvailable)
                {
                    RunFourRoiBatchScenario("GPU CUDA FP16 — Batch=4 (FastDecision=true)", grayModelPath, grayRois, VzDeviceMode.Cuda, fp16: true, fast: true, intra: 1, warmup: 4, iters: 25);
                    RunFourRoiParallelScenario("GPU CUDA FP16 — 4 執行緒獨立單張 (FastDecision=true)", grayModelPath, grayRois, VzDeviceMode.Cuda, fp16: true, fast: true, intra: 1, warmup: 4, iters: 25);
                }
                RunFourRoiBatchScenario("CPU FP32 — Batch=4 (intra=1 無OpenMP, FastDecision=true)", grayModelPath, grayRois, VzDeviceMode.Cpu, fp16: false, fast: true, intra: 1, warmup: 2, iters: 10);
                RunFourRoiBatchScenario("CPU FP32 — Batch=4 (intra=6 OpenMP, FastDecision=true)", grayModelPath, grayRois, VzDeviceMode.Cpu, fp16: false, fast: true, intra: 6, warmup: 2, iters: 10);
                RunFourRoiParallelScenario("CPU FP32 — 4 執行緒獨立單張 (intra=1 無OpenMP, FastDecision=true)", grayModelPath, grayRois, VzDeviceMode.Cpu, fp16: false, fast: true, intra: 1, warmup: 2, iters: 12);
                RunFourRoiParallelScenario("CPU FP32 — 4 執行緒獨立單張 (FullProbMap, intra=1)", grayModelPath, grayRois, VzDeviceMode.Cpu, fp16: false, fast: false, intra: 1, warmup: 2, iters: 10);

                // =========================================================================
                // 情境 C：多 .vzmodel 並發壓測（並發數 1, 2, 4, 6, 8）— 真實 CPU% 與 FPS
                // =========================================================================
                Console.WriteLine();
                Console.WriteLine("=== [情境 C] 多 .vzmodel 並發壓測（純 CPU FP32，無 OpenMP intra=1，無綁核，無全域鎖） ===");
                Console.WriteLine("模型：彩色 256x256 (3ch) RepVGG-Narrow 0.5x，FastDecision=true");
                foreach (int conc in new[] { 1, 2, 4, 6, 8 })
                {
                    RunMultiModelCpuScenario(multiColorPaths, colorImg, conc, totalJobsPerWorker: 16);
                }

                Console.WriteLine();
                Console.WriteLine("=== [情境 C-2] 多 .vzmodel 並發壓測（單色 1024x256 1ch，純 CPU FP32，intra=1） ===");
                var multiGrayPaths = new List<string>();
                for (int i = 0; i < 8; i++)
                {
                    string p = Path.Combine(workDir, $"cam{i + 1}_gray_1024x256.vzmodel");
                    File.Copy(grayModelPath, p, true);
                    multiGrayPaths.Add(p);
                }
                foreach (int conc in new[] { 1, 2, 4, 6, 8 })
                {
                    RunMultiModelCpuScenario(multiGrayPaths, grayRois[0], conc, totalJobsPerWorker: 8);
                }

                if (probe.CudaAvailable)
                {
                    Console.WriteLine();
                    Console.WriteLine("=== [情境 C-GPU] 多 .vzmodel 並發壓測（GPU CUDA FP16，彩色 256x256） ===");
                    foreach (int conc in new[] { 1, 2, 4 })
                        RunMultiModelGpuScenario(multiColorPaths, colorImg, conc, totalJobsPerWorker: 24);
                }

                RunFlowScenarios(workDir, colorWeights, grayWeights, probe.CudaAvailable);
                Console.WriteLine();
                Console.WriteLine("=== 壓測全部完成 ===");
                return 0;
            }
            finally
            {
                try { if (Directory.Exists(workDir)) Directory.Delete(workDir, true); } catch { }
            }
        }

        private static void RunSingleScenario(
            string label, string modelPath, VzCameraImage img, VzDeviceMode device, bool fp16, bool fast, int intra, int warmup, int iters)
        {
            VzNativeBridge.SetCpuThreads(intra, 1);
            using (var session = VzModelSession.Open(modelPath, overrideDevice: device, overrideFp16: fp16, cpuIntraThreads: intra))
            {
                session.UpdateRuntimeConfig(c =>
                {
                    c.FastDecisionMode = fast;
                    c.InputWidth = img.Width;
                    c.InputHeight = img.Height;
                });
                session.Warmup(warmup);

                var times = new List<double>(iters);
                var proc = Process.GetCurrentProcess();
                var cpuStart = proc.TotalProcessorTime;
                var swTotal = Stopwatch.StartNew();

                for (int i = 0; i < iters; i++)
                {
                    var sw = Stopwatch.StartNew();
                    var res = session.Inspect(img);
                    sw.Stop();
                    times.Add(sw.Elapsed.TotalMilliseconds);
                }

                swTotal.Stop();
                var cpuDelta = (proc.TotalProcessorTime - cpuStart).TotalMilliseconds;
                double procCpuPct = Math.Min(100.0, cpuDelta / (swTotal.Elapsed.TotalMilliseconds * Environment.ProcessorCount) * 100.0);

                times.Sort();
                double avg = times.Average();
                double med = times[times.Count / 2];
                double p90 = times[(int)(times.Count * 0.9)];
                double fps = 1000.0 / avg;
                Console.WriteLine($"  {label,-52} | avg={avg,6:F2} ms | med={med,6:F2} ms | p90={p90,6:F2} ms | FPS={fps,7:F1} | ProcCPU={procCpuPct,5:F1}%");
            }
        }

        private static void RunFourRoiBatchScenario(
            string label, string modelPath, VzCameraImage[] rois, VzDeviceMode device, bool fp16, bool fast, int intra, int warmup, int iters)
        {
            VzNativeBridge.SetCpuThreads(intra, 1);
            using (var session = VzModelSession.Open(modelPath, overrideDevice: device, overrideFp16: fp16, cpuIntraThreads: intra))
            {
                session.UpdateRuntimeConfig(c =>
                {
                    c.FastDecisionMode = fast;
                    c.InputWidth = rois[0].Width;
                    c.InputHeight = rois[0].Height;
                    c.BatchSize = 4;
                });
                for (int w = 0; w < warmup; w++)
                    session.InspectBatch(rois);

                var times = new List<double>(iters);
                var proc = Process.GetCurrentProcess();
                var cpuStart = proc.TotalProcessorTime;
                var swTotal = Stopwatch.StartNew();

                for (int i = 0; i < iters; i++)
                {
                    var sw = Stopwatch.StartNew();
                    var res = session.InspectBatch(rois);
                    sw.Stop();
                    if (res.Length != 4) throw new Exception("Batch count mismatch");
                    times.Add(sw.Elapsed.TotalMilliseconds);
                }

                swTotal.Stop();
                var cpuDelta = (proc.TotalProcessorTime - cpuStart).TotalMilliseconds;
                double procCpuPct = Math.Min(100.0, cpuDelta / (swTotal.Elapsed.TotalMilliseconds * Environment.ProcessorCount) * 100.0);

                times.Sort();
                double avg4 = times.Average();
                double med4 = times[times.Count / 2];
                double fpsSets = 1000.0 / avg4;
                Console.WriteLine($"  {label,-62} | 4ROI總耗時 avg={avg4,6:F2} ms (med={med4,6:F2}) | 每ROI={avg4 / 4.0,5:F2} ms | 組/秒={fpsSets,5:F1} | ProcCPU={procCpuPct,5:F1}%");
            }
        }

        private static void RunFourRoiParallelScenario(
            string label, string modelPath, VzCameraImage[] rois, VzDeviceMode device, bool fp16, bool fast, int intra, int warmup, int iters)
        {
            using (var scheduler = new VzRuntimeScheduler(new VzSchedulerOptions
            {
                MaxConcurrency = 4,
                DisableInternalOpenMp = (intra == 1)
            }))
            {
                if (intra != 1) VzNativeBridge.SetCpuThreads(intra, 1);
                var sessions = Enumerable.Range(0, 4).Select(_ =>
                {
                    var s = VzModelSession.Open(modelPath, overrideDevice: device, overrideFp16: fp16, cpuIntraThreads: intra);
                    s.UpdateRuntimeConfig(c =>
                    {
                        c.FastDecisionMode = fast;
                        c.InputWidth = rois[0].Width;
                        c.InputHeight = rois[0].Height;
                    });
                    return s;
                }).ToArray();

                try
                {
                    scheduler.WarmupAllAsync(sessions, warmup).GetAwaiter().GetResult();

                    var times = new List<double>(iters);
                    var proc = Process.GetCurrentProcess();
                    var cpuStart = proc.TotalProcessorTime;
                    var swTotal = Stopwatch.StartNew();

                    for (int i = 0; i < iters; i++)
                    {
                        var jobs = new (VzModelSession, VzCameraImage)[4];
                        for (int k = 0; k < 4; k++) jobs[k] = (sessions[k], rois[k]);

                        var sw = Stopwatch.StartNew();
                        var res = scheduler.InspectManyAsync(jobs).GetAwaiter().GetResult();
                        sw.Stop();
                        if (res.Length != 4) throw new Exception("Parallel count mismatch");
                        times.Add(sw.Elapsed.TotalMilliseconds);
                    }

                    swTotal.Stop();
                    var cpuDelta = (proc.TotalProcessorTime - cpuStart).TotalMilliseconds;
                    double procCpuPct = Math.Min(100.0, cpuDelta / (swTotal.Elapsed.TotalMilliseconds * Environment.ProcessorCount) * 100.0);

                    times.Sort();
                    double avg4 = times.Average();
                    double med4 = times[times.Count / 2];
                    double fpsSets = 1000.0 / avg4;
                    Console.WriteLine($"  {label,-62} | 4ROI總耗時 avg={avg4,6:F2} ms (med={med4,6:F2}) | 每ROI={avg4 / 4.0,5:F2} ms | 組/秒={fpsSets,5:F1} | ProcCPU={procCpuPct,5:F1}%");
                }
                finally
                {
                    foreach (var s in sessions) s.Dispose();
                }
            }
        }

        private static void RunMultiModelCpuScenario(List<string> modelPaths, VzCameraImage img, int concurrency, int totalJobsPerWorker)
        {
            using (var scheduler = new VzRuntimeScheduler(new VzSchedulerOptions
            {
                MaxConcurrency = concurrency,
                DisableInternalOpenMp = true
            }))
            {
                var sessions = modelPaths.Take(concurrency).Select(p =>
                {
                    var s = VzModelSession.Open(p, overrideDevice: VzDeviceMode.Cpu, overrideFp16: false, cpuIntraThreads: 1);
                    s.UpdateRuntimeConfig(c =>
                    {
                        c.FastDecisionMode = true;
                        c.InputWidth = img.Width;
                        c.InputHeight = img.Height;
                    });
                    return s;
                }).ToArray();

                try
                {
                    scheduler.WarmupAllAsync(sessions, 2).GetAwaiter().GetResult();

                    int totalJobs = concurrency * totalJobsPerWorker;
                    var jobLatencies = new double[totalJobs];
                    var proc = Process.GetCurrentProcess();
                    var cpuStart = proc.TotalProcessorTime;
                    var swWall = Stopwatch.StartNew();

                    var tasks = new Task[totalJobs];
                    for (int i = 0; i < totalJobs; i++)
                    {
                        int idx = i;
                        var sess = sessions[idx % concurrency];
                        tasks[idx] = scheduler.EnqueueAsync(() =>
                        {
                            var sw = Stopwatch.StartNew();
                            var r = sess.Inspect(img);
                            sw.Stop();
                            jobLatencies[idx] = sw.Elapsed.TotalMilliseconds;
                            return r;
                        });
                    }
                    Task.WaitAll(tasks);

                    swWall.Stop();
                    var cpuDeltaMs = (proc.TotalProcessorTime - cpuStart).TotalMilliseconds;
                    double procCpuPct = Math.Min(100.0, cpuDeltaMs / (swWall.Elapsed.TotalMilliseconds * Environment.ProcessorCount) * 100.0);
                    double avgLatency = jobLatencies.Average();
                    double fps = totalJobs / swWall.Elapsed.TotalSeconds;
                    Console.WriteLine($"  並發={concurrency} | 總工作={totalJobs,3} | 單次耗時 avg={avgLatency,6:F2} ms | 總吞吐={fps,6:F1} FPS | 行程真實CPU%={procCpuPct,5:F1}% | 牆鐘={swWall.Elapsed.TotalMilliseconds,7:F1} ms");
                }
                finally
                {
                    foreach (var s in sessions) s.Dispose();
                }
            }
        }

        private static void RunMultiModelGpuScenario(List<string> modelPaths, VzCameraImage img, int concurrency, int totalJobsPerWorker)
        {
            using (var scheduler = new VzRuntimeScheduler(new VzSchedulerOptions
            {
                MaxConcurrency = concurrency,
                DisableInternalOpenMp = true
            }))
            {
                var sessions = modelPaths.Take(concurrency).Select(p =>
                {
                    var s = VzModelSession.Open(p, overrideDevice: VzDeviceMode.Cuda, overrideFp16: true, cpuIntraThreads: 1);
                    s.UpdateRuntimeConfig(c =>
                    {
                        c.FastDecisionMode = true;
                        c.InputWidth = img.Width;
                        c.InputHeight = img.Height;
                    });
                    return s;
                }).ToArray();

                try
                {
                    scheduler.WarmupAllAsync(sessions, 3).GetAwaiter().GetResult();

                    int totalJobs = concurrency * totalJobsPerWorker;
                    var jobLatencies = new double[totalJobs];
                    var swWall = Stopwatch.StartNew();

                    var tasks = new Task[totalJobs];
                    for (int i = 0; i < totalJobs; i++)
                    {
                        int idx = i;
                        var sess = sessions[idx % concurrency];
                        tasks[idx] = scheduler.EnqueueAsync(() =>
                        {
                            var sw = Stopwatch.StartNew();
                            var r = sess.Inspect(img);
                            sw.Stop();
                            jobLatencies[idx] = sw.Elapsed.TotalMilliseconds;
                            return r;
                        });
                    }
                    Task.WaitAll(tasks);

                    swWall.Stop();
                    double avgLatency = jobLatencies.Average();
                    double fps = totalJobs / swWall.Elapsed.TotalSeconds;
                    Console.WriteLine($"  GPU 並發={concurrency} | 總工作={totalJobs,3} | 單次耗時 avg={avgLatency,6:F2} ms | 總吞吐={fps,6:F1} FPS | 牆鐘={swWall.Elapsed.TotalMilliseconds,7:F1} ms");
                }
                finally
                {
                    foreach (var s in sessions) s.Dispose();
                }
            }
        }

        private static VzCameraImage MakeTestImage(int w, int h, int ch, int seed)
        {
            var buf = new byte[w * h * ch];
            var rng = new Random(seed);
            rng.NextBytes(buf);
            return new VzCameraImage(w, h, ch, buf);
        }

        private static string TrainRealWeights(string workDir, string tag, int channels)
        {
            string dsDir = Path.Combine(workDir, "train_" + tag);
            string outDir = Path.Combine(workDir, "out_" + tag);
            Directory.CreateDirectory(dsDir);
            Directory.CreateDirectory(outDir);

            const int w = 32, h = 32;
            var sampleEntries = new List<string>();
            for (int i = 0; i < 4; i++)
            {
                string ip = Path.Combine(dsDir, $"img_{i}.raw");
                string lp = Path.Combine(dsDir, $"lbl_{i}.raw");
                var img = new byte[w * h * channels];
                var lbl = new byte[w * h * 2];
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        bool def = x >= 10 && x <= 20 && y >= 10 && y <= 20;
                        lbl[(y * w + x) * 2] = def ? (byte)1 : (byte)0;
                        for (int c = 0; c < channels; c++)
                            img[(y * w + x) * channels + c] = def ? (byte)210 : (byte)60;
                    }
                }
                File.WriteAllBytes(ip, img);
                File.WriteAllBytes(lp, lbl);
                sampleEntries.Add(JsonConvert.SerializeObject(new { width = w, height = h, channels, imagePath = ip, labelPath = lp }));
            }

            string channelMode = channels == 1 ? "Gray" : "Color";
            string cfgJson = JsonConvert.SerializeObject(new { architecture = "repvgg_narrow", backbone = "repvgg_narrow", widthMultiplier = 0.5, channelMode, numClasses = 2, epochs = 1, batchSize = 2, learningRate = 0.001, inputWidth = w, inputHeight = h, deviceMode = "auto", preferCuda = true });
            string samplesJson = "{\"samples\":[" + string.Join(",", sampleEntries) + "]}";

            VzNativeBridge.EnsureNativeLoaded();
            IntPtr pCfg = ToUtf8(cfgJson);
            IntPtr pSmp = ToUtf8(samplesJson);
            IntPtr pOut = ToUtf8(outDir);
            int stop = 0;
            try
            {
                int rc = vz_train_segmentation(pCfg, pSmp, pOut, ref stop, IntPtr.Zero, IntPtr.Zero, out IntPtr outJsonPtr);
                if (outJsonPtr != IntPtr.Zero) vz_free_string(outJsonPtr);
                if (rc != 0)
                {
                    IntPtr errPtr = vz_get_last_error();
                    string err = errPtr != IntPtr.Zero ? ReadUtf8(errPtr) : "unknown";
                    throw new Exception($"訓練真實測試權重失敗（{tag}）：{err}");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(pCfg);
                Marshal.FreeHGlobal(pSmp);
                Marshal.FreeHGlobal(pOut);
            }

            string pt = Directory.GetFiles(outDir, "*.pt", SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new Exception($"訓練完成但找不到 .pt 權重於 {outDir}");
            return pt;
        }

        private static string PackVzModel(string workDir, string fileName, string ptPath, int channels, int w, int h)
        {
            string dst = Path.Combine(workDir, fileName);
            var manifest = new VzModelManifest
            {
                Backbone = "repvgg_narrow",
                InputChannels = channels,
                ClassCount = 2,
                TrainInputWidth = w,
                TrainInputHeight = h,
                Classes = new List<VzModelClassSpec>
                {
                    new VzModelClassSpec { Id = 0, Name = "背景" },
                    new VzModelClassSpec { Id = 1, Name = "缺陷" }
                },
                Stages = new List<VzPipelineStageSpec>
                {
                    new VzPipelineStageSpec
                    {
                        Id = "stage1",
                        Name = "分割推論",
                        Kind = VzPipelineStageKind.Segmentation,
                        WeightsFile = "model.vzseg.pt",
                        Backbone = "repvgg_narrow",
                        InputChannels = channels,
                        Classes = new List<VzModelClassSpec>
                        {
                            new VzModelClassSpec { Id = 0, Name = "背景" },
                            new VzModelClassSpec { Id = 1, Name = "缺陷" }
                        }
                    }
                }
            };
            var cfg = new VzRuntimeConfig
            {
                DeviceMode = VzDeviceMode.Auto,
                EnableFp16 = true,
                FastDecisionMode = true,
                InputWidth = w,
                InputHeight = h,
                BatchSize = 1
            };

            byte[] ptBytes = File.ReadAllBytes(ptPath);
            using (var fs = File.Create(dst))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "manifest.json", JsonConvert.SerializeObject(manifest, JsonOpts));
                WriteEntry(zip, "runtime_config.json", JsonConvert.SerializeObject(cfg, JsonOpts));
                var we = zip.CreateEntry("weights/model.vzseg.pt", CompressionLevel.NoCompression);
                using (var s = we.Open()) s.Write(ptBytes, 0, ptBytes.Length);
            }
            return dst;
        }

        private static void WriteEntry(ZipArchive zip, string name, string text)
        {
            var e = zip.CreateEntry(name, CompressionLevel.Optimal);
            using (var sw = new StreamWriter(e.Open(), new UTF8Encoding(false)))
                sw.Write(text);
        }

        

        private static IntPtr ToUtf8(string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s);
            IntPtr p = Marshal.AllocHGlobal(b.Length + 1);
            Marshal.Copy(b, 0, p, b.Length);
            Marshal.WriteByte(p, b.Length, 0);
            return p;
        }

        private static string ReadUtf8(IntPtr p)
        {
            int n = 0;
            while (Marshal.ReadByte(p, n) != 0) n++;
            byte[] b = new byte[n];
            Marshal.Copy(p, b, 0, n);
            return Encoding.UTF8.GetString(b);
        }
    }
}
