using System.Diagnostics;
using System.Text;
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

namespace VzAiStudio.HeadlessTests;

/// <summary>流程形狀。</summary>
public enum FlowShape
{
    /// <summary>輸入 → 分割 → 綜合判定。</summary>
    Single,
    /// <summary>輸入 → 分割1（定位）→ 動態裁切 → 分割2（缺陷）→ 綜合判定。</summary>
    TwoStage,
    /// <summary>舊式兩段工程：前後段各用不同影像，視圖轉換不啟用動態裁切，分割2 直接看整張圖。</summary>
    LegacyTwoStage
}

/// <summary>
/// 內建合成工程：產生影像、用原生引擎在 CPU 訓練小模型，再組成單段或兩段流程。
/// 影像全部由程式畫出，不含客戶影像；權重只放在暫存資料夾。
/// </summary>
internal sealed class SyntheticFlow : IDisposable
{
    private static readonly Dictionary<ChannelMode, string> Trained = [];
    private static readonly object TrainGate = new();

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "VzParity", Guid.NewGuid().ToString("N"));
    public StudioSession Session { get; }
    public OpenProjectState Project { get; }
    public string ImageDir => Path.Combine(Root, "待測影像");
    public string ModelPath => Path.Combine(Root, "流程.vzmodel");
    public string OutDir => Path.Combine(Root, "比對輸出");
    public bool Color { get; }

    private SyntheticFlow(bool color)
    {
        Color = color;
        Directory.CreateDirectory(ImageDir);
        Session = new StudioSession(Path.Combine(Root, "_settings"));
        Session.CreateWorkspace(Path.Combine(Root, "ws"), "比對工作區");
        Project = Session.CreateProject("合成工程");
        Project.Flow = FlowGraph.CreateDefault();
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 清不掉暫存檔不影響判定。 */ }
    }

    /// <summary>原生 DLL 所在目錄；沒有含 LibTorch 的原生引擎時回傳 null。</summary>
    public static string? NativeDir { get; } = FindNative();

    /// <summary>找不到含 LibTorch 的原生引擎時失敗，避免測試靜默當成通過。</summary>
    public static void RequireNative()
    {
        Assert.False(NativeDir is null, "找不到含 LibTorch 的 VzAiStudio.Native。請先建置原生引擎並複製到測試輸出目錄。");
    }

    private static string? FindNative()
    {
        // 優先使用測試輸出目錄裡剛複製的 DLL，避免搜尋到 PATH 或舊的 vz-native-build。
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

    public static SyntheticFlow Create(bool color, FlowShape shape)
    {
        var flow = new SyntheticFlow(color);
        string? from = flow.Project.Flow.Nodes[0].Id;
        if (shape == FlowShape.Single)
        {
            flow.Add("seg2", "segment", "缺陷分割", from);
        }
        else
        {
            flow.Add("seg1", "segment", "分割1", from);
            flow.Add("vc2", "view-converter", "視圖轉換", "seg1");
            flow.Add("seg2", "segment", "分割2", "vc2");
        }
        flow.Add("judge", "integration", "綜合判定", "seg2");
        flow.InstallModels(shape);
        flow.PinInferCpu();
        flow.Session.SaveActiveProjectFlow();

        if (shape == FlowShape.TwoStage)
        {
            var doc = flow.Session.ViewConverters.PeekOrDefault(flow.Project.RootPath, "vc2");
            doc.DynamicCrop.Enabled = true;
            doc.DynamicCrop.Padding = 6;
            doc.DynamicCrop.MinComponentArea = 200;
            flow.Session.ViewConverters.Save(flow.Project.RootPath, doc);
        }
        if (shape == FlowShape.LegacyTwoStage)
        {
            flow.Session.Training.SaveSplit(flow.Project.RootPath, new DatasetSplitDocument { NodeId = "seg1", TrainImageIds = ["整圖"] });
            flow.Session.Training.SaveSplit(flow.Project.RootPath, new DatasetSplitDocument { NodeId = "seg2", TrainImageIds = ["裁切圖"] });
        }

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

    private void InstallModels(FlowShape shape)
    {
        string source = TrainOnce(Color ? ChannelMode.Color : ChannelMode.Grayscale);
        foreach (var id in shape == FlowShape.Single ? new[] { "seg2" } : ["seg1", "seg2"])
        {
            string dest = SegmentationTrainingService.NodeDir(Project.RootPath, id);
            Directory.CreateDirectory(dest);
            foreach (var file in Directory.GetFiles(Path.Combine(source, id)))
                File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), true);
        }
        SetClasses("seg2", "亮點", "暗點");
        if (shape != FlowShape.Single) SetClasses("seg1", "工件");
    }

    private void SetClasses(string nodeId, params string[] names)
    {
        var doc = Session.Segmentations.LoadOrCreate(Project, nodeId);
        doc.Palette.Classes = names.Select((n, i) => new LabelClass { Id = (byte)(i + 1), Name = n }).ToList();
        Session.Segmentations.SaveDocument(Project.RootPath, doc);
    }

    /// <summary>每種通道只訓練一次，回傳含 seg1、seg2 模型檔的資料夾。</summary>
    private static string TrainOnce(ChannelMode mode)
    {
        lock (TrainGate)
        {
            if (Trained.TryGetValue(mode, out var ready)) return ready;
            bool color = mode == ChannelMode.Color;
            using var tmp = new SyntheticFlow(color);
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

            string keep = Path.Combine(Path.GetTempPath(), "VzParity", $"weights-{mode}-{Environment.ProcessId}");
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

    /// <summary>把合成影像寫成 BMP（灰階 8 位元、彩色 24 位元，列寬依規格補位）。</summary>
    public void WriteImage(string name, int width, int height, int seed, bool? color = null)
    {
        bool asColor = color ?? Color;
        var s = Scene.Draw(width, height, asColor, seed);
        string path = Path.Combine(ImageDir, name);
        if (asColor) VisionBmpCodec.Write(path, new RgbImageBuffer(width, height, s.Pixels, false));
        else GrayBmpCodec.Write(path, width, height, s.Pixels);
    }

    public void SaveInfer(string nodeId, Action<SegmentationInferConfig> edit)
    {
        var infer = Session.Training.LoadThresholdsOrDefault(Project.RootPath, nodeId);
        edit(infer);
        Session.Training.SaveThresholds(Project.RootPath, nodeId, infer);
    }

    /// <summary>以獨立行程執行 FlowCli，與現場命令列完全相同。</summary>
    public static (int ExitCode, string Output) RunCli(params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "VzAiStudio.FlowCli.dll"));
        foreach (var a in args) start.ArgumentList.Add(a);
        if (NativeDir is not null) { start.ArgumentList.Add("--native"); start.ArgumentList.Add(NativeDir); }
        using var p = Process.Start(start)!;
        var err = p.StandardError.ReadToEndAsync();
        string text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, text + err.Result);
    }

    public (int ExitCode, string Output) ExportCli() => RunCli("export-flow", "--project", Project.RootPath, "--out", ModelPath, "--eval");

    public (int ExitCode, string Output) CompareCli(string device = "cpu") =>
        RunCli("compare", "--project", Project.RootPath, "--images", ImageDir, "--model", ModelPath, "--out", OutDir, "--device", device);

    /// <summary>把各分割節點的推論裝置固定為 CPU、單執行緒，避免 Auto 在有 GPU 時改走 CUDA。</summary>
    public void PinInferCpu()
    {
        foreach (var id in new[] { "seg1", "seg2" })
        {
            if (!Project.Flow.Nodes.Any(n => n.Id == id)) continue;
            SaveInfer(id, infer =>
            {
                infer.DeviceMode = ComputeDeviceMode.Cpu;
                infer.PreferCuda = false;
                infer.CpuThreads = 1;
            });
        }
    }

    /// <summary>合成場景：暗背景上有三個工件，其中兩個帶亮點或暗點。</summary>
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
            // R 與 B 刻意相差很大，通道順序弄反時結果會明顯不同。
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
