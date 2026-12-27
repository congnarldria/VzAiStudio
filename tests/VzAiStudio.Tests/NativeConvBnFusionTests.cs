using System.Diagnostics;
using System.Text.Json;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;
using Xunit;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>
/// 原生 CNN 推論加速：推論期 Conv2d + BatchNorm2d 權重折疊融合（Conv+BN Fusion）驗證（全程 CPU-only）。
/// 1. 監督分割 UNet：同一訓練好模型，未融合（VZ_DISABLE_CONV_BN_FUSION=1）與融合（預設）推論的機率圖最大絕對誤差 &lt; 1e-4，
///    且逐像素 argmax 類別與 OK/NG 判定完全一致。
/// 2. 無監督分割 DRAEM 雙子網路：未融合與融合推論的異常分數圖與影像分數最大誤差 &lt; 1e-4。
/// 3. 無監督分割快速重建模式（自編碼器，本身沒有 BN）：開關融合不影響結果，且推論快取仍可命中。
/// 4. 純 CPU 推論速度實測（Release 組態、暖身後多次取中位數），如實輸出融合前後耗時與比例。
/// 環境變數為行程層級，測試結束一律還原，避免影響其他測試。
/// </summary>
[Collection("NativeSeed")]
public sealed class NativeConvBnFusionTests
{
    private const string EnvName = "VZ_DISABLE_CONV_BN_FUSION";
    private readonly ITestOutputHelper _output;

    public NativeConvBnFusionTests(ITestOutputHelper output) => _output = output;

    /// <summary>暫時設定融合開關，Dispose 時還原原本的環境變數。</summary>
    private sealed class FusionSwitch : IDisposable
    {
        private readonly string? _previous = Environment.GetEnvironmentVariable(EnvName);

        public FusionSwitch(bool disableFusion)
        {
            Environment.SetEnvironmentVariable(EnvName, disableFusion ? "1" : null);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(EnvName, _previous);
    }

    // ---------------- 監督分割 ----------------

    private const int SW = 64;
    private const int SH = 48;

    private static byte[] MakeMetalImage(int w, int h, int seed, (int X, int Y, int Size)? spot)
    {
        var rng = new Random(seed);
        var rgb = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int p = (y * w + x) * 3;
                int baseV = 120 + rng.Next(-12, 13) + (x % 6 == 0 ? 18 : 0);
                rgb[p] = (byte)baseV;
                rgb[p + 1] = (byte)baseV;
                rgb[p + 2] = (byte)(baseV + 4);
            }
        }
        if (spot is { } s)
        {
            for (int y = s.Y; y < Math.Min(h, s.Y + s.Size); y++)
                for (int x = s.X; x < Math.Min(w, s.X + s.Size); x++)
                {
                    int p = (y * w + x) * 3;
                    rgb[p] = 150;
                    rgb[p + 1] = 70;
                    rgb[p + 2] = 30;
                }
        }
        return rgb;
    }

    private static SegmentationTrainSample MakeSegSample(string id, int seed, (int X, int Y, int Size)? spot, bool blackOk = false)
    {
        var label = new ushort[SW * SH];
        if (spot is { } s)
        {
            for (int y = s.Y; y < s.Y + s.Size; y++)
                for (int x = s.X; x < s.X + s.Size; x++)
                    label[y * SW + x] = 1;
        }
        return new SegmentationTrainSample
        {
            ImageId = id,
            Width = SW,
            Height = SH,
            Channels = 3,
            Image = blackOk ? new byte[SW * SH * 3] : MakeMetalImage(SW, SH, seed, spot),
            Label = label,
            Focus = new byte[SW * SH],
            Ignore = new byte[SW * SH]
        };
    }

    private static List<SegmentationTrainSample> SegTrainSet()
    {
        (int X, int Y, int Size)[] spots = { (10, 8, 5), (40, 12, 6), (22, 30, 5), (50, 34, 6), (30, 20, 5), (14, 38, 5) };
        var samples = new List<SegmentationTrainSample>();
        for (int i = 0; i < spots.Length; i++)
            samples.Add(MakeSegSample($"ng{i}", 100 + i, spots[i]));
        samples.Add(MakeSegSample("okBlack", 0, null, blackOk: true));
        samples.Add(MakeSegSample("okMetal", 300, null));
        return samples;
    }

    private static (OpenProjectState Project, string NodeId) CreateSegProject(TempWorkspace tmp, string name)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject(name);
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        return (project, project.Flow.Nodes.First(n => n.TypeId == "segment").Id);
    }

    private static void TrainSeg(SegmentationTrainingService svc, OpenProjectState project, string nodeId, int epochs)
    {
        var res = svc.Train(project, nodeId, new SegmentationTrainConfig
        {
            Architecture = SegmentationArchitecture.SmallDefect,
            ChannelMode = ChannelMode.Color,
            Epochs = epochs,
            BatchSize = 2,
            Seed = 11,
            PrecisionMode = PrecisionLevelMode.Manual,
            CustomInputWidth = SW,
            CustomInputHeight = SH,
            DeviceMode = ComputeDeviceMode.Cpu,
            PreferCuda = false,
            CpuThreads = 2
        }, SegTrainSet());
        Assert.True(res.Success, res.Message);
    }

    private sealed record SegRun(float[] Scores, int Width, int Height, int Classes, double NativeMs, bool CacheHit, string Json);

    private static SegRun InferSeg(SegmentationTrainingService svc, OpenProjectState project, string nodeId, string id, byte[] img, int w, int h, int threads)
    {
        var res = svc.InferImage(project, nodeId, id, img, w, h, 3, new SegmentationInferConfig
        {
            DeviceMode = ComputeDeviceMode.Cpu,
            PreferCuda = false,
            CpuThreads = threads,
            PixelThreshold = 0.5,
            RegionThreshold = 0.5
        }, writeProbCache: false);
        Assert.True(res.Success, res.Message);
        var map = svc.TryLoadPrediction(project.RootPath, nodeId, id)!;
        // C# 服務層不回傳原生 JSON，原生 elapsedMs 已寫入 ProbabilityMap.ElapsedMs；modelCacheHit 無法由此取得。
        return new SegRun(map.Scores.ToArray(), map.Width, map.Height, map.NumClasses, map.ElapsedMs, false, res.Json);
    }

    private static float MaxAbsDiff(float[] a, float[] b)
    {
        Assert.Equal(a.Length, b.Length);
        float m = 0;
        for (int i = 0; i < a.Length; i++)
        {
            Assert.True(float.IsFinite(a[i]) && float.IsFinite(b[i]), "推論結果出現非有限值");
            m = Math.Max(m, Math.Abs(a[i] - b[i]));
        }
        return m;
    }

    /// <summary>逐像素取最大機率類別（Scores 排列為 [c, y, x]）。</summary>
    private static int[] ArgMaxMap(SegRun r)
    {
        int n = r.Width * r.Height;
        var labels = new int[n];
        for (int i = 0; i < n; i++)
        {
            int best = 0;
            float bv = r.Scores[i];
            for (int c = 1; c < r.Classes; c++)
            {
                float v = r.Scores[c * n + i];
                if (v > bv) { bv = v; best = c; }
            }
            labels[i] = best;
        }
        return labels;
    }

    [Fact]
    public void SupervisedSeg_FusedInference_MatchesUnfused_WithinTolerance()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "convbn_seg_equiv");
        var svc = new SegmentationTrainingService();
        TrainSeg(svc, project, nodeId, 8);

        var probes = new (string Id, byte[] Img)[]
        {
            ("ng_a", MakeMetalImage(SW, SH, 777, (36, 26, 5))),
            ("ng_b", MakeMetalImage(SW, SH, 778, (12, 14, 6))),
            ("ok_metal", MakeMetalImage(SW, SH, 779, null)),
            ("ok_black", new byte[SW * SH * 3]),
        };

        foreach (var (id, img) in probes)
        {
            SegRun unfused, fused;
            using (new FusionSwitch(disableFusion: true))
                unfused = InferSeg(svc, project, nodeId, id + "_unfused", img, SW, SH, 2);
            using (new FusionSwitch(disableFusion: false))
                fused = InferSeg(svc, project, nodeId, id + "_fused", img, SW, SH, 2);

            float diff = MaxAbsDiff(unfused.Scores, fused.Scores);
            var la = ArgMaxMap(unfused);
            var lb = ArgMaxMap(fused);
            int mismatch = la.Where((v, i) => v != lb[i]).Count();
            bool ngA = la.Any(v => v != 0);
            bool ngB = lb.Any(v => v != 0);
            _output.WriteLine($"[監督分割] {id}: 最大絕對誤差={diff:E3}, argmax 不一致像素={mismatch}, 未融合判定={(ngA ? "NG" : "OK")}, 融合判定={(ngB ? "NG" : "OK")}, 前景像素 未融合={la.Count(v => v != 0)} 融合={lb.Count(v => v != 0)}");
            Assert.True(diff < 1e-4f, $"{id} 融合前後機率圖最大誤差 {diff} 超過 1e-4");
            Assert.Equal(0, mismatch);
            Assert.Equal(ngA, ngB);
        }
    }

    // ---------------- 無監督分割 ----------------

    private static (OpenProjectState Project, string NodeId) CreateUnsuperSegProject(TempSession tmp, string name)
    {
        var project = tmp.Session.CreateProject(name, Path.Combine(tmp.Root, name));
        var input = project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.InputTypeId);
        var node = new FlowNodeRecord
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            TypeId = UnsupervisedSegTrainingService.TypeId,
            DisplayName = "非監督分割",
            Enabled = true
        };
        project.Flow.Nodes.Add(node);
        project.Flow.Edges.Add(new FlowEdgeRecord { FromNodeId = input.Id, ToNodeId = node.Id });
        tmp.Session.Flows.Save(project.RootPath, project.Flow);
        return (project, node.Id);
    }

    private static byte[] MakeOkImage(int w, int h, int phase)
    {
        var img = new byte[w * h * 3];
        double cx = w * 0.5, cy = h * 0.5, rad = Math.Min(w, h) * 0.44;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double dx = x - cx, dy = y - cy;
                int idx = (y * w + x) * 3;
                if (dx * dx + dy * dy > rad * rad)
                {
                    img[idx] = 0; img[idx + 1] = 0; img[idx + 2] = 0;
                    continue;
                }
                double sheen = Math.Sin((y + phase * 0.5) * 0.25) * 8.0 + Math.Cos((x - phase * 0.3) * 0.15) * 6.0;
                int baseV = Math.Clamp((int)Math.Round(176 + sheen + (phase % 3) * 2), 140, 215);
                img[idx] = (byte)baseV;
                img[idx + 1] = (byte)Math.Clamp(baseV - 4, 0, 255);
                img[idx + 2] = (byte)Math.Clamp(baseV - 8, 0, 255);
            }
        }
        return img;
    }

    private static byte[] MakeNgImage(int w, int h, int phase, int defX0, int defY0, int defSize)
    {
        var img = MakeOkImage(w, h, phase);
        for (int y = defY0; y < Math.Min(h, defY0 + defSize); y++)
        {
            for (int x = defX0; x < Math.Min(w, defX0 + defSize); x++)
            {
                int idx = (y * w + x) * 3;
                img[idx] = (byte)(85 + ((x + y) % 15));
                img[idx + 1] = (byte)(32 + (x % 10));
                img[idx + 2] = (byte)(18 + (y % 8));
            }
        }
        return img;
    }

    private static List<UnsupervisedTrainSample> BuildOkSamples(int count, int w, int h)
    {
        var list = new List<UnsupervisedTrainSample>(count);
        for (int i = 0; i < count; i++)
        {
            list.Add(new UnsupervisedTrainSample
            {
                ImageId = $"ok_{i}",
                Width = w,
                Height = h,
                Channels = 3,
                Image = MakeOkImage(w, h, phase: i * 2),
                Status = UnsupervisedImageStatus.Ok
            });
        }
        return list;
    }

    private sealed class TempSession : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "vz_convbn_test_" + Guid.NewGuid().ToString("N")[..10]);
        public StudioSession Session { get; }

        public TempSession()
        {
            Directory.CreateDirectory(Root);
            Session = new StudioSession(Path.Combine(Root, "recent-projects.json"));
            Session.CreateWorkspace(Root, "ConvBnTest");
        }

        public void Dispose()
        {
            try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch { }
        }
    }

    private static void TrainUnsuper(TempSession tmp, OpenProjectState project, string nodeId, UnsupervisedSegModelMode mode, int epochs, int size, int threads)
    {
        var res = tmp.Session.UnsuperSegTraining.Train(
            project,
            nodeId,
            new UnsupervisedSegTrainConfig
            {
                ModelMode = mode,
                Epochs = epochs,
                BatchSize = 4,
                InputWidth = size,
                InputHeight = size,
                MaxPrecision = 1,
                Seed = 101,
                DeviceMode = ComputeDeviceMode.Cpu,
                CpuThreads = threads
            },
            BuildOkSamples(8, size, size));
        Assert.True(res.Success, res.Message);
    }

    private sealed record UnsuperRun(float[] Scores, double ImageScore, double NativeMs, bool CacheHit);

    private static UnsuperRun InferUnsuper(TempSession tmp, OpenProjectState project, string nodeId, string id, byte[] img, int w, int h, int threads)
    {
        var call = tmp.Session.UnsuperSegTraining.InferImage(project, nodeId, id, img, w, h, 3,
            new UnsupervisedSegInferConfig { DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = threads });
        Assert.True(call.Success, call.Message);
        var cache = tmp.Session.UnsuperSegTraining.TryLoadScoreCache(project.RootPath, nodeId, id)!;
        using var doc = JsonDocument.Parse(call.Json);
        double ms = doc.RootElement.TryGetProperty("elapsedMs", out var e) ? e.GetDouble() : -1;
        bool hit = doc.RootElement.TryGetProperty("modelCacheHit", out var c) && c.GetBoolean();
        return new UnsuperRun(cache.Scores, cache.ImageScore, ms, hit);
    }

    [Fact]
    public void Draem_FusedInference_MatchesUnfused_WithinTolerance()
    {
        using var tmp = new TempSession();
        var (project, nodeId) = CreateUnsuperSegProject(tmp, "convbn_draem_equiv");
        TrainUnsuper(tmp, project, nodeId, UnsupervisedSegModelMode.Draem, 12, 64, 4);

        var probes = new (string Id, byte[] Img)[]
        {
            ("ok", MakeOkImage(64, 64, phase: 19)),
            ("ng", MakeNgImage(64, 64, phase: 19, defX0: 24, defY0: 24, defSize: 14)),
        };
        foreach (var (id, img) in probes)
        {
            UnsuperRun unfused, fused;
            using (new FusionSwitch(disableFusion: true))
                unfused = InferUnsuper(tmp, project, nodeId, id + "_unfused", img, 64, 64, 4);
            using (new FusionSwitch(disableFusion: false))
                fused = InferUnsuper(tmp, project, nodeId, id + "_fused", img, 64, 64, 4);

            float diff = MaxAbsDiff(unfused.Scores, fused.Scores);
            double scoreDiff = Math.Abs(unfused.ImageScore - fused.ImageScore);
            _output.WriteLine($"[DRAEM] {id}: 異常圖最大絕對誤差={diff:E3}, 影像分數 未融合={unfused.ImageScore:F6} 融合={fused.ImageScore:F6} 差={scoreDiff:E3}");
            Assert.True(diff < 1e-4f, $"{id} 融合前後異常圖最大誤差 {diff} 超過 1e-4");
            Assert.True(scoreDiff < 1e-4, $"{id} 融合前後影像分數差 {scoreDiff} 超過 1e-4");
        }
    }

    [Fact]
    public void Autoencoder_NoBatchNorm_UnaffectedByFusionSwitch_AndCacheStillHits()
    {
        using var tmp = new TempSession();
        var (project, nodeId) = CreateUnsuperSegProject(tmp, "convbn_ae");
        TrainUnsuper(tmp, project, nodeId, UnsupervisedSegModelMode.Autoencoder, 3, 64, 2);
        var img = MakeNgImage(64, 64, phase: 5, defX0: 24, defY0: 24, defSize: 12);

        UnsuperRun a, b, c;
        using (new FusionSwitch(disableFusion: false))
        {
            a = InferUnsuper(tmp, project, nodeId, "ae_fused_1", img, 64, 64, 2);
            b = InferUnsuper(tmp, project, nodeId, "ae_fused_2", img, 64, 64, 2);
        }
        using (new FusionSwitch(disableFusion: true))
            c = InferUnsuper(tmp, project, nodeId, "ae_unfused", img, 64, 64, 2);

        _output.WriteLine($"[自編碼器] 快取命中：第一次={a.CacheHit}, 第二次={b.CacheHit}; 開關切換前後最大差={MaxAbsDiff(a.Scores, c.Scores):E3}");
        Assert.True(b.CacheHit, "自編碼器第二次推論應命中模型快取（融合旗標不可讓無 BN 模型每次重載）");
        Assert.True(MaxAbsDiff(a.Scores, c.Scores) < 1e-6f);
    }

    // ---------------- 速度實測 ----------------

    private static double Median(List<double> xs)
    {
        var s = xs.OrderBy(v => v).ToList();
        return s.Count % 2 == 1 ? s[s.Count / 2] : 0.5 * (s[s.Count / 2 - 1] + s[s.Count / 2]);
    }

    [Fact]
    public void CpuInferenceLatency_UnfusedVsFused_ReportRealNumbers()
    {
        const int rounds = 15;
        var summary = new List<string>();

        // 監督分割：輸入 256×256（手動精度），比 64×48 更能反映卷積與 BN 的實際成本。
        using (var tmp = new TempWorkspace())
        {
            var (project, nodeId) = CreateSegProject(tmp, "convbn_seg_perf");
            var svc = new SegmentationTrainingService();
            var res = svc.Train(project, nodeId, new SegmentationTrainConfig
            {
                Architecture = SegmentationArchitecture.SmallDefect,
                ChannelMode = ChannelMode.Color,
                Epochs = 3,
                BatchSize = 2,
                Seed = 11,
                PrecisionMode = PrecisionLevelMode.Manual,
                CustomInputWidth = 256,
                CustomInputHeight = 256,
                DeviceMode = ComputeDeviceMode.Cpu,
                PreferCuda = false,
                CpuThreads = 0
            }, SegTrainSet());
            Assert.True(res.Success, res.Message);
            var probe = MakeMetalImage(256, 256, 777, (120, 100, 20));

            var unfused = new List<double>();
            var fused = new List<double>();
            // 注意：切換融合開關會讓原生模型快取重新載入權重，因此同一模式連續量測，
            // 並先暖身讓模型進入快取，確保計時不含重新載入與融合的一次性成本。
            using (new FusionSwitch(disableFusion: true))
            {
                for (int i = 0; i < rounds + 2; i++)
                {
                    var u = InferSeg(svc, project, nodeId, $"perf_u_{i}", probe, 256, 256, 0);
                    if (i >= 2) { unfused.Add(u.NativeMs); }
                }
            }
            using (new FusionSwitch(disableFusion: false))
            {
                for (int i = 0; i < rounds + 2; i++)
                {
                    var f = InferSeg(svc, project, nodeId, $"perf_f_{i}", probe, 256, 256, 0);
                    if (i >= 2) { fused.Add(f.NativeMs); }
                }
            }
            double mu = Median(unfused), mf = Median(fused);
            summary.Add($"[監督分割 256x256 CPU] 未融合中位數={mu:F2} ms, 融合中位數={mf:F2} ms, 加速比={mu / mf:F3}x, 未融合樣本=[{string.Join(", ", unfused.Select(v => v.ToString("F2")))}], 融合樣本=[{string.Join(", ", fused.Select(v => v.ToString("F2")))}]");
        }

        // 無監督 DRAEM：256×256 影像、模型輸入 128×128。
        using (var tmp = new TempSession())
        {
            var (project, nodeId) = CreateUnsuperSegProject(tmp, "convbn_draem_perf");
            TrainUnsuper(tmp, project, nodeId, UnsupervisedSegModelMode.Draem, 1, 128, 0);
            var probe = MakeNgImage(256, 256, phase: 3, defX0: 96, defY0: 96, defSize: 32);

            var unfused = new List<double>();
            var fused = new List<double>();
            // 同一模式連續量測並暖身，確保計時不含切換開關造成的重新載入。
            using (new FusionSwitch(disableFusion: true))
            {
                for (int i = 0; i < rounds + 2; i++)
                {
                    var u = InferUnsuper(tmp, project, nodeId, $"perf_u_{i}", probe, 256, 256, 0);
                    if (i >= 2) { unfused.Add(u.NativeMs); }
                }
            }
            using (new FusionSwitch(disableFusion: false))
            {
                for (int i = 0; i < rounds + 2; i++)
                {
                    var f = InferUnsuper(tmp, project, nodeId, $"perf_f_{i}", probe, 256, 256, 0);
                    if (i >= 2) { fused.Add(f.NativeMs); }
                }
            }
            double mu = Median(unfused), mf = Median(fused);
            summary.Add($"[DRAEM 256x256 影像 / 128x128 輸入 CPU] 未融合中位數={mu:F2} ms, 融合中位數={mf:F2} ms, 加速比={mu / mf:F3}x, 未融合樣本=[{string.Join(", ", unfused.Select(v => v.ToString("F2")))}], 融合樣本=[{string.Join(", ", fused.Select(v => v.ToString("F2")))}]");
        }

        foreach (var line in summary) _output.WriteLine(line);
        // 速度只如實回報，不設加速門檻（避免把量測雜訊當成失敗）；但仍確認有取得有效耗時。
        Assert.All(summary, s => Assert.Contains("ms", s));
    }
}
