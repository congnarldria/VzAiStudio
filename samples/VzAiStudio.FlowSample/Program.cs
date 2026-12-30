using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using VzAiStudio.Runtime;

namespace VzAiStudio.FlowSample
{
    /// <summary>整條流程範例：呼叫一次 Run，取得最終判定、個體框、缺陷框與各階段耗時。</summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            if (args.Length < 2)
            {
                Console.WriteLine("用法：VzAiStudio.FlowSample <模型.vzmodel> <影像> [auto|cuda|cpu] [重複次數] [CPU執行緒數]");
                return 2;
            }
            var device = args.Length > 2 && Enum.TryParse(args[2], true, out VzDeviceMode d) ? d : VzDeviceMode.Auto;
            int repeat = args.Length > 3 ? Math.Max(1, int.Parse(args[3])) : 1;
            int threads = args.Length > 4 ? int.Parse(args[4]) : 1;
            try
            {
                var image = Load(args[1]);
                // 模型只需載入一次，之後每張影像重複使用。
                using (var session = VzModelSession.Open(args[0], device, cpuIntraThreads: threads))
                {
                    Console.WriteLine($"裝置：{session.DeviceStatusMessage}");
                    Console.WriteLine($"格式版本：{session.Manifest.FormatVersion}");
                    session.Warmup(2);

                    var result = session.Run(image, new VzRunOptions { ReturnMasks = false });
                    Print(result);

                    if (repeat > 1)
                    {
                        for (int i = 0; i < 3; i++) session.Run(image);
                        var times = new List<double>();
                        var stages = result.StageTimings.Select(_ => 0.0).ToArray();
                        for (int i = 0; i < repeat; i++)
                        {
                            var sw = Stopwatch.StartNew();
                            var r = session.Run(image);
                            times.Add(sw.Elapsed.TotalMilliseconds);
                            for (int k = 0; k < stages.Length && k < r.StageTimings.Count; k++) stages[k] += r.StageTimings[k].ElapsedMs;
                        }
                        times.Sort();
                        Console.WriteLine($"量測 {repeat} 次：平均 {times.Average():F2} ms，中位數 {times[times.Count / 2]:F2} ms，P90 {times[(int)(times.Count * 0.9)]:F2} ms");
                        for (int k = 0; k < stages.Length; k++) Console.WriteLine($"  {result.StageTimings[k].StageName}：平均 {stages[k] / repeat:F2} ms");
                    }
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("執行失敗：" + ex.Message);
                return 1;
            }
        }

        private static void Print(VzInspectionResult r)
        {
            Console.WriteLine($"判定：{r.Decision}（{r.DecisionClass}）{r.DecisionMessage}  總耗時 {r.TotalElapsedMs:F2} ms");
            foreach (var i in r.Instances)
                Console.WriteLine($"  個體 #{i.Index} [{i.DecisionClass}] {i.ClassName} 外框={Fmt(i.Rect)} 面積={i.Area} 分數={i.Score:F3} 缺陷數={i.DefectCount}");
            foreach (var d in r.Defects)
                Console.WriteLine($"  缺陷（個體 #{d.InstanceIndex}）{d.ClassName} 外框={Fmt(d.Rect)} 面積={d.Area} 分數={d.Score:F3}");
            foreach (var c in r.Classifications)
                Console.WriteLine($"  分類（個體 #{c.InstanceIndex}）{c.ClassName} 分數={c.Score:F3}");
            foreach (var t in r.StageTimings)
                Console.WriteLine($"  階段 {t.StageName}［{t.StageKind}］視圖 {t.ViewCount}：{t.ElapsedMs:F2} ms");
        }

        private static string Fmt(VzRect r) => $"({r.X}, {r.Y}, {r.Width}, {r.Height})";

        // 8 位元灰階圖保持 1 通道；其餘轉成 RGB 3 通道。stride 交給 VzCameraImage 去除補位。
        private static VzCameraImage Load(string path)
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
                    for (int x = 0, i = y * data.Stride; x < bmp.Width; x++, i += 3) { byte b = buf[i]; buf[i] = buf[i + 2]; buf[i + 2] = b; }
                    return new VzCameraImage(bmp.Width, bmp.Height, 3, buf, data.Stride);
                }
                finally { bmp.UnlockBits(data); }
            }
        }
    }
}
