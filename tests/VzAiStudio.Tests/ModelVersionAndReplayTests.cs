using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>
/// P1-7 模型版本比較、資料指紋、快照還原與續訓舊樣本回放測試（全程純 CPU）。
/// </summary>
[Collection("NativeSeed")]
public sealed class ModelVersionAndReplayTests
{
    private const int W = 32;
    private const int H = 32;
    private readonly ITestOutputHelper _output;

    public ModelVersionAndReplayTests(ITestOutputHelper output)
    {
        _output = output;
    }

    /// <summary>建立 A 類特徵樣本：暗灰背景，瑕疵為左上角 (4..13, 4..13) 亮紅方塊。</summary>
    private static SegmentationTrainSample MakeDomainASample(string id, int seed, bool isNg)
    {
        var rng = new Random(seed);
        var rgb = new byte[W * H * 3];
        var label = new ushort[W * H];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int idx = y * W + x;
                int p = idx * 3;
                int bg = 70 + rng.Next(-5, 6);
                bool defect = isNg && x >= 4 && x < 14 && y >= 4 && y < 14;
                if (defect)
                {
                    rgb[p] = 235;
                    rgb[p + 1] = 45;
                    rgb[p + 2] = 35;
                    label[idx] = 1;
                }
                else
                {
                    rgb[p] = (byte)bg;
                    rgb[p + 1] = (byte)bg;
                    rgb[p + 2] = (byte)(bg + 4);
                }
            }
        }

        return new SegmentationTrainSample
        {
            ImageId = id,
            Width = W,
            Height = H,
            Channels = 3,
            Image = rgb,
            Label = label,
            Focus = new byte[W * H],
            Ignore = new byte[W * H]
        };
    }

    /// <summary>
    /// 建立 B 類特徵樣本：暗灰背景，瑕疵為右下角 (18..28, 18..28) 亮藍方塊；
    /// 並在左上角放入無標注的微亮紅紋理，使無回放續訓時更容易遺忘 A 類紅方塊特徵。
    /// </summary>
    private static SegmentationTrainSample MakeDomainBSample(string id, int seed, bool isNg)
    {
        var rng = new Random(seed);
        var rgb = new byte[W * H * 3];
        var label = new ushort[W * H];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int idx = y * W + x;
                int p = idx * 3;
                int bg = 72 + rng.Next(-5, 6);
                bool defectB = isNg && x >= 18 && x < 28 && y >= 18 && y < 28;
                bool distractorA = x >= 4 && x < 14 && y >= 4 && y < 14;
                if (defectB)
                {
                    rgb[p] = 35;
                    rgb[p + 1] = 95;
                    rgb[p + 2] = 240;
                    label[idx] = 1;
                }
                else if (distractorA)
                {
                    // 在 B 類資料中，左上角偏紅區域為正常背景（非瑕疵）
                    rgb[p] = 215;
                    rgb[p + 1] = 55;
                    rgb[p + 2] = 45;
                }
                else
                {
                    rgb[p] = (byte)bg;
                    rgb[p + 1] = (byte)bg;
                    rgb[p + 2] = (byte)(bg + 4);
                }
            }
        }

        return new SegmentationTrainSample
        {
            ImageId = id,
            Width = W,
            Height = H,
            Channels = 3,
            Image = rgb,
            Label = label,
            Focus = new byte[W * H],
            Ignore = new byte[W * H]
        };
    }

    private static (OpenProjectState Project, string NodeId) CreateSegProject(TempWorkspace tmp, string name)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject(name);
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var nodeId = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        return (project, nodeId);
    }

    private static SegmentationTrainConfig MakeCpuConfig(int epochs, int seed) => new()
    {
        Architecture = SegmentationArchitecture.SmallDefect,
        ChannelMode = ChannelMode.Color,
        Epochs = epochs,
        BatchSize = 2,
        Seed = seed,
        PrecisionMode = PrecisionLevelMode.Manual,
        CustomInputWidth = W,
        CustomInputHeight = H,
        DeviceMode = ComputeDeviceMode.Cpu,
        CpuThreads = 2,
        UseEma = true,
        EmaDecay = 0.98,
        KeepBestValidationCheckpoint = true
    };

    private static ProbabilityMap InferCpu(SegmentationTrainingService svc, OpenProjectState project, string nodeId, byte[] rgb, string imageId)
    {
        var r = svc.InferImage(project, nodeId, imageId, rgb, W, H, 3, new SegmentationInferConfig
        {
            DeviceMode = ComputeDeviceMode.Cpu,
            CpuThreads = 2,
            PixelThreshold = 0.5
        });
        Assert.True(r.Success, r.Message);
        var map = svc.TryLoadPrediction(project.RootPath, nodeId, imageId);
        Assert.NotNull(map);
        return map!;
    }

    private static (double Dice, double MeanFgProb) EvaluateForeground(ProbabilityMap map, ushort[] gt)
    {
        int tp = 0, fp = 0, fn = 0;
        double fgProbSum = 0;
        int fgCount = 0;
        for (int y = 0; y < map.Height; y++)
        {
            for (int x = 0; x < map.Width; x++)
            {
                int idx = y * map.Width + x;
                float prob = map.At(1, x, y);
                bool pred = prob >= 0.5f;
                bool truth = gt[idx] > 0;
                if (truth)
                {
                    fgProbSum += prob;
                    fgCount++;
                }
                if (pred && truth) tp++;
                else if (pred && !truth) fp++;
                else if (!pred && truth) fn++;
            }
        }

        double dice = (2 * tp + fp + fn) == 0 ? 1.0 : (2.0 * tp) / (2 * tp + fp + fn);
        double meanFg = fgCount == 0 ? 0.0 : fgProbSum / fgCount;
        return (dice, meanFg);
    }

    [Fact]
    public void DatasetFingerprint_IsDeterministicAndSensitiveToAnyChange()
    {
        var s1 = MakeDomainASample("img-01", 101, isNg: true);
        var s2 = MakeDomainASample("img-02", 102, isNg: false);
        var s3 = MakeDomainASample("img-03", 103, isNg: true);
        var val = new[] { MakeDomainASample("val-01", 201, isNg: true) };

        var fpForward = DatasetFingerprintEngine.Compute(new[] { s1, s2, s3 }, val);
        var fpReversed = DatasetFingerprintEngine.Compute(new[] { s3, s1, s2 }, val);

        Assert.Equal(64, fpForward.Sha256.Length);
        Assert.Equal(fpForward.Sha256, fpReversed.Sha256);
        Assert.Equal(3, fpForward.TrainSampleCount);
        Assert.Equal(1, fpForward.ValidationSampleCount);
        Assert.Equal(2, fpForward.ForegroundSampleCount);
        Assert.Equal(1, fpForward.OkSampleCount);
        Assert.Equal(new[] { "img-01", "img-02", "img-03" }, fpForward.SampleIds);

        // 修改單一標注像素 → 指紋必須改變
        var s2EditedLabel = MakeDomainASample("img-02", 102, isNg: false);
        s2EditedLabel.Label[15] = 1;
        var fpLabelChanged = DatasetFingerprintEngine.Compute(new[] { s1, s2EditedLabel, s3 }, val);
        Assert.NotEqual(fpForward.Sha256, fpLabelChanged.Sha256);

        // 修改單一影像像素 → 指紋必須改變
        var s1EditedImage = MakeDomainASample("img-01", 101, isNg: true);
        s1EditedImage.Image[0] = (byte)(s1EditedImage.Image[0] ^ 1);
        var fpImageChanged = DatasetFingerprintEngine.Compute(new[] { s1EditedImage, s2, s3 }, val);
        Assert.NotEqual(fpForward.Sha256, fpImageChanged.Sha256);

        // 減少或增加樣本 → 指紋必須改變
        var fpRemoved = DatasetFingerprintEngine.Compute(new[] { s1, s2 }, val);
        var fpAdded = DatasetFingerprintEngine.Compute(new[] { s1, s2, s3, MakeDomainASample("img-04", 104, isNg: false) }, val);
        Assert.NotEqual(fpForward.Sha256, fpRemoved.Sha256);
        Assert.NotEqual(fpForward.Sha256, fpAdded.Sha256);

        _output.WriteLine($"[測試1 指紋] 原始={fpForward.Sha256[..16]}... 反序={fpReversed.Sha256[..16]}... 改標注={fpLabelChanged.Sha256[..16]}... 改影像={fpImageChanged.Sha256[..16]}... 減樣本={fpRemoved.Sha256[..16]}... 增樣本={fpAdded.Sha256[..16]}...");
    }

    [Fact]
    public void ModelVersionComparison_AndRestore_PreservesSnapshotsAndExactInference()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "VersionCompareProj");
        var svc = tmp.Session.Training;

        var v1Samples = new[]
        {
            MakeDomainASample("a-ng-1", 11, isNg: true),
            MakeDomainASample("a-ng-2", 12, isNg: true),
            MakeDomainASample("a-ok-1", 13, isNg: false),
            MakeDomainASample("a-ok-2", 14, isNg: false)
        };
        var valSamples = new[]
        {
            MakeDomainASample("val-a-ng", 21, isNg: true),
            MakeDomainASample("val-a-ok", 22, isNg: false)
        };

        // 訓練 v1（標準 FocalDice，4 輪）
        var cfg1 = MakeCpuConfig(epochs: 4, seed: 1001);
        cfg1.LossMode = SegmentationLossMode.FocalDice;
        var r1 = svc.Train(project, nodeId, cfg1, v1Samples, validationSamples: valSamples);
        Assert.True(r1.Success, r1.Message);

        var probeSample = MakeDomainASample("probe-a", 99, isNg: true);
        var mapV1 = InferCpu(svc, project, nodeId, probeSample.Image, "probe-v1");
        var scoresV1 = (float[])mapV1.Scores.Clone();

        var versionsAfter1 = ModelVersionComparisonEngine.ListVersions(project.RootPath, nodeId);
        Assert.Single(versionsAfter1);
        var v1 = versionsAfter1[0];
        Assert.False(v1.IsResume);
        Assert.True(v1.TrainingElapsedMs > 0);
        Assert.Equal(4, v1.TrainSampleCount);
        Assert.Equal(2, v1.ValidationSampleCount);
        Assert.Equal(2, v1.ForegroundSampleCount);
        Assert.Equal(2, v1.OkSampleCount);

        // 寫入 v1 的真實評估指標
        var (v1Dice, _) = EvaluateForeground(mapV1, probeSample.Label);
        double v1IoU = v1Dice / (2.0 - v1Dice);
        ModelVersionComparisonEngine.UpdateEvaluationMetrics(project.RootPath, nodeId, v1.VersionId, v1IoU, v1Dice, 0.0, 0.0, 1.0);
        v1 = ModelVersionComparisonEngine.TryLoadVersion(project.RootPath, nodeId, v1.VersionId)!;

        // 訓練 v2（新增 2 張 B 類樣本，改用 FocalTversky + OHEM，6 輪）
        var v2Samples = v1Samples.Concat(new[]
        {
            MakeDomainBSample("b-ng-1", 31, isNg: true),
            MakeDomainBSample("b-ok-1", 32, isNg: false)
        }).ToArray();

        var cfg2 = MakeCpuConfig(epochs: 6, seed: 2002);
        cfg2.LossMode = SegmentationLossMode.FocalTversky;
        cfg2.UsePixelOhem = true;
        cfg2.OhemTopKRatio = 0.3;
        var r2 = svc.Train(project, nodeId, cfg2, v2Samples, validationSamples: valSamples);
        Assert.True(r2.Success, r2.Message);

        var mapV2 = InferCpu(svc, project, nodeId, probeSample.Image, "probe-v2");
        var scoresV2 = (float[])mapV2.Scores.Clone();

        var versionsAfter2 = ModelVersionComparisonEngine.ListVersions(project.RootPath, nodeId);
        Assert.Equal(2, versionsAfter2.Count);
        var v2 = versionsAfter2[0];
        Assert.NotEqual(v1.VersionId, v2.VersionId);

        var (v2Dice, _) = EvaluateForeground(mapV2, probeSample.Label);
        double v2IoU = v2Dice / (2.0 - v2Dice);
        ModelVersionComparisonEngine.UpdateEvaluationMetrics(project.RootPath, nodeId, v2.VersionId, v2IoU, v2Dice, 0.0, 0.0, 1.0);
        v2 = ModelVersionComparisonEngine.TryLoadVersion(project.RootPath, nodeId, v2.VersionId)!;

        // 並排比較 v1 -> v2
        var diff = ModelVersionComparisonEngine.Compare(v1, v2);
        Assert.False(diff.SameDatasetFingerprint);
        Assert.Equal(new[] { "b-ng-1", "b-ok-1" }, diff.AddedSampleIds);
        Assert.Empty(diff.RemovedSampleIds);
        Assert.Equal(4, diff.CommonSampleCount);
        Assert.Contains(diff.ParameterChanges, c => c.ParameterName == "損失函數");
        Assert.Contains(diff.ParameterChanges, c => c.ParameterName == "像素 OHEM");
        Assert.Contains(diff.ParameterChanges, c => c.ParameterName == "訓練輪數");
        Assert.Equal(v2.FinalLoss - v1.FinalLoss, diff.DeltaFinalLoss, 10);
        Assert.Equal(v2.TrainingElapsedMs - v1.TrainingElapsedMs, diff.DeltaTrainingElapsedMs, 10);
        Assert.NotNull(diff.DeltaPixelIoU);
        Assert.Equal(v2IoU - v1IoU, diff.DeltaPixelIoU!.Value, 10);

        // 確認 v1 與 v2 推論結果確實不同
        float maxDiffV1V2 = 0f;
        for (int i = 0; i < scoresV1.Length; i++)
            maxDiffV1V2 = Math.Max(maxDiffV1V2, Math.Abs(scoresV1[i] - scoresV2[i]));
        Assert.True(maxDiffV1V2 > 1e-4f, $"預期 v1 與 v2 推論輸出不同，實際最大差值={maxDiffV1V2}");

        // 還原回 v1，確認過期快取被清除且重新推論與 v1 完全一致
        Assert.True(svc.HasPrediction(project.RootPath, nodeId, "probe-v2"));
        var restored = ModelVersionComparisonEngine.RestoreVersion(project.RootPath, nodeId, v1.VersionId, svc);
        Assert.True(restored.Success, restored.Message);
        Assert.False(svc.HasPrediction(project.RootPath, nodeId, "probe-v2"));
        Assert.Equal(v1.VersionId, svc.TryLoadMeta(project.RootPath, nodeId)?.ActiveVersionId);

        var mapRestored = InferCpu(svc, project, nodeId, probeSample.Image, "probe-restored");
        float maxDiffRestored = 0f;
        for (int i = 0; i < scoresV1.Length; i++)
            maxDiffRestored = Math.Max(maxDiffRestored, Math.Abs(scoresV1[i] - mapRestored.Scores[i]));
        Assert.True(maxDiffRestored < 1e-6f, $"還原至 v1 後推論最大誤差過大：{maxDiffRestored}");

        _output.WriteLine($"[測試2 版本比較與還原] v1={v1.VersionId} ({v1.DatasetFingerprintShort}) vs v2={v2.VersionId} ({v2.DatasetFingerprintShort})");
        _output.WriteLine(diff.SummaryText);
        _output.WriteLine($"[測試2 還原一致性] maxDiff(v1, v2)={maxDiffV1V2:E3}, maxDiff(v1, restored)={maxDiffRestored:E3}");
    }

    [Fact]
    public void IncrementalReplay_StratifiedDeterministic_AndPreventsForgettingOnCpu()
    {
        // A. 先驗證分層抽樣與同種子確定性
        var oldPool = new[]
        {
            MakeDomainASample("old-ng-1", 101, isNg: true),
            MakeDomainASample("old-ng-2", 102, isNg: true),
            MakeDomainASample("old-ng-3", 103, isNg: true),
            MakeDomainASample("old-ng-4", 104, isNg: true),
            MakeDomainASample("old-ok-1", 105, isNg: false),
            MakeDomainASample("old-ok-2", 106, isNg: false),
            MakeDomainASample("old-ok-3", 107, isNg: false),
            MakeDomainASample("old-ok-4", 108, isNg: false)
        };
        var prevIds = oldPool.Select(s => s.ImageId).ToList();
        var newSamples = new[]
        {
            MakeDomainBSample("new-b-ng-1", 201, isNg: true),
            MakeDomainBSample("new-b-ok-1", 202, isNg: false)
        };

        var replayCfg = new TrainingReplaySettings
        {
            EnableReplayOnResume = true,
            ReplayOldSampleRatio = 0.5,
            ReplaySeed = 2026
        };

        var sel1 = TrainingReplaySampler.Select(prevIds, newSamples, oldPool, replayCfg);
        var sel2 = TrainingReplaySampler.Select(prevIds, newSamples, oldPool.Reverse().ToArray(), replayCfg);

        Assert.Equal(2, sel1.NewSampleCount);
        Assert.Equal(4, sel1.ReplayedOldSampleCount);
        Assert.Equal(6, sel1.TotalSampleCount);
        Assert.True(sel1.ReplayedOldNgCount >= 1 && sel1.ReplayedOldOkCount >= 1,
            $"分層抽樣應同時包含舊 NG 與舊 OK，實際 NG={sel1.ReplayedOldNgCount}, OK={sel1.ReplayedOldOkCount}");
        Assert.Equal(sel1.ReplayedSampleIds, sel2.ReplayedSampleIds);

        // B. 純 CPU 防遺忘實測：先用 A 類訓出完全相同的 v1，再僅用 B 類做「無回放續訓」vs「開啟回放續訓」
        var domainATrain = new[]
        {
            MakeDomainASample("a-ng-1", 301, isNg: true),
            MakeDomainASample("a-ng-2", 302, isNg: true),
            MakeDomainASample("a-ng-3", 303, isNg: true),
            MakeDomainASample("a-ng-4", 304, isNg: true),
            MakeDomainASample("a-ok-1", 305, isNg: false),
            MakeDomainASample("a-ok-2", 306, isNg: false)
        };
        var domainBTrain = new[]
        {
            MakeDomainBSample("b-ng-1", 401, isNg: true),
            MakeDomainBSample("b-ng-2", 402, isNg: true),
            MakeDomainBSample("b-ng-3", 403, isNg: true),
            MakeDomainBSample("b-ng-4", 404, isNg: true),
            MakeDomainBSample("b-ok-1", 405, isNg: false),
            MakeDomainBSample("b-ok-2", 406, isNg: false)
        };
        var testA = MakeDomainASample("test-a-ng", 901, isNg: true);
        var testB = MakeDomainBSample("test-b-ng", 902, isNg: true);

        // 1) 對照組：無回放續訓
        using var tmpNoReplay = new TempWorkspace();
        var (projNo, nodeNo) = CreateSegProject(tmpNoReplay, "ResumeNoReplay");
        var svcNo = tmpNoReplay.Session.Training;
        var baseCfgNo = MakeCpuConfig(epochs: 8, seed: 555);
        baseCfgNo.UseEma = false;
        baseCfgNo.KeepBestValidationCheckpoint = false;
        Assert.True(svcNo.Train(projNo, nodeNo, baseCfgNo, domainATrain).Success);
        var baseEvalA = EvaluateForeground(InferCpu(svcNo, projNo, nodeNo, testA.Image, "base-a"), testA.Label);

        var resumeNoCfg = MakeCpuConfig(epochs: 12, seed: 555);
        resumeNoCfg.TrainMode = TrainMode.Resume;
        resumeNoCfg.UseEma = false;
        resumeNoCfg.KeepBestValidationCheckpoint = false;
        resumeNoCfg.EnableReplayOnResume = false;
        var resNo = svcNo.Train(projNo, nodeNo, resumeNoCfg, domainBTrain);
        Assert.True(resNo.Success, resNo.Message);
        var noReplayA = EvaluateForeground(InferCpu(svcNo, projNo, nodeNo, testA.Image, "noreplay-a"), testA.Label);
        var noReplayB = EvaluateForeground(InferCpu(svcNo, projNo, nodeNo, testB.Image, "noreplay-b"), testB.Label);

        // 2) 實驗組：開啟舊樣本分層回放續訓
        using var tmpWithReplay = new TempWorkspace();
        var (projYes, nodeYes) = CreateSegProject(tmpWithReplay, "ResumeWithReplay");
        var svcYes = tmpWithReplay.Session.Training;
        var baseCfgYes = MakeCpuConfig(epochs: 8, seed: 555);
        baseCfgYes.UseEma = false;
        baseCfgYes.KeepBestValidationCheckpoint = false;
        Assert.True(svcYes.Train(projYes, nodeYes, baseCfgYes, domainATrain).Success);

        var v1Yes = ModelVersionComparisonEngine.ListVersions(projYes.RootPath, nodeYes)[0];

        var resumeYesCfg = MakeCpuConfig(epochs: 12, seed: 555);
        resumeYesCfg.TrainMode = TrainMode.Resume;
        resumeYesCfg.UseEma = false;
        resumeYesCfg.KeepBestValidationCheckpoint = false;
        resumeYesCfg.EnableReplayOnResume = true;
        resumeYesCfg.ReplayOldSampleRatio = 0.75;
        resumeYesCfg.ReplaySeed = 77;
        var resYes = svcYes.Train(projYes, nodeYes, resumeYesCfg, domainBTrain, replaySamplePool: domainATrain);
        Assert.True(resYes.Success, resYes.Message);

        var v2Yes = ModelVersionComparisonEngine.ListVersions(projYes.RootPath, nodeYes)[0];
        Assert.True(v2Yes.IsResume);
        Assert.Equal(v1Yes.VersionId, v2Yes.ParentVersionId);
        Assert.True(v2Yes.ReplayEnabled);
        Assert.True(v2Yes.ReplayedOldSampleCount > 0);
        Assert.True(v2Yes.ReplayedOldNgCount > 0);
        Assert.True(v2Yes.ReplayedOldOkCount > 0);

        var withReplayA = EvaluateForeground(InferCpu(svcYes, projYes, nodeYes, testA.Image, "withreplay-a"), testA.Label);
        var withReplayB = EvaluateForeground(InferCpu(svcYes, projYes, nodeYes, testB.Image, "withreplay-b"), testB.Label);

        _output.WriteLine($"[測試3 分層回放抽樣] {sel1.SummaryMessage} IDs=[{string.Join(", ", sel1.ReplayedSampleIds)}]");
        _output.WriteLine($"[測試3 防遺忘實測] v1基準(A類) Dice={baseEvalA.Dice:P2}, MeanFgProb={baseEvalA.MeanFgProb:0.####}");
        _output.WriteLine($"[測試3 防遺忘實測] 無回放續訓(A類) Dice={noReplayA.Dice:P2}, MeanFgProb={noReplayA.MeanFgProb:0.####} | (B類) Dice={noReplayB.Dice:P2}, MeanFgProb={noReplayB.MeanFgProb:0.####}");
        _output.WriteLine($"[測試3 防遺忘實測] 開啟回放續訓(A類) Dice={withReplayA.Dice:P2}, MeanFgProb={withReplayA.MeanFgProb:0.####} | (B類) Dice={withReplayB.Dice:P2}, MeanFgProb={withReplayB.MeanFgProb:0.####} (混入舊樣本 {v2Yes.ReplayedOldSampleCount} 張: NG {v2Yes.ReplayedOldNgCount}/OK {v2Yes.ReplayedOldOkCount})");

        // 開啟回放後對 A 類舊樣本的保留表現應優於或等於無回放對照
        Assert.True(
            withReplayA.Dice >= noReplayA.Dice && withReplayA.MeanFgProb >= noReplayA.MeanFgProb - 1e-4,
            $"預期開啟回放對舊 A 類保留優於或等於無回放：withReplay(Dice={withReplayA.Dice:0.####}, Prob={withReplayA.MeanFgProb:0.####}) vs noReplay(Dice={noReplayA.Dice:0.####}, Prob={noReplayA.MeanFgProb:0.####})");
    }
}
