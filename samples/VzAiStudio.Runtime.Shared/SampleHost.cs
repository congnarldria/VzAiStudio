using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using VzAiStudio.Runtime;

namespace VzAiStudio.RuntimeSamples
{
    internal sealed class SampleArgs
    {
        public string Model;
        public string Image;
        public string Folder;
        public string Csv;
        public string Config;
        public string Device = "auto";
        public int Warmup = 4;
        public int Threads;
        public bool SelfTest;
        public bool Help;
        public string Error;
    }

    /// <summary>兩個範例共用的產線呼叫流程。</summary>
    internal static class SampleHost
    {
        public static SampleArgs Parse(string[] args)
        {
            var parsed = new SampleArgs();
            if (args == null)
                return parsed;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--help" || a == "-h" || a == "/?")
                    parsed.Help = true;
                else if (a == "--self-test")
                    parsed.SelfTest = true;
                else if (a == "--model" && i + 1 < args.Length)
                    parsed.Model = args[++i];
                else if (a == "--image" && i + 1 < args.Length)
                    parsed.Image = args[++i];
                else if (a == "--folder" && i + 1 < args.Length)
                    parsed.Folder = args[++i];
                else if (a == "--csv" && i + 1 < args.Length)
                    parsed.Csv = args[++i];
                else if (a == "--config" && i + 1 < args.Length)
                    parsed.Config = args[++i];
                else if (a == "--device" && i + 1 < args.Length)
                    parsed.Device = args[++i];
                else if (a == "--warmup" && i + 1 < args.Length)
                    parsed.Warmup = int.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (a == "--threads" && i + 1 < args.Length)
                    parsed.Threads = int.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (!a.StartsWith("-", StringComparison.Ordinal) && parsed.Model == null)
                    parsed.Model = a;
                else if (!a.StartsWith("-", StringComparison.Ordinal) && parsed.Image == null)
                    parsed.Image = a;
                else
                    parsed.Error = "無法辨識的參數：" + a;
            }

            if (parsed.Warmup < 3) parsed.Warmup = 3;
            if (parsed.Warmup > 5) parsed.Warmup = 5;
            return parsed;
        }

        public static void PrintHelp()
        {
            Console.WriteLine("用法：");
            Console.WriteLine("  --model <檔.vzmodel> --image <圖> [--device auto|cuda|cpu] [--warmup 3..5] [--threads N] [--config runtime_config.json]");
            Console.WriteLine("  --model <檔.vzmodel> --folder <目錄> --csv <結果.csv> [--device auto|cuda|cpu] [--config runtime_config.json]");
            Console.WriteLine("  --self-test --model <檔.vzmodel> --folder <目錄> --csv <結果.csv>");
            Console.WriteLine("未指定 --config 時，若模型旁有 runtime_config.json 就套用；否則使用封裝內的 runtime_config.json。");
            Console.WriteLine("沒有 --model 時只探測硬體。沒有 GPU 或 nvcuda.dll 時 Auto 會改用 CPU，行程不應崩潰。");
        }

        public static int Run(string[] args, TextWriter output)
        {
            var parsed = Parse(args);
            if (!string.IsNullOrEmpty(parsed.Error))
            {
                output.WriteLine(parsed.Error);
                PrintHelp();
                return 2;
            }

            if (parsed.Help)
            {
                PrintHelp();
                return 0;
            }

            try
            {
                ProbeAndPrint(output);
                if (parsed.SelfTest)
                    return RunSelfTest(parsed, output);
                if (string.IsNullOrWhiteSpace(parsed.Model))
                    return 0;
                if (!string.IsNullOrWhiteSpace(parsed.Folder))
                    return RunFolder(parsed, output);
                if (string.IsNullOrWhiteSpace(parsed.Image))
                {
                    output.WriteLine("請指定 --image 或 --folder。");
                    return 2;
                }

                return RunOne(parsed, output);
            }
            catch (Exception ex)
            {
                output.WriteLine("執行失敗：" + ex.Message);
                return 1;
            }
        }

        public static VzDeviceMode ParseDevice(string text)
        {
            if (string.Equals(text, "cuda", StringComparison.OrdinalIgnoreCase))
                return VzDeviceMode.Cuda;
            if (string.Equals(text, "cpu", StringComparison.OrdinalIgnoreCase))
                return VzDeviceMode.Cpu;
            return VzDeviceMode.Auto;
        }

        public static VzModelSession OpenSession(string model, string device, int threads)
        {
            return VzModelSession.Open(model, new VzModelOpenOptions
            {
                DeviceMode = ParseDevice(device),
                CpuIntraThreads = threads,
                EnableWarmup = false
            });
        }

        public static void ProbeAndPrint(TextWriter output)
        {
            var probe = VzNativeBridge.ProbeDevice();
            output.WriteLine("原生 DLL：" + (probe.DllLoaded ? "已載入" : "未載入"));
            output.WriteLine("LibTorch：" + (probe.HasLibTorch ? probe.TorchVersion : "未連結"));
            output.WriteLine("nvcuda.dll：" + (probe.NvCudaPresent ? "存在" : "不存在"));
            output.WriteLine("CUDA：" + (probe.CudaAvailable ? "可用 " + probe.DeviceName : "不可用"));
            if (!string.IsNullOrWhiteSpace(probe.Message))
                output.WriteLine(probe.Message);
        }

        private static int RunOne(SampleArgs parsed, TextWriter output)
        {
            using (var session = OpenSession(parsed.Model, parsed.Device, parsed.Threads))
            {
                output.WriteLine("裝置：" + session.ResolvedDevice + "；" + session.DeviceStatusMessage);
                var warm = session.WarmupDetailed(parsed.Warmup);
                output.WriteLine(warm.Message);
                ApplyThresholds(session, parsed, output);
                var image = SampleBmp.Load(parsed.Image);
                output.WriteLine("影像：" + parsed.Image + "，" + image.Width + "×" + image.Height + "，通道 " + image.Channels + "，來源 stride " + image.SourceStride + (image.HadRowPaddingStripped ? "（已去除列補位）" : ""));
                var result = session.Run(image, new VzRunOptions { KeepRawNativeJson = false });
                PrintResult(result, output);
                return 0;
            }
        }

        private static int RunFolder(SampleArgs parsed, TextWriter output)
        {
            using (var session = OpenSession(parsed.Model, parsed.Device, parsed.Threads))
            {
                output.WriteLine("裝置：" + session.ResolvedDevice + "；" + session.DeviceStatusMessage);
                session.Warmup(parsed.Warmup);
                ApplyThresholds(session, parsed, output);
                string csv = string.IsNullOrWhiteSpace(parsed.Csv) ? Path.Combine(parsed.Folder, "結果.csv") : parsed.Csv;
                int n = WriteFolderCsv(session, parsed.Folder, csv, output);
                output.WriteLine("已寫入 " + n + " 筆：" + csv);
                return 0;
            }
        }

        private static int RunSelfTest(SampleArgs parsed, TextWriter output)
        {
            if (string.IsNullOrWhiteSpace(parsed.Model) || !File.Exists(parsed.Model))
                throw new InvalidOperationException("自我測試需要 --model。");
            if (string.IsNullOrWhiteSpace(parsed.Folder) || !Directory.Exists(parsed.Folder))
                throw new InvalidOperationException("自我測試需要 --folder。");

            string csv = string.IsNullOrWhiteSpace(parsed.Csv)
                ? Path.Combine(Path.GetTempPath(), "vz-sdk-sample-self-test.csv")
                : parsed.Csv;

            using (var session = OpenSession(parsed.Model, "auto", parsed.Threads))
            {
                output.WriteLine("SELFTEST device=" + session.ResolvedDevice);
                output.WriteLine("SELFTEST message=" + session.DeviceStatusMessage);
                if (session.ResolvedDevice != VzDeviceMode.Cpu && session.ResolvedDevice != VzDeviceMode.Cuda)
                    throw new InvalidOperationException("Auto 未能解析出 CPU 或 CUDA。");
                if (!VzNativeBridge.IsNvCudaPresent() && session.ResolvedDevice != VzDeviceMode.Cpu)
                    throw new InvalidOperationException("沒有 nvcuda.dll 時 Auto 應改用 CPU。");
                if (!VzNativeBridge.IsNvCudaPresent() && session.DeviceStatusMessage.IndexOf("CPU", StringComparison.OrdinalIgnoreCase) < 0)
                    throw new InvalidOperationException("沒有 GPU 時應顯示改用 CPU 的原因。");

                var warm = session.WarmupDetailed(parsed.Warmup);
                output.WriteLine("SELFTEST warmupRuns=" + warm.TotalRuns);
                if (warm.TotalRuns < 3)
                    throw new InvalidOperationException("預熱次數少於 3。");

                ApplyThresholds(session, parsed, output);
                string sidecar = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(parsed.Model)) ?? ".", "runtime_config.json");
                WriteThresholdSidecar(session, sidecar);
                parsed.Config = sidecar;
                ApplyThresholds(session, parsed, output);
                output.WriteLine("SELFTEST config=" + sidecar);

                string[] files = ListImages(parsed.Folder);
                if (files.Length == 0)
                    throw new InvalidOperationException("自我測試資料夾沒有影像。");

                var first = SampleBmp.Load(files[0]);
                var result = session.Run(first, new VzRunOptions { KeepRawNativeJson = false });
                PrintResult(result, output);
                if (result.StageTimings == null || result.StageTimings.Count == 0)
                    throw new InvalidOperationException("結果沒有各階段耗時。");

                int csvCount = WriteFolderCsv(session, parsed.Folder, csv, output);
                output.WriteLine("SELFTEST csv=" + csvCount);
                if (csvCount != files.Length)
                    throw new InvalidOperationException("CSV 筆數與影像數不符。");

                RunTwoSessions(parsed.Model, first, output);
                RunSharedSessionLocked(session, first, output);
            }

            try
            {
                using (var cuda = OpenSession(parsed.Model, "cuda", 1))
                {
                    if (!VzNativeBridge.IsNvCudaPresent())
                        throw new InvalidOperationException("沒有 nvcuda.dll 時強制 CUDA 應失敗。");
                }
            }
            catch (VzRuntimeException ex)
            {
                if (ex.Code != VzRuntimeErrorCode.CudaUnavailable && !VzNativeBridge.IsNvCudaPresent())
                    throw;
                output.WriteLine("SELFTEST cudaRejected=" + ex.Message);
            }

            VzModelSession disposed;
            using (disposed = OpenSession(parsed.Model, "cpu", 1))
            {
            }

            try
            {
                disposed.Run(SampleBmp.Load(ListImages(parsed.Folder)[0]));
                throw new InvalidOperationException("釋放後仍可 Run。");
            }
            catch (ObjectDisposedException ex)
            {
                output.WriteLine("SELFTEST disposed=" + ex.Message);
            }

            output.WriteLine("SELFTEST ok");
            return 0;
        }

        public static void ApplyThresholds(VzModelSession session, SampleArgs parsed, TextWriter output)
        {
            string path = ResolveConfigPath(parsed);
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                ApplyRuntimeConfigFile(session, path);
                output.WriteLine("已套用門檻檔：" + path);
            }
            else
            {
                output.WriteLine("使用 .vzmodel 內的 runtime_config.json。");
            }

            var cfg = session.RuntimeConfig;
            output.WriteLine("全域 ScoreThreshold=" + cfg.ScoreThreshold.ToString("0.###", CultureInfo.InvariantCulture) + " MinDefectArea=" + cfg.MinDefectArea);
            if (cfg.StageConfigs == null)
                return;
            foreach (var stage in cfg.StageConfigs)
            {
                if (stage.PixelThreshold.HasValue)
                    output.WriteLine("門檻 " + stage.StageName + " PixelThreshold=" + stage.PixelThreshold.Value.ToString("0.###", CultureInfo.InvariantCulture));
                if (stage.MinArea.HasValue)
                    output.WriteLine("門檻 " + stage.StageName + " MinArea=" + stage.MinArea.Value);
            }
        }

        public static string ResolveConfigPath(SampleArgs parsed)
        {
            if (!string.IsNullOrWhiteSpace(parsed.Config))
                return parsed.Config;
            if (string.IsNullOrWhiteSpace(parsed.Model))
                return null;
            string sidecar = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(parsed.Model)) ?? ".", "runtime_config.json");
            return File.Exists(sidecar) ? sidecar : null;
        }

        public static void ApplyRuntimeConfigFile(VzModelSession session, string path)
        {
            var root = JObject.Parse(File.ReadAllText(path, Encoding.UTF8));
            session.UpdateRuntimeConfig(cfg =>
            {
                if (root["scoreThreshold"] != null)
                    cfg.ScoreThreshold = root.Value<double>("scoreThreshold");
                if (root["minDefectArea"] != null)
                    cfg.MinDefectArea = root.Value<int>("minDefectArea");
                var stages = root["stageConfigs"] as JArray;
                if (stages == null || cfg.StageConfigs == null)
                    return;
                foreach (var item in stages.OfType<JObject>())
                {
                    string id = item.Value<string>("stageId") ?? item.Value<string>("stageName");
                    if (string.IsNullOrWhiteSpace(id))
                        continue;
                    VzAiStudio.Runtime.Pipeline.VzFlowStageConfig stage;
                    try { stage = cfg.GetStageConfig(id); }
                    catch (VzRuntimeException) { continue; }
                    if (item["pixelThreshold"] != null)
                        stage.PixelThreshold = item.Value<double>("pixelThreshold");
                    if (item["minArea"] != null)
                        stage.MinArea = item.Value<int>("minArea");
                    if (item["regionThreshold"] != null)
                        stage.RegionThreshold = item.Value<double>("regionThreshold");
                }
            });
        }

        public static void WriteThresholdSidecar(VzModelSession session, string path)
        {
            var cfg = session.RuntimeConfig;
            var root = new JObject
            {
                ["scoreThreshold"] = cfg.ScoreThreshold,
                ["minDefectArea"] = cfg.MinDefectArea
            };
            var stages = new JArray();
            if (cfg.StageConfigs != null)
            {
                foreach (var stage in cfg.StageConfigs)
                {
                    var item = new JObject { ["stageId"] = stage.StageId, ["stageName"] = stage.StageName };
                    if (stage.PixelThreshold.HasValue) item["pixelThreshold"] = stage.PixelThreshold.Value;
                    if (stage.MinArea.HasValue) item["minArea"] = Math.Max(1, stage.MinArea.Value);
                    stages.Add(item);
                }
            }
            root["stageConfigs"] = stages;
            File.WriteAllText(path, root.ToString(), new UTF8Encoding(false));
        }

        public static string ReadPackedRuntimeConfig(string vzModelPath)
        {
            using (var fs = File.OpenRead(vzModelPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                var entry = zip.GetEntry("runtime_config.json");
                if (entry == null)
                    throw new InvalidOperationException(".vzmodel 缺少 runtime_config.json。");
                using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
                    return reader.ReadToEnd();
            }
        }

        public static void PrintResult(VzInspectionResult result, TextWriter output)
        {
            output.WriteLine("判定：" + result.Decision + "（" + result.DecisionClass + "） " + result.DecisionMessage);
            output.WriteLine("總耗時：" + result.TotalElapsedMs.ToString("0.00", CultureInfo.InvariantCulture) + " ms；裝置 " + result.ResolvedDevice);
            foreach (var inst in result.Instances)
                output.WriteLine("個體 #" + inst.Index + " " + inst.ClassName + " 框=" + inst.Rect + " 面積=" + inst.Area + " 分數=" + inst.Score.ToString("0.000", CultureInfo.InvariantCulture) + " " + inst.DecisionClass);
            foreach (var d in result.Defects)
                output.WriteLine("缺陷 #" + d.InstanceIndex + " " + d.ClassName + " 框=" + d.Rect + " 面積=" + d.Area + " 分數=" + d.Score.ToString("0.000", CultureInfo.InvariantCulture));
            foreach (var t in result.StageTimings)
                output.WriteLine("階段 " + t.StageName + "：" + t.ElapsedMs.ToString("0.00", CultureInfo.InvariantCulture) + " ms（前處理 " + t.PreprocessMs.ToString("0.00", CultureInfo.InvariantCulture) + "／推論 " + t.InferMs.ToString("0.00", CultureInfo.InvariantCulture) + "／後處理 " + t.PostprocessMs.ToString("0.00", CultureInfo.InvariantCulture) + "）");
        }

        public static int WriteFolderCsv(VzModelSession session, string folder, string csv, TextWriter output)
        {
            var files = ListImages(folder);
            var sb = new StringBuilder();
            sb.AppendLine("file,decision,instances,defects,totalMs,device");
            foreach (var file in files)
            {
                var image = SampleBmp.Load(file);
                var result = session.Run(image, new VzRunOptions { KeepRawNativeJson = false });
                sb.Append(Escape(Path.GetFileName(file))).Append(',')
                    .Append(result.Decision).Append(',')
                    .Append(result.Instances.Count).Append(',')
                    .Append(result.Defects.Count).Append(',')
                    .Append(result.TotalElapsedMs.ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
                    .Append(result.ResolvedDevice).AppendLine();
                output.WriteLine(Path.GetFileName(file) + " " + result.Decision + " 個體 " + result.Instances.Count + " 缺陷 " + result.Defects.Count);
            }

            string dir = Path.GetDirectoryName(Path.GetFullPath(csv));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(csv, sb.ToString(), new UTF8Encoding(true));
            return files.Length;
        }

        private static void RunTwoSessions(string model, VzCameraImage image, TextWriter output)
        {
            VzModelSession a = null;
            VzModelSession b = null;
            try
            {
                a = OpenSession(model, "cpu", 1);
                b = OpenSession(model, "cpu", 1);
                a.Warmup(3);
                b.Warmup(3);
                VzInspectionResult ra = null;
                VzInspectionResult rb = null;
                Exception ea = null;
                Exception eb = null;
                var ta = new Thread(() => { try { ra = a.Run(image); } catch (Exception ex) { ea = ex; } });
                var tb = new Thread(() => { try { rb = b.Run(image); } catch (Exception ex) { eb = ex; } });
                ta.Start();
                tb.Start();
                ta.Join();
                tb.Join();
                if (ea != null) throw ea;
                if (eb != null) throw eb;
                output.WriteLine("SELFTEST twoSessions=" + ra.Decision + "/" + rb.Decision);
            }
            finally
            {
                if (a != null) a.Dispose();
                if (b != null) b.Dispose();
            }
        }

        private static void RunSharedSessionLocked(VzModelSession session, VzCameraImage image, TextWriter output)
        {
            VzInspectionResult ra = null;
            VzInspectionResult rb = null;
            Exception ea = null;
            Exception eb = null;
            var ta = new Thread(() => { try { ra = session.Run(image); } catch (Exception ex) { ea = ex; } });
            var tb = new Thread(() => { try { rb = session.Run(image); } catch (Exception ex) { eb = ex; } });
            ta.Start();
            tb.Start();
            ta.Join();
            tb.Join();
            if (ea != null) throw ea;
            if (eb != null) throw eb;
            output.WriteLine("SELFTEST sharedSession=" + ra.Decision + "/" + rb.Decision);
        }

        internal static string[] ListImages(string folder)
        {
            var list = new List<string>();
            foreach (var ext in new[] { "*.bmp", "*.png", "*.jpg", "*.jpeg" })
                list.AddRange(Directory.GetFiles(folder, ext));
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list.ToArray();
        }

        private static string Escape(string text)
        {
            if (text.IndexOfAny(new[] { ',', '"', '\n' }) < 0)
                return text;
            return "\"" + text.Replace("\"", "\"\"") + "\"";
        }
    }
}
