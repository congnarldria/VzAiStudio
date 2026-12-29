using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using VzAiStudio.Runtime;

namespace VzAiStudio.FlowCli
{
    /// <summary>
    /// 整條流程命令列工具。bench --concurrent 可在同一行程內用多條執行緒同時跑多個 .vzmodel，
    /// 方便比較 CPU 執行緒 auto 與固定 N。
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            VzCpuShare.PrepareBeforeNativeLoad();

            if (args.Length == 0 || args[0] == "-h" || args[0] == "--help")
            {
                PrintHelp();
                return 2;
            }

            try
            {
                if (string.Equals(args[0], "bench", StringComparison.OrdinalIgnoreCase))
                    return RunBench(args.Skip(1).ToArray());

                return RunSingle(args);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("執行失敗：" + ex.Message);
                return 1;
            }
        }

        private static void PrintHelp()
        {
            Console.WriteLine("用法：");
            Console.WriteLine("  VzAiStudio.FlowCli <模型.vzmodel> <影像> [auto|cuda|cpu] [重複次數] [auto|N]");
            Console.WriteLine("  VzAiStudio.FlowCli bench --concurrent model1.vzmodel model2.vzmodel --threads auto|N [--image 圖檔] [--repeat 次數] [--device cpu|cuda|auto]");
            Console.WriteLine();
            Console.WriteLine("bench --concurrent 會在同一行程內為每個模型開一條執行緒同時推論，");
            Console.WriteLine("輸出每個模型整串的平均／最小／最大毫秒，以及總牆鐘時間。");
            Console.WriteLine("--threads auto：依實體核心÷CPU 模型數分配；--threads N：每個模型固定 N 條 intra-op 執行緒。");
        }

        private static int RunSingle(string[] args)
        {
            if (args.Length < 2)
            {
                PrintHelp();
                return 2;
            }
            var device = args.Length > 2 && Enum.TryParse(args[2], true, out VzDeviceMode d) ? d : VzDeviceMode.Auto;
            int repeat = args.Length > 3 ? Math.Max(1, int.Parse(args[3], CultureInfo.InvariantCulture)) : 1;
            int threads = 0;
            if (args.Length > 4)
                threads = ParseThreads(args[4]);

            var image = LoadImage(args[1]);
            using (var session = VzModelSession.Open(args[0], device, cpuIntraThreads: threads))
            {
                Console.WriteLine("裝置：" + session.DeviceStatusMessage);
                Console.WriteLine("實體核心：" + VzCpuShare.PhysicalCores + "，CPU 模型數：" + VzCpuShare.CpuModelCount);
                session.Warmup(2);
                var result = session.Run(image, new VzRunOptions { ReturnMasks = false });
                Console.WriteLine("判定：" + result.Decision + "  總耗時 " + result.TotalElapsedMs.ToString("F2", CultureInfo.InvariantCulture) + " ms");
                if (repeat > 1)
                {
                    var times = Measure(session, image, repeat);
                    PrintStats(args[0], times, times.Sum());
                }
            }
            return 0;
        }

        private static int RunBench(string[] args)
        {
            var models = new List<string>();
            string threadsArg = "auto";
            string? imagePath = null;
            int repeat = 20;
            var device = VzDeviceMode.Cpu;
            bool concurrent = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--concurrent")
                {
                    concurrent = true;
                    continue;
                }
                if (a == "--threads" && i + 1 < args.Length)
                {
                    threadsArg = args[++i];
                    continue;
                }
                if (a == "--image" && i + 1 < args.Length)
                {
                    imagePath = args[++i];
                    continue;
                }
                if (a == "--repeat" && i + 1 < args.Length)
                {
                    repeat = Math.Max(1, int.Parse(args[++i], CultureInfo.InvariantCulture));
                    continue;
                }
                if (a == "--device" && i + 1 < args.Length)
                {
                    device = Enum.TryParse(args[++i], true, out VzDeviceMode d) ? d : VzDeviceMode.Cpu;
                    continue;
                }
                if (a.EndsWith(".vzmodel", StringComparison.OrdinalIgnoreCase))
                    models.Add(a);
            }

            if (!concurrent || models.Count == 0)
            {
                Console.Error.WriteLine("bench 需要 --concurrent 以及至少一個 .vzmodel。");
                PrintHelp();
                return 2;
            }

            int threads = ParseThreads(threadsArg);
            if (threads > 0)
                VzCpuShare.SetFixedThreads(threads);
            else
                VzCpuShare.SetFixedThreads(0);

            Console.WriteLine("=== FlowCli 同行程多模型並發 ===");
            Console.WriteLine("實體核心=" + VzCpuShare.PhysicalCores +
                "，邏輯處理器=" + VzCpuTopology.LogicalCoreCount +
                "，執行緒模式=" + (threads > 0 ? ("固定 " + threads) : "auto") +
                "，OMP_NUM_THREADS=" + (Environment.GetEnvironmentVariable("OMP_NUM_THREADS") ?? "") +
                "，模型數=" + models.Count);

            var sessions = new List<VzModelSession>();
            try
            {
                foreach (var path in models)
                    sessions.Add(VzModelSession.Open(path, device, cpuIntraThreads: threads));

                Console.WriteLine("已開啟 CPU 模型數=" + VzCpuShare.CpuModelCount +
                    "，每個模型預計執行緒=" + VzCpuShare.ResolveThreads(Math.Max(1, VzCpuShare.CpuModelCount), threads));

                var images = new VzCameraImage[sessions.Count];
                for (int i = 0; i < sessions.Count; i++)
                    images[i] = imagePath != null ? LoadImage(imagePath) : DummyImage(sessions[i]);

                for (int i = 0; i < sessions.Count; i++)
                    sessions[i].Warmup(2);

                var perModel = new List<double>[sessions.Count];
                for (int i = 0; i < sessions.Count; i++)
                    perModel[i] = new List<double>();

                var wall = Stopwatch.StartNew();
                var workers = new Thread[sessions.Count];
                for (int i = 0; i < sessions.Count; i++)
                {
                    int idx = i;
                    workers[i] = new Thread(() =>
                    {
                        for (int r = 0; r < repeat; r++)
                        {
                            var sw = Stopwatch.StartNew();
                            sessions[idx].Run(images[idx], new VzRunOptions { ReturnMasks = false });
                            lock (perModel[idx])
                                perModel[idx].Add(sw.Elapsed.TotalMilliseconds);
                        }
                    })
                    {
                        IsBackground = true,
                        Name = "FlowCli-" + idx
                    };
                    workers[i].Start();
                }
                foreach (var w in workers)
                    w.Join();
                wall.Stop();

                for (int i = 0; i < sessions.Count; i++)
                    PrintStats(models[i], perModel[i], wall.Elapsed.TotalMilliseconds);
                Console.WriteLine("總牆鐘時間：" + wall.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture) + " ms（每模型 " + repeat + " 次）");
                return 0;
            }
            finally
            {
                foreach (var s in sessions)
                    s.Dispose();
            }
        }

        private static int ParseThreads(string text)
        {
            if (string.Equals(text, "auto", StringComparison.OrdinalIgnoreCase))
                return 0;
            return Math.Max(1, int.Parse(text, CultureInfo.InvariantCulture));
        }

        private static List<double> Measure(VzModelSession session, VzCameraImage image, int repeat)
        {
            var times = new List<double>();
            for (int i = 0; i < repeat; i++)
            {
                var sw = Stopwatch.StartNew();
                session.Run(image);
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            return times;
        }

        private static void PrintStats(string name, List<double> times, double wallMs)
        {
            if (times.Count == 0)
            {
                Console.WriteLine(name + "：沒有量到樣本。");
                return;
            }
            Console.WriteLine(name +
                "：平均 " + times.Average().ToString("F2", CultureInfo.InvariantCulture) +
                " ms，最小 " + times.Min().ToString("F2", CultureInfo.InvariantCulture) +
                " ms，最大 " + times.Max().ToString("F2", CultureInfo.InvariantCulture) +
                " ms，樣本 " + times.Count +
                "，牆鐘 " + wallMs.ToString("F2", CultureInfo.InvariantCulture) + " ms");
        }

        private static VzCameraImage DummyImage(VzModelSession session)
        {
            var cfg = session.RuntimeConfig;
            int w = cfg.InputWidth > 0 ? cfg.InputWidth : 256;
            int h = cfg.InputHeight > 0 ? cfg.InputHeight : 256;
            int ch = session.Manifest.InputChannels == 1 ? 1 : 3;
            return new VzCameraImage(w, h, ch, new byte[w * h * ch]);
        }

        private static VzCameraImage LoadImage(string path)
        {
            using (var bmp = new Bitmap(path))
            {
                bool gray = bmp.PixelFormat == PixelFormat.Format8bppIndexed && bmp.Palette.Entries.All(c => c.R == c.G && c.G == c.B);
                var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, gray ? PixelFormat.Format8bppIndexed : PixelFormat.Format24bppRgb);
                try
                {
                    if (data.Stride < 0) throw new NotSupportedException("不支援由下而上的影像緩衝。");
                    var buf = new byte[data.Stride * bmp.Height];
                    Marshal.Copy(data.Scan0, buf, 0, buf.Length);
                    if (gray)
                    {
                        var pal = bmp.Palette.Entries;
                        for (int i = 0; i < buf.Length; i++) buf[i] = pal[buf[i]].R;
                        return new VzCameraImage(bmp.Width, bmp.Height, 1, buf, data.Stride);
                    }
                    for (int y = 0; y < bmp.Height; y++)
                    for (int x = 0, i = y * data.Stride; x < bmp.Width; x++, i += 3)
                    {
                        byte b = buf[i];
                        buf[i] = buf[i + 2];
                        buf[i + 2] = b;
                    }
                    return new VzCameraImage(bmp.Width, bmp.Height, 3, buf, data.Stride);
                }
                finally { bmp.UnlockBits(data); }
            }
        }
    }
}
