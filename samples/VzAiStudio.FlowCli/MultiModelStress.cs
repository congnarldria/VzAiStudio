using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Deployment;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Runtime;
using RtDevice = VzAiStudio.Runtime.VzDeviceMode;
using RtResult = VzAiStudio.Runtime.VzInspectionResult;

namespace VzAiStudio.FlowCli;

/// <summary>多模型同時推論壓力測試：同行程多 runner，或每個模型一個獨立行程。</summary>
internal static class MultiModelStress
{
    private const int ExitOk = 0;
    private const int ExitRuntime = 1;
    private const int ExitUsage = 2;
    private const int ExitMismatch = 3;
    private const int ExitHardLimit = 4;

    public static int Run(string[] args)
    {
        if (args.Length == 0 || args.Any(IsHelp))
        {
            PrintHelp();
            return args.Length == 0 ? ExitUsage : ExitOk;
        }

        StressOptions opt;
        try { opt = StressOptions.Parse(args); }
        catch (Exception ex) { return UsageError(ex.Message); }

        if (!string.IsNullOrWhiteSpace(opt.NativeDir))
        {
            NativeSegmentationBridge.PreferredNativeDirectory = opt.NativeDir;
            VzNativeBridge.PreferredNativeDirectory = opt.NativeDir;
        }

        try
        {
            if (opt.Synthetic)
                MultiModelSynthetic.Prepare(opt);

            if (opt.Worker)
                return RunWorker(opt);

            return RunCoordinator(opt);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("壓力測試失敗：" + ex.Message);
            return ExitRuntime;
        }
    }

    private static int RunCoordinator(StressOptions opt)
    {
        if (opt.Slots.Count == 0)
            return UsageError("stress 需要至少一組 --model/--project 與 --images。");
        if (string.IsNullOrWhiteSpace(opt.OutDir))
            return UsageError("stress 需要 --out。");

        Directory.CreateDirectory(opt.OutDir);
        ResolveSlots(opt);

        ApplyThreadStrategy(opt, opt.Slots.Count);

        Console.WriteLine("=== FlowCli 多模型同時推論 ===");
        Console.WriteLine("實體核心=" + VzCpuShare.PhysicalCores +
            "，策略=" + opt.Threads +
            "，隔離=" + opt.Isolation +
            "，模型數=" + opt.Slots.Count +
            "，裝置=CPU" +
            "，OMP_WAIT_POLICY=" + (Environment.GetEnvironmentVariable("OMP_WAIT_POLICY") ?? "") +
            "，KMP_BLOCKTIME=" + (Environment.GetEnvironmentVariable("KMP_BLOCKTIME") ?? ""));
        if (string.Equals(opt.Isolation, "process", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(opt.Threads, "auto", StringComparison.OrdinalIgnoreCase) &&
            opt.Slots.Count > 1)
        {
            Console.WriteLine("注意：獨立行程 + auto 時，每個行程只看到自己的 1 個模型，可能各自開滿實體核心而超額訂閱。跨行程請改用 --threads cpushare 或固定 N。");
        }

        // 先單獨跑，留下一致性基準。專案資料夾只讀，匯出寫在 --out。
        var solo = new Dictionary<string, Dictionary<string, StressResultFingerprint>>(StringComparer.OrdinalIgnoreCase);
        if (!opt.SkipCompare)
        {
            foreach (var slot in opt.Slots)
            {
                Console.WriteLine("單獨基準：" + slot.Name);
                solo[slot.Name] = RunSoloBaseline(slot, opt);
            }
            WriteFingerprints(Path.Combine(opt.OutDir, "solo-fingerprints.json"), solo);
        }

        int rc;
        if (string.Equals(opt.Isolation, "process", StringComparison.OrdinalIgnoreCase))
            rc = RunMultiProcess(opt, solo);
        else
            rc = RunInProcess(opt, solo);

        return rc;
    }

    private static int RunWorker(StressOptions opt)
    {
        if (opt.Slots.Count != 1)
            return UsageError("worker 模式只能指定一個模型。");
        if (string.IsNullOrWhiteSpace(opt.OutDir))
            return UsageError("worker 需要 --out。");
        Directory.CreateDirectory(opt.OutDir);
        ResolveSlots(opt);
        ApplyThreadStrategy(opt, Math.Max(1, opt.ShareModels));

        var slot = opt.Slots[0];
        var gallery = LoadGallery(slot.ImageDir);
        using var session = OpenSession(slot.ModelPath, opt);
        ExtraWarmup(session, gallery, opt.Warmup);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();

        var rows = new List<InferRow>();
        var prints = new Dictionary<string, StressResultFingerprint>(StringComparer.OrdinalIgnoreCase);
        var resources = new List<ResourceSample>();
        using var sampler = new ResourceSampler(Process.GetCurrentProcess(), resources);
        sampler.Start();

        RunLoop(slot, session, gallery, opt, rows, prints, Stopwatch.StartNew());
        sampler.Stop();

        WriteInferCsv(Path.Combine(opt.OutDir, "infer.csv"), rows);
        WriteFingerprints(Path.Combine(opt.OutDir, "fingerprints.json"),
            new Dictionary<string, Dictionary<string, StressResultFingerprint>> { [slot.Name] = prints });
        WriteResourceCsv(Path.Combine(opt.OutDir, "resource.csv"), resources);
        var summary = MultiModelStressMath.Summarize(slot.Name, rows.Select(r => r.TotalMs).ToList(), rows.Select(r => r.ElapsedSec).ToList());
        File.WriteAllText(Path.Combine(opt.OutDir, "summary.json"), JsonSerializer.Serialize(summary, JsonOpts()), new UTF8Encoding(false));
        Console.WriteLine(MultiModelStressMath.FormatSummary(summary));
        return summary.Over1000Count > 0 ? ExitHardLimit : ExitOk;
    }

    private static int RunInProcess(StressOptions opt, Dictionary<string, Dictionary<string, StressResultFingerprint>> solo)
    {
        var sessions = new List<VzModelSession>();
        var galleries = new List<List<(string Name, string Path, VzCameraImage Image)>>();
        try
        {
            foreach (var slot in opt.Slots)
            {
                var gallery = LoadGallery(slot.ImageDir);
                galleries.Add(gallery);
                var session = OpenSession(slot.ModelPath, opt);
                ExtraWarmup(session, gallery, opt.Warmup);
                sessions.Add(session);
                Console.WriteLine(slot.Name + " 預熱：" + session.LastWarmup.Message +
                    "，intra=" + VzCpuShare.ResolveThreads(Math.Max(1, VzCpuShare.CpuModelCount), opt.FixedThreads));
            }

            var allRows = new List<InferRow>[opt.Slots.Count];
            var allPrints = new Dictionary<string, StressResultFingerprint>[opt.Slots.Count];
            for (int i = 0; i < opt.Slots.Count; i++)
            {
                allRows[i] = [];
                allPrints[i] = new Dictionary<string, StressResultFingerprint>(StringComparer.OrdinalIgnoreCase);
            }

            var resources = new List<ResourceSample>();
            using var sampler = new ResourceSampler(Process.GetCurrentProcess(), resources);
            sampler.Start();

            // 預熱後先做一次完整回收，避免量測前半段被 GC 暫停放大。
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

            Exception? workerError = null;
            var wall = Stopwatch.StartNew();
            var workers = new Thread[opt.Slots.Count];
            for (int i = 0; i < opt.Slots.Count; i++)
            {
                int idx = i;
                workers[i] = new Thread(() =>
                {
                    try
                    {
                        RunLoop(opt.Slots[idx], sessions[idx], galleries[idx], opt, allRows[idx], allPrints[idx], wall);
                    }
                    catch (Exception ex)
                    {
                        workerError = ex;
                    }
                })
                {
                    IsBackground = true,
                    Name = "stress-" + idx
                };
                workers[i].Start();
            }
            foreach (var w in workers)
                w.Join();
            wall.Stop();
            sampler.Stop();

            if (workerError is not null)
                return RuntimeError("同行程並發推論失敗：" + workerError.Message);

            return Finish(opt, allRows, allPrints, resources, solo, wall.Elapsed.TotalSeconds, "inproc");
        }
        finally
        {
            foreach (var s in sessions)
                s.Dispose();
        }
    }

    private static int RunMultiProcess(StressOptions opt, Dictionary<string, Dictionary<string, StressResultFingerprint>> solo)
    {
        var children = new List<Process>();
        var wall = Stopwatch.StartNew();
        try
        {
            for (int i = 0; i < opt.Slots.Count; i++)
            {
                var slot = opt.Slots[i];
                string childOut = Path.Combine(opt.OutDir, "worker-" + Sanitize(slot.Name));
                Directory.CreateDirectory(childOut);
                var psi = SelfStart();
                psi.ArgumentList.Add("stress");
                psi.ArgumentList.Add("--worker");
                psi.ArgumentList.Add("--model");
                psi.ArgumentList.Add(slot.ModelPath);
                psi.ArgumentList.Add("--images");
                psi.ArgumentList.Add(slot.ImageDir);
                psi.ArgumentList.Add("--name");
                psi.ArgumentList.Add(slot.Name);
                psi.ArgumentList.Add("--out");
                psi.ArgumentList.Add(childOut);
                psi.ArgumentList.Add("--threads");
                psi.ArgumentList.Add(opt.Threads);
                psi.ArgumentList.Add("--device");
                psi.ArgumentList.Add("cpu");
                psi.ArgumentList.Add("--warmup");
                psi.ArgumentList.Add(opt.Warmup.ToString(CultureInfo.InvariantCulture));
                psi.ArgumentList.Add("--share-models");
                psi.ArgumentList.Add(opt.Slots.Count.ToString(CultureInfo.InvariantCulture));
                psi.ArgumentList.Add("--isolation");
                psi.ArgumentList.Add("process");
                if (opt.DurationSec > 0)
                {
                    psi.ArgumentList.Add("--duration");
                    psi.ArgumentList.Add(opt.DurationSec.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    psi.ArgumentList.Add("--repeat");
                    psi.ArgumentList.Add(opt.Repeat.ToString(CultureInfo.InvariantCulture));
                }
                if (!string.IsNullOrWhiteSpace(opt.NativeDir))
                {
                    psi.ArgumentList.Add("--native");
                    psi.ArgumentList.Add(opt.NativeDir);
                }
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.UseShellExecute = false;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
                // 子行程繼承目前環境；cpushare 時補上整機模型數。
                if (string.Equals(opt.Threads, "cpushare", StringComparison.OrdinalIgnoreCase))
                    psi.Environment["VZ_CPU_SHARE_MODELS"] = opt.Slots.Count.ToString(CultureInfo.InvariantCulture);
                else
                    psi.Environment.Remove("VZ_CPU_SHARE_MODELS");

                var p = Process.Start(psi) ?? throw new InvalidOperationException("無法啟動子行程。");
                children.Add(p);
                Console.WriteLine("已啟動子行程 PID=" + p.Id + " 模型=" + slot.Name);
            }

            var resources = new List<ResourceSample>();
            var monitors = children.Select(p => new ResourceSampler(p, resources)).ToList();
            foreach (var m in monitors) m.Start();

            var outputs = children.Select(p => (p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync())).ToList();
            foreach (var p in children)
                p.WaitForExit();
            wall.Stop();
            foreach (var m in monitors) m.Stop();

            var allRows = new List<InferRow>[opt.Slots.Count];
            var allPrints = new Dictionary<string, StressResultFingerprint>[opt.Slots.Count];
            int worst = ExitOk;
            for (int i = 0; i < children.Count; i++)
            {
                string text = outputs[i].Item1.Result + outputs[i].Item2.Result;
                Console.WriteLine(text);
                if (children[i].ExitCode != 0 && children[i].ExitCode != ExitHardLimit)
                    worst = ExitRuntime;
                if (children[i].ExitCode == ExitHardLimit && worst == ExitOk)
                    worst = ExitHardLimit;

                string childOut = Path.Combine(opt.OutDir, "worker-" + Sanitize(opt.Slots[i].Name));
                allRows[i] = ReadInferCsv(Path.Combine(childOut, "infer.csv"));
                allPrints[i] = ReadFingerprints(Path.Combine(childOut, "fingerprints.json"), opt.Slots[i].Name);
                var childRes = ReadResourceCsv(Path.Combine(childOut, "resource.csv"));
                resources.AddRange(childRes);
            }

            int finish = Finish(opt, allRows, allPrints, resources, solo, wall.Elapsed.TotalSeconds, "process");
            return finish != ExitOk ? finish : worst;
        }
        finally
        {
            foreach (var p in children)
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                p.Dispose();
            }
        }
    }

    private static int Finish(
        StressOptions opt,
        List<InferRow>[] allRows,
        Dictionary<string, StressResultFingerprint>[] allPrints,
        List<ResourceSample> resources,
        Dictionary<string, Dictionary<string, StressResultFingerprint>> solo,
        double wallSec,
        string isolation)
    {
        var csv = new StringBuilder();
        csv.AppendLine("seq,elapsed_sec,utc,model,device,image,image_w,image_h,total_ms,preprocess_ms,seg1_ms,crop_ms,seg2_ms,post_ms,judge_ms,instances,defects,decision,over_150,over_1000,stages,gc0,gc1,gc2,gc0_delta,gc1_delta,gc2_delta,gc_pause_ms,gc_pause_delta_ms,threads,heap_bytes,native_wall_ms,thread_cpu_ms,cache_lock_wait_ms,stamp_ms,forward_wall_ms,intra_threads,aten_threads,omp_threads,concurrent_infer,native_calls");
        var report = new Dictionary<string, object?>();
        int over1000 = 0;
        var summaries = new List<MultiModelTimingSummary>();

        for (int i = 0; i < opt.Slots.Count; i++)
        {
            var rows = allRows[i];
            foreach (var row in rows)
                csv.AppendLine(row.ToCsv());
            var summary = MultiModelStressMath.Summarize(opt.Slots[i].Name, rows.Select(r => r.TotalMs).ToList(), rows.Select(r => r.ElapsedSec).ToList());
            summaries.Add(summary);
            Console.WriteLine(MultiModelStressMath.FormatSummary(summary));
            foreach (var m in summary.PerMinuteMax)
                Console.WriteLine("  第 " + m.MinuteIndex + " 分鐘最大 " + m.MaxMs.ToString("F2", CultureInfo.InvariantCulture) + " ms，樣本 " + m.Count);
            over1000 += summary.Over1000Count;
            report[opt.Slots[i].Name] = summary;
        }

        File.WriteAllText(Path.Combine(opt.OutDir, "stress.csv"), csv.ToString(), new UTF8Encoding(false));
        WriteResourceCsv(Path.Combine(opt.OutDir, "resource.csv"), resources);
        WriteMinuteCsv(Path.Combine(opt.OutDir, "per-minute-max.csv"), summaries);

        bool leak = false;
        foreach (var group in resources.GroupBy(r => r.ProcessId))
        {
            var mb = group.Select(x => x.PrivateMb).ToList();
            bool one = MultiModelStressMath.LooksLikeLeak(mb);
            leak |= one;
            if (mb.Count > 0)
            {
                Console.WriteLine("行程 " + group.Key +
                    " 私有記憶體 " + mb[0].ToString("F1", CultureInfo.InvariantCulture) +
                    " → " + mb[^1].ToString("F1", CultureInfo.InvariantCulture) + " MB" +
                    "，控制代碼 " + group.First().HandleCount + " → " + group.Last().HandleCount +
                    (one ? "，疑似持續增加" : "，趨勢穩定"));
            }
        }

        var mismatches = new List<StressCompareRow>();
        if (!opt.SkipCompare)
        {
            for (int i = 0; i < opt.Slots.Count; i++)
            {
                string name = opt.Slots[i].Name;
                if (!solo.TryGetValue(name, out var baseline))
                    continue;
                int taken = 0;
                foreach (var kv in baseline)
                {
                    if (taken >= opt.CompareSample)
                        break;
                    if (!allPrints[i].TryGetValue(kv.Key, out var concurrent))
                    {
                        // 次數模式可能還沒輪到這張圖，不算結果不一致。
                        continue;
                    }
                    var row = MultiModelStressMath.Compare(name, kv.Value, concurrent);
                    if (!row.Match)
                        mismatches.Add(row);
                    taken++;
                }
            }
            WriteCompareCsv(Path.Combine(opt.OutDir, "compare.csv"), mismatches, opt);
            Console.WriteLine("一致性抽樣：不一致 " + mismatches.Count + " 張。");
            foreach (var row in mismatches)
                Console.WriteLine("  不一致：" + row.Model + " / " + row.ImageName + " — " + row.Note);
        }

        report["isolation"] = isolation;
        report["threads"] = opt.Threads;
        report["wallSec"] = wallSec;
        report["over1000"] = over1000;
        report["mismatch"] = mismatches.Count;
        report["memoryLeakSuspect"] = leak;
        report["physicalCores"] = VzCpuShare.PhysicalCores;
        File.WriteAllText(Path.Combine(opt.OutDir, "stress.json"), JsonSerializer.Serialize(report, JsonOpts()), new UTF8Encoding(false));
        Console.WriteLine("已寫入：" + Path.Combine(opt.OutDir, "stress.csv"));
        Console.WriteLine("牆鐘：" + wallSec.ToString("F2", CultureInfo.InvariantCulture) + " 秒");

        if (over1000 > 0)
            return ExitHardLimit;
        if (mismatches.Count > 0)
            return ExitMismatch;
        return ExitOk;
    }

    private static void RunLoop(
        StressSlot slot,
        VzModelSession session,
        List<(string Name, string Path, VzCameraImage Image)> gallery,
        StressOptions opt,
        List<InferRow> rows,
        Dictionary<string, StressResultFingerprint> prints,
        Stopwatch wall)
    {
        int r = 0;
        var clock = Stopwatch.StartNew();
        while (opt.DurationSec > 0 ? clock.Elapsed.TotalSeconds < opt.DurationSec : r < opt.Repeat)
        {
            var img = gallery[r % gallery.Count];
            var started = DateTime.UtcNow;
            var before = CaptureRuntime();
            var sw = Stopwatch.StartNew();
            var result = session.Run(img.Image, new VzRunOptions { ReturnMasks = false, KeepRawNativeJson = false });
            sw.Stop();
            var after = CaptureRuntime();
            var native = NativeDiagSnap.Parse(VzNativeBridge.ReadInferDiagJson());
            double ms = result.TotalElapsedMs > 0 ? result.TotalElapsedMs : sw.Elapsed.TotalMilliseconds;
            var stages = SplitStages(result);
            var row = new InferRow
            {
                Seq = r + 1,
                ElapsedSec = wall.Elapsed.TotalSeconds,
                Utc = started,
                Model = slot.Name,
                Device = session.ResolvedDevice.ToString(),
                Image = img.Name,
                Width = img.Image.Width,
                Height = img.Image.Height,
                TotalMs = ms,
                PreprocessMs = stages.Pre,
                Seg1Ms = stages.Seg1,
                CropMs = stages.Crop,
                Seg2Ms = stages.Seg2,
                PostMs = stages.Post,
                JudgeMs = stages.Judge,
                Instances = result.Instances.Count,
                Defects = result.Defects.Count,
                Decision = result.IsOk ? "OK" : "NG",
                Stages = stages.Text,
                Gc0 = after.Gc0,
                Gc1 = after.Gc1,
                Gc2 = after.Gc2,
                Gc0Delta = after.Gc0 - before.Gc0,
                Gc1Delta = after.Gc1 - before.Gc1,
                Gc2Delta = after.Gc2 - before.Gc2,
                PauseMs = after.PauseMs,
                PauseDeltaMs = Math.Max(0, after.PauseMs - before.PauseMs),
                ThreadCount = after.ThreadCount,
                HeapBytes = after.HeapBytes,
                NativeWallMs = native.NativeWallMs,
                ThreadCpuMs = native.ThreadCpuMs,
                CacheLockWaitMs = native.CacheLockWaitMs,
                StampMs = native.StampMs,
                ForwardWallMs = native.ForwardWallMs,
                IntraThreads = native.IntraThreads,
                AtenThreads = native.AtenThreads,
                OmpThreads = native.OmpThreads,
                ConcurrentInfer = native.Concurrent,
                NativeCalls = native.Calls,
                NativeDiagJson = native.RawJson
            };
            lock (rows)
                rows.Add(row);
            lock (prints)
                prints[img.Name] = MultiModelStressMath.Fingerprint(img.Name, result);

            if (ms > MultiModelStressMath.HardLimitMs)
            {
                var sample = new StressRuntimeSample
                {
                    Gc0 = row.Gc0,
                    Gc1 = row.Gc1,
                    Gc2 = row.Gc2,
                    Gc0Delta = row.Gc0Delta,
                    Gc1Delta = row.Gc1Delta,
                    Gc2Delta = row.Gc2Delta,
                    PauseMs = row.PauseMs,
                    PauseDeltaMs = row.PauseDeltaMs,
                    ThreadCount = row.ThreadCount,
                    HeapBytes = row.HeapBytes,
                    PrivateBytes = after.PrivateBytes,
                    NativeDiagJson = row.NativeDiagJson
                };
                string dump = StressSpikeLog.Format(started, slot.Name, img.Name, ms, stages.Text, sample, after.GcMemory);
                Console.WriteLine("超過 1000 ms：時間=" + started.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff") +
                    "，模型=" + slot.Name +
                    "，圖片=" + img.Name +
                    "，總耗時=" + ms.ToString("F2", CultureInfo.InvariantCulture) +
                    " ms，階段=" + stages.Text +
                    "，GC0/1/2=" + row.Gc0Delta + "/" + row.Gc1Delta + "/" + row.Gc2Delta +
                    "，暫停=" + row.PauseDeltaMs.ToString("F2", CultureInfo.InvariantCulture) +
                    " ms，執行緒=" + row.ThreadCount);
                try
                {
                    string spikePath = Path.Combine(opt.OutDir, "spike-" + Sanitize(slot.Name) + "-" + row.Seq.ToString(CultureInfo.InvariantCulture) + ".log");
                    File.WriteAllText(spikePath, dump, new UTF8Encoding(false));
                }
                catch
                {
                    // 詳細紀錄寫入失敗不可中斷壓測。
                }
            }
            r++;
        }
    }

    private static Dictionary<string, StressResultFingerprint> RunSoloBaseline(StressSlot slot, StressOptions opt)
    {
        var gallery = LoadGallery(slot.ImageDir);
        using var session = OpenSession(slot.ModelPath, opt);
        ExtraWarmup(session, gallery, opt.Warmup);
        var prints = new Dictionary<string, StressResultFingerprint>(StringComparer.OrdinalIgnoreCase);
        int limit = Math.Min(gallery.Count, Math.Max(1, opt.CompareSample));
        for (int i = 0; i < limit; i++)
        {
            var img = gallery[i];
            var result = session.Run(img.Image, new VzRunOptions { ReturnMasks = false });
            prints[img.Name] = MultiModelStressMath.Fingerprint(img.Name, result);
        }
        return prints;
    }

    private static VzModelSession OpenSession(string modelPath, StressOptions opt)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("找不到 .vzmodel：" + modelPath);
        return VzModelSession.Open(modelPath, RtDevice.Cpu, overrideFp16: false, cpuIntraThreads: opt.FixedThreads);
    }

    private static void ExtraWarmup(VzModelSession session, List<(string Name, string Path, VzCameraImage Image)> gallery, int warmup)
    {
        int n = Math.Max(0, warmup);
        for (int i = 0; i < n; i++)
            session.Run(gallery[i % gallery.Count].Image, new VzRunOptions { ReturnMasks = false });
    }

    private static void ApplyThreadStrategy(StressOptions opt, int slotCount)
    {
        int share = MultiModelStressMath.ShareModelCount(opt.Threads, opt.Isolation, slotCount);
        // 只有 cpushare 才用整機模型數；auto 在獨立行程時應維持「本行程 1 個模型」。
        if (opt.ShareModels > 0 && string.Equals(opt.Threads, "cpushare", StringComparison.OrdinalIgnoreCase))
            share = opt.ShareModels;
        opt.FixedThreads = MultiModelStressMath.ResolveFixedThreads(opt.Threads, VzCpuShare.PhysicalCores, share);

        if (string.Equals(opt.Threads, "cpushare", StringComparison.OrdinalIgnoreCase) ||
            (string.Equals(opt.Isolation, "inproc", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(opt.Threads, "auto", StringComparison.OrdinalIgnoreCase)))
        {
            VzCpuShare.SetPeerModels(share);
        }
        else if (opt.FixedThreads <= 0)
        {
            VzCpuShare.SetPeerModels(0);
        }

        if (opt.FixedThreads > 0)
            VzCpuShare.SetFixedThreads(opt.FixedThreads);
        else
            VzCpuShare.SetFixedThreads(0);
    }

    private static void ResolveSlots(StressOptions opt)
    {
        foreach (var slot in opt.Slots)
        {
            if (string.IsNullOrWhiteSpace(slot.ImageDir) || !Directory.Exists(slot.ImageDir))
                throw new DirectoryNotFoundException("找不到影像資料夾：" + slot.ImageDir);

            if (!string.IsNullOrWhiteSpace(slot.ModelPath) && File.Exists(slot.ModelPath))
                continue;

            if (string.IsNullOrWhiteSpace(slot.ProjectDir) || !Directory.Exists(slot.ProjectDir))
                throw new DirectoryNotFoundException("找不到模型或工程：" + slot.ProjectDir);

            string? existing = FindExistingModel(slot.ProjectDir);
            if (existing is not null)
            {
                slot.ModelPath = existing;
                continue;
            }

            // 多段壓測共用同一份匯出，避免每段都複製整個唯讀工程。
            string cacheRoot = string.IsNullOrWhiteSpace(opt.ModelCacheDir) ? opt.OutDir : opt.ModelCacheDir;
            Directory.CreateDirectory(cacheRoot);
            string cached = Path.Combine(cacheRoot, "export", Sanitize(slot.Name) + ".vzmodel");
            if (File.Exists(cached))
            {
                slot.ModelPath = cached;
                Console.WriteLine("重用已匯出模型：" + cached);
                continue;
            }

            // 工程可能唯讀：複製到快取再開啟匯出，避免寫入原始專案。
            string snapshot = Path.Combine(cacheRoot, "project-snapshot", Sanitize(slot.Name));
            if (!Directory.Exists(snapshot))
                CopyDirectory(slot.ProjectDir, snapshot);
            Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
            ExportProject(snapshot, cached);
            slot.ModelPath = cached;
        }
    }

    private static string? FindExistingModel(string projectDir)
    {
        string preferred = Path.Combine(projectDir, "流程.vzmodel");
        if (File.Exists(preferred))
            return preferred;
        var found = Directory.GetFiles(projectDir, "*.vzmodel");
        return found.Length > 0 ? found[0] : null;
    }

    private static void ExportProject(string projectRoot, string dest)
    {
        var session = new StudioSession(Path.Combine(Path.GetTempPath(), "vz-flowcli-stress-settings"));
        var project = session.Projects.Open(projectRoot);
        var plan = VzFlowModelExporter.Inspect(project);
        if (!plan.CanExport)
            throw new InvalidOperationException(plan.Error ?? "目前無法匯出。");
        var done = VzFlowModelExporter.Export(project, dest, null, default, allowEvaluationOnly: true);
        Console.WriteLine("已匯出：" + done.OutputPath);
    }

    private static List<(string Name, string Path, VzCameraImage Image)> LoadGallery(string imageDir)
    {
        var list = new List<(string, string, VzCameraImage)>();
        foreach (var path in ListImages(imageDir))
        {
            var decoded = StudioImageCodec.DecodeFile(path);
            VzCameraImage image = decoded.IsGrayscale
                ? new VzCameraImage(decoded.Width, decoded.Height, 1, decoded.Buffer.ToGrayscaleBytes())
                : new VzCameraImage(decoded.Width, decoded.Height, 3, decoded.Rgb);
            list.Add((Path.GetFileName(path), path, image));
        }
        if (list.Count == 0)
            throw new InvalidOperationException("影像資料夾裡沒有可解碼的 BMP／PNG／JPEG：" + imageDir);
        return list;
    }

    private static List<string> ListImages(string dir) =>
        Directory.GetFiles(dir)
            .Where(p =>
            {
                string ext = Path.GetExtension(p);
                return ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static (double Pre, double Seg1, double Crop, double Seg2, double Post, double Judge, string Text) SplitStages(RtResult result)
    {
        double pre = 0, po = 0, cr = 0, ju = 0, s1 = 0, s2 = 0;
        int seg = 0;
        var parts = new List<string>();
        foreach (var st in result.StageTimings)
        {
            parts.Add(st.StageId + ":" + st.ElapsedMs.ToString("0.###", CultureInfo.InvariantCulture) +
                      "(pre=" + st.PreprocessMs.ToString("0.###", CultureInfo.InvariantCulture) +
                      ",infer=" + st.InferMs.ToString("0.###", CultureInfo.InvariantCulture) +
                      ",post=" + st.PostprocessMs.ToString("0.###", CultureInfo.InvariantCulture) + ")");
            if (string.Equals(st.StageKind, "Crop", StringComparison.OrdinalIgnoreCase)) cr += st.ElapsedMs;
            else if (string.Equals(st.StageKind, "Judgment", StringComparison.OrdinalIgnoreCase)) ju += st.ElapsedMs;
            else
            {
                pre += st.PreprocessMs;
                po += st.PostprocessMs;
                if (string.Equals(st.StageKind, "Segmentation", StringComparison.OrdinalIgnoreCase))
                {
                    seg++;
                    if (seg == 1) s1 = st.ElapsedMs;
                    else if (seg == 2) s2 = st.ElapsedMs;
                }
            }
        }
        return (pre, s1, cr, s2, po, ju, string.Join(";", parts));
    }

    private static ProcessStartInfo SelfStart()
    {
        var psi = new ProcessStartInfo();
        string? process = Environment.ProcessPath;
        string dll = typeof(MultiModelStress).Assembly.Location;
        if (!string.IsNullOrWhiteSpace(process) &&
            Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = process;
            psi.ArgumentList.Add(dll);
        }
        else
        {
            psi.FileName = process ?? dll;
        }
        return psi;
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(source, dir);
            Directory.CreateDirectory(Path.Combine(dest, rel));
        }
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(source, file);
            string target = Path.Combine(dest, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }

    private static string Sanitize(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "model" : name;
    }

    private static void WriteInferCsv(string path, List<InferRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("seq,elapsed_sec,utc,model,device,image,image_w,image_h,total_ms,preprocess_ms,seg1_ms,crop_ms,seg2_ms,post_ms,judge_ms,instances,defects,decision,over_150,over_1000,stages,gc0,gc1,gc2,gc0_delta,gc1_delta,gc2_delta,gc_pause_ms,gc_pause_delta_ms,threads,heap_bytes,native_wall_ms,thread_cpu_ms,cache_lock_wait_ms,stamp_ms,forward_wall_ms,intra_threads,aten_threads,omp_threads,concurrent_infer,native_calls");
        foreach (var row in rows)
            sb.AppendLine(row.ToCsv());
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static List<InferRow> ReadInferCsv(string path)
    {
        var list = new List<InferRow>();
        if (!File.Exists(path))
            return list;
        foreach (var line in File.ReadAllLines(path).Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var c = SplitCsv(line);
            if (c.Count < 19)
                continue;
            list.Add(new InferRow
            {
                Seq = ParseInt(c[0]),
                ElapsedSec = ParseDouble(c[1]),
                Model = c[3],
                Device = c[4],
                Image = c[5],
                Width = ParseInt(c[6]),
                Height = ParseInt(c[7]),
                TotalMs = ParseDouble(c[8]),
                PreprocessMs = ParseDouble(c[9]),
                Seg1Ms = ParseDouble(c[10]),
                CropMs = ParseDouble(c[11]),
                Seg2Ms = ParseDouble(c[12]),
                PostMs = ParseDouble(c[13]),
                JudgeMs = ParseDouble(c[14]),
                Instances = ParseInt(c[15]),
                Defects = ParseInt(c[16]),
                Decision = c[17],
                Stages = c.Count > 20 ? c[20] : ""
            });
        }
        return list;
    }

    private static void WriteResourceCsv(string path, List<ResourceSample> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("elapsed_sec,pid,private_mb,handles,cpu_percent");
        foreach (var r in rows.OrderBy(x => x.ElapsedSec).ThenBy(x => x.ProcessId))
        {
            sb.AppendLine(string.Join(",",
                r.ElapsedSec.ToString("0.###", CultureInfo.InvariantCulture),
                r.ProcessId,
                r.PrivateMb.ToString("0.###", CultureInfo.InvariantCulture),
                r.HandleCount,
                r.CpuPercent.ToString("0.###", CultureInfo.InvariantCulture)));
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static List<ResourceSample> ReadResourceCsv(string path)
    {
        var list = new List<ResourceSample>();
        if (!File.Exists(path))
            return list;
        foreach (var line in File.ReadAllLines(path).Skip(1))
        {
            var c = line.Split(',');
            if (c.Length < 5) continue;
            list.Add(new ResourceSample
            {
                ElapsedSec = ParseDouble(c[0]),
                ProcessId = ParseInt(c[1]),
                PrivateMb = ParseDouble(c[2]),
                HandleCount = ParseInt(c[3]),
                CpuPercent = ParseDouble(c[4])
            });
        }
        return list;
    }

    private static void WriteMinuteCsv(string path, List<MultiModelTimingSummary> summaries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("model,minute,max_ms,count");
        foreach (var s in summaries)
        {
            foreach (var m in s.PerMinuteMax)
                sb.AppendLine(s.Name + "," + m.MinuteIndex + "," + m.MaxMs.ToString("0.###", CultureInfo.InvariantCulture) + "," + m.Count);
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteCompareCsv(string path, List<StressCompareRow> rows, StressOptions opt)
    {
        var sb = new StringBuilder();
        sb.AppendLine("model,image,match,solo,concurrent,note");
        if (rows.Count == 0)
            sb.AppendLine(",,1,,,抽樣全部一致");
        foreach (var r in rows)
            sb.AppendLine(string.Join(",", Csv(r.Model), Csv(r.ImageName), r.Match ? "1" : "0", r.SoloDecision, r.ConcurrentDecision, Csv(r.Note)));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteFingerprints(string path, Dictionary<string, Dictionary<string, StressResultFingerprint>> data)
    {
        File.WriteAllText(path, JsonSerializer.Serialize(data, JsonOpts()), new UTF8Encoding(false));
    }

    private static Dictionary<string, StressResultFingerprint> ReadFingerprints(string path, string model)
    {
        var empty = new Dictionary<string, StressResultFingerprint>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
            return empty;
        var data = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, StressResultFingerprint>>>(File.ReadAllText(path), JsonOpts());
        if (data is null)
            return empty;
        if (data.TryGetValue(model, out var one))
            return new Dictionary<string, StressResultFingerprint>(one, StringComparer.OrdinalIgnoreCase);
        if (data.Count == 1)
            return new Dictionary<string, StressResultFingerprint>(data.Values.First(), StringComparer.OrdinalIgnoreCase);
        return empty;
    }

    private static List<string> SplitCsv(string line)
    {
        var list = new List<string>();
        var cur = new StringBuilder();
        bool quote = false;
        foreach (char ch in line)
        {
            if (ch == '"') { quote = !quote; continue; }
            if (ch == ',' && !quote) { list.Add(cur.ToString()); cur.Clear(); continue; }
            cur.Append(ch);
        }
        list.Add(cur.ToString());
        return list;
    }

    private static string Csv(string text)
    {
        if (text.Contains('"') || text.Contains(',') || text.Contains('\n'))
            return "\"" + text.Replace("\"", "\"\"") + "\"";
        return text;
    }

    private static JsonSerializerOptions JsonOpts() => new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static int ParseInt(string text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static double ParseDouble(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static bool IsHelp(string arg) => arg is "-h" or "--help" or "-?" or "/?";

    private static void PrintHelp()
    {
        Console.WriteLine("""
            用法：
              VzAiStudio.FlowCli stress --model <流程.vzmodel> --images <資料夾> [--model <...> --images <...>]
                                       [--project <工程資料夾> --images <資料夾>]
                                       --out <輸出資料夾> [--device cpu] [--threads auto|cpushare|N]
                                       [--isolation inproc|process] [--duration <秒>|--repeat <次數>]
                                       [--warmup <次數>] [--compare-sample <張數>] [--skip-compare]
                                       [--synthetic] [--native <原生程式庫目錄>] [--model-cache <共用匯出資料夾>]

            說明：
              每個模型各自一條執行緒（inproc）或一個獨立行程（process）連續推論。裝置強制 CPU。
              --threads auto：本行程 CpuShare 自動分配（實體核心÷本行程 CPU 模型數）。
              --threads cpushare：依整機同時模型數分配，兩個獨立行程時每個模型拿到一半核心。
              --threads N：每個模型固定 N 條 intra-op 執行緒。
              輸出 stress.csv、summary、per-minute-max.csv、resource.csv、compare.csv。
              任何一次超過 1000 ms 會印出發生時間、圖片與各階段耗時，結束碼 4。
              一致性抽樣比對單獨跑與同時跑的個體數、缺陷框、OK/NG；不一致時結束碼 3。
              --project 不會寫入原始工程；若沒有現成 .vzmodel，會先複製到 --model-cache（未指定則用 --out）再匯出。
              多段壓測應共用同一個 --model-cache，避免每段重複製整個工程。
              每筆推論會記錄 GC 次數、暫停時間與行程執行緒數；超過 1000 ms 會另寫 spike-*.log。
              --synthetic 會在 --out 產生測試用小模型與合成圖，不含客戶資料。

            結束碼：
              0 成功
              1 執行失敗
              2 參數錯誤
              3 一致性不一致
              4 有樣本超過 1000 ms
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

    private static RuntimeSnap CaptureRuntime()
    {
        var proc = Process.GetCurrentProcess();
        int threads;
        long priv;
        try { proc.Refresh(); threads = proc.Threads.Count; priv = proc.PrivateMemorySize64; }
        catch { threads = 0; priv = 0; }
        var info = GC.GetGCMemoryInfo();
        return new RuntimeSnap
        {
            Gc0 = GC.CollectionCount(0),
            Gc1 = GC.CollectionCount(1),
            Gc2 = GC.CollectionCount(2),
            PauseMs = GC.GetTotalPauseDuration().TotalMilliseconds,
            ThreadCount = threads,
            HeapBytes = info.HeapSizeBytes,
            PrivateBytes = priv,
            GcMemory = "gen=" + info.Generation +
                ",compacted=" + info.Compacted +
                ",heap=" + info.HeapSizeBytes +
                ",fragmented=" + info.FragmentedBytes +
                ",pause_ms=" + info.PauseDurations.ToArray().Select(p => p.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture)).DefaultIfEmpty("").Aggregate((a, b) => a + "/" + b)
        };
    }

    private sealed class RuntimeSnap
    {
        public int Gc0 { get; init; }
        public int Gc1 { get; init; }
        public int Gc2 { get; init; }
        public double PauseMs { get; init; }
        public int ThreadCount { get; init; }
        public long HeapBytes { get; init; }
        public long PrivateBytes { get; init; }
        public string GcMemory { get; init; } = "";
    }

    private sealed class InferRow
    {
        public int Seq { get; init; }
        public double ElapsedSec { get; init; }
        public DateTime Utc { get; init; }
        public string Model { get; init; } = "";
        public string Device { get; init; } = "";
        public string Image { get; init; } = "";
        public int Width { get; init; }
        public int Height { get; init; }
        public double TotalMs { get; init; }
        public double PreprocessMs { get; init; }
        public double Seg1Ms { get; init; }
        public double CropMs { get; init; }
        public double Seg2Ms { get; init; }
        public double PostMs { get; init; }
        public double JudgeMs { get; init; }
        public int Instances { get; init; }
        public int Defects { get; init; }
        public string Decision { get; init; } = "";
        public string Stages { get; init; } = "";
        public int Gc0 { get; init; }
        public int Gc1 { get; init; }
        public int Gc2 { get; init; }
        public int Gc0Delta { get; init; }
        public int Gc1Delta { get; init; }
        public int Gc2Delta { get; init; }
        public double PauseMs { get; init; }
        public double PauseDeltaMs { get; init; }
        public int ThreadCount { get; init; }
        public long HeapBytes { get; init; }
        public double NativeWallMs { get; init; }
        public double ThreadCpuMs { get; init; }
        public double CacheLockWaitMs { get; init; }
        public double StampMs { get; init; }
        public double ForwardWallMs { get; init; }
        public int IntraThreads { get; init; }
        public int AtenThreads { get; init; }
        public int OmpThreads { get; init; }
        public int ConcurrentInfer { get; init; }
        public int NativeCalls { get; init; }
        public string NativeDiagJson { get; init; } = "";

        public string ToCsv() => string.Join(",",
            Seq,
            ElapsedSec.ToString("0.###", CultureInfo.InvariantCulture),
            Utc.ToString("o", CultureInfo.InvariantCulture),
            Csv(Model),
            Device,
            Csv(Image),
            Width,
            Height,
            TotalMs.ToString("0.###", CultureInfo.InvariantCulture),
            PreprocessMs.ToString("0.###", CultureInfo.InvariantCulture),
            Seg1Ms.ToString("0.###", CultureInfo.InvariantCulture),
            CropMs.ToString("0.###", CultureInfo.InvariantCulture),
            Seg2Ms.ToString("0.###", CultureInfo.InvariantCulture),
            PostMs.ToString("0.###", CultureInfo.InvariantCulture),
            JudgeMs.ToString("0.###", CultureInfo.InvariantCulture),
            Instances,
            Defects,
            Decision,
            TotalMs > MultiModelStressMath.TargetMs ? "1" : "0",
            TotalMs > MultiModelStressMath.HardLimitMs ? "1" : "0",
            Csv(Stages),
            Gc0,
            Gc1,
            Gc2,
            Gc0Delta,
            Gc1Delta,
            Gc2Delta,
            PauseMs.ToString("0.###", CultureInfo.InvariantCulture),
            PauseDeltaMs.ToString("0.###", CultureInfo.InvariantCulture),
            ThreadCount,
            HeapBytes,
            NativeWallMs.ToString("0.###", CultureInfo.InvariantCulture),
            ThreadCpuMs.ToString("0.###", CultureInfo.InvariantCulture),
            CacheLockWaitMs.ToString("0.###", CultureInfo.InvariantCulture),
            StampMs.ToString("0.###", CultureInfo.InvariantCulture),
            ForwardWallMs.ToString("0.###", CultureInfo.InvariantCulture),
            IntraThreads,
            AtenThreads,
            OmpThreads,
            ConcurrentInfer,
            NativeCalls);
    }

    private sealed class NativeDiagSnap
    {
        public double NativeWallMs { get; init; }
        public double ThreadCpuMs { get; init; }
        public double CacheLockWaitMs { get; init; }
        public double StampMs { get; init; }
        public double ForwardWallMs { get; init; }
        public int IntraThreads { get; init; }
        public int AtenThreads { get; init; }
        public int OmpThreads { get; init; }
        public int Concurrent { get; init; }
        public int Calls { get; init; }
        public string RawJson { get; init; } = "";

        public static NativeDiagSnap Parse(string json)
        {
            var snap = new NativeDiagSnap { RawJson = json ?? "" };
            if (string.IsNullOrWhiteSpace(json))
                return snap;
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("accum", out var accum))
                    return snap;
                return new NativeDiagSnap
                {
                    RawJson = json,
                    NativeWallMs = ReadDouble(accum, "nativeWallMs"),
                    ThreadCpuMs = ReadDouble(accum, "threadCpuMs"),
                    CacheLockWaitMs = ReadDouble(accum, "cacheLockWaitMs"),
                    StampMs = ReadDouble(accum, "stampMs"),
                    ForwardWallMs = ReadDouble(accum, "forwardWallMs"),
                    IntraThreads = ReadInt(accum, "intraThreads"),
                    AtenThreads = ReadInt(accum, "atenThreads"),
                    OmpThreads = ReadInt(accum, "ompThreads"),
                    Concurrent = ReadInt(accum, "concurrent"),
                    Calls = ReadInt(accum, "calls")
                };
            }
            catch
            {
                return snap;
            }
        }

        private static double ReadDouble(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var v) && v.TryGetDouble(out var d) ? d : 0;

        private static int ReadInt(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;
    }

    private sealed class ResourceSampler : IDisposable
    {
        private readonly Process _process;
        private readonly List<ResourceSample> _rows;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private Thread? _thread;
        private volatile bool _running;
        private TimeSpan _lastCpu;
        private DateTime _lastWall = DateTime.UtcNow;

        public ResourceSampler(Process process, List<ResourceSample> rows)
        {
            _process = process;
            _rows = rows;
        }

        public void Start()
        {
            _running = true;
            try { _lastCpu = _process.TotalProcessorTime; } catch { _lastCpu = TimeSpan.Zero; }
            _lastWall = DateTime.UtcNow;
            _thread = new Thread(Loop) { IsBackground = true, Name = "stress-resource" };
            _thread.Start();
        }

        public void Stop()
        {
            _running = false;
            _thread?.Join(2000);
            SampleOnce();
        }

        public void Dispose() => Stop();

        private void Loop()
        {
            // 先取一次基準，避免把啟動瞬間的累計 CPU 時間算進第一筆使用率。
            try
            {
                _process.Refresh();
                _lastCpu = _process.TotalProcessorTime;
                _lastWall = DateTime.UtcNow;
            }
            catch { }
            while (_running)
            {
                Thread.Sleep(1000);
                SampleOnce();
            }
        }

        private void SampleOnce()
        {
            try
            {
                _process.Refresh();
                if (_process.HasExited && _clock.Elapsed.TotalSeconds > 1)
                    return;
                var nowCpu = _process.TotalProcessorTime;
                var nowWall = DateTime.UtcNow;
                double wallMs = Math.Max(1, (nowWall - _lastWall).TotalMilliseconds);
                double cpu = (nowCpu - _lastCpu).TotalMilliseconds / wallMs / Math.Max(1, Environment.ProcessorCount) * 100.0;
                _lastCpu = nowCpu;
                _lastWall = nowWall;
                var sample = new ResourceSample
                {
                    ElapsedSec = _clock.Elapsed.TotalSeconds,
                    ProcessId = _process.Id,
                    PrivateMb = _process.PrivateMemorySize64 / (1024.0 * 1024.0),
                    HandleCount = _process.HandleCount,
                    CpuPercent = Math.Max(0, cpu)
                };
                lock (_rows)
                    _rows.Add(sample);
            }
            catch
            {
                // 行程結束或無權限時略過該次取樣。
            }
        }
    }
}

/// <summary>一組模型與影像。</summary>
internal sealed class StressSlot
{
    public string Name { get; set; } = "";
    public string ModelPath { get; set; } = "";
    public string ProjectDir { get; set; } = "";
    public string ImageDir { get; set; } = "";
}

/// <summary>stress 子命令參數。</summary>
internal sealed class StressOptions
{
    public List<StressSlot> Slots { get; } = [];
    public string OutDir { get; set; } = "";
    public string Threads { get; set; } = "auto";
    public string Isolation { get; set; } = "inproc";
    public int DurationSec { get; set; }
    public int Repeat { get; set; } = 20;
    public int Warmup { get; set; } = 3;
    public int CompareSample { get; set; } = 32;
    public int ShareModels { get; set; }
    public int FixedThreads { get; set; }
    public bool SkipCompare { get; set; }
    public bool Worker { get; set; }
    public bool Synthetic { get; set; }
    public string? NativeDir { get; set; }
    public string? ModelCacheDir { get; set; }
    public string? PendingName { get; set; }

    public static StressOptions Parse(string[] args)
    {
        var opt = new StressOptions();
        StressSlot? current = null;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Need()
            {
                if (i + 1 >= args.Length)
                    throw new InvalidOperationException("參數 " + a + " 缺少值。");
                return args[++i];
            }

            if (string.Equals(a, "--model", StringComparison.OrdinalIgnoreCase))
            {
                current = new StressSlot { ModelPath = Need() };
                current.Name = Path.GetFileNameWithoutExtension(current.ModelPath);
                opt.Slots.Add(current);
            }
            else if (string.Equals(a, "--project", StringComparison.OrdinalIgnoreCase))
            {
                current = new StressSlot { ProjectDir = Need() };
                current.Name = Path.GetFileName(current.ProjectDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                opt.Slots.Add(current);
            }
            else if (string.Equals(a, "--images", StringComparison.OrdinalIgnoreCase))
            {
                if (current is null)
                    throw new InvalidOperationException("--images 必須跟在 --model 或 --project 後面。");
                current.ImageDir = Need();
            }
            else if (string.Equals(a, "--name", StringComparison.OrdinalIgnoreCase))
            {
                string name = Need();
                if (current is not null) current.Name = name;
                else opt.PendingName = name;
            }
            else if (string.Equals(a, "--out", StringComparison.OrdinalIgnoreCase)) opt.OutDir = Need();
            else if (string.Equals(a, "--threads", StringComparison.OrdinalIgnoreCase)) opt.Threads = Need();
            else if (string.Equals(a, "--isolation", StringComparison.OrdinalIgnoreCase)) opt.Isolation = Need();
            else if (string.Equals(a, "--duration", StringComparison.OrdinalIgnoreCase)) opt.DurationSec = Math.Max(0, int.Parse(Need(), CultureInfo.InvariantCulture));
            else if (string.Equals(a, "--repeat", StringComparison.OrdinalIgnoreCase)) opt.Repeat = Math.Max(1, int.Parse(Need(), CultureInfo.InvariantCulture));
            else if (string.Equals(a, "--warmup", StringComparison.OrdinalIgnoreCase)) opt.Warmup = Math.Max(0, int.Parse(Need(), CultureInfo.InvariantCulture));
            else if (string.Equals(a, "--compare-sample", StringComparison.OrdinalIgnoreCase)) opt.CompareSample = Math.Max(1, int.Parse(Need(), CultureInfo.InvariantCulture));
            else if (string.Equals(a, "--share-models", StringComparison.OrdinalIgnoreCase)) opt.ShareModels = Math.Max(0, int.Parse(Need(), CultureInfo.InvariantCulture));
            else if (string.Equals(a, "--native", StringComparison.OrdinalIgnoreCase)) opt.NativeDir = Need();
            else if (string.Equals(a, "--model-cache", StringComparison.OrdinalIgnoreCase)) opt.ModelCacheDir = Need();
            else if (string.Equals(a, "--device", StringComparison.OrdinalIgnoreCase))
            {
                string d = Need();
                if (!string.Equals(d, "cpu", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("stress 模式強制使用 CPU，--device 只能是 cpu。");
            }
            else if (string.Equals(a, "--skip-compare", StringComparison.OrdinalIgnoreCase)) opt.SkipCompare = true;
            else if (string.Equals(a, "--worker", StringComparison.OrdinalIgnoreCase)) opt.Worker = true;
            else if (string.Equals(a, "--synthetic", StringComparison.OrdinalIgnoreCase)) opt.Synthetic = true;
            else
                throw new InvalidOperationException("無法辨識的參數：" + a);
        }

        if (opt.Worker && opt.Slots.Count == 1 && !string.IsNullOrWhiteSpace(opt.PendingName))
            opt.Slots[0].Name = opt.PendingName!;
        if (!string.Equals(opt.Isolation, "inproc", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(opt.Isolation, "process", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("--isolation 只能是 inproc 或 process。");
        MultiModelStressMath.ResolveFixedThreads(opt.Threads, 8, 2);
        return opt;
    }
}
