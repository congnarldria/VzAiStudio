using System.Globalization;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;
using Xunit;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>
/// P2-3：自動參數小範圍搜尋（學習率、輪數、閾值）純 CPU 實測。
/// 每組候選都真正呼叫監督分割訓練與驗證集推論，並以 19 點閾值掃描挑選最佳像素閾值。
/// </summary>
[Collection("NativeSeed")]
public sealed class AutoHyperparameterSearchTests
{
    private const int W = 64;
    private const int H = 48;
    private readonly ITestOutputHelper _output;

    public AutoHyperparameterSearchTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static (byte[] Rgb, ushort[] Label) Make(int seed, (int X, int Y, int S)? spot)
    {
        var rng = new Random(seed);
        var rgb = new byte[W * H * 3];
        var label = new ushort[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int p = (y * W + x) * 3;
                int b = 120 + rng.Next(-10, 11);
                rgb[p] = (byte)b;
                rgb[p + 1] = (byte)b;
                rgb[p + 2] = (byte)(b + 4);
            }
        if (spot is { } s)
        {
            for (int y = s.Y; y < s.Y + s.S; y++)
                for (int x = s.X; x < s.X + s.S; x++)
                {
                    int p = (y * W + x) * 3;
                    rgb[p] = 200;
                    rgb[p + 1] = 40;
                    rgb[p + 2] = 30;
                    label[y * W + x] = 1;
                }
        }
        return (rgb, label);
    }

    private static SegmentationTrainSample Sample(string id, (byte[] Rgb, ushort[] Label) m) => new()
    {
        ImageId = id,
        Width = W,
        Height = H,
        Channels = 3,
        Image = m.Rgb,
        Label = m.Label,
        Focus = new byte[W * H],
        Ignore = new byte[W * H]
    };

    private static (List<SegmentationTrainSample> Train, List<SegmentationTrainSample> Val) BuildData()
    {
        var spots = new (int X, int Y, int S)[] { (8, 8, 10), (40, 10, 10), (20, 28, 10), (46, 30, 10) };
        var train = new List<SegmentationTrainSample>();
        for (int i = 0; i < spots.Length; i++)
            train.Add(Sample($"ng{i}", Make(10 + i, spots[i])));
        for (int i = 0; i < 3; i++)
            train.Add(Sample($"ok{i}", Make(50 + i, null)));

        var val = new List<SegmentationTrainSample>
        {
            Sample("vng0", Make(80, (12, 26, 10))),
            Sample("vng1", Make(81, (36, 8, 10))),
            Sample("vok0", Make(82, null)),
            Sample("vok1", Make(83, null))
        };
        return (train, val);
    }

    private static SegmentationTrainConfig BaseConfig(int epochs) => new()
    {
        Architecture = SegmentationArchitecture.SmallDefect,
        ChannelMode = ChannelMode.Color,
        Epochs = epochs,
        BatchSize = 2,
        Seed = 7,
        LearningRate = 0.001,
        PrecisionMode = PrecisionLevelMode.Manual,
        CustomInputWidth = W,
        CustomInputHeight = H,
        DeviceMode = ComputeDeviceMode.Cpu,
        PreferCuda = false,
        CpuThreads = 2
    };

    private static SegmentationInferConfig BaseInfer() => new()
    {
        DeviceMode = ComputeDeviceMode.Cpu,
        PreferCuda = false,
        CpuThreads = 2,
        PixelThreshold = 0.5,
        RegionThreshold = 0.5
    };

    private static string CreateSegmentProject(TempWorkspace tmp, string name, out string nodeId)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject(name);
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        nodeId = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        return nodeId;
    }

    /// <summary>記錄目錄內容與檔案雜湊，用來確認搜尋沒有改動正式模型目錄。</summary>
    private static Dictionary<string, string> Snapshot(string dir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(dir))
            return map;
        foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            map[Path.GetRelativePath(dir, f)] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)));
        return map;
    }

    private static List<string> SearchTempLeftovers() =>
        Directory.GetDirectories(Path.GetTempPath(), AutoHyperparameterSearchService.TempFolderPrefix + "*").ToList();

    private void Dump(AutoHyperparameterSearchResult r)
    {
        _output.WriteLine(r.SummaryText);
        foreach (var t in r.Trials)
        {
            _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"#{t.TrialIndex} lr={t.LearningRate:0.######} epochs={t.Epochs} status={t.StatusText} thr={t.BestPixelThreshold:0.00} scan={t.ThresholdScanPoints} pixF1={t.ValidationPixelF1:0.0000} pixIoU={t.ValidationPixelIoU:0.0000} imgF1={t.ValidationImageF1:0.0000} overkill={t.ValidationOverkillRate:0.0000} miss={t.ValidationMissRate:0.0000} valImgs={t.ValidationImageCount} sec={t.ElapsedSeconds:0.000} best={t.IsBest} msg={t.Message}"));
        }
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"executed={r.ExecutedTrials}/{r.TotalCandidates} elapsed={r.ElapsedSeconds:0.000}s timeBudget={r.StoppedByTimeBudget} cancelled={r.Cancelled} completed={r.Completed}"));
    }

    [Fact]
    public void RealSearch_ThreeCandidates_PicksBestTrial_WithoutTouchingProjectModel()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch)
            return;

        using var tmp = new TempWorkspace();
        CreateSegmentProject(tmp, "自動尋參真實搜尋", out string nodeId);
        var project = tmp.Session.ActiveProject!;

        // 先做一次正式訓練，讓專案有正式模型，之後確認搜尋不會改動它。
        var (train, val) = BuildData();
        var official = svc.Train(project, nodeId, BaseConfig(6), train, validationSamples: val);
        Assert.True(official.Success, official.Message);
        string nodeDir = SegmentationTrainingService.NodeDir(project.RootPath, nodeId);
        var before = Snapshot(nodeDir);
        Assert.NotEmpty(before);
        var leftoversBefore = SearchTempLeftovers();

        var request = new AutoHyperparameterSearchRequest
        {
            Project = project,
            NodeId = nodeId,
            BaseTrainConfig = BaseConfig(8),
            BaseInferConfig = BaseInfer(),
            TrainSamples = train,
            ValidationSamples = val,
            LearningRates = [0.0005, 0.001, 0.002],
            Epochs = [8],
            MaxTotalSeconds = 600,
            MaxTrials = 3
        };
        var progressMessages = new List<string>();
        var progress = new SyncProgress(p => progressMessages.Add(p.Message));
        var result = new AutoHyperparameterSearchService(svc).Search(request, CancellationToken.None, progress);
        Dump(result);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.Completed, result.SummaryText);
        Assert.False(result.StoppedByTimeBudget);
        Assert.False(result.Cancelled);
        Assert.Equal(3, result.TotalCandidates);
        Assert.Equal(3, result.ExecutedTrials);
        Assert.Equal(3, result.Trials.Count);
        Assert.All(result.Trials, t => Assert.Equal(AutoHyperparameterTrialStatus.Success, t.Status));
        Assert.Equal(new[] { 0.0005, 0.001, 0.002 }, result.Trials.Select(t => t.LearningRate).ToArray());
        Assert.All(result.Trials, t =>
        {
            Assert.Equal(19, t.ThresholdScanPoints);
            Assert.InRange(t.BestPixelThreshold, 0.05, 0.95);
            Assert.InRange(t.ValidationPixelF1, 0, 1);
            Assert.InRange(t.ValidationPixelIoU, 0, 1);
            Assert.InRange(t.ValidationImageF1, 0, 1);
            Assert.Equal(val.Count, t.ValidationImageCount);
            Assert.True(t.ElapsedSeconds > 0);
        });
        // 真實訓練應讓驗證集出現可量測的缺陷重疊，而不是全部為 0 的假分數。
        Assert.Contains(result.Trials, t => t.ValidationPixelF1 > 0);

        var best = Assert.IsType<AutoHyperparameterTrialResult>(result.BestTrial);
        var expected = result.Trials
            .OrderByDescending(t => t.ValidationPixelF1)
            .ThenByDescending(t => t.ValidationImageF1)
            .ThenBy(t => t.ElapsedSeconds)
            .First();
        Assert.Same(expected, best);
        Assert.Single(result.Trials, t => t.IsBest);
        Assert.Contains("最佳組合", result.SummaryText);
        Assert.NotEmpty(progressMessages);

        // 正式模型目錄完全未變動。
        var after = Snapshot(nodeDir);
        Assert.Equal(before.Count, after.Count);
        foreach (var kv in before)
        {
            Assert.True(after.TryGetValue(kv.Key, out var hash), "正式模型檔案消失：" + kv.Key);
            Assert.Equal(kv.Value, hash);
        }

        // 暫存目錄 0 殘留。
        var leftoversAfter = SearchTempLeftovers();
        Assert.Empty(leftoversAfter.Except(leftoversBefore));
    }

    [Fact]
    public void TimeBudget_StopsBeforeRemainingCandidates_AndKeepsBestCompletedTrial()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch)
            return;

        using var tmp = new TempWorkspace();
        CreateSegmentProject(tmp, "自動尋參時間上限", out string nodeId);
        var project = tmp.Session.ActiveProject!;
        var (train, val) = BuildData();
        var leftoversBefore = SearchTempLeftovers();

        // 先量測單組耗時，再把總時間上限設為略大於單組耗時，確保第 1 組完成後即超時。
        var probe = new AutoHyperparameterSearchService(svc).Search(new AutoHyperparameterSearchRequest
        {
            Project = project,
            NodeId = nodeId,
            BaseTrainConfig = BaseConfig(4),
            BaseInferConfig = BaseInfer(),
            TrainSamples = train,
            ValidationSamples = val,
            LearningRates = [0.001],
            Epochs = [4],
            MaxTotalSeconds = 600,
            MaxTrials = 1
        });
        Dump(probe);
        Assert.True(probe.Completed, probe.SummaryText);
        double oneTrial = probe.ElapsedSeconds;

        var result = new AutoHyperparameterSearchService(svc).Search(new AutoHyperparameterSearchRequest
        {
            Project = project,
            NodeId = nodeId,
            BaseTrainConfig = BaseConfig(4),
            BaseInferConfig = BaseInfer(),
            TrainSamples = train,
            ValidationSamples = val,
            LearningRates = [0.0005, 0.001, 0.002],
            Epochs = [4],
            MaxTotalSeconds = oneTrial * 1.5,
            MaxTrials = 3
        });
        Dump(result);
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"單組耗時 {oneTrial:0.000} 秒，時間上限 {oneTrial * 1.5:0.000} 秒"));

        Assert.True(result.StoppedByTimeBudget, result.SummaryText);
        Assert.False(result.Cancelled);
        Assert.Equal(3, result.TotalCandidates);
        Assert.True(result.ExecutedTrials >= 1);
        Assert.True(result.ExecutedTrials < result.TotalCandidates, $"執行組數 {result.ExecutedTrials} 應小於總候選 {result.TotalCandidates}");
        Assert.Contains(result.Trials, t => t.Status == AutoHyperparameterTrialStatus.Skipped && t.StatusText == "超時略過");
        var best = Assert.IsType<AutoHyperparameterTrialResult>(result.BestTrial);
        Assert.Equal(AutoHyperparameterTrialStatus.Success, best.Status);
        Assert.Contains(result.Trials.Where(t => t.Status == AutoHyperparameterTrialStatus.Success), t => ReferenceEquals(t, best));
        Assert.Contains("提前結束", result.SummaryText);
        Assert.Empty(SearchTempLeftovers().Except(leftoversBefore));

        // 時間上限極短（0.000001 秒）：啟動第 1 組前檢查時已達上限，誠實回報時間上限不足、沒有可建議的最佳組合。
        var tiny = new AutoHyperparameterSearchService(svc).Search(new AutoHyperparameterSearchRequest
        {
            Project = project,
            NodeId = nodeId,
            BaseTrainConfig = BaseConfig(4),
            BaseInferConfig = BaseInfer(),
            TrainSamples = train,
            ValidationSamples = val,
            LearningRates = [0.0005, 0.001, 0.002],
            Epochs = [4],
            MaxTotalSeconds = 0.000001,
            MaxTrials = 3
        });
        Dump(tiny);
        Assert.True(tiny.StoppedByTimeBudget);
        Assert.Equal(0, tiny.ExecutedTrials);
        Assert.Null(tiny.BestTrial);
        Assert.False(tiny.Completed);
        Assert.Contains("時間上限不足", tiny.SummaryText);
        Assert.Empty(SearchTempLeftovers().Except(leftoversBefore));
    }

    [Fact]
    public void Cancellation_AndInvalidInputs_ReportHonestTraditionalChineseErrors()
    {
        using var tmp = new TempWorkspace();
        CreateSegmentProject(tmp, "自動尋參取消與錯誤", out string nodeId);
        var project = tmp.Session.ActiveProject!;
        var (train, val) = BuildData();
        var leftoversBefore = SearchTempLeftovers();
        var service = new AutoHyperparameterSearchService();

        // 事先取消：不執行任何試驗。
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            var cancelled = service.Search(new AutoHyperparameterSearchRequest
            {
                Project = project,
                NodeId = nodeId,
                BaseTrainConfig = BaseConfig(4),
                BaseInferConfig = BaseInfer(),
                TrainSamples = train,
                ValidationSamples = val,
                LearningRates = [0.0005, 0.001, 0.002],
                Epochs = [4],
                MaxTotalSeconds = 600,
                MaxTrials = 3
            }, cts.Token);
            Dump(cancelled);
            Assert.True(cancelled.Cancelled);
            Assert.Equal(0, cancelled.ExecutedTrials);
            Assert.Null(cancelled.BestTrial);
            Assert.All(cancelled.Trials, t => Assert.Equal(AutoHyperparameterTrialStatus.Skipped, t.Status));
            Assert.Contains("已被停止", cancelled.SummaryText);
        }

        // 執行途中取消：第 1 組訓練開始後取消。
        if (new SegmentationTrainingService().Native.Probe().HasLibTorch)
        {
            using var cts = new CancellationTokenSource();
            var progress = new SyncProgress(_ => cts.Cancel());
            var mid = service.Search(new AutoHyperparameterSearchRequest
            {
                Project = project,
                NodeId = nodeId,
                BaseTrainConfig = BaseConfig(30),
                BaseInferConfig = BaseInfer(),
                TrainSamples = train,
                ValidationSamples = val,
                LearningRates = [0.0005, 0.001, 0.002],
                Epochs = [30],
                MaxTotalSeconds = 600,
                MaxTrials = 3
            }, cts.Token, progress);
            Dump(mid);
            Assert.True(mid.Cancelled, mid.SummaryText);
            Assert.True(mid.ExecutedTrials < mid.TotalCandidates || mid.Trials.Any(t => t.Status != AutoHyperparameterTrialStatus.Success));
        }

        // 非法時間上限。
        foreach (double bad in new[] { 0.0, -5.0, double.NaN })
        {
            var r = service.Search(new AutoHyperparameterSearchRequest
            {
                Project = project,
                NodeId = nodeId,
                BaseTrainConfig = BaseConfig(4),
                TrainSamples = train,
                ValidationSamples = val,
                MaxTotalSeconds = bad
            });
            _output.WriteLine($"[非法時間上限 {bad}] {r.SummaryText}");
            Assert.False(r.Success);
            Assert.Contains("總時間上限必須大於 0 秒", r.ErrorMessage);
            Assert.Empty(r.Trials);
        }

        // 驗證集為空。
        var noVal = service.Search(new AutoHyperparameterSearchRequest
        {
            Project = project,
            NodeId = nodeId,
            BaseTrainConfig = BaseConfig(4),
            TrainSamples = train,
            ValidationSamples = [],
            MaxTotalSeconds = 60
        });
        _output.WriteLine("[驗證集為空] " + noVal.SummaryText);
        Assert.False(noVal.Success);
        Assert.Contains("驗證集為空", noVal.ErrorMessage);

        // 沒有訓練樣本。
        var noTrain = service.Search(new AutoHyperparameterSearchRequest
        {
            Project = project,
            NodeId = nodeId,
            BaseTrainConfig = BaseConfig(4),
            TrainSamples = [],
            ValidationSamples = val,
            MaxTotalSeconds = 60
        });
        _output.WriteLine("[沒有訓練樣本] " + noTrain.SummaryText);
        Assert.False(noTrain.Success);
        Assert.Contains("沒有可用的訓練樣本", noTrain.ErrorMessage);

        // 完全沒有缺陷標注。
        var unlabeled = train.Select(s => Sample(s.ImageId, (s.Image, new ushort[W * H]))).ToList();
        var unlabeledVal = val.Select(s => Sample(s.ImageId, (s.Image, new ushort[W * H]))).ToList();
        var noLabel = service.Search(new AutoHyperparameterSearchRequest
        {
            Project = project,
            NodeId = nodeId,
            BaseTrainConfig = BaseConfig(4),
            TrainSamples = unlabeled,
            ValidationSamples = unlabeledVal,
            MaxTotalSeconds = 60
        });
        _output.WriteLine("[沒有標注] " + noLabel.SummaryText);
        Assert.False(noLabel.Success);
        Assert.Contains("沒有任何缺陷標注", noLabel.ErrorMessage);

        // 候選清單全部非法。
        var badLr = service.Search(new AutoHyperparameterSearchRequest
        {
            Project = project,
            NodeId = nodeId,
            BaseTrainConfig = BaseConfig(4),
            TrainSamples = train,
            ValidationSamples = val,
            LearningRates = [-1, 0, double.NaN],
            MaxTotalSeconds = 60
        });
        _output.WriteLine("[候選學習率全部非法] " + badLr.SummaryText);
        Assert.False(badLr.Success);
        Assert.Contains("候選學習率清單沒有任何合法值", badLr.ErrorMessage);

        // 預設候選展開與解析。
        Assert.Equal(new[] { 0.0005, 0.001, 0.002 }, AutoHyperparameterSearchService.DefaultLearningRates(0.001).ToArray());
        Assert.Equal(new[] { 4, 8 }, AutoHyperparameterSearchService.DefaultEpochs(8).ToArray());
        Assert.Equal(new[] { 2, 3 }, AutoHyperparameterSearchService.DefaultEpochs(3).ToArray());
        Assert.Null(AutoHyperparameterSearchService.ParseNumberList("  "));
        Assert.Equal(new[] { 0.001, 0.002 }, AutoHyperparameterSearchService.NormalizeLearningRates(AutoHyperparameterSearchService.ParseNumberList("0.002, 0.001，0.002 abc")).ToArray());

        Assert.Empty(SearchTempLeftovers().Except(leftoversBefore));
    }

    /// <summary>同步進度回報，避免 Progress&lt;T&gt; 透過同步內容非同步派送造成測試競態。</summary>
    private sealed class SyncProgress : IProgress<AutoHyperparameterSearchProgress>
    {
        private readonly Action<AutoHyperparameterSearchProgress> _handler;
        public SyncProgress(Action<AutoHyperparameterSearchProgress> handler) => _handler = handler;
        public void Report(AutoHyperparameterSearchProgress value) => _handler(value);
    }
}
