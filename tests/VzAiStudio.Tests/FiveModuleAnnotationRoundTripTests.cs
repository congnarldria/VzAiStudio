using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Core.VlmDetection;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 五個非分割模組（檢測、分類、定位、字元識別、VLM 檢測）的標注存檔與重開驗證。
/// 每個模組都接在已套用的視圖轉換之後（成對流程），建立標注、寫入磁碟，
/// 再用全新的 StudioSession 重新開啟專案，確認標注內容完全一致。
/// 另外涵蓋 CPU-only 裝置決策，以及上游視圖幾何改變的偵測。
/// </summary>
public sealed class FiveModuleAnnotationRoundTripTests
{
    private sealed record Env(TempWorkspace Temp, string ProjectRoot, Dictionary<string, string> Nodes, Dictionary<string, string> ViewConverters, string ImageId);

    private static readonly string[] ModuleTypes = ["detection", "classify", "location", "ocr", "vlm-detection"];

    private static Env CreatePairedProject()
    {
        var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("五模組標注往返");
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU8AAA==");
        tmp.Session.ImportImages([tmp.WriteDummyImage("螺絲.png", png)]);
        var image = project.Catalog.Images[0];
        image.Width = 64;
        image.Height = 48;
        tmp.Session.SaveActiveProjectCatalog();

        var flow = new FlowEditorState(project.Flow);
        var input = flow.Document.Nodes[0].Id;
        var nodes = new Dictionary<string, string>();
        var vcs = new Dictionary<string, string>();
        foreach (var type in ModuleTypes)
        {
            Assert.True(flow.AddNode(ToolRegistry.ViewConverterTypeId, input).Success);
            var vc = flow.Document.Nodes.Last(n => n.TypeId == ToolRegistry.ViewConverterTypeId).Id;
            Assert.True(flow.AddNode(type, vc).Success);
            var module = flow.Document.Nodes.Last(n => n.TypeId == type).Id;
            nodes[type] = module;
            vcs[type] = vc;
        }

        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();

        // 每個上游視圖轉換都套用一個置中、尺寸為原圖一半的視圖。
        foreach (var type in ModuleTypes)
        {
            var doc = tmp.Session.ViewConverters.LoadOrCreate(project, vcs[type]);
            var views = doc.Images[image.Id].Views;
            foreach (var v in views)
            {
                v.Cx = 32;
                v.Cy = 24;
                v.Width = 32;
                v.Height = 24;
            }

            doc.Applied = true;
            doc.LastApplied = doc.Images.Select(kv => new AppliedViewSnapshot
            {
                ImageId = kv.Key,
                Views = kv.Value.Views.Select(v => v.Clone()).ToList()
            }).ToList();
            tmp.Session.ViewConverters.Save(project.RootPath, doc);
        }

        // 成對流程：每個模組都與它前面的視圖轉換組成一對。
        var pairs = FlowPairing.GetPairs(project.Flow);
        foreach (var type in ModuleTypes)
            Assert.Contains(pairs, p => p.Module.Id == nodes[type] && p.ViewConverter.Id == vcs[type]);

        return new Env(tmp, project.RootPath, nodes, vcs, image.Id);
    }

    private static (StudioSession Session, OpenProjectState Project) Reopen(Env env)
    {
        var session = new StudioSession(env.Temp.SettingsDir);
        var project = session.OpenProject(env.ProjectRoot);
        return (session, project);
    }

    private static byte[] IgnoreSample(int w, int h)
    {
        var ignore = new byte[w * h];
        for (int y = 5; y < 10; y++)
        for (int x = 6; x < 12; x++)
            ignore[y * w + x] = 1;
        return ignore;
    }

    [Fact]
    public void Detection_BoxesAndIgnore_SurviveCloseAndReopen()
    {
        var env = CreatePairedProject();
        using var _ = env.Temp;
        const int w = 64, h = 48;
        var node = env.Nodes["detection"];
        var doc = env.Temp.Session.Detections.LoadOrCreate(env.Temp.Session.ActiveProject!, node);
        var editor = new DetectionEditorState(w, h, doc.Palette);
        editor.AddFreeBox(4, 5, 24, 30);
        editor.AddStandardBox(40, 20);
        var ignore = IgnoreSample(w, h);
        env.Temp.Session.Detections.SaveView(env.ProjectRoot, doc, env.ImageId, ViewClipBuilder.FullViewId, w, h, editor.Boxes, ignore);
        var expected = editor.Boxes.Select(b => (b.ClassId, b.X, b.Y, b.Width, b.Height)).ToList();
        Assert.Equal(2, expected.Count);

        var (session, project) = Reopen(env);
        var reloaded = session.Detections.LoadOrCreate(project, node);
        var boxes = session.Detections.LoadBoxes(env.ProjectRoot, node, env.ImageId, ViewClipBuilder.FullViewId);
        Assert.Equal(expected, boxes.Select(b => (b.ClassId, b.X, b.Y, b.Width, b.Height)).ToList());
        Assert.Equal(ignore, session.Detections.LoadIgnore(env.ProjectRoot, node, env.ImageId, ViewClipBuilder.FullViewId, w, h));
        Assert.Equal(DetectionImageStatus.Ng, reloaded.Images[env.ImageId].Status);
    }

    [Fact]
    public void Classification_LabelAndIgnore_SurviveCloseAndReopen()
    {
        var env = CreatePairedProject();
        using var _ = env.Temp;
        const int w = 64, h = 48;
        var node = env.Nodes["classify"];
        var doc = env.Temp.Session.Classifications.LoadOrCreate(env.Temp.Session.ActiveProject!, node);
        var target = doc.Palette.Classes.Last().Id;
        env.Temp.Session.Classifications.AssignLabel(env.ProjectRoot, doc, env.ImageId, target);
        var ignore = IgnoreSample(w, h);
        env.Temp.Session.Classifications.SaveIgnore(env.ProjectRoot, doc, env.ImageId, ViewClipBuilder.FullViewId, w, h, ignore);

        var (session, project) = Reopen(env);
        var reloaded = session.Classifications.LoadOrCreate(project, node);
        Assert.Equal(target, reloaded.Images[env.ImageId].ClassId);
        Assert.Equal(VzAiStudio.Core.Classification.ClassificationImageStatus.Labeled, reloaded.Images[env.ImageId].Status);
        Assert.Equal(ignore, session.Classifications.LoadIgnore(env.ProjectRoot, node, env.ImageId, ViewClipBuilder.FullViewId, w, h));
    }

    [Fact]
    public void Location_PointsAngleSizeAndIgnore_SurviveCloseAndReopen()
    {
        var env = CreatePairedProject();
        using var _ = env.Temp;
        const int w = 64, h = 48;
        var node = env.Nodes["location"];
        var doc = env.Temp.Session.Locations.LoadOrCreate(env.Temp.Session.ActiveProject!, node);
        var editor = new LocationEditorState(w, h, doc.Palette);
        editor.AddPoint(10, 12);
        editor.AddQuickLocate(20, 20, 44, 26, 32, 14);
        var ignore = IgnoreSample(w, h);
        Buffer.BlockCopy(ignore, 0, editor.Ignore, 0, ignore.Length);
        env.Temp.Session.Locations.SaveView(env.ProjectRoot, doc, env.ImageId, ViewClipBuilder.FullViewId, w, h, editor.Points, editor.Ignore);
        var expected = editor.Points.Select(p => (p.ClassId, p.X, p.Y, p.Width, p.Height, p.AngleDeg)).ToList();
        Assert.Equal(2, expected.Count);
        Assert.NotEqual(0, expected[1].AngleDeg);

        var (session, _) = Reopen(env);
        var points = session.Locations.LoadPoints(env.ProjectRoot, node, env.ImageId, ViewClipBuilder.FullViewId);
        Assert.Equal(expected, points.Select(p => (p.ClassId, p.X, p.Y, p.Width, p.Height, p.AngleDeg)).ToList());
        Assert.Equal(ignore, session.Locations.LoadIgnore(env.ProjectRoot, node, env.ImageId, ViewClipBuilder.FullViewId, w, h));
    }

    [Fact]
    public void Ocr_CharBoxesTextAndIgnore_SurviveCloseAndReopen()
    {
        var env = CreatePairedProject();
        using var _ = env.Temp;
        const int w = 64, h = 48;
        var node = env.Nodes["ocr"];
        var doc = env.Temp.Session.Ocrs.LoadOrCreate(env.Temp.Session.ActiveProject!, node);
        var editor = new OcrEditorState(w, h, doc.Palette);
        var first = editor.AddFreeBox(3, 4, 13, 24);
        editor.EditBox(first.Id, text: "7");
        editor.BeginQuickBox(16, 4, 26, 24);
        editor.BeginQuickBox(29, 4, 39, 24);
        editor.CommitQuickLabel("A3");
        var ignore = IgnoreSample(w, h);
        env.Temp.Session.Ocrs.SaveView(env.ProjectRoot, doc, env.ImageId, ViewClipBuilder.FullViewId, w, h, editor.Boxes, ignore);

        var (session, _) = Reopen(env);
        var boxes = session.Ocrs.LoadBoxes(env.ProjectRoot, node, env.ImageId, ViewClipBuilder.FullViewId);
        Assert.Equal(["7", "A", "3"], boxes.Select(b => b.Text).ToList());
        Assert.Equal(editor.Boxes.Select(b => (b.ClassId, b.X, b.Y, b.Width, b.Height)).ToList(),
            boxes.Select(b => (b.ClassId, b.X, b.Y, b.Width, b.Height)).ToList());

        // 不學習遮罩必須能讀回；否則工作區重開後再保存會把它清成空白。
        Assert.Equal(ignore, session.Ocrs.LoadIgnore(env.ProjectRoot, node, env.ImageId, ViewClipBuilder.FullViewId, w, h));
        var reloadedEditor = new OcrEditorState(w, h, doc.Palette);
        reloadedEditor.Load(boxes, session.Ocrs.LoadIgnore(env.ProjectRoot, node, env.ImageId, ViewClipBuilder.FullViewId, w, h));
        session.Ocrs.SaveView(env.ProjectRoot, session.Ocrs.LoadOrCreate(session.ActiveProject!, node), env.ImageId, ViewClipBuilder.FullViewId, w, h, reloadedEditor.Boxes, reloadedEditor.Ignore);
        Assert.Equal(ignore, session.Ocrs.LoadIgnore(env.ProjectRoot, node, env.ImageId, ViewClipBuilder.FullViewId, w, h));
    }

    [Fact]
    public void Vlm_BoxesPromptAndIgnore_SurviveCloseAndReopen()
    {
        var env = CreatePairedProject();
        using var _ = env.Temp;
        const int w = 64, h = 48;
        var node = env.Nodes["vlm-detection"];
        var doc = env.Temp.Session.VlmDetections.LoadOrCreate(env.Temp.Session.ActiveProject!, node);
        var editor = new VlmEditorState(w, h, doc.Palette);
        editor.AddFreeBox(8, 9, 28, 33);
        var classId = doc.Palette.Classes[0].Id;
        VlmPaletteService.SetPrompt(doc.Palette, classId, "生鏽");
        env.Temp.Session.VlmDetections.SaveDocument(env.ProjectRoot, doc);
        var ignore = IgnoreSample(w, h);
        env.Temp.Session.VlmDetections.SaveView(env.ProjectRoot, doc, env.ImageId, ViewClipBuilder.FullViewId, w, h, editor.Boxes, ignore);
        var expected = editor.Boxes.Select(b => (b.ClassId, b.X, b.Y, b.Width, b.Height)).ToList();
        Assert.Single(expected);

        var (session, project) = Reopen(env);
        var reloaded = session.VlmDetections.LoadOrCreate(project, node);
        var boxes = session.VlmDetections.LoadBoxes(env.ProjectRoot, node, env.ImageId, ViewClipBuilder.FullViewId);
        Assert.Equal(expected, boxes.Select(b => (b.ClassId, b.X, b.Y, b.Width, b.Height)).ToList());
        Assert.Equal(ignore, session.VlmDetections.LoadIgnore(env.ProjectRoot, node, env.ImageId, ViewClipBuilder.FullViewId, w, h));
        Assert.Equal("生鏽", reloaded.Palette.Classes.First(c => c.Id == classId).Prompt);
    }

    [Fact]
    public void PairedUpstreamAppliedViews_AreResolvableForEveryModule()
    {
        var env = CreatePairedProject();
        using var _ = env.Temp;
        var (session, project) = Reopen(env);
        foreach (var type in ModuleTypes)
        {
            var resolution = SegmentationUpstreamViews.Resolve(
                project.Flow, env.Nodes[type], env.ImageId,
                vcId => session.ViewConverters.PeekOrDefault(project.RootPath, vcId));
            Assert.True(resolution.HasUpstream, type);
            Assert.True(resolution.Applied, type);
            var view = Assert.Single(resolution.AppliedViews);
            Assert.Equal(32, view.Width);
            Assert.Equal(24, view.Height);
        }
    }

    [Fact]
    public void CpuOnly_ForcesCpuAndFp32_AndAutoFallsBackWithoutCuda()
    {
        var cpu = ComputeDeviceSelector.Resolve(ComputeDeviceMode.Cpu, cudaAvailable: true, requestedFp16: true);
        Assert.True(cpu.Success);
        Assert.Equal(ComputeDeviceMode.Cpu, cpu.Resolved);
        Assert.False(cpu.UseCuda);
        Assert.False(cpu.UseFp16);
        Assert.Contains("CPU", cpu.Message);

        var auto = ComputeDeviceSelector.Resolve(ComputeDeviceMode.Auto, cudaAvailable: false, requestedFp16: true);
        Assert.True(auto.Success);
        Assert.Equal(ComputeDeviceMode.Cpu, auto.Resolved);
        Assert.False(auto.UseFp16);
        Assert.Equal(ComputeDeviceSelector.AutoFallbackMessage, auto.Message);

        var cudaMissing = ComputeDeviceSelector.Resolve(ComputeDeviceMode.Cuda, cudaAvailable: false, requestedFp16: false);
        Assert.False(cudaMissing.Success);
        Assert.False(cudaMissing.UseCuda);

        var gpuZero = ComputeDeviceSelector.Resolve(ComputeDeviceMode.Auto, cudaAvailable: true, requestedFp16: true, maxGpuCount: 0);
        Assert.Equal(ComputeDeviceMode.Cpu, gpuZero.Resolved);
        Assert.False(gpuZero.UseFp16);
    }

    [Fact]
    public void ViewGeometryChange_IsDetectedAgainstStoredMaskGeometry()
    {
        var stored = new SegmentationViewRecord
        {
            ViewId = "v1",
            ViewCx = 32,
            ViewCy = 24,
            ViewWidth = 32,
            ViewHeight = 24,
            ViewAngleDeg = 0
        };
        var same = new ViewItem { ViewId = "v1", Cx = 32, Cy = 24, Width = 32, Height = 24, AngleDeg = 0 };
        var resized = new ViewItem { ViewId = "v1", Cx = 32, Cy = 24, Width = 40, Height = 24, AngleDeg = 0 };
        var rotated = new ViewItem { ViewId = "v1", Cx = 32, Cy = 24, Width = 32, Height = 24, AngleDeg = 15 };
        Assert.False(SegmentationUpstreamViews.GeometryDiffers(stored, same));
        Assert.True(SegmentationUpstreamViews.GeometryDiffers(stored, resized));
        Assert.True(SegmentationUpstreamViews.GeometryDiffers(stored, rotated));
    }
}
