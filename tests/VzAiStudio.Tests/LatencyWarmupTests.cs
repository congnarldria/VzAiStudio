using VzAiStudio.Core.Deployment;
using VzAiStudio.Runtime;
using VzAiStudio.Runtime.Pipeline;
using VzAiStudio.Tests.TestSupport;
using Kind = VzAiStudio.Runtime.VzPipelineStageKind;

namespace VzAiStudio.Tests;

/// <summary>預熱、逐次計時統計，以及黑圖不會讓第二段被略過。</summary>
public sealed class LatencyWarmupTests
{
    [Fact]
    public void BenchStats_ReportsTailPercentilesAndSplitsFirstSample()
    {
        var samples = new double[] { 80, 10, 12, 11, 13, 2000 };
        var all = FlowBenchStats.Compute("整體", samples, 1000);
        Assert.Equal(6, all.Count);
        Assert.Equal(2000, all.MaxMs);
        Assert.Equal(1, all.OverThresholdCount);
        Assert.True(all.P99Ms >= all.P50Ms);
        Assert.True(all.P999Ms >= all.P99Ms);

        var split = FlowBenchStats.ComputeSplit("整體", samples, 1000);
        Assert.Equal(80, split.First.MaxMs);
        Assert.Equal(5, split.Rest.Count);
        Assert.Equal(2000, split.Rest.MaxMs);
        Assert.Equal(1, split.Rest.OverThresholdCount);
    }

    [Fact]
    public void Warmup_兩段流程會逐段呼叫第二段_黑圖不會讓後段被略過()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("預熱兩段");
        project.Flow = VzAiStudio.Core.Flow.FlowGraph.CreateDefault();
        string from = project.Flow.Nodes[0].Id;
        void Add(string id, string type, string parent)
        {
            project.Flow.Nodes.Add(new VzAiStudio.Core.Flow.FlowNodeRecord { Id = id, TypeId = type, DisplayName = id });
            project.Flow.Edges.Add(new VzAiStudio.Core.Flow.FlowEdgeRecord { Id = "e" + id, FromNodeId = parent, ToNodeId = id });
            if (type == "segment")
            {
                tmp.Session.Training.SaveMeta(project.RootPath, new VzAiStudio.Core.Training.ModelMetaDocument { NodeId = id, NumClasses = 2, InputWidth = 64, InputHeight = 64 });
                File.WriteAllBytes(VzAiStudio.Core.Training.SegmentationTrainingService.WeightsWritePath(project.RootPath, id), [1, 2, 3]);
            }
        }
        Add("seg1", "segment", from);
        Add("vc2", "view-converter", "seg1");
        Add("seg2", "segment", "vc2");
        var doc = tmp.Session.ViewConverters.PeekOrDefault(project.RootPath, "vc2");
        doc.DynamicCrop.Enabled = true;
        doc.DynamicCrop.Padding = 4;
        tmp.Session.ViewConverters.Save(project.RootPath, doc);

        string path = Path.Combine(tmp.Root, "warm.vzmodel");
        VzFlowModelExporter.Export(project, path);
        var backend = new CountingBackend();
        using var session = VzModelSession.OpenCore(path, VzAiStudio.Runtime.VzDeviceMode.Cpu, false, 1, backend);
        Assert.False(session.LastWarmup.Ran);

        // 只跑黑圖時，第一段找不到工件，第二段不會執行。
        session.Run(new VzCameraImage(64, 64, 1, new byte[64 * 64]));
        int afterBlack = backend.Seg2Calls;
        Assert.Equal(0, afterBlack);

        var warm = session.WarmupDetailed();
        Assert.True(warm.Ran);
        Assert.True(warm.TotalRuns >= 3);
        Assert.True(warm.LastMs >= 0);
        Assert.Contains(warm.Stages, s => s.StageId == "seg2" && s.Runs >= 3);
        Assert.True(backend.Seg2Calls > afterBlack, "預熱必須直接跑第二段，不能依賴第一段在黑圖上找到工件。");
        Assert.True(backend.SeenSizes.Count >= 2, "預熱應涵蓋不只一種代表尺寸。");
    }

    [Fact]
    public void Warmup_預熱後第一張真實圖各段耗時接近穩態()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("預熱穩態");
        project.Flow = VzAiStudio.Core.Flow.FlowGraph.CreateDefault();
        string from = project.Flow.Nodes[0].Id;
        project.Flow.Nodes.Add(new VzAiStudio.Core.Flow.FlowNodeRecord { Id = "seg1", TypeId = "segment", DisplayName = "seg1" });
        project.Flow.Edges.Add(new VzAiStudio.Core.Flow.FlowEdgeRecord { Id = "e1", FromNodeId = from, ToNodeId = "seg1" });
        tmp.Session.Training.SaveMeta(project.RootPath, new VzAiStudio.Core.Training.ModelMetaDocument { NodeId = "seg1", NumClasses = 2, InputWidth = 32, InputHeight = 32 });
        File.WriteAllBytes(VzAiStudio.Core.Training.SegmentationTrainingService.WeightsWritePath(project.RootPath, "seg1"), [1, 2, 3]);
        string path = Path.Combine(tmp.Root, "one.vzmodel");
        VzFlowModelExporter.Export(project, path);

        var backend = new SlowFirstBackend();
        using var session = VzModelSession.OpenCore(path, VzAiStudio.Runtime.VzDeviceMode.Cpu, false, 1, backend);
        session.WarmupDetailed();
        // 預熱會跑訓練尺寸 32×32；第一張真實圖用同一尺寸，才能驗證冷啟動已被吃掉。
        var img = new VzCameraImage(32, 32, 1, Enumerable.Repeat((byte)180, 32 * 32).ToArray());
        var first = session.Run(img);
        var later = new List<double>();
        for (int i = 0; i < 5; i++) later.Add(session.Run(img).TotalElapsedMs);
        double steady = later.Average();
        Assert.True(first.TotalElapsedMs < steady * 3 + 20, $"預熱後第一張 {first.TotalElapsedMs:F1} ms 應接近穩態 {steady:F1} ms。");
        Assert.All(first.StageTimings, t => Assert.True(t.ElapsedMs >= 0));
    }

    [Fact]
    public void CropBucket_補邊不改原像素且可裁回()
    {
        var src = new byte[] { 1, 2, 3, 4, 5, 6 };
        VzCropBucket.PadSize(3, 2, 4, out int pw, out int ph);
        Assert.Equal(4, pw);
        Assert.Equal(4, ph);
        var padded = VzCropBucket.Pad(src, 3, 2, 1, pw, ph);
        Assert.Equal(1, padded[0]);
        Assert.Equal(6, padded[1 * 4 + 2]);
        Assert.Equal(0, padded[3]);
        var scores = new float[2 * 4 * 4];
        scores[0] = 0.9f;
        scores[1 * 4 + 2] = 0.8f;
        var cropped = VzCropBucket.CropScores(scores, 2, 4, 4, 3, 2);
        Assert.Equal(0.9f, cropped[0]);
        Assert.Equal(0.8f, cropped[1 * 3 + 2]);
    }

    private sealed class CountingBackend : IVzInferenceBackend
    {
        public int Seg2Calls;
        public HashSet<string> SeenSizes { get; } = [];
        public string Segment(string config, byte[] images, int count, int width, int height, int channels, float[] p)
        {
            SeenSizes.Add(width + "x" + height + "x" + count);
            bool stage2 = config.Contains("seg2", StringComparison.OrdinalIgnoreCase) || config.Contains("stage2_", StringComparison.OrdinalIgnoreCase);
            if (stage2) Seg2Calls++;
            byte min = stage2 ? (byte)200 : (byte)100;
            FlowModelPipelineTestsFill(images, count, width * height, channels, min, p);
            return "{\"elapsedMs\":1,\"modelCacheHit\":true}";
        }
        public string Run(Kind kind, string config, byte[] image, int width, int height, int channels, float[]? map) =>
            "{\"elapsedMs\":1}";
        private static void FlowModelPipelineTestsFill(byte[] img, int count, int plane, int ch, byte min, float[] p)
        {
            for (int n = 0; n < count; n++)
                for (int i = 0; i < plane; i++)
                {
                    bool fg = img[(n * plane + i) * ch] >= min;
                    p[n * 2 * plane + i] = fg ? 0.1f : 0.9f;
                    p[n * 2 * plane + plane + i] = fg ? 0.9f : 0.1f;
                }
        }
    }

    /// <summary>每種尺寸第一次故意變慢，用來驗證預熱是否吃掉冷啟動。</summary>
    private sealed class SlowFirstBackend : IVzInferenceBackend
    {
        private readonly HashSet<string> _seen = [];
        public string Segment(string config, byte[] images, int count, int width, int height, int channels, float[] p)
        {
            string key = width + "x" + height + "x" + count;
            if (_seen.Add(key)) Thread.Sleep(25);
            int plane = width * height;
            for (int n = 0; n < count; n++)
                for (int i = 0; i < plane; i++)
                {
                    p[n * 2 * plane + i] = 0.1f;
                    p[n * 2 * plane + plane + i] = 0.9f;
                }
            return "{\"elapsedMs\":1,\"modelCacheHit\":true}";
        }
        public string Run(Kind kind, string config, byte[] image, int width, int height, int channels, float[]? map) => "{\"elapsedMs\":1}";
    }
}
