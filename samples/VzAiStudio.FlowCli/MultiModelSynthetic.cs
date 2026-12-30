using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Tooling;
using VzAiStudio.Core.Training;

namespace VzAiStudio.FlowCli;

/// <summary>在輸出資料夾產生測試用兩段流程小模型與合成圖，不含客戶影像或權重。</summary>
internal static class MultiModelSynthetic
{
    public static void Prepare(StressOptions opt)
    {
        if (string.IsNullOrWhiteSpace(opt.OutDir))
            throw new InvalidOperationException("--synthetic 需要 --out。");
        string root = Path.Combine(opt.OutDir, "synthetic");
        Directory.CreateDirectory(root);

        string grayProj = Path.Combine(root, "gray-project");
        string colorProj = Path.Combine(root, "color-project");
        string grayImg = Path.Combine(root, "gray-images");
        string colorImg = Path.Combine(root, "color-images");
        string grayModel = Path.Combine(root, "gray.vzmodel");
        string colorModel = Path.Combine(root, "color.vzmodel");

        if (!File.Exists(grayModel) || !File.Exists(colorModel))
        {
            Console.WriteLine("正在訓練測試用小模型（灰階 1ch 與彩色 3ch）…");
            BuildProject(grayProj, color: false, grayModel);
            BuildProject(colorProj, color: true, colorModel);
        }

        WriteImages(grayImg, color: false);
        WriteImages(colorImg, color: true);

        if (opt.Slots.Count == 0)
        {
            opt.Slots.Add(new StressSlot { Name = "GrayTwoStage", ModelPath = grayModel, ImageDir = grayImg });
            opt.Slots.Add(new StressSlot { Name = "ColorTwoStage", ModelPath = colorModel, ImageDir = colorImg });
        }
        Console.WriteLine("合成模型：" + grayModel);
        Console.WriteLine("合成模型：" + colorModel);
    }

    private static void BuildProject(string projectRoot, bool color, string modelPath)
    {
        if (Directory.Exists(projectRoot))
            Directory.Delete(projectRoot, true);
        var session = new StudioSession(Path.Combine(projectRoot, "_settings"));
        session.CreateWorkspace(Path.Combine(projectRoot, "ws"), "合成工作區");
        var project = session.CreateProject("合成工程");
        project.Flow = FlowGraph.CreateDefault();
        string? from = project.Flow.Nodes[0].Id;
        Add(project, "seg1", "segment", "分割1", from);
        Add(project, "vc2", "view-converter", "視圖轉換", "seg1");
        Add(project, "seg2", "segment", "分割2", "vc2");
        Add(project, "judge", "integration", "綜合判定", "seg2");
        session.SaveActiveProjectFlow();

        var doc = session.ViewConverters.PeekOrDefault(project.RootPath, "vc2");
        doc.DynamicCrop.Enabled = true;
        doc.DynamicCrop.Padding = 6;
        doc.DynamicCrop.MinComponentArea = 80;
        session.ViewConverters.Save(project.RootPath, doc);

        SetClasses(session, project, "seg1", "工件");
        SetClasses(session, project, "seg2", "亮點", "暗點");
        PinCpu(session, project);

        var whole = new List<SegmentationTrainSample>();
        var crops = new List<SegmentationTrainSample>();
        var mode = color ? ChannelMode.Color : ChannelMode.Grayscale;
        for (int i = 0; i < 6; i++)
        {
            var s = Draw(160, 120, color, i);
            whole.Add(Sample(s, "w" + i, s.PartLabel, 0, 0, s.Width, s.Height));
            foreach (var p in s.Parts)
                crops.Add(Sample(s, $"c{i}-{p.X}", s.DefectLabel, p.X - 2, p.Y - 2, p.W + 4, p.H + 4));
            crops.Add(Sample(s, "full" + i, s.DefectLabel, 0, 0, s.Width, s.Height));
        }
        Train(session, project, "seg1", mode, whole, 12);
        Train(session, project, "seg2", mode, crops, 14);

        var rules = session.Judgments.LoadOrCreate(project, "judge");
        rules.Classes[0].Conditions = [new JudgmentCondition { ModuleNodeId = "seg2", Count = new JudgmentNumericRange { Enabled = true, Op = JudgmentCompareOp.GreaterOrEqual, Min = 1 } }];
        session.Judgments.Save(project.RootPath, rules);

        var plan = VzAiStudio.Core.Deployment.VzFlowModelExporter.Inspect(project);
        if (!plan.CanExport)
            throw new InvalidOperationException(plan.Error ?? "合成工程無法匯出。");
        VzAiStudio.Core.Deployment.VzFlowModelExporter.Export(project, modelPath, null, default, allowEvaluationOnly: true);
    }

    private static void WriteImages(string dir, bool color)
    {
        Directory.CreateDirectory(dir);
        int[][] sizes = color
            ? [[168, 124], [176, 130], [184, 136], [192, 142]]
            : [[162, 118], [170, 126], [178, 132], [186, 140]];
        for (int i = 0; i < sizes.Length; i++)
        {
            var s = Draw(sizes[i][0], sizes[i][1], color, i + 3);
            string path = Path.Combine(dir, "img" + i + ".bmp");
            if (color) VisionBmpCodec.Write(path, new RgbImageBuffer(s.Width, s.Height, s.Pixels, false));
            else GrayBmpCodec.Write(path, s.Width, s.Height, s.Pixels);
        }
    }

    private static void Add(OpenProjectState project, string id, string type, string name, string from)
    {
        project.Flow.Nodes.Add(new FlowNodeRecord { Id = id, TypeId = type, DisplayName = name });
        project.Flow.Edges.Add(new FlowEdgeRecord { Id = "e" + id, FromNodeId = from, ToNodeId = id });
    }

    private static void SetClasses(StudioSession session, OpenProjectState project, string nodeId, params string[] names)
    {
        var doc = session.Segmentations.LoadOrCreate(project, nodeId);
        doc.Palette.Classes = names.Select((n, i) => new LabelClass { Id = (byte)(i + 1), Name = n }).ToList();
        session.Segmentations.SaveDocument(project.RootPath, doc);
    }

    private static void PinCpu(StudioSession session, OpenProjectState project)
    {
        foreach (var id in new[] { "seg1", "seg2" })
        {
            var infer = session.Training.LoadThresholdsOrDefault(project.RootPath, id);
            infer.DeviceMode = ComputeDeviceMode.Cpu;
            infer.PreferCuda = false;
            infer.CpuThreads = 1;
            session.Training.SaveThresholds(project.RootPath, id, infer);
        }
    }

    private static void Train(StudioSession session, OpenProjectState project, string nodeId, ChannelMode mode, List<SegmentationTrainSample> samples, int epochs)
    {
        var call = session.Training.Train(project, nodeId, new SegmentationTrainConfig
        {
            ChannelMode = mode,
            Epochs = epochs,
            BatchSize = 4,
            Seed = 2026,
            LearningRate = 0.004,
            PrecisionMode = PrecisionLevelMode.Manual,
            CustomInputWidth = 64,
            CustomInputHeight = 64,
            DeviceMode = ComputeDeviceMode.Cpu,
            CpuThreads = 2
        }, samples);
        if (!call.Success)
            throw new InvalidOperationException("合成模型訓練失敗：" + call.Message);
    }

    private sealed class Scene
    {
        public int Width, Height, Channels;
        public byte[] Pixels = [];
        public ushort[] PartLabel = [], DefectLabel = [];
        public List<(int X, int Y, int W, int H)> Parts = [];
    }

    private static Scene Draw(int w, int h, bool color, int seed)
    {
        int ch = color ? 3 : 1;
        var s = new Scene { Width = w, Height = h, Channels = ch, Pixels = new byte[w * h * ch], PartLabel = new ushort[w * h], DefectLabel = new ushort[w * h] };
        var rnd = new Random(seed * 7919 + 17);
        byte[] back = color ? [20, 30, 60] : [30];
        byte[] part = color ? [90, 130, 160] : [130];
        byte[] bright = color ? [250, 235, 215] : [245];
        byte[] dark = color ? [150, 20, 5] : [5];
        Fill(s, 0, 0, w, h, back, null, 0);
        for (int i = 0; i < 3; i++)
        {
            int pw = w * (18 + rnd.Next(6)) / 100, ph = h * (26 + rnd.Next(10)) / 100;
            int x = w * (6 + i * 32) / 100 + rnd.Next(Math.Max(1, w * 5 / 100)), y = h * 10 / 100 + rnd.Next(h * 45 / 100);
            s.Parts.Add((x, y, pw, ph));
            Fill(s, x, y, pw, ph, part, s.PartLabel, 1);
            if (i == seed % 3) continue;
            int dw = Math.Max(2, pw * 30 / 100), dh = Math.Max(2, ph * 28 / 100);
            Fill(s, x + pw / 8, y + ph / 6, dw, dh, bright, s.DefectLabel, 1);
            Fill(s, x + pw * 55 / 100, y + ph * 55 / 100, dw, dh, dark, s.DefectLabel, 2);
        }
        for (int i = 0; i < s.Pixels.Length; i++)
            s.Pixels[i] = (byte)Math.Clamp(s.Pixels[i] + rnd.Next(-4, 5), 0, 255);
        return s;
    }

    private static void Fill(Scene s, int x, int y, int w, int h, byte[] v, ushort[]? label, ushort id)
    {
        for (int j = y; j < Math.Min(s.Height, y + h); j++)
            for (int i = x; i < Math.Min(s.Width, x + w); i++)
            {
                for (int c = 0; c < s.Channels; c++) s.Pixels[(j * s.Width + i) * s.Channels + c] = v[c];
                if (label is not null) label[j * s.Width + i] = id;
            }
    }

    private static SegmentationTrainSample Sample(Scene s, string id, ushort[] label, int x, int y, int w, int h)
    {
        x = Math.Max(0, x); y = Math.Max(0, y); w = Math.Min(w, s.Width - x); h = Math.Min(h, s.Height - y);
        var img = new byte[w * h * s.Channels];
        var lab = new ushort[w * h];
        for (int j = 0; j < h; j++)
        {
            Buffer.BlockCopy(s.Pixels, ((y + j) * s.Width + x) * s.Channels, img, j * w * s.Channels, w * s.Channels);
            Array.Copy(label, (y + j) * s.Width + x, lab, j * w, w);
        }
        return new SegmentationTrainSample { ImageId = id, Width = w, Height = h, Channels = s.Channels, Image = img, Label = lab, Focus = new byte[w * h], Ignore = new byte[w * h] };
    }
}
