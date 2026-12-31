using VzAiStudio.Core.DefectSynth;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 雲端實跑用：從真實專案匯出裁切樣本，並把生成結果匯入專案複本後讀回。
/// 未設定環境變數時略過，避免一般回歸依賴現場影像。
/// </summary>
public sealed class DefectSynthCloudRunTests
{
    [Fact]
    public void ExportCrops_And_ImportGenerated_RoundTrip_WhenEnvSet()
    {
        var threadRoot = Environment.GetEnvironmentVariable("VZ_CLOUD_THREAD_PROJECT");
        var rustRoot = Environment.GetEnvironmentVariable("VZ_CLOUD_RUST_PROJECT");
        var work = Environment.GetEnvironmentVariable("VZ_CLOUD_WORK");
        if (string.IsNullOrWhiteSpace(threadRoot) || string.IsNullOrWhiteSpace(rustRoot) || string.IsNullOrWhiteSpace(work))
            return;

        Directory.CreateDirectory(work);
        var threadNg = DefectSynthProjectSampler.ExportCrops(threadRoot, "segment-2", Path.Combine(work, "thread_ng"), defectsOnly: true, maxCount: 12);
        var threadOk = DefectSynthProjectSampler.ExportCrops(threadRoot, "segment-2", Path.Combine(work, "thread_ok"), defectsOnly: false, maxCount: 6);
        var rustNg = DefectSynthProjectSampler.ExportCrops(rustRoot, "segment-2", Path.Combine(work, "rust_ng"), defectsOnly: true, maxCount: 12);
        var rustOk = DefectSynthProjectSampler.ExportCrops(rustRoot, "segment-2", Path.Combine(work, "rust_ok"), defectsOnly: false, maxCount: 6);

        Assert.True(threadNg.Count >= 10, "牙傷 NG 裁切不足");
        Assert.True(rustNg.Count >= 10, "紅鏽 NG 裁切不足");
        Assert.True(threadOk.Count >= 4, "牙傷 OK 裁切不足");
        Assert.True(rustOk.Count >= 4, "紅鏽 OK 裁切不足");
        Assert.All(threadNg, s => Assert.True(File.Exists(s.MaskPath) && s.Width == 112 && s.Height == 552));
        Assert.All(rustNg, s => Assert.True(File.Exists(s.MaskPath) && s.Width == 112 && s.Height == 112));
        Assert.Contains(threadNg, s => MaskHasForeground(s.MaskPath));
        Assert.Contains(rustNg, s => MaskHasForeground(s.MaskPath));
    }

    [Fact]
    public async Task GenerateWithLora_WhenEnvSet()
    {
        var okDir = Environment.GetEnvironmentVariable("VZ_CLOUD_OK_DIR");
        var outDir = Environment.GetEnvironmentVariable("VZ_CLOUD_GEN_DIR");
        var kindText = Environment.GetEnvironmentVariable("VZ_CLOUD_KIND");
        if (string.IsNullOrWhiteSpace(okDir) || string.IsNullOrWhiteSpace(outDir) || string.IsNullOrWhiteSpace(kindText))
            return;

        var kind = kindText.Equals("rust", StringComparison.OrdinalIgnoreCase)
            ? DefectSynthKind.Rust
            : DefectSynthKind.ThreadDamage;
        int take = 5;
        int.TryParse(Environment.GetEnvironmentVariable("VZ_CLOUD_COUNT"), out take);
        if (take <= 0) take = 5;
        var ok = Directory.GetFiles(okDir)
            .Where(f => Path.GetFileName(f).StartsWith("crop_", StringComparison.OrdinalIgnoreCase))
            .Where(f => !f.EndsWith(".mask.png", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Take(take)
            .ToList();
        Assert.True(ok.Count >= Math.Min(3, take), "OK 裁切不足");

        var times = new List<string>();
        var pipeline = new DefectSynthPipeline(
            new DefectSynthOllamaClient(),
            new DefectSynthPythonInpainter(Environment.GetEnvironmentVariable("VZ_DEFECT_SYNTH_ROOT"), requireLora: true));
        var swAll = System.Diagnostics.Stopwatch.StartNew();
        var subtype = DefectSynthPrompts.ParseSubtype(Environment.GetEnvironmentVariable("VZ_CLOUD_SUBTYPE"));
        var prompt = Environment.GetEnvironmentVariable("VZ_CLOUD_PROMPT");
        var donor = Environment.GetEnvironmentVariable("VZ_CLOUD_DONOR");
        var result = await pipeline.GenerateAsync(ok, outDir, kind, progress: new Progress<string>(msg =>
        {
            times.Add($"{swAll.Elapsed.TotalSeconds:0.###}s {msg}");
        }), donorMaskDirectory: donor, subtype: subtype, prompt: prompt);
        swAll.Stop();
        File.WriteAllLines(Path.Combine(outDir, "generate_timing.txt"), times.Append($"total={swAll.Elapsed.TotalSeconds:0.###}"));
        Assert.True(result.Success, result.Message);
        Assert.True(result.Session!.Samples.Count >= Math.Min(3, take));
        Assert.All(result.Session.Samples, s =>
        {
            Assert.True(File.Exists(s.GeneratedImagePath));
            Assert.True(File.Exists(s.MaskPngPath));
            Assert.True(File.Exists(s.OverlayPath));
        });
    }

    [Fact]
    public void ImportGeneratedSession_IntoProjectCopy_AndReloadMasks()
    {
        var projectCopy = Environment.GetEnvironmentVariable("VZ_CLOUD_IMPORT_PROJECT");
        var sessionDir = Environment.GetEnvironmentVariable("VZ_CLOUD_IMPORT_SESSION");
        if (string.IsNullOrWhiteSpace(projectCopy) || string.IsNullOrWhiteSpace(sessionDir))
            return;

        using var tmp = new TempWorkspace();
        var session = new StudioSession(tmp.SettingsDir);
        var project = session.OpenProject(projectCopy);
        var review = new DefectSynthReviewStore(DefectSynthPipeline.LoadSession(sessionDir));
        foreach (var i in Enumerable.Range(0, review.Count))
            review.Keep(i);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var imported = DefectSynthImportExport.ImportKept(session, project, "segment-2", review);
        sw.Stop();
        File.WriteAllText(Path.Combine(sessionDir, "import_seconds.txt"), sw.Elapsed.TotalSeconds.ToString("0.###"));
        Assert.True(imported.Success, imported.Message);
        Assert.True(imported.ImportedCount > 0);

        var synth = project.Catalog.Images.Where(i => DefectSynthPaths.IsSyntheticFileName(i.FileName)).ToList();
        Assert.NotEmpty(synth);
        foreach (var image in synth)
        {
            var path = ProjectService.ResolveImagePath(project.RootPath, image);
            var decoded = StudioImageCodec.DecodeFile(path);
            var canvas = session.Segmentations.LoadCanvas(project.RootPath, "segment-2", image.Id, "full", decoded.Width, decoded.Height);
            Assert.True(canvas.HasAnyDefect(), image.FileName + " 匯入後讀不到缺陷遮罩");
        }
    }

    private static bool MaskHasForeground(string path)
    {
        var decoded = StudioImageCodec.DecodeFile(path);
        return decoded.Buffer.ToGrayscaleBytes().Any(v => v > 0);
    }
}
