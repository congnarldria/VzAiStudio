using VzAiStudio.Core.Deployment;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Tooling;
using VzAiStudio.Core.Training;
using VzAiStudio.Runtime;
using Xunit;

namespace VzAiStudio.SdkSample.Tests;

/// <summary>
/// 測試用合成工程：程式畫圖、CPU 訓練小模型、匯出 .vzmodel。
/// 不含客戶影像；權重只放暫存資料夾。
/// </summary>
internal sealed class SyntheticSampleFlow : IDisposable
{
    private static readonly Dictionary<ChannelMode, string> Trained = [];
    private static readonly object TrainGate = new();

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "VzSdkSample", Guid.NewGuid().ToString("N"));
    public StudioSession Session { get; }
    public OpenProjectState Project { get; }
    public string ImageDir => Path.Combine(Root, "images");
    public string ModelPath { get; private set; } = "";
    public bool Color { get; }

    private SyntheticSampleFlow(bool color)
    {
        Color = color;
        Directory.CreateDirectory(ImageDir);
        Session = new StudioSession(Path.Combine(Root, "_settings"));
        Session.CreateWorkspace(Path.Combine(Root, "ws"), "sdk-sample");
        Project = Session.CreateProject("synthetic");
        Project.Flow = FlowGraph.CreateDefault();
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static string? NativeDir { get; } = FindNative();

    public static void RequireNative()
    {
        Assert.False(NativeDir is null, "找不到含 LibTorch 的 VzAiStudio.Native。");
    }

    private static string? FindNative()
    {
        var ordered = new List<string>();
        string local = Path.Combine(AppContext.BaseDirectory, "VzAiStudio.Native.dll");
        if (File.Exists(local)) ordered.Add(local);
        foreach (var path in NativeSegmentationBridge.CandidateNativePaths())
        {
            if (!ordered.Contains(path, StringComparer.OrdinalIgnoreCase))
                ordered.Add(path);
        }
        foreach (var path in ordered)
        {
            if (!File.Exists(path)) continue;
            string dir = Path.GetDirectoryName(path)!;
            NativeSegmentationBridge.PreferredNativeDirectory = dir;
            VzNativeBridge.PreferredNativeDirectory = dir;
            return new NativeSegmentationBridge().Probe().HasLibTorch ? dir : null;
        }
        return null;
    }

    public static SyntheticSampleFlow Create(bool color)
    {
        var flow = new SyntheticSampleFlow(color);
        string? from = flow.Project.Flow.Nodes[0].Id;
        flow.Add("seg1", "segment", "分割1", from);
        flow.Add("vc2", "view-converter", "視圖轉換", "seg1");
        flow.Add("seg2", "segment", "分割2", "vc2");
        flow.Add("judge", "integration", "綜合判定", "seg2");
        flow.InstallModels();
        flow.PinInferCpu();
        flow.Session.SaveActiveProjectFlow();

        var doc = flow.Session.ViewConverters.PeekOrDefault(flow.Project.RootPath, "vc2");
        doc.DynamicCrop.Enabled = true;
        doc.DynamicCrop.Padding = 6;
        doc.DynamicCrop.MinComponentArea = 200;
        flow.Session.ViewConverters.Save(flow.Project.RootPath, doc);

        var rules = flow.Session.Judgments.LoadOrCreate(flow.Project, "judge");
        rules.Classes[0].Conditions = [new JudgmentCondition { ModuleNodeId = "seg2", Count = new JudgmentNumericRange { Enabled = true, Op = JudgmentCompareOp.GreaterOrEqual, Min = 1 } }];
        flow.Session.Judgments.Save(flow.Project.RootPath, rules);
        return flow;
    }

    private void Add(string id, string type, string name, string from)
    {
        Project.Flow.Nodes.Add(new FlowNodeRecord { Id = id, TypeId = type, DisplayName = name });
        Project.Flow.Edges.Add(new FlowEdgeRecord { Id = "e" + id, FromNodeId = from, ToNodeId = id });
    }

    private void InstallModels()
    {
        string source = TrainOnce(Color ? ChannelMode.Color : ChannelMode.Grayscale);
        foreach (var id in new[] { "seg1", "seg2" })
        {
            string dest = SegmentationTrainingService.NodeDir(Project.RootPath, id);
            Directory.CreateDirectory(dest);
            foreach (var file in Directory.GetFiles(Path.Combine(source, id)))
                File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), true);
        }
        SetClasses("seg2", "亮點", "暗點");
        SetClasses("seg1", "工件");
    }

    private void SetClasses(string nodeId, params string[] names)
    {
        var doc = Session.Segmentations.LoadOrCreate(Project, nodeId);
        doc.Palette.Classes = names.Select((n, i) => new LabelClass { Id = (byte)(i + 1), Name = n }).ToList();
        Session.Segmentations.SaveDocument(Project.RootPath, doc);
    }

    private static string TrainOnce(ChannelMode mode)
    {
        lock (TrainGate)
        {
            if (Trained.TryGetValue(mode, out var ready)) return ready;
            bool color = mode == ChannelMode.Color;
            using var tmp = new SyntheticSampleFlow(color);
            string input = tmp.Project.Flow.Nodes[0].Id;
            tmp.Add("seg1", "segment", "分割1", input);
            tmp.Add("seg2", "segment", "分割2", input);
            tmp.Session.SaveActiveProjectFlow();
            tmp.SetClasses("seg1", "工件");
            tmp.SetClasses("seg2", "亮點", "暗點");

            var whole = new List<SegmentationTrainSample>();
            var crops = new List<SegmentationTrainSample>();
            for (int i = 0; i < 6; i++)
            {
                var s = Scene.Draw(320, 240, color, i);
                whole.Add(s.Sample("w" + i, s.PartLabel, 0, 0, s.Width, s.Height));
                foreach (var p in s.Parts)
                    crops.Add(s.Sample($"c{i}-{p.X}", s.DefectLabel, p.X - 4, p.Y - 4, p.W + 8, p.H + 8));
                crops.Add(s.Sample("full" + i, s.DefectLabel, 0, 0, s.Width, s.Height));
            }
            tmp.Train("seg1", mode, whole, 25);
            tmp.Train("seg2", mode, crops, 30);

            string keep = Path.Combine(Path.GetTempPath(), "VzSdkSample", $"weights-{mode}-{Environment.ProcessId}");
            foreach (var id in new[] { "seg1", "seg2" })
            {
                Directory.CreateDirectory(Path.Combine(keep, id));
                foreach (var file in Directory.GetFiles(SegmentationTrainingService.NodeDir(tmp.Project.RootPath, id)))
                    File.Copy(file, Path.Combine(keep, id, Path.GetFileName(file)), true);
            }
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(keep, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } };
            return Trained[mode] = keep;
        }
    }

    private void Train(string nodeId, ChannelMode mode, List<SegmentationTrainSample> samples, int epochs)
    {
        var call = Session.Training.Train(Project, nodeId, new SegmentationTrainConfig
        {
            ChannelMode = mode, Epochs = epochs, BatchSize = 4, Seed = 2026, LearningRate = 0.004,
            PrecisionMode = PrecisionLevelMode.Manual, CustomInputWidth = 96, CustomInputHeight = 96,
            DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 4
        }, samples);
        if (!call.Success) throw new InvalidOperationException($"合成模型 {nodeId} 訓練失敗：{call.Message}");
    }

    public void WriteImage(string name, int width, int height, int seed, bool? color = null)
    {
        bool asColor = color ?? Color;
        var s = Scene.Draw(width, height, asColor, seed);
        string path = Path.Combine(ImageDir, name);
        if (asColor) VisionBmpCodec.Write(path, new RgbImageBuffer(width, height, s.Pixels, false));
        else GrayBmpCodec.Write(path, width, height, s.Pixels);
    }

    public void Export()
    {
        string dest = Path.Combine(Root, "flow.vzmodel");
        var plan = VzFlowModelExporter.Export(Project, dest, allowEvaluationOnly: true);
        if (!string.IsNullOrWhiteSpace(plan.Error))
            throw new InvalidOperationException("匯出失敗：" + plan.Error);
        ModelPath = string.IsNullOrWhiteSpace(plan.OutputPath) ? dest : plan.OutputPath;
        Assert.True(File.Exists(ModelPath), "匯出後找不到 .vzmodel。");
    }

    public void PinInferCpu()
    {
        foreach (var id in new[] { "seg1", "seg2" })
        {
            var infer = Session.Training.LoadThresholdsOrDefault(Project.RootPath, id);
            infer.DeviceMode = ComputeDeviceMode.Cpu;
            infer.PreferCuda = false;
            infer.CpuThreads = 1;
            Session.Training.SaveThresholds(Project.RootPath, id, infer);
        }
    }

    internal sealed class Scene
    {
        public int Width, Height, Channels;
        public byte[] Pixels = [];
        public ushort[] PartLabel = [], DefectLabel = [];
        public List<(int X, int Y, int W, int H)> Parts = [];

        public static Scene Draw(int w, int h, bool color, int seed)
        {
            int ch = color ? 3 : 1;
            var s = new Scene { Width = w, Height = h, Channels = ch, Pixels = new byte[w * h * ch], PartLabel = new ushort[w * h], DefectLabel = new ushort[w * h] };
            var rnd = new Random(seed * 7919 + 17);
            byte[] back = [20, 30, 60], part = [90, 130, 160], bright = [250, 235, 215], dark = [150, 20, 5];
            byte[] backG = [30], partG = [130], brightG = [245], darkG = [5];
            s.Fill(0, 0, w, h, color ? back : backG, null, 0);
            for (int i = 0; i < 3; i++)
            {
                int pw = w * (18 + rnd.Next(6)) / 100, ph = h * (26 + rnd.Next(10)) / 100;
                int x = w * (6 + i * 32) / 100 + rnd.Next(Math.Max(1, w * 5 / 100)), y = h * 10 / 100 + rnd.Next(h * 45 / 100);
                s.Parts.Add((x, y, pw, ph));
                s.Fill(x, y, pw, ph, color ? part : partG, s.PartLabel, 1);
                if (i == seed % 3) continue;
                int dw = pw * 30 / 100, dh = ph * 28 / 100;
                s.Fill(x + pw / 8, y + ph / 6, dw, dh, color ? bright : brightG, s.DefectLabel, 1);
                s.Fill(x + pw * 55 / 100, y + ph * 55 / 100, dw, dh, color ? dark : darkG, s.DefectLabel, 2);
            }
            for (int i = 0; i < s.Pixels.Length; i++) s.Pixels[i] = (byte)Math.Clamp(s.Pixels[i] + rnd.Next(-4, 5), 0, 255);
            return s;
        }

        private void Fill(int x, int y, int w, int h, byte[] v, ushort[]? label, ushort id)
        {
            for (int j = y; j < Math.Min(Height, y + h); j++)
                for (int i = x; i < Math.Min(Width, x + w); i++)
                {
                    for (int c = 0; c < Channels; c++) Pixels[(j * Width + i) * Channels + c] = v[c];
                    if (label is not null) label[j * Width + i] = id;
                }
        }

        public SegmentationTrainSample Sample(string id, ushort[] label, int x, int y, int w, int h)
        {
            x = Math.Max(0, x); y = Math.Max(0, y); w = Math.Min(w, Width - x); h = Math.Min(h, Height - y);
            var img = new byte[w * h * Channels];
            var lab = new ushort[w * h];
            for (int j = 0; j < h; j++)
            {
                Buffer.BlockCopy(Pixels, ((y + j) * Width + x) * Channels, img, j * w * Channels, w * Channels);
                Array.Copy(label, (y + j) * Width + x, lab, j * w, w);
            }
            return new SegmentationTrainSample { ImageId = id, Width = w, Height = h, Channels = Channels, Image = img, Label = lab, Focus = new byte[w * h], Ignore = new byte[w * h] };
        }
    }
}
