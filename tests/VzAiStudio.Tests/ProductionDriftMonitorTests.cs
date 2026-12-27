using System.Diagnostics;
using System.Globalization;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Factory;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Inference;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Tooling;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>
/// P2-5：產線分數漂移監控與誤報回饋。全程純 CPU，專案與監控資料皆位於獨立 %TEMP% 目錄並於 finally 清除。
/// </summary>
[Collection("NativeSeed")]
public sealed class ProductionDriftMonitorTests
{
    private readonly ITestOutputHelper _output;

    public ProductionDriftMonitorTests(ITestOutputHelper output) => _output = output;

    private static string NewTempDir(string tag)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vz-drift-" + tag + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteDir(string dir)
    {
        for (int i = 0; i < 3 && Directory.Exists(dir); i++)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch { Thread.Sleep(100); }
        }
    }

    private static ProductionInferenceRecord Rec(int index, double score, bool ng, string? source = null, string nodeId = "seg-node", string module = "segment") => new()
    {
        RecordId = $"rec{index:D4}",
        TimestampUtc = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(index),
        NodeId = nodeId,
        ModuleType = module,
        SourceImagePath = source ?? $"D:\\line\\img{index:D4}.bmp",
        PredictedNg = ng,
        MaxDefectScore = score,
        MeanDefectScore = score / 2,
        DefectCount = ng ? 1 : 0,
        DefectAreaRatio = ng ? 0.02 : 0
    };

    /// <summary>穩定分布：低分為主，每 15 筆有 1 筆 NG（NG 率約 6.7%）。</summary>
    private static List<ProductionInferenceRecord> StableBatch(int startIndex, int count)
    {
        var list = new List<ProductionInferenceRecord>();
        for (int k = 0; k < count; k++)
        {
            int i = startIndex + k;
            bool ng = k % 15 == 7;
            double score = ng ? 0.80 + 0.01 * (k % 5) : 0.02 + 0.005 * (k % 12);
            list.Add(Rec(i, score, ng));
        }
        return list;
    }

    /// <summary>漂移分布：光源改變使分數明顯右移，NG 率上升至 50% 以上。</summary>
    private static List<ProductionInferenceRecord> DriftBatch(int startIndex, int count)
    {
        var list = new List<ProductionInferenceRecord>();
        for (int k = 0; k < count; k++)
        {
            int i = startIndex + k;
            bool ng = k % 10 < 6; // 60%
            double score = ng ? 0.70 + 0.01 * (k % 20) : 0.45 + 0.01 * (k % 15);
            list.Add(Rec(i, score, ng));
        }
        return list;
    }

    private static string F(double v) => v.ToString("0.0000", CultureInfo.InvariantCulture);

    private void Dump(string title, ProductionDriftReport r)
    {
        _output.WriteLine($"[{title}] 狀態={r.AlertLevelText} PSI={F(r.Psi)} 基線均分={F(r.BaselineMeanScore)} 近期均分={F(r.RecentMeanScore)} 偏移={F(r.MeanScoreShift)} Z={F(r.MeanShiftZScore)} 基線NG率={F(r.BaselineNgRate)} 近期NG率={F(r.RecentNgRate)} NG率變化={F(r.NgRateDelta)} 近期筆數={r.RecentWindowCount} 總筆數={r.TotalRecordCount} 誤報={r.FalsePositiveCount} 漏報={r.FalseNegativeCount} 已回流={r.AddedToTrainingCount}");
        _output.WriteLine("摘要：" + r.SummaryText);
        foreach (var reason in r.Reasons)
            _output.WriteLine("  ・" + reason);
    }

    [Fact]
    public void StableBaseline_ThenSameDistributionBatch_IsNormal()
    {
        string dir = NewTempDir("stable");
        try
        {
            var monitor = new ProductionDriftMonitorService(dir);

            // 尚無任何紀錄：樣本不足。
            var empty = monitor.EvaluateDrift();
            Assert.Equal(DriftAlertLevel.InsufficientData, empty.AlertLevel);
            Assert.Contains("尚未建立產線基線", empty.SummaryText);

            foreach (var r in StableBatch(0, 30))
                monitor.RecordInference(r);
            var baseline = monitor.CreateBaselineFromRecent(200, "穩定產線基線");
            Assert.Equal(30, baseline.SampleCount);
            Assert.Equal(10, baseline.ScoreHistogram10Bins.Count);
            Assert.Equal(1.0, baseline.ScoreHistogram10Bins.Sum(), 6);
            Assert.InRange(baseline.NgRate, 0.06, 0.07);
            Assert.True(File.Exists(monitor.BaselinePath));

            foreach (var r in StableBatch(30, 30))
                monitor.RecordInference(r);

            var sw = Stopwatch.StartNew();
            var report = monitor.EvaluateDrift(recentWindowSize: 30);
            sw.Stop();
            Dump("穩定", report);
            _output.WriteLine($"穩定組評估耗時 {sw.Elapsed.TotalMilliseconds:0.00} ms");

            Assert.Equal(DriftAlertLevel.Normal, report.AlertLevel);
            Assert.True(report.Psi < 0.10, $"PSI={report.Psi}");
            Assert.Equal(30, report.RecentWindowCount);
            Assert.Equal(60, report.TotalRecordCount);
            Assert.True(Math.Abs(report.NgRateDelta) < 0.08);
            Assert.Contains("正常", report.SummaryText);
            Assert.Contains("PSI", report.SummaryText);
            Assert.Contains(report.Reasons, x => x.Contains("分數分布穩定"));

            // 壞行不影響讀取。
            File.AppendAllText(monitor.RecordsPath, "{ this is broken json\n\n");
            monitor.RecordInference(Rec(999, 0.03, false));
            var after = monitor.LoadRecords(out int skipped);
            Assert.Equal(61, after.Count);
            Assert.Equal(1, skipped);
            Assert.Equal(DriftAlertLevel.Normal, monitor.EvaluateDrift(30).AlertLevel);

            // 樣本不足的基線誠實報錯。
            var ex = Assert.Throws<StudioException>(() => monitor.CreateBaselineFromRecords(StableBatch(0, 3)));
            Assert.Contains("至少需要 5 筆", ex.Message);
        }
        finally
        {
            DeleteDir(dir);
            Assert.False(Directory.Exists(dir));
        }
    }

    [Fact]
    public void LightingDrift_WithNgRateSurge_RaisesAlert()
    {
        string dir = NewTempDir("drift");
        try
        {
            var monitor = new ProductionDriftMonitorService(dir);
            foreach (var r in StableBatch(0, 30))
                monitor.RecordInference(r);
            monitor.CreateBaselineFromRecent();
            foreach (var r in StableBatch(30, 30))
                monitor.RecordInference(r);
            var normal = monitor.EvaluateDrift(30);
            Assert.Equal(DriftAlertLevel.Normal, normal.AlertLevel);

            foreach (var r in DriftBatch(60, 30))
                monitor.RecordInference(r);
            var sw = Stopwatch.StartNew();
            var report = monitor.EvaluateDrift(recentWindowSize: 30);
            sw.Stop();
            Dump("漂移", report);
            _output.WriteLine($"漂移組評估耗時 {sw.Elapsed.TotalMilliseconds:0.00} ms");
            _output.WriteLine($"對照：正常組 PSI={F(normal.Psi)} 近期NG率={F(normal.RecentNgRate)}；漂移組 PSI={F(report.Psi)} 近期NG率={F(report.RecentNgRate)}");

            Assert.Equal(DriftAlertLevel.Alert, report.AlertLevel);
            Assert.True(report.Psi >= 0.25, $"PSI={report.Psi}");
            Assert.True(report.NgRateDelta >= 0.15, $"NgRateDelta={report.NgRateDelta}");
            Assert.True(report.RecentMeanScore > report.BaselineMeanScore);
            Assert.True(report.MeanShiftZScore > 0);
            Assert.Contains("告警", report.SummaryText);
            Assert.Contains(report.Reasons, x => x.Contains("PSI"));
            Assert.Contains(report.Reasons, x => x.Contains("NG 率"));
            Assert.Contains(report.Reasons, x => x.Contains("光源"));

            // 重新載入（新服務實例）結果一致，確認基線與紀錄皆已持久化。
            var again = new ProductionDriftMonitorService(dir).EvaluateDrift(30);
            Assert.Equal(report.AlertLevel, again.AlertLevel);
            Assert.Equal(report.Psi, again.Psi, 9);
        }
        finally
        {
            DeleteDir(dir);
            Assert.False(Directory.Exists(dir));
        }
    }

    private static byte[] MakeBmp(int seed, bool spot)
    {
        const int w = 64, h = 48;
        var rng = new Random(seed);
        var rgb = new byte[w * h * 3];
        for (int i = 0; i < w * h; i++)
        {
            byte b = (byte)(120 + rng.Next(-10, 11));
            rgb[i * 3] = b; rgb[i * 3 + 1] = b; rgb[i * 3 + 2] = (byte)(b + 4);
        }
        if (spot)
        {
            for (int y = 10; y < 20; y++)
                for (int x = 10 + seed % 20; x < 20 + seed % 20; x++)
                {
                    int p = (y * w + x) * 3;
                    rgb[p] = 200; rgb[p + 1] = 40; rgb[p + 2] = 30;
                }
        }
        using var ms = new MemoryStream();
        // 以暫存檔透過既有 BMP 編碼器產生真實 BMP 位元組。
        string tmp = Path.Combine(Path.GetTempPath(), "vz-drift-bmp-" + Guid.NewGuid().ToString("N") + ".bmp");
        try
        {
            VisionBmpCodec.Write(tmp, new RgbImageBuffer(w, h, rgb));
            return File.ReadAllBytes(tmp);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void Feedback_回流訓練集_DuplicateAndMissingProtection()
    {
        using var tmp = new TempWorkspace();
        string srcDir = NewTempDir("feedback-src");
        try
        {
            tmp.CreateWorkspaceFolder();
            var project = tmp.Session.CreateProject("漂移回饋回流");
            var flow = new FlowEditorState(project.Flow);
            Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
            project.Flow = flow.Document;
            tmp.Session.SaveActiveProjectFlow();
            string nodeId = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;

            string fpPath = Path.Combine(srcDir, "line_fp.bmp");
            string fnPath = Path.Combine(srcDir, "line_fn.bmp");
            string lostPath = Path.Combine(srcDir, "line_lost.bmp");
            File.WriteAllBytes(fpPath, MakeBmp(1, false));
            File.WriteAllBytes(fnPath, MakeBmp(2, true));
            File.WriteAllBytes(lostPath, MakeBmp(3, true));

            var monitor = new ProductionDriftMonitorService(project.RootPath);
            var stable = StableBatch(0, 10);
            foreach (var r in stable) monitor.RecordInference(r);
            var fp = monitor.RecordInference(Rec(100, 0.82, true, fpPath, nodeId));
            var fn = monitor.RecordInference(Rec(101, 0.03, false, fnPath, nodeId));
            var lost = monitor.RecordInference(Rec(102, 0.77, true, lostPath, nodeId));
            var noFeedback = monitor.RecordInference(Rec(103, 0.05, false, fpPath, nodeId));

            // 未標記回饋前不可回流。
            var exNo = Assert.Throws<StudioException>(() => monitor.AddFeedbackSampleToTrainingSet(project, noFeedback.RecordId));
            Assert.Contains("尚未標記誤報或漏報", exNo.Message);

            var sw = Stopwatch.StartNew();
            monitor.SubmitFeedback(fp.RecordId, ProductionFeedbackKind.FalsePositiveActualOk, "現場確認為反光");
            monitor.SubmitFeedback(fn.RecordId, ProductionFeedbackKind.FalseNegativeActualNg, "現場確認有刮傷");
            monitor.SubmitFeedback(lost.RecordId, ProductionFeedbackKind.FalsePositiveActualOk);

            var reloaded = new ProductionDriftMonitorService(project.RootPath).LoadRecords();
            var fpReload = reloaded.Single(r => r.RecordId == fp.RecordId);
            Assert.Equal(ProductionFeedbackKind.FalsePositiveActualOk, fpReload.FeedbackKind);
            Assert.Equal("現場確認為反光", fpReload.FeedbackNote);
            Assert.NotNull(fpReload.FeedbackAtUtc);
            Assert.Equal(ProductionFeedbackKind.FalseNegativeActualNg, reloaded.Single(r => r.RecordId == fn.RecordId).FeedbackKind);

            var report = monitor.EvaluateDrift();
            Assert.Equal(2, report.FalsePositiveCount);
            Assert.Equal(1, report.FalseNegativeCount);
            Assert.Equal(3, report.FeedbackTotalCount);

            var exId = Assert.Throws<StudioException>(() => monitor.SubmitFeedback("no-such-record", ProductionFeedbackKind.FalsePositiveActualOk));
            Assert.Contains("找不到產線推論紀錄", exId.Message);

            // 回流誤報樣本。
            int catalogBefore = project.Catalog.Images.Count;
            var imp1 = monitor.AddFeedbackSampleToTrainingSet(project, fp.RecordId);
            _output.WriteLine("回流 1：" + imp1.Message);
            Assert.True(imp1.Success);
            Assert.True(imp1.NewlyImported);
            Assert.False(imp1.AlreadyAdded);
            Assert.True(imp1.AddedToTrainSplit);
            Assert.Equal(catalogBefore + 1, project.Catalog.Images.Count);
            var importedImage = project.Catalog.Images.Single(i => i.Id == imp1.ProjectImageId);
            string importedFull = Path.Combine(project.RootPath, importedImage.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(importedFull));
            Assert.Equal(File.ReadAllBytes(fpPath), File.ReadAllBytes(importedFull));
            Assert.Contains("產線回流：誤報（實際 OK）", importedImage.Notes);
            var tag = project.Tags.Tags.Single(t => t.Name == ProductionDriftMonitorService.FeedbackTagName);
            Assert.Contains(tag.Id, importedImage.TagIds);
            var split = tmp.Session.Training.LoadSplitOrDefault(project.RootPath, nodeId);
            Assert.Contains(imp1.ProjectImageId, split.TrainImageIds);
            Assert.DoesNotContain(imp1.ProjectImageId, split.TestImageIds);

            // 重新開啟專案確認影像清單已持久化。
            var reopened = new ProjectService().Open(project.RootPath);
            Assert.Contains(reopened.Catalog.Images, i => i.Id == imp1.ProjectImageId);

            // 重複回流防呆。
            var imp2 = monitor.AddFeedbackSampleToTrainingSet(project.RootPath, fp.RecordId);
            _output.WriteLine("重複回流：" + imp2.Message);
            Assert.True(imp2.AlreadyAdded);
            Assert.Contains("不重複匯入", imp2.Message);
            Assert.Equal(catalogBefore + 1, new ProjectService().Open(project.RootPath).Catalog.Images.Count);
            Assert.Single(tmp.Session.Training.LoadSplitOrDefault(project.RootPath, nodeId).TrainImageIds);

            // 漏報樣本回流。
            var imp3 = monitor.AddFeedbackSampleToTrainingSet(project, fn.RecordId);
            _output.WriteLine("回流 2：" + imp3.Message);
            Assert.True(imp3.NewlyImported);
            Assert.Equal(2, tmp.Session.Training.LoadSplitOrDefault(project.RootPath, nodeId).TrainImageIds.Count);

            // 來源檔遺失。
            File.Delete(lostPath);
            var exLost = Assert.Throws<StudioException>(() => monitor.AddFeedbackSampleToTrainingSet(project, lost.RecordId));
            _output.WriteLine("來源遺失：" + exLost.Message);
            Assert.Contains("來源影像檔遺失", exLost.Message);
            Assert.False(monitor.LoadRecords().Single(r => r.RecordId == lost.RecordId).AddedToTrainingSet);

            var exImpId = Assert.Throws<StudioException>(() => monitor.AddFeedbackSampleToTrainingSet(project, "missing-id"));
            Assert.Contains("找不到產線推論紀錄", exImpId.Message);
            sw.Stop();

            var finalReport = new ProductionDriftMonitorService(project.RootPath).EvaluateDrift();
            Dump("回饋統計", finalReport);
            Assert.Equal(2, finalReport.AddedToTrainingCount);
            var fpFinal = monitor.LoadRecords().Single(r => r.RecordId == fp.RecordId);
            Assert.True(fpFinal.AddedToTrainingSet);
            Assert.Equal(imp1.ProjectImageId, fpFinal.ImportedProjectImageId);
            _output.WriteLine($"誤報／漏報回饋與回流測試耗時 {sw.Elapsed.TotalMilliseconds:0.00} ms");
        }
        finally
        {
            DeleteDir(srcDir);
            string root = tmp.Root;
            tmp.Dispose();
            Assert.False(Directory.Exists(srcDir));
            Assert.False(Directory.Exists(root));
        }
    }

    private static (byte[] Rgb, ushort[] Label) MakeTrain(int seed, (int X, int Y, int S)? spot)
    {
        const int w = 64, h = 48;
        var rng = new Random(seed);
        var rgb = new byte[w * h * 3];
        var label = new ushort[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int p = (y * w + x) * 3;
                int b = 120 + rng.Next(-10, 11);
                rgb[p] = (byte)b; rgb[p + 1] = (byte)b; rgb[p + 2] = (byte)(b + 4);
            }
        if (spot is { } s)
        {
            for (int y = s.Y; y < s.Y + s.S; y++)
                for (int x = s.X; x < s.X + s.S; x++)
                {
                    int p = (y * w + x) * 3;
                    rgb[p] = 200; rgb[p + 1] = 40; rgb[p + 2] = 30;
                    label[y * w + x] = 1;
                }
        }
        return (rgb, label);
    }

    [Fact]
    public void FactoryInference_EndToEnd_WritesMonitoringRecords_AndDriftCanBeEvaluated()
    {
        var training = new SegmentationTrainingService();
        if (!training.Native.Probe().HasLibTorch)
        {
            _output.WriteLine("原生 LibTorch 不可用，無法執行真實工廠推論。");
            Assert.Fail("原生 LibTorch 不可用");
        }

        using var tmp = new TempWorkspace();
        string srcDir = NewTempDir("e2e-src");
        try
        {
            tmp.CreateWorkspaceFolder();
            var project = tmp.Session.CreateProject("工廠漂移端對端");
            var flow = new FlowEditorState(project.Flow);
            Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
            project.Flow = flow.Document;
            tmp.Session.SaveActiveProjectFlow();
            var node = project.Flow.Nodes.First(n => n.TypeId == "segment");

            SegmentationTrainSample Sample(string id, (byte[] Rgb, ushort[] Label) mm) => new()
            {
                ImageId = id, Width = 64, Height = 48, Channels = 3, Image = mm.Rgb, Label = mm.Label,
                Focus = new byte[64 * 48], Ignore = new byte[64 * 48]
            };
            var spots = new (int X, int Y, int S)[] { (8, 8, 10), (40, 10, 10), (20, 28, 10), (46, 30, 10) };
            var train = new List<SegmentationTrainSample>();
            for (int i = 0; i < spots.Length; i++) train.Add(Sample($"ng{i}", MakeTrain(10 + i, spots[i])));
            for (int i = 0; i < 3; i++) train.Add(Sample($"ok{i}", MakeTrain(50 + i, null)));
            var cfg = new SegmentationTrainConfig
            {
                Architecture = SegmentationArchitecture.SmallDefect,
                ChannelMode = ChannelMode.Color,
                Epochs = 8,
                BatchSize = 2,
                Seed = 7,
                LearningRate = 0.002,
                PrecisionMode = PrecisionLevelMode.Manual,
                CustomInputWidth = 64,
                CustomInputHeight = 48,
                DeviceMode = ComputeDeviceMode.Cpu,
                PreferCuda = false,
                CpuThreads = 2
            };
            var trained = training.Train(project, node.Id, cfg, train);
            Assert.True(trained.Success, trained.Message);

            // 準備 12 張工廠影像：前 6 張穩定（基線），後 6 張穩定（近期）。
            var files = new List<string>();
            for (int i = 0; i < 12; i++)
            {
                bool spot = i % 6 == 2;
                string p = Path.Combine(srcDir, $"factory_{i:D2}.bmp");
                const int w = 64, h = 48;
                var mm = MakeTrain(200 + i, spot ? (12 + i % 3 * 10, 20, 10) : null);
                VisionBmpCodec.Write(p, new RgbImageBuffer(w, h, mm.Rgb));
                files.Add(p);
            }
            var factoryImages = tmp.Session.Factory.ImportLocalFiles(project, files);
            Assert.Equal(12, factoryImages.Count);

            var monitor = new ProductionDriftMonitorService(project.RootPath);
            var svc = new FactoryInferenceService(tmp.Session);
            var sw = Stopwatch.StartNew();
            int success = 0;
            for (int i = 0; i < 6; i++)
            {
                var res = svc.InferOne(project, factoryImages[i], node);
                Assert.True(res.Success, res.Message);
                success++;
            }
            Assert.True(File.Exists(monitor.RecordsPath));
            var baseline = monitor.CreateBaselineFromRecent();
            for (int i = 6; i < 12; i++)
            {
                var res = svc.InferOne(project, factoryImages[i], node);
                Assert.True(res.Success, res.Message);
                success++;
            }
            sw.Stop();

            var records = monitor.LoadRecords(out int skipped);
            Assert.Equal(0, skipped);
            Assert.Equal(12, records.Count);
            Assert.Equal(12, success);
            Assert.All(records, r =>
            {
                Assert.Equal(node.Id, r.NodeId);
                Assert.Equal("segment", r.ModuleType);
                Assert.True(File.Exists(r.SourceImagePath), r.SourceImagePath);
                Assert.StartsWith(project.RootPath, r.SourceImagePath, StringComparison.OrdinalIgnoreCase);
                Assert.InRange(r.MaxDefectScore, 0, 1);
                Assert.False(string.IsNullOrWhiteSpace(r.FactoryImageId));
            });
            foreach (var r in records)
                _output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"紀錄 {Path.GetFileName(r.SourceImagePath)} NG={r.PredictedNg} 最高前景分數={r.MaxDefectScore:0.0000} 平均前景分數={r.MeanDefectScore:0.0000} 缺陷數={r.DefectCount} 面積比={r.DefectAreaRatio:0.0000}"));

            var report = monitor.EvaluateDrift(recentWindowSize: 6);
            Dump("工廠端對端", report);
            Assert.NotEqual(DriftAlertLevel.InsufficientData, report.AlertLevel);
            Assert.Equal(6, report.RecentWindowCount);
            Assert.Equal(6, baseline.SampleCount);
            _output.WriteLine($"工廠模式端對端（含訓練 8 輪與 12 次推論）耗時 {sw.Elapsed.TotalMilliseconds:0.0} ms");

            // 推論失敗（缺檔）不寫入紀錄。
            var miss = svc.InferOne(project, new FactoryImageRecord { Id = "missing01", FileName = "none.bmp", RelativePath = "factory/images/none.bmp" }, node);
            Assert.False(miss.Success);
            Assert.Equal(12, monitor.LoadRecords().Count);
        }
        finally
        {
            DeleteDir(srcDir);
            string root = tmp.Root;
            tmp.Dispose();
            Assert.False(Directory.Exists(srcDir));
            Assert.False(Directory.Exists(root));
        }
    }
}
