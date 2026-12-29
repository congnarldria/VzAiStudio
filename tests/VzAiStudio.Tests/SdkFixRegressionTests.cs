using VzAiStudio.Core.Training;
using VzAiStudio.Runtime;
using VzAiStudio.Runtime.Pipeline;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>stage5-sdkfix：Score、分割判定方式、RawNativeJson 與 Open 選項。</summary>
public sealed class SdkFixRegressionTests
{
    [Fact]
    public void ThresholdEngine_WeakForeground_ArgMaxMisses_ClassThresholdFinds()
    {
        // 前景最高 0.41、背景 0.63：argmax 應判背景，類別機率門檻在 0.40 時應出框。
        var map = new ProbabilityMap
        {
            Width = 8,
            Height = 8,
            NumClasses = 2,
            Scores = new float[2 * 8 * 8]
        };
        for (int i = 0; i < 64; i++)
        {
            map.Scores[i] = 0.63f;
            map.Scores[64 + i] = 0.10f;
        }
        for (int y = 2; y < 6; y++)
        for (int x = 2; x < 6; x++)
        {
            int i = y * 8 + x;
            map.Scores[i] = 0.63f;
            map.Scores[64 + i] = 0.41f;
        }

        var argMax = new SegmentationInferConfig { PixelThreshold = 0.40, RegionThreshold = 0, MinArea = 0, LabelDecisionMode = SegmentationLabelDecisionMode.ArgMax };
        var thresh = new SegmentationInferConfig { PixelThreshold = 0.40, RegionThreshold = 0, MinArea = 0, LabelDecisionMode = SegmentationLabelDecisionMode.ClassProbabilityThreshold };

        Assert.Empty(SegmentationThresholdEngine.Apply(map, argMax).Regions);
        var found = Assert.Single(SegmentationThresholdEngine.Apply(map, thresh).Regions);
        Assert.Equal(16, found.Area);
        Assert.InRange(found.Score, 0.40, 0.42);
    }

    [Fact]
    public void FlowRun_DefaultArgMax_WeakModelFindsNothing_ClassThresholdFindsInstance()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("弱模型判定");
        project.Flow = VzAiStudio.Core.Flow.FlowGraph.CreateDefault();
        string from = project.Flow.Nodes[0].Id;
        project.Flow.Nodes.Add(new VzAiStudio.Core.Flow.FlowNodeRecord { Id = "seg1", TypeId = "segment", DisplayName = "分割" });
        project.Flow.Edges.Add(new VzAiStudio.Core.Flow.FlowEdgeRecord { Id = "e1", FromNodeId = from, ToNodeId = "seg1" });
        tmp.Session.Training.SaveMeta(project.RootPath, new ModelMetaDocument { NodeId = "seg1", NumClasses = 2, InputWidth = 32, InputHeight = 32 });
        File.WriteAllBytes(SegmentationTrainingService.WeightsWritePath(project.RootPath, "seg1"), [1, 2, 3]);
        tmp.Session.Training.SaveThresholds(project.RootPath, "seg1", new SegmentationInferConfig { PixelThreshold = 0.40, RegionThreshold = 0, MinArea = 0 });

        string path = Path.Combine(tmp.Root, "弱模型.vzmodel");
        VzAiStudio.Core.Deployment.VzFlowModelExporter.Export(project, path);

        var backend = new WeakForegroundBackend();
        using var session = VzModelSession.OpenCore(path, VzDeviceMode.Cpu, false, 1, backend);
        var image = new VzCameraImage(32, 32, 1, Enumerable.Repeat((byte)80, 32 * 32).ToArray());

        var argMax = session.Run(image);
        Assert.Empty(argMax.Instances);
        Assert.Empty(argMax.Defects);
        Assert.False(string.IsNullOrWhiteSpace(argMax.RawNativeJson));
        Assert.Contains("分割", argMax.RawNativeJson);

        session.UpdateRuntimeConfig(cfg =>
        {
            cfg.GetStageConfig("分割").LabelDecisionMode = VzLabelDecisionMode.ClassProbabilityThreshold;
            cfg.GetStageConfig("分割").PixelThreshold = 0.40;
            cfg.GetStageConfig("分割").RegionThreshold = 0;
        });
        var byThresh = session.Run(image);
        Assert.NotEmpty(byThresh.Defects.Concat(byThresh.Instances.Select(i => new VzDefectRegion { Score = i.Score, MeanProbability = i.Score })));
        var region = byThresh.Defects.Count > 0 ? byThresh.Defects[0] : null;
        if (region != null)
        {
            Assert.True(region.Score > 0);
            Assert.Equal(region.MeanProbability, region.Score, 5);
        }
        else
        {
            Assert.True(byThresh.Instances[0].Score > 0);
        }

        session.UpdateRuntimeConfig(cfg => cfg.KeepRawNativeJson = false);
        Assert.True(string.IsNullOrEmpty(session.Run(image).RawNativeJson));
        Assert.True(string.IsNullOrEmpty(session.Run(image, new VzRunOptions { KeepRawNativeJson = false }).RawNativeJson));
    }

    [Fact]
    public void OpenOptions_ExposeNativeAndLibTorchDirectories()
    {
        var options = new VzModelOpenOptions
        {
            NativeDllDirectory = @"D:\vzai\native",
            LibTorchDirectory = @"C:\third_party\libtorch-cpu",
            DeviceMode = VzDeviceMode.Cpu,
            CpuIntraThreads = 1
        };
        Assert.Equal(@"D:\vzai\native", options.NativeDllDirectory);
        Assert.Equal(@"C:\third_party\libtorch-cpu", options.LibTorchDirectory);
        VzNativeBridge.ConfigureDllDirectories(options.NativeDllDirectory, options.LibTorchDirectory);
        Assert.Equal(@"D:\vzai\native", VzNativeBridge.PreferredNativeDirectory);
    }

    /// <summary>固定輸出前景 0.41、背景 0.63 的假後端。</summary>
    private sealed class WeakForegroundBackend : IVzInferenceBackend
    {
        public string Segment(string config, byte[] images, int count, int width, int height, int channels, float[] p)
        {
            int plane = width * height;
            for (int n = 0; n < count; n++)
            for (int i = 0; i < plane; i++)
            {
                bool fg = (i % width) is >= 8 and < 24 && (i / width) is >= 8 and < 24;
                p[n * 2 * plane + i] = 0.63f;
                p[n * 2 * plane + plane + i] = fg ? 0.41f : 0.10f;
            }
            return "{\"elapsedMs\":1,\"modelCacheHit\":true}";
        }

        public string Run(VzPipelineStageKind kind, string config, byte[] image, int width, int height, int channels, float[]? map) =>
            "{\"elapsedMs\":1}";
    }
}
