using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading;
using VzAiStudio.Core.Deployment;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Inference;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Runtime;
using RtDevice = VzAiStudio.Runtime.VzDeviceMode;
using RtResult = VzAiStudio.Runtime.VzInspectionResult;

namespace VzAiStudio.FlowCli;

/// <summary>無頭命令列：export-flow、compare、bench。</summary>
internal static class Program
{
    private const int ExitOk = 0;
    private const int ExitRuntime = 1;
    private const int ExitUsage = 2;
    private const int ExitMismatch = 3;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        VzCpuShare.PrepareBeforeNativeLoad();
        LibTorchCudaPin.PrepareProcessCudaRuntime();
        NativeDllLoadLog.WriteLoadedNativeModules();
        if (args.Length == 0 || IsHelp(args[0]))
        {
            PrintRootHelp();
            return args.Length == 0 ? ExitUsage : ExitOk;
        }

        try
        {
            return args[0] switch
            {
                "export-flow" => RunExport(args.Skip(1).ToArray()),
                "compare" => RunCompare(args.Skip(1).ToArray()),
                "bench" => RunBench(args.Skip(1).ToArray()),
                "stress" => MultiModelStress.Run(args.Skip(1).ToArray()),
                _ => UsageError($"未知子命令「{args[0]}」。請使用 export-flow、compare、bench 或 stress。")
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("執行失敗：" + ex.Message);
            return ExitRuntime;
        }
    }

    private static int RunExport(string[] args)
    {
        if (args.Length == 0 || args.Any(IsHelp))
        {
            Console.WriteLine("""
                用法：VzAiStudio.FlowCli export-flow --project <工程資料夾> --out <輸出.vzmodel> [--eval] [--native <原生程式庫目錄>]

                說明：
                  讀取工程資料夾，把整條流程（例如 分割1 → 視圖轉換裁切 → 分割2 → 綜合判定）
                  匯出成單一 .vzmodel。實際寫檔呼叫與介面相同的 VzFlowModelExporter.Export。

                結束碼：
                  0 成功
                  1 匯出失敗（流程不完整、缺少權重、授權阻擋等）
                  2 參數錯誤
                """);
            return args.Length == 0 ? ExitUsage : ExitOk;
        }

        var opt = ParseOptions(args);
        if (!opt.TryGetValue("project", out var projectRoot) || !opt.TryGetValue("out", out var dest))
            return UsageError("export-flow 需要 --project 與 --out。");
        ApplyNative(opt);

        if (!Directory.Exists(projectRoot))
            return RuntimeError($"找不到工程資料夾：{projectRoot}");

        var session = CreateSession();
        OpenProjectState project;
        try { project = session.Projects.Open(projectRoot); }
        catch (Exception ex) { return RuntimeError("無法開啟工程：" + ex.Message); }

        var plan = VzFlowModelExporter.Inspect(project);
        Console.WriteLine(plan.Describe());
        if (!plan.CanExport)
            return RuntimeError(plan.Error ?? "目前無法匯出。");

        if (plan.BlocksReleaseExport && !opt.ContainsKey("eval"))
            return RuntimeError("此工程含受限或未記錄授權的資料，正式匯出被阻擋。若只要評估用檔案，請加上 --eval。");

        try
        {
            var done = VzFlowModelExporter.Export(project, dest, (msg, n, total) =>
                Console.WriteLine($"[{n}/{total}] {msg}"), allowEvaluationOnly: opt.ContainsKey("eval"));
            Console.WriteLine((done.EvaluationOnly ? "【僅評估】已匯出：" : "已匯出整條流程：") + done.OutputPath);
            return ExitOk;
        }
        catch (Exception ex)
        {
            return RuntimeError("匯出 .vzmodel 失敗：" + ex.Message);
        }
    }

    private static int RunCompare(string[] args)
    {
        if (args.Length == 0 || args.Any(IsHelp))
        {
            Console.WriteLine("""
                用法：VzAiStudio.FlowCli compare --project <工程資料夾> --images <影像資料夾> --model <流程.vzmodel> --out <輸出資料夾> [--device auto|cuda|cpu] [--native <原生程式庫目錄>]

                說明：
                  對影像資料夾內每一張圖，分別走工作站推論路徑（OneClickInferenceService + JudgmentService）
                  與 SDK VzModelSession.Run（載入匯出的 .vzmodel），逐張比對 OK/NG、每個個體矩形、
                  每個缺陷矩形與遮罩 IoU。輸出 compare.csv 與 summary.json。

                結束碼：
                  0 全部一致
                  1 執行失敗
                  2 參數錯誤
                  3 有不一致的影像
                """);
            return args.Length == 0 ? ExitUsage : ExitOk;
        }

        var opt = ParseOptions(args);
        if (!opt.TryGetValue("project", out var projectRoot) ||
            !opt.TryGetValue("images", out var imageDir) ||
            !opt.TryGetValue("model", out var modelPath) ||
            !opt.TryGetValue("out", out var outDir))
            return UsageError("compare 需要 --project、--images、--model 與 --out。");
        ApplyNative(opt);

        if (!Directory.Exists(projectRoot)) return RuntimeError($"找不到工程資料夾：{projectRoot}");
        if (!Directory.Exists(imageDir)) return RuntimeError($"找不到影像資料夾：{imageDir}");
        if (!File.Exists(modelPath)) return RuntimeError($"找不到 .vzmodel：{modelPath}");

        var device = ParseDevice(opt.GetValueOrDefault("device", "auto"));
        if (device is null) return UsageError("--device 只能是 auto、cuda 或 cpu。");

        var images = ListImages(imageDir);
        if (images.Count == 0) return RuntimeError("影像資料夾裡沒有可解碼的 BMP／PNG／JPEG。");

        Directory.CreateDirectory(outDir);
        var session = CreateSession();
        OpenProjectState project;
        try { project = session.Projects.Open(projectRoot); }
        catch (Exception ex) { return RuntimeError("無法開啟工程：" + ex.Message); }

        VzModelSession sdk;
        try { sdk = VzModelSession.Open(modelPath, ToVzDevice(device.Value), overrideFp16: false, cpuIntraThreads: 1); }
        catch (Exception ex) { return RuntimeError("無法載入 .vzmodel：" + ex.Message); }

        using (sdk)
        {
            VzNativeBridge.SetCpuThreads(1, 1);
            Console.WriteLine("SDK 裝置：" + sdk.DeviceStatusMessage);
            var runner = new WorkstationFlowRunner(session);
            var summary = new FlowCompareSummary
            {
                SdkDevice = sdk.DeviceStatusMessage
            };

            var csv = new StringBuilder();
            csv.AppendLine("file,match,workstation,sdk,ws_instances,sdk_instances,ws_defects,sdk_defects,max_instance_rect_diff,max_defect_rect_diff,min_mask_iou,note");

            foreach (var path in images)
            {
                DecodedImage decoded;
                try { decoded = StudioImageCodec.DecodeFile(path); }
                catch (Exception ex) { return RuntimeError($"解碼失敗（{Path.GetFileName(path)}）：{ex.Message}"); }

                string imageId = Path.GetFileNameWithoutExtension(path);
                var ws = runner.Run(project, imageId, decoded.Buffer, device.Value, cpuThreads: 1);
                if (summary.WorkstationDevice.Length == 0)
                    summary.WorkstationDevice = ws.DeviceStatusMessage;
                if (!ws.Success)
                    return RuntimeError($"工作站推論失敗（{Path.GetFileName(path)}）：{ws.Message}");

                RtResult sdkResult;
                try
                {
                    var cam = ToCamera(decoded);
                    sdkResult = sdk.Run(cam, new VzRunOptions { ReturnMasks = true });
                }
                catch (Exception ex)
                {
                    return RuntimeError($"SDK 推論失敗（{Path.GetFileName(path)}）：{ex.Message}");
                }

                var one = FlowCompareMath.Compare(Path.GetFileName(path), ws, sdkResult, decoded.Width, decoded.Height);
                summary.Images.Add(one);
                summary.ImageCount++;
                if (!one.Match) summary.MismatchCount++;
                summary.MaxInstanceRectDiff = Math.Max(summary.MaxInstanceRectDiff, Finite(one.MaxInstanceRectDiff));
                summary.MaxDefectRectDiff = Math.Max(summary.MaxDefectRectDiff, Finite(one.MaxDefectRectDiff));
                summary.MinMaskIoU = Math.Min(summary.MinMaskIoU, one.MinMaskIoU);

                csv.AppendLine(string.Join(",",
                    Csv(one.FileName),
                    one.Match ? "1" : "0",
                    one.WorkstationDecision,
                    one.SdkDecision,
                    one.WorkstationInstanceCount,
                    one.SdkInstanceCount,
                    one.WorkstationDefectCount,
                    one.SdkDefectCount,
                    Fmt(one.MaxInstanceRectDiff),
                    Fmt(one.MaxDefectRectDiff),
                    Fmt(one.MinMaskIoU),
                    Csv(one.Note)));
                Console.WriteLine($"{one.FileName}：工作站 {one.WorkstationDecision}／SDK {one.SdkDecision}，{(one.Match ? "一致" : "不一致")} {one.Note}");
            }

            File.WriteAllText(Path.Combine(outDir, "compare.csv"), csv.ToString(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(outDir, "summary.json"), JsonSerializer.Serialize(summary, JsonOpts()), new UTF8Encoding(false));
            Console.WriteLine($"比對完成：{summary.ImageCount} 張，不一致 {summary.MismatchCount} 張，最大個體矩形差 {Fmt(summary.MaxInstanceRectDiff)} px，最大缺陷矩形差 {Fmt(summary.MaxDefectRectDiff)} px，最小遮罩 IoU {Fmt(summary.MinMaskIoU)}。");
            Console.WriteLine($"工作站裝置：{summary.WorkstationDevice}");
            Console.WriteLine($"SDK 裝置：{summary.SdkDevice}");
            return summary.MismatchCount == 0 ? ExitOk : ExitMismatch;
        }
    }

    private static int RunBench(string[] args)
    {
        if (args.Length == 0 || args.Any(IsHelp))
        {
            Console.WriteLine("""
                用法：
                  VzAiStudio.FlowCli bench --model <流程.vzmodel> --images <影像資料夾> [--out <輸出資料夾>] [--warmup <次數>] [--repeat <每張重複次數>] [--duration <秒>] [--threshold-ms <毫秒>] [--device auto|cuda|cpu] [--threads auto|N] [--native <原生程式庫目錄>]
                  VzAiStudio.FlowCli bench --concurrent <模型1.vzmodel> <模型2.vzmodel> ... --threads auto|N [--images <資料夾>|--image <圖檔>] [--repeat <次數>] [--duration <秒>] [--threshold-ms <毫秒>] [--device auto|cuda|cpu] [--out <輸出資料夾>] [--native <原生程式庫目錄>]

                說明：
                  預設對同一批圖分別以 CUDA 與 CPU 量測整條流程。每次推論都寫入 CSV（序號、模型、裝置、各階段耗時、總耗時、影像尺寸、裁切尺寸）。
                  摘要列出 p50／p99／p99.9／最大值、超過門檻次數（預設 1000 ms），並把第一次與之後分開統計。
                  --duration 或很大的 --repeat 可在同一行程連跑；會輪流使用資料夾裡的多張圖。請勿只用同一張圖重複，否則會掩蓋「每張裁切尺寸都不同」的尾部耗時。
                  載入模型時 SDK 會預設逐段預熱。未指定 --threads 時與 SDK／工作站相同，使用 auto（實體核心÷CPU 模型數），inter_op=1。
                  --concurrent 會在同一行程內為每個模型開一條執行緒同時推論。
                  --threads auto：依實體核心÷CPU 模型數分配；--threads N：每個模型固定 N 條 intra-op 執行緒。
                  bench.json 會記錄實際套用的 intra-op 執行緒數。
                  不設 ProcessorAffinity，也不跨模型加全域鎖。
                  目標參考：GPU 整體 ≤ 50 ms，純 CPU ≤ 150 ms。產線硬性要求：預熱後單張不得超過 1 秒。

                結束碼：
                  0 成功
                  1 執行失敗
                  2 參數錯誤
                """);
            return args.Length == 0 ? ExitUsage : ExitOk;
        }

        if (args.Any(a => string.Equals(a, "--concurrent", StringComparison.OrdinalIgnoreCase)))
            return RunConcurrentBench(args);

        var opt = ParseOptions(args);
        if (!opt.TryGetValue("model", out var modelPath) || !opt.TryGetValue("images", out var imageDir))
            return UsageError("bench 需要 --model 與 --images。");
        ApplyNative(opt);
        if (!File.Exists(modelPath)) return RuntimeError($"找不到 .vzmodel：{modelPath}");
        if (!Directory.Exists(imageDir)) return RuntimeError($"找不到影像資料夾：{imageDir}");

        int warmup = ParseInt(opt.GetValueOrDefault("warmup", "3"), 3);
        int repeat = ParseInt(opt.GetValueOrDefault("repeat", "1"), 1);
        int durationSec = ParseInt(opt.GetValueOrDefault("duration", "0"), 0);
        double thresholdMs = ParseDouble(opt.GetValueOrDefault("threshold-ms", "1000"), 1000);
        if (warmup < 0 || repeat < 1) return UsageError("--warmup 不可為負，--repeat 至少為 1。");
        if (durationSec < 0) return UsageError("--duration 不可為負。");
        var onlyDevice = opt.TryGetValue("device", out var deviceText) ? ParseDevice(deviceText) : null;
        if (opt.ContainsKey("device") && onlyDevice is null) return UsageError("--device 只能是 auto、cuda 或 cpu。");
        int cpuThreads = 0;
        if (opt.TryGetValue("threads", out var threadsText))
        {
            if (!TryParseThreads(threadsText, out cpuThreads))
                return UsageError("--threads 只能是 auto 或正整數。");
        }

        var images = ListImages(imageDir);
        if (images.Count == 0) return RuntimeError("影像資料夾裡沒有可解碼的 BMP／PNG／JPEG。");
        var decoded = new List<(string Name, VzCameraImage Image)>();
        foreach (var path in images)
        {
            try { decoded.Add((Path.GetFileName(path), ToCamera(StudioImageCodec.DecodeFile(path)))); }
            catch (Exception ex) { return RuntimeError($"解碼失敗（{Path.GetFileName(path)}）：{ex.Message}"); }
        }

        var report = new Dictionary<string, object?>();
        bool cpuOk = false;
        var csv = new StringBuilder();
        csv.AppendLine("seq,model,device,image,image_w,image_h,crop_sizes,preprocess_ms,seg1_ms,crop_ms,seg2_ms,post_ms,judge_ms,total_ms,over_threshold");
        var devices = onlyDevice is null
            ? new[] { RtDevice.Cuda, RtDevice.Cpu }
            : new[] { ToVzDevice(onlyDevice.Value) };
        foreach (var request in devices)
        {
            var one = BenchDevice(modelPath, decoded, request, warmup, repeat, durationSec, thresholdMs, cpuThreads, csv);
            report[request == RtDevice.Cuda ? "cuda" : request == RtDevice.Cpu ? "cpu" : "auto"] = one;
            PrintBench(one);
            if (request != RtDevice.Cuda && one.TryGetValue("ok", out var okFlag) && okFlag is not false)
                cpuOk = true;
            if (request != RtDevice.Cuda && !one.ContainsKey("ok"))
                cpuOk = true;
            if (request == RtDevice.Cpu)
                cpuOk = one.TryGetValue("ok", out var cpuFlag) ? cpuFlag is not false : true;
        }
        if (devices.Contains(RtDevice.Cpu) && !cpuOk)
            return RuntimeError("CPU 量測失敗，無法完成 bench。");

        if (opt.TryGetValue("out", out var outDir))
        {
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, "bench.json"), JsonSerializer.Serialize(report, JsonOpts()), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(outDir, "bench.csv"), csv.ToString(), new UTF8Encoding(false));
            Console.WriteLine("已寫入：" + Path.Combine(outDir, "bench.json"));
            Console.WriteLine("已寫入：" + Path.Combine(outDir, "bench.csv"));
        }
        else
        {
            Console.WriteLine(csv.ToString());
        }
        return ExitOk;
    }

    /// <summary>同一行程內多模型並發量測。保留 acceptance 的 bench 子命令，並加上 --concurrent 與 --threads。</summary>
    private static int RunConcurrentBench(string[] args)
    {
        var models = new List<string>();
        string threadsArg = "auto";
        string? imagePath = null;
        string? imageDir = null;
        string? outDir = null;
        int repeat = 20;
        int durationSec = 0;
        double thresholdMs = 1000;
        var device = RtDevice.Cpu;
        string? nativeDir = null;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--concurrent", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(a, "--threads", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                threadsArg = args[++i];
                continue;
            }
            if (string.Equals(a, "--image", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                imagePath = args[++i];
                continue;
            }
            if (string.Equals(a, "--images", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                imageDir = args[++i];
                continue;
            }
            if (string.Equals(a, "--out", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                outDir = args[++i];
                continue;
            }
            if (string.Equals(a, "--repeat", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                repeat = Math.Max(1, ParseInt(args[++i], 20));
                continue;
            }
            if (string.Equals(a, "--duration", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                durationSec = Math.Max(0, ParseInt(args[++i], 0));
                continue;
            }
            if (string.Equals(a, "--threshold-ms", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                thresholdMs = Math.Max(1, ParseDouble(args[++i], 1000));
                continue;
            }
            if (string.Equals(a, "--device", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                var parsed = ParseDevice(args[++i]);
                if (parsed is null) return UsageError("--device 只能是 auto、cuda 或 cpu。");
                device = ToVzDevice(parsed.Value);
                continue;
            }
            if (string.Equals(a, "--native", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                nativeDir = args[++i];
                continue;
            }
            if (a.EndsWith(".vzmodel", StringComparison.OrdinalIgnoreCase))
            {
                models.Add(a);
                continue;
            }
            return UsageError("無法辨識的參數：" + a);
        }

        if (models.Count == 0)
            return UsageError("bench --concurrent 需要至少一個 .vzmodel。");
        if (!TryParseThreads(threadsArg, out int threads))
            return UsageError("--threads 只能是 auto 或正整數。");

        if (!string.IsNullOrWhiteSpace(nativeDir))
        {
            NativeSegmentationBridge.PreferredNativeDirectory = nativeDir;
            VzNativeBridge.PreferredNativeDirectory = nativeDir;
        }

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
            {
                if (!File.Exists(path))
                    return RuntimeError("找不到 .vzmodel：" + path);
                sessions.Add(VzModelSession.Open(path, device, overrideFp16: false, cpuIntraThreads: threads));
            }

            Console.WriteLine("已開啟 CPU 模型數=" + VzCpuShare.CpuModelCount +
                "，每個模型預計執行緒=" + VzCpuShare.ResolveThreads(Math.Max(1, VzCpuShare.CpuModelCount), threads));

            var gallery = new List<(string Name, VzCameraImage Image)>();
            if (!string.IsNullOrWhiteSpace(imageDir))
            {
                if (!Directory.Exists(imageDir))
                    return RuntimeError("找不到影像資料夾：" + imageDir);
                foreach (var path in ListImages(imageDir))
                    gallery.Add((Path.GetFileName(path), ToCamera(StudioImageCodec.DecodeFile(path))));
            }
            else if (!string.IsNullOrWhiteSpace(imagePath))
            {
                if (!File.Exists(imagePath))
                    return RuntimeError("找不到影像：" + imagePath);
                gallery.Add((Path.GetFileName(imagePath), ToCamera(StudioImageCodec.DecodeFile(imagePath))));
            }
            if (gallery.Count == 0)
            {
                for (int i = 0; i < sessions.Count; i++)
                    gallery.Add(("dummy-" + i, DummyImage(sessions[i])));
            }

            for (int i = 0; i < sessions.Count; i++)
                Console.WriteLine(Path.GetFileName(models[i]) + " 預熱：" + sessions[i].LastWarmup.Message);

            var perModel = new List<double>[sessions.Count];
            var csvRows = new List<string>[sessions.Count];
            for (int i = 0; i < sessions.Count; i++)
            {
                perModel[i] = [];
                csvRows[i] = [];
            }

            Exception? workerError = null;
            var wall = Stopwatch.StartNew();
            var workers = new Thread[sessions.Count];
            for (int i = 0; i < sessions.Count; i++)
            {
                int idx = i;
                workers[i] = new Thread(() =>
                {
                    try
                    {
                        int r = 0;
                        var clock = Stopwatch.StartNew();
                        while (durationSec > 0 ? clock.Elapsed.TotalSeconds < durationSec : r < repeat)
                        {
                            var img = gallery[r % gallery.Count];
                            var sw = Stopwatch.StartNew();
                            var result = sessions[idx].Run(img.Image, new VzRunOptions { ReturnMasks = false });
                            sw.Stop();
                            double ms = result.TotalElapsedMs > 0 ? result.TotalElapsedMs : sw.Elapsed.TotalMilliseconds;
                            string crops = string.Join(";", result.Instances.Select(x => x.CropRect.Width + "x" + x.CropRect.Height));
                            double pre = 0, po = 0, cr = 0, ju = 0, s1 = 0, s2 = 0;
                            int seg = 0;
                            foreach (var st in result.StageTimings)
                            {
                                if (string.Equals(st.StageKind, "Crop", StringComparison.OrdinalIgnoreCase)) cr += st.ElapsedMs;
                                else if (string.Equals(st.StageKind, "Judgment", StringComparison.OrdinalIgnoreCase)) ju += st.ElapsedMs;
                                else
                                {
                                    pre += st.PreprocessMs; po += st.PostprocessMs;
                                    if (string.Equals(st.StageKind, "Segmentation", StringComparison.OrdinalIgnoreCase))
                                    {
                                        seg++;
                                        if (seg == 1) s1 = st.ElapsedMs;
                                        else if (seg == 2) s2 = st.ElapsedMs;
                                    }
                                }
                            }
                            lock (perModel[idx])
                            {
                                perModel[idx].Add(ms);
                                csvRows[idx].Add(string.Join(",",
                                    r + 1, Csv(Path.GetFileName(models[idx])), sessions[idx].ResolvedDevice, Csv(img.Name),
                                    img.Image.Width, img.Image.Height, Csv(crops),
                                    Fmt(pre), Fmt(s1), Fmt(cr), Fmt(s2), Fmt(po), Fmt(ju), Fmt(ms),
                                    ms > thresholdMs ? "1" : "0"));
                            }
                            r++;
                        }
                    }
                    catch (Exception ex)
                    {
                        workerError = ex;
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

            if (workerError is not null)
                return RuntimeError("並發推論失敗：" + workerError.Message);

            var csv = new StringBuilder();
            csv.AppendLine("seq,model,device,image,image_w,image_h,crop_sizes,preprocess_ms,seg1_ms,crop_ms,seg2_ms,post_ms,judge_ms,total_ms,over_threshold");
            for (int i = 0; i < sessions.Count; i++)
            {
                PrintConcurrentStats(models[i], perModel[i], wall.Elapsed.TotalMilliseconds, thresholdMs);
                foreach (var row in csvRows[i]) csv.AppendLine(row);
            }
            Console.WriteLine("總牆鐘時間：" + wall.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture) + " ms");
            if (!string.IsNullOrWhiteSpace(outDir))
            {
                Directory.CreateDirectory(outDir);
                File.WriteAllText(Path.Combine(outDir, "bench-concurrent.csv"), csv.ToString(), new UTF8Encoding(false));
                Console.WriteLine("已寫入：" + Path.Combine(outDir, "bench-concurrent.csv"));
            }
            return ExitOk;
        }
        finally
        {
            foreach (var s in sessions)
                s.Dispose();
        }
    }

    private static bool TryParseThreads(string text, out int threads)
    {
        threads = 0;
        if (string.Equals(text, "auto", StringComparison.OrdinalIgnoreCase))
            return true;
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0)
        {
            threads = n;
            return true;
        }
        return false;
    }

    private static void PrintConcurrentStats(string name, List<double> times, double wallMs, double thresholdMs = 1000)
    {
        if (times.Count == 0)
        {
            Console.WriteLine(name + "：沒有量到樣本。");
            return;
        }
        var split = FlowBenchStats.ComputeSplit(name, times, thresholdMs);
        Console.WriteLine(name +
            "：平均 " + times.Average().ToString("F2", CultureInfo.InvariantCulture) +
            " ms，P50 " + split.All.P50Ms.ToString("F2", CultureInfo.InvariantCulture) +
            " ms，P99 " + split.All.P99Ms.ToString("F2", CultureInfo.InvariantCulture) +
            " ms，P99.9 " + split.All.P999Ms.ToString("F2", CultureInfo.InvariantCulture) +
            " ms，最大 " + split.All.MaxMs.ToString("F2", CultureInfo.InvariantCulture) +
            " ms，超過門檻 " + split.All.OverThresholdCount +
            "，第一次 " + split.First.MaxMs.ToString("F2", CultureInfo.InvariantCulture) +
            " ms，之後最大 " + split.Rest.MaxMs.ToString("F2", CultureInfo.InvariantCulture) +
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

    private static Dictionary<string, object?> BenchDevice(
        string modelPath,
        List<(string Name, VzCameraImage Image)> images,
        RtDevice request,
        int warmup,
        int repeat,
        int durationSec,
        double thresholdMs,
        int cpuThreads,
        StringBuilder csv)
    {
        VzModelSession session;
        try
        {
            if (cpuThreads > 0)
                VzCpuShare.SetFixedThreads(cpuThreads);
            else
                VzCpuShare.SetFixedThreads(0);
            session = VzModelSession.Open(modelPath, request, overrideFp16: false, cpuIntraThreads: cpuThreads);
        }
        catch (Exception ex)
        {
            return new Dictionary<string, object?>
            {
                ["requested"] = request.ToString(),
                ["ok"] = false,
                ["error"] = ex.Message
            };
        }

        using (session)
        {
            VzNativeBridge.SetCpuThreads(cpuThreads, 1);
            bool fallback = request == RtDevice.Cuda && session.ResolvedDevice != RtDevice.Cuda;
            Console.WriteLine($"請求 {request}，實際 {session.ResolvedDevice}：{session.DeviceStatusMessage}");
            Console.WriteLine("預熱：" + session.LastWarmup.Message);
            if (warmup > 0)
                session.Warmup(warmup);

            int actualIntra = VzCpuShare.ThisThreadThreads();
            if (actualIntra <= 0)
                actualIntra = VzNativeBridge.GetCpuThreads().IntraOp;
            Console.WriteLine("CPU intra-op 執行緒：" + actualIntra +
                "（模式=" + (cpuThreads > 0 ? ("固定 " + cpuThreads) : "auto") +
                "，實體核心=" + VzCpuShare.PhysicalCores + "）");

            var overall = new List<double>();
            var preprocess = new List<double>();
            var segInfer = new List<(int Ordinal, double Ms)>();
            var crop = new List<double>();
            var post = new List<double>();
            var judge = new List<double>();
            var stageBuckets = new Dictionary<string, List<double>>(StringComparer.Ordinal);
            var cropSeen = new HashSet<string>(StringComparer.Ordinal);

            int seq = 0;
            int cursor = 0;
            var clock = Stopwatch.StartNew();
            bool durationMode = durationSec > 0;
            while (true)
            {
                if (durationMode)
                {
                    if (clock.Elapsed.TotalSeconds >= durationSec) break;
                }
                else if (seq >= images.Count * repeat)
                    break;

                var img = images[cursor % images.Count];
                cursor++;
                seq++;
                var result = session.Run(img.Image);
                overall.Add(result.TotalElapsedMs);
                double pre = 0, po = 0, cr = 0, ju = 0, s1 = 0, s2 = 0;
                int segOrdinal = 0;
                foreach (var st in result.StageTimings)
                {
                    if (!stageBuckets.TryGetValue(st.StageName, out var bucket))
                        stageBuckets[st.StageName] = bucket = [];
                    bucket.Add(st.ElapsedMs);
                    if (string.Equals(st.StageKind, "Crop", StringComparison.OrdinalIgnoreCase))
                        cr += st.ElapsedMs;
                    else if (string.Equals(st.StageKind, "Judgment", StringComparison.OrdinalIgnoreCase))
                        ju += st.ElapsedMs;
                    else
                    {
                        pre += st.PreprocessMs;
                        po += st.PostprocessMs;
                        if (string.Equals(st.StageKind, "Segmentation", StringComparison.OrdinalIgnoreCase))
                        {
                            segOrdinal++;
                            segInfer.Add((segOrdinal, st.InferMs));
                            if (segOrdinal == 1) s1 = st.ElapsedMs;
                            else if (segOrdinal == 2) s2 = st.ElapsedMs;
                        }
                    }
                }
                preprocess.Add(pre);
                crop.Add(cr);
                post.Add(po);
                judge.Add(ju);
                string crops = string.Join(";", result.Instances.Select(i => i.CropRect.Width + "x" + i.CropRect.Height));
                if (crops.Length > 0) cropSeen.Add(crops);
                csv.AppendLine(string.Join(",",
                    seq,
                    Csv(Path.GetFileName(modelPath)),
                    session.ResolvedDevice,
                    Csv(img.Name),
                    img.Image.Width,
                    img.Image.Height,
                    Csv(crops),
                    Fmt(pre), Fmt(s1), Fmt(cr), Fmt(s2), Fmt(po), Fmt(ju),
                    Fmt(result.TotalElapsedMs),
                    result.TotalElapsedMs > thresholdMs ? "1" : "0"));
            }

            var phases = new Dictionary<string, FlowTimingStats>
            {
                ["整體"] = FlowBenchStats.Compute("整體", overall, thresholdMs),
                ["前處理"] = FlowBenchStats.Compute("前處理", preprocess, thresholdMs),
                ["裁切"] = FlowBenchStats.Compute("裁切", crop, thresholdMs),
                ["後處理"] = FlowBenchStats.Compute("後處理", post, thresholdMs),
                ["判定"] = FlowBenchStats.Compute("判定", judge, thresholdMs)
            };
            foreach (var g in segInfer.GroupBy(s => s.Ordinal).OrderBy(g => g.Key))
                phases["分割" + g.Key] = FlowBenchStats.Compute("分割" + g.Key, g.Select(x => x.Ms).ToList(), thresholdMs);

            return new Dictionary<string, object?>
            {
                ["requested"] = request.ToString(),
                ["resolved"] = session.ResolvedDevice.ToString(),
                ["fallback"] = fallback,
                ["deviceStatus"] = session.DeviceStatusMessage,
                ["cpuThreadMode"] = cpuThreads > 0 ? "fixed" : "auto",
                ["cpuIntraOpRequested"] = cpuThreads,
                ["cpuIntraOp"] = actualIntra,
                ["cpuInterOp"] = 1,
                ["physicalCores"] = VzCpuShare.PhysicalCores,
                ["processorAffinity"] = false,
                ["warmup"] = warmup,
                ["sdkWarmup"] = session.LastWarmup,
                ["repeat"] = repeat,
                ["durationSec"] = durationSec,
                ["thresholdMs"] = thresholdMs,
                ["imageCount"] = images.Count,
                ["sampleCount"] = overall.Count,
                ["distinctCropSignatures"] = cropSeen.Count,
                ["split"] = FlowBenchStats.ComputeSplit("整體", overall, thresholdMs),
                ["phases"] = phases,
                ["stages"] = stageBuckets.ToDictionary(kv => kv.Key, kv => FlowBenchStats.Compute(kv.Key, kv.Value, thresholdMs))
            };
        }
    }

    private static void PrintBench(Dictionary<string, object?> one)
    {
        if (one.TryGetValue("ok", out var ok) && ok is false)
        {
            Console.WriteLine($"請求 {one["requested"]} 失敗：{one["error"]}");
            return;
        }
        Console.WriteLine($"[{one["requested"]} → {one["resolved"]}] {one["deviceStatus"]}" +
                          (one["fallback"] is true ? "（已回退）" : ""));
        if (one["phases"] is Dictionary<string, FlowTimingStats> phases)
        {
            foreach (var p in phases.Values)
                Console.WriteLine($"  {p.Name}：平均 {p.MeanMs:F2} ms，P50 {p.P50Ms:F2} ms，P99 {p.P99Ms:F2} ms，P99.9 {p.P999Ms:F2} ms，最大 {p.MaxMs:F2} ms，超過門檻 {p.OverThresholdCount}（n={p.Count}）");
        }
        if (one.TryGetValue("split", out var splitObj) && splitObj is FlowBenchSplitStats split)
        {
            Console.WriteLine($"  第一次：{split.First.MaxMs:F2} ms；之後：P50 {split.Rest.P50Ms:F2} ms，最大 {split.Rest.MaxMs:F2} ms，超過門檻 {split.Rest.OverThresholdCount}");
        }
        if (one.TryGetValue("distinctCropSignatures", out var crops))
            Console.WriteLine("  不同裁切尺寸組合數：" + crops);
    }

    private static StudioSession CreateSession()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vz-flowcli-settings");
        Directory.CreateDirectory(dir);
        return new StudioSession(dir);
    }

    private static void ApplyNative(Dictionary<string, string> opt)
    {
        if (opt.TryGetValue("native", out var dir) && !string.IsNullOrWhiteSpace(dir))
        {
            NativeSegmentationBridge.PreferredNativeDirectory = dir;
            VzNativeBridge.PreferredNativeDirectory = dir;
        }
    }

    private static List<string> ListImages(string dir) =>
        Directory.GetFiles(dir)
            .Where(p =>
            {
                var ext = Path.GetExtension(p);
                return ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static VzCameraImage ToCamera(DecodedImage decoded)
    {
        if (decoded.IsGrayscale)
            return new VzCameraImage(decoded.Width, decoded.Height, 1, decoded.Buffer.ToGrayscaleBytes());
        return new VzCameraImage(decoded.Width, decoded.Height, 3, decoded.Rgb);
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal))
                throw new InvalidOperationException("無法辨識的參數：" + a);
            string key = a[2..];
            if (key is "eval" or "help" or "concurrent")
            {
                map[key] = "1";
                continue;
            }
            if (i + 1 >= args.Length)
                throw new InvalidOperationException($"參數 --{key} 缺少值。");
            map[key] = args[++i];
        }
        return map;
    }

    private static ComputeDeviceMode? ParseDevice(string text) => text.ToLowerInvariant() switch
    {
        "auto" => ComputeDeviceMode.Auto,
        "cuda" => ComputeDeviceMode.Cuda,
        "cpu" => ComputeDeviceMode.Cpu,
        _ => null
    };

    private static RtDevice ToVzDevice(ComputeDeviceMode mode) => mode switch
    {
        ComputeDeviceMode.Cuda => RtDevice.Cuda,
        ComputeDeviceMode.Cpu => RtDevice.Cpu,
        _ => RtDevice.Auto
    };

    private static int ParseInt(string text, int fallback) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : fallback;

    private static double ParseDouble(string text, double fallback) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : fallback;

    private static bool IsHelp(string arg) =>
        arg is "-h" or "--help" or "-?" or "/?";

    private static void PrintRootHelp()
    {
        Console.WriteLine("""
            VzAiStudio.FlowCli — 無頭流程工具

            子命令：
              export-flow   把工程整條流程匯出成單一 .vzmodel（與介面共用 VzFlowModelExporter）
              compare       比對工作站推論與 SDK Run 的 OK/NG、個體框、缺陷框與遮罩 IoU
              bench         在 CUDA 與 CPU 量測整條流程與各階段耗時；加上 --concurrent 可同時跑多個模型
              stress        多模型同時推論壓力測試：可指定多個模型／工程、各自影像、CPU、執行緒策略、同行程或獨立行程

            使用 --help 查看各子命令的參數、結束碼與說明。
            """);
    }

    private static int UsageError(string message)
    {
        Console.Error.WriteLine(message);
        return ExitUsage;
    }

    private static int RuntimeError(string message)
    {
        Console.Error.WriteLine(message);
        return ExitRuntime;
    }

    private static JsonSerializerOptions JsonOpts() => new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    }.WithFiniteNumbers();

    private static string Fmt(double v) =>
        double.IsInfinity(v) ? "inf" : v.ToString("0.###", CultureInfo.InvariantCulture);

    private static double Finite(double v) => double.IsInfinity(v) ? 1e9 : v;

    private static string Csv(string text)
    {
        if (text.Contains('"') || text.Contains(',') || text.Contains('\n'))
            return "\"" + text.Replace("\"", "\"\"") + "\"";
        return text;
    }
}
