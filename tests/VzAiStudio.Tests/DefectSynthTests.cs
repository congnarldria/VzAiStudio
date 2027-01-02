using System.Net;
using System.Net.Http;
using System.Text;
using VzAiStudio.App.ViewModels;
using VzAiStudio.App.Views;
using VzAiStudio.Core.DefectSynth;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Tooling;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>缺陷圖生成：路徑、mock Ollama、遮罩慣例、挑圖、匯入匯出與視窗初始化。</summary>
public sealed class DefectSynthTests
{
    [Fact]
    public void Paths_DefaultRootAndEnvOverride_AndSyntheticPrefix()
    {
        var previous = Environment.GetEnvironmentVariable(DefectSynthPaths.ExternalRootEnvVarName);
        try
        {
            Environment.SetEnvironmentVariable(DefectSynthPaths.ExternalRootEnvVarName, null);
            Assert.Equal(@"D:\Models\DefectSynth", DefectSynthPaths.ResolveExternalRoot());
            Environment.SetEnvironmentVariable(DefectSynthPaths.ExternalRootEnvVarName, @"D:\Tmp\DefectSynthRoot");
            Assert.Equal(Path.GetFullPath(@"D:\Tmp\DefectSynthRoot"), DefectSynthPaths.ResolveExternalRoot());
            Assert.True(DefectSynthPaths.IsSyntheticFileName("synth_ok01.bmp"));
            Assert.False(DefectSynthPaths.IsSyntheticFileName("ok01.bmp"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(DefectSynthPaths.ExternalRootEnvVarName, previous);
        }
    }

    [Fact]
    public async Task OllamaClient_MockHandler_ParsesAdvice_WithoutRealServer()
    {
        var handler = new StubHandler("""
            {"message":{"content":"{\"object\":\"螺絲\",\"defect\":\"牙傷\",\"region\":\"牙紋區\",\"bbox\":[200,200,800,800]}"}}
            """);
        var client = new DefectSynthOllamaClient(handler);
        var image = MakeGrayScrew(64, 48);
        var advice = await client.AdviseAsync(image, DefectSynthKind.ThreadDamage, "http://localhost:11434");
        Assert.True(advice.Success);
        Assert.Equal(DefectSynthKind.ThreadDamage, advice.SuggestedKind);
        Assert.True(advice.Width > 0 && advice.Height > 0);
        Assert.Contains("牙", advice.RegionName);
    }

    [Fact]
    public async Task OllamaClient_WhenServerDown_FallsBackToHeuristic()
    {
        var handler = new FailHandler();
        var client = new DefectSynthOllamaClient(handler);
        var image = MakeGrayScrew(64, 48);
        var advice = await client.AdviseAsync(image, DefectSynthKind.Auto);
        Assert.True(advice.Success);
        Assert.Equal(DefectSynthKind.ThreadDamage, advice.SuggestedKind);
        Assert.Contains("啟發式", advice.Message);
    }

    [Fact]
    public void MaskPlanner_ProducesSolidNonRectangularMask_AndHonorsConventions()
    {
        var gray = MakeGrayScrew(80, 60);
        var advice = DefectSynthOllamaClient.HeuristicAdvice(gray, DefectSynthKind.ThreadDamage);
        var threadMask = DefectSynthMaskPlanner.Plan(gray, advice, DefectSynthKind.ThreadDamage, seed: 3);
        Assert.True(DefectSynthMaskPlanner.IsSolidFilled(threadMask, gray.Width, gray.Height));
        Assert.False(DefectSynthMaskPlanner.IsAxisAlignedRectangle(threadMask, gray.Width, gray.Height));

        var color = MakeRustyCandidate(80, 60);
        var rustAdvice = DefectSynthOllamaClient.HeuristicAdvice(color, DefectSynthKind.Rust);
        var rustMask = DefectSynthMaskPlanner.Plan(color, rustAdvice, DefectSynthKind.Rust, seed: 5);
        Assert.False(DefectSynthMaskPlanner.IsAxisAlignedRectangle(rustMask, color.Width, color.Height));
        Assert.Contains(rustMask, b => b != 0);

        var generated = new DefectSynthMockInpainter().Inpaint(color, rustMask, DefectSynthKind.Rust, 9);
        var refined = DefectSynthMaskPlanner.RefineAfterGenerate(color, generated, rustMask, DefectSynthKind.Rust);
        Assert.True(DefectSynthMaskPlanner.IsSolidFilled(refined, color.Width, color.Height));
        Assert.False(DefectSynthMaskPlanner.IsAxisAlignedRectangle(refined, color.Width, color.Height));
        Assert.True(DefectSynthMaskPlanner.IsDarkBrownMiddleLayer(96, 50, 24));
        Assert.False(DefectSynthMaskPlanner.IsDarkBrownMiddleLayer(220, 210, 80));
    }

    [Fact]
    public async Task Pipeline_MockGenerate_WritesPrefixedFilesMasksAndMetadata()
    {
        using var tmp = new TempWorkspace();
        var okDir = Path.Combine(tmp.Root, "ok");
        var outDir = Path.Combine(tmp.Root, "out");
        Directory.CreateDirectory(okDir);
        var okPath = Path.Combine(okDir, "screw_ok.bmp");
        GrayBmpCodec.Write(okPath, 64, 48, MakeGrayScrew(64, 48).ToGrayscaleBytes());

        var pipeline = new DefectSynthPipeline(new DefectSynthOllamaClient(new FailHandler()), new DefectSynthMockInpainter());
        var result = await pipeline.GenerateAsync([okPath], outDir, DefectSynthKind.ThreadDamage);
        Assert.True(result.Success, result.Message);
        Assert.NotNull(result.Session);
        var sample = Assert.Single(result.Session!.Samples);
        Assert.True(DefectSynthPaths.IsSyntheticFileName(sample.GeneratedImagePath));
        Assert.True(File.Exists(sample.MaskVzrlePath));
        Assert.True(File.Exists(sample.MetadataPath));
        var meta = File.ReadAllText(sample.MetadataPath);
        Assert.Contains("synthetic", meta, StringComparison.OrdinalIgnoreCase);

        var decoded = StudioImageCodec.DecodeFile(sample.GeneratedImagePath);
        var mask = DefectSynthPipeline.ReadMaskBytes(sample.MaskVzrlePath, decoded.Width, decoded.Height);
        Assert.False(DefectSynthMaskPlanner.IsAxisAlignedRectangle(mask, decoded.Width, decoded.Height));
        Assert.True(DefectSynthMaskPlanner.IsSolidFilled(mask, decoded.Width, decoded.Height));
    }

    [Fact]
    public async Task Review_OnlyKeptSamples_AreImportedAndExported_UsingExistingMaskStorage()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("缺陷合成匯入");
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var nodeId = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;

        var okDir = Path.Combine(tmp.Root, "ok");
        var outDir = Path.Combine(tmp.Root, "synth");
        Directory.CreateDirectory(okDir);
        var ok1 = Path.Combine(okDir, "a.bmp");
        var ok2 = Path.Combine(okDir, "b.bmp");
        GrayBmpCodec.Write(ok1, 48, 32, MakeGrayScrew(48, 32).ToGrayscaleBytes());
        GrayBmpCodec.Write(ok2, 48, 32, MakeGrayScrew(48, 32).ToGrayscaleBytes());

        var pipeline = new DefectSynthPipeline(new DefectSynthOllamaClient(new FailHandler()), new DefectSynthMockInpainter());
        var gen = await pipeline.GenerateAsync([ok1, ok2], outDir, DefectSynthKind.ThreadDamage);
        Assert.True(gen.Success, gen.Message);
        var review = new DefectSynthReviewStore(gen.Session!);
        review.Keep(0);
        review.Reject(1);
        review.Persist();

        var imported = DefectSynthImportExport.ImportKept(tmp.Session, project, nodeId, review);
        Assert.True(imported.Success, imported.Message);
        Assert.Equal(1, imported.ImportedCount);
        Assert.Contains(project.Catalog.Images, i => DefectSynthPaths.IsSyntheticFileName(i.FileName));
        Assert.DoesNotContain(project.Catalog.Images, i => i.FileName.Contains("b.bmp", StringComparison.OrdinalIgnoreCase) && DefectSynthPaths.IsSyntheticFileName(i.FileName) && i.FileName.Contains("s0002"));

        var synth = project.Catalog.Images.First(i => DefectSynthPaths.IsSyntheticFileName(i.FileName));
        var decoded = StudioImageCodec.DecodeFile(ProjectService.ResolveImagePath(project.RootPath, synth));
        var canvas = tmp.Session.Segmentations.LoadCanvas(project.RootPath, nodeId, synth.Id, "full", decoded.Width, decoded.Height);
        Assert.True(canvas.HasAnyDefect());
        var maskPath = SegmentationService.MaskPath(project.RootPath, nodeId, synth.Id, "full", ".defect.vzrle");
        Assert.True(File.Exists(maskPath));

        var exportDir = Path.Combine(tmp.Root, "export");
        var exported = DefectSynthImportExport.ExportKeptFolder(review, exportDir);
        Assert.True(exported.Success, exported.Message);
        Assert.Equal(1, exported.ExportedCount);
        Assert.Single(Directory.GetFiles(exportDir, "synth_*.bmp"), f => !f.EndsWith(".overlay.bmp", StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(Path.Combine(exportDir, "classes.txt")));
        Assert.Contains(Directory.GetFiles(exportDir, "synth_*.json"), f => !f.EndsWith(".synth.json", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void LabeledSampleScan_RequiresMaskPair()
    {
        using var tmp = new TempWorkspace();
        var dir = Path.Combine(tmp.Root, "ng");
        Directory.CreateDirectory(dir);
        var img = Path.Combine(dir, "ng1.bmp");
        GrayBmpCodec.Write(img, 16, 16, new byte[256]);
        Assert.Empty(DefectSynthPipeline.ScanLabeledDefects(dir, DefectSynthKind.ThreadDamage));
        var mask = new byte[256];
        mask[8 * 16 + 8] = 255;
        GrayPngCodec.Write(Path.Combine(dir, "ng1.mask.png"), 16, 16, mask);
        Assert.Single(DefectSynthPipeline.ScanLabeledDefects(dir, DefectSynthKind.ThreadDamage));
    }

    [Fact]
    public void PythonSmoke_MockTrainAndInfer_SmallImages()
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tools", "defect_synth", "smoke_test.py"));
        if (!File.Exists(script))
            script = Path.Combine(Directory.GetCurrentDirectory(), "tools", "defect_synth", "smoke_test.py");
        Assert.True(File.Exists(script), "找不到 smoke_test.py：" + script);

        // 與程式本身相同：優先用缺陷圖生成專用 venv（內含 Pillow），找不到才退回 PATH 上的 python。
        // PATH 上的 python 可能是其他軟體附帶、沒有 Pillow 的版本，不能直接假設。
        var venvPython = DefectSynthPaths.VenvPython();
        var python = File.Exists(venvPython) ? venvPython : "python";
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = python,
            Arguments = $"\"{script}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = System.Diagnostics.Process.Start(psi);
        Assert.NotNull(proc);
        var stdout = proc!.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(60000);
        Assert.True(proc.ExitCode == 0, stdout + stderr);
        Assert.Contains("smoke ok", stdout);
    }

    [Fact]
    public void Prompt_EnsureTrigger_DoesNotRequireUserToTypeTrigger()
    {
        var custom = DefectSynthPrompts.EnsureTrigger("flattened crest close-up", DefectSynthKind.ThreadDamage, DefectSynthThreadSubtype.Dent);
        Assert.StartsWith("vzthreaddent,", custom);
        var already = DefectSynthPrompts.EnsureTrigger(DefectSynthPrompts.ThreadBreak, DefectSynthKind.ThreadDamage, DefectSynthThreadSubtype.Break);
        Assert.Equal(DefectSynthPrompts.ThreadBreak, already);
        Assert.Contains("vzthreadbreak", DefectSynthPrompts.ThreadBreak);
        Assert.Contains("black and white", DefectSynthPrompts.ThreadDent);
    }

    [Fact]
    public void PromptStore_SavesCustomPrompt_ForNextSelection()
    {
        using var tmp = new TempWorkspace();
        var store = new DefectSynthPromptStore(tmp.Root);
        store.Save("custom dent prompt");
        var again = new DefectSynthPromptStore(tmp.Root);
        Assert.Contains("custom dent prompt", again.Load());
    }

    [Fact]
    public void MaskBorrower_PlacesLargestComponent_OnCrestRow()
    {
        using var tmp = new TempWorkspace();
        var dir = Path.Combine(tmp.Root, "donors");
        Directory.CreateDirectory(dir);
        var mask = new byte[40 * 40];
        for (int y = 16; y < 22; y++)
        {
            for (int x = 10; x < 28; x++)
            {
                if (y == 16 && x > 22)
                    continue;
                mask[y * 40 + x] = 255;
            }
        }

        GrayPngCodec.Write(Path.Combine(dir, "donor.mask.png"), 40, 40, mask);
        File.WriteAllText(Path.Combine(dir, "subtypes.csv"), "檔名,子類型\ndonor.png,dent\n");
        var donors = DefectSynthMaskBorrower.LoadDonors(dir, DefectSynthPrompts.LoadSubtypeCsv(Path.Combine(dir, "subtypes.csv")));
        Assert.Single(donors);
        Assert.Equal(DefectSynthThreadSubtype.Dent, donors[0].Subtype);

        var image = MakeGrayScrew(80, 120);
        var placed = DefectSynthMaskBorrower.Place(image, donors, DefectSynthKind.ThreadDamage, DefectSynthThreadSubtype.Dent, 4);
        Assert.Contains(placed, b => b != 0);
        Assert.False(DefectSynthMaskPlanner.IsAxisAlignedRectangle(placed, image.Width, image.Height));
        var crests = DefectSynthMaskBorrower.FindCrestRows(image);
        Assert.NotEmpty(crests);
    }

    [Fact]
    public void DefectSynthWindow_Initializes()
    {
        WpfTestHost.Run(() =>
        {
            var app = System.Windows.Application.Current;
            if (app is not null &&
                !app.Resources.MergedDictionaries.Any(d =>
                    d.Source is not null && d.Source.OriginalString.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase)))
            {
                app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/VzAiStudio.App;component/Themes/DarkTheme.xaml", UriKind.Absolute)
                });
            }

            var vm = new DefectSynthViewModel(null);
            var win = new DefectSynthWindow(vm);
            win.Show();
            win.UpdateLayout();
            Assert.Equal("缺陷圖生成", win.Title);
            win.Close();
        });
    }

    private static RgbImageBuffer MakeGrayScrew(int w, int h)
    {
        var gray = new byte[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                bool body = x > w / 8 && x < w * 7 / 8 && y > h / 8 && y < h * 7 / 8;
                byte v = body ? (byte)(120 + (y % 3 == 0 ? 80 : 0)) : (byte)12;
                gray[y * w + x] = v;
            }
        }

        return RgbImageBuffer.FromGray(w, h, gray);
    }

    private static RgbImageBuffer MakeRustyCandidate(int w, int h)
    {
        var img = RgbImageBuffer.CreateSolid(w, h, 18, 18, 18);
        img.FillRect(w / 6, h / 6, w * 2 / 3, h * 2 / 3, 150, 148, 146);
        return img;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly string _body;
        public StubHandler(string body) => _body = body;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class FailHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("mock offline");
    }
}
