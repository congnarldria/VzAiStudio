using VzAiStudio.Core.Detection;
using VzAiStudio.Core.GeometricMatching;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Services;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>框／點類模組的自動儲存與本輪介面修正的檢查。</summary>
public class ModuleAnnotationAutoSaveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vz-modsave-" + Guid.NewGuid().ToString("N"));
    private readonly DetectionService _svc = new();
    private readonly DetectionAnnotationDocument _doc;
    private readonly List<DetectionBox> _boxes = new();
    private readonly byte[] _mask = new byte[32 * 32];

    public ModuleAnnotationAutoSaveTests()
    {
        Directory.CreateDirectory(_root);
        _doc = DetectionService.CreateEmpty("det-1");
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private ModuleAnnotationAutoSaver Attach(int ms = 30)
    {
        var saver = new ModuleAnnotationAutoSaver("檢測標注", TimeSpan.FromMilliseconds(ms));
        saver.Attach(() => (_boxes, _mask), () => _svc.SaveView(_root, _doc, "img-1", "full", 32, 32, _boxes, _mask));
        return saver;
    }

    [Fact]
    public void DefaultDelayIs400Ms() => Assert.Equal(400, ModuleAnnotationAutoSaver.DefaultDelay.TotalMilliseconds);

    [Fact]
    public void NoChange_DoesNotWrite()
    {
        var saver = Attach();
        Assert.False(saver.CaptureIfChanged());
        Assert.False(saver.HasUnsavedChanges);
        saver.Flush();
        Assert.Equal(0, saver.CompletedWrites);
        Assert.False(File.Exists(DetectionService.DocumentPath(_root, "det-1")));
    }

    [Fact]
    public async Task Edits_AreCoalescedAndWrittenInBackground()
    {
        var saver = Attach(300);
        _boxes.Add(new DetectionBox { X = 1, Y = 1, Width = 10, Height = 10 });
        Assert.True(saver.HasUnsavedChanges);
        Assert.True(saver.CaptureIfChanged());
        _boxes.Add(new DetectionBox { X = 5, Y = 5, Width = 8, Height = 8 });
        _mask[3] = 1;
        Assert.True(saver.CaptureIfChanged());
        // 記憶體文件立刻更新，磁碟稍後才寫。
        Assert.Equal(DetectionImageStatus.Ng, _doc.Images["img-1"].Status);
        for (int i = 0; i < 100 && saver.HasUnsavedChanges; i++) await Task.Delay(50);
        Assert.False(saver.HasUnsavedChanges);
        Assert.Equal(1, saver.CompletedWrites);
        Assert.Equal(2, _svc.LoadBoxes(_root, "det-1", "img-1", "full").Count);
        Assert.Equal(1, _svc.LoadIgnore(_root, "det-1", "img-1", "full", 32, 32)[3]);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task FlushBeforeDirectWrite_IsNotOverwrittenLater()
    {
        var saver = Attach(100);
        _boxes.Add(new DetectionBox { Width = 10, Height = 10 });
        saver.CaptureIfChanged();
        saver.Flush();
        _svc.SaveView(_root, _doc, "img-1", "full", 32, 32, [], _mask, DetectionImageStatus.Ok);
        await Task.Delay(250);
        Assert.Empty(_svc.LoadBoxes(_root, "det-1", "img-1", "full"));
    }

    [Fact]
    public async Task Discard_DropsPendingEdits()
    {
        var saver = Attach(100);
        _boxes.Add(new DetectionBox { Width = 10, Height = 10 });
        saver.CaptureIfChanged();
        saver.Discard();
        await Task.Delay(250);
        Assert.False(saver.HasUnsavedChanges);
        Assert.False(File.Exists(DetectionService.BoxPath(_root, "det-1", "img-1", "full")));
    }

    [Fact]
    public void FailedWrite_StaysDirtyAndCanRetry()
    {
        var blocker = Path.Combine(_root, "blocker");
        File.WriteAllText(blocker, "x");
        int value = 0;
        var saver = new ModuleAnnotationAutoSaver("測試", TimeSpan.FromMinutes(1));
        saver.Attach(() => (value, null), () => AtomicFileWriter.WriteAllText(Path.Combine(blocker, "a.txt"), value.ToString()));
        Exception? seen = null;
        saver.Failed += ex => seen = ex;
        value = 1;
        saver.CaptureIfChanged();
        Assert.False(saver.TryFlush());
        Assert.NotNull(seen);
        Assert.True(saver.HasUnsavedChanges);
        Assert.ThrowsAny<Exception>(saver.Flush);
        File.Delete(blocker);
        saver.Flush();
        Assert.False(saver.HasUnsavedChanges);
        Assert.Equal("1", File.ReadAllText(Path.Combine(blocker, "a.txt")));
    }

    [Fact]
    public void PartialCaptureFailure_DoesNotLeakDeferredMode()
    {
        Assert.Throws<InvalidOperationException>(() => AtomicFileWriter.Capture(() => throw new InvalidOperationException()));
        var path = Path.Combine(_root, "direct.txt");
        AtomicFileWriter.WriteAllText(path, "ok");
        Assert.True(File.Exists(path));
    }

    [Theory]
    [InlineData("Classification")]
    [InlineData("Detection")]
    [InlineData("Ocr")]
    [InlineData("Location")]
    [InlineData("VlmDetection")]
    public void ModuleViewModels_UseAutoSave(string name)
    {
        var src = Read("ViewModels", name + "ViewModel.cs");
        Assert.Contains("InitAutoSave();", src);
        Assert.Contains("AttachAutoSave(", src);
        Assert.Contains("AutoSave.CaptureIfChanged();", src);
        Assert.Contains("AutoSave.MarkCurrentAsSaved();", src);
        Assert.Contains("AutoSave.TryFlush();", src);
        Assert.Contains("AutoSaveText", Read("Views", name + "Window.xaml"));
    }

    [Fact]
    public void MainWindow_IncludesModuleAutoSaveAndReturnClick()
    {
        var src = Read("Views", "MainWindow.xaml.cs");
        Assert.Contains("tracker.MarkDirty(\"module\"", src);
        Assert.Contains("moduleSave.Flush();", src);
        Assert.Contains("moduleSave.Discard();", src);
        Assert.Contains("NodeLeftClicked += OnFlowNodeLeftClicked", src);
    }

    [Theory]
    [InlineData("GeometricMatchViewModel.cs")]
    [InlineData("SegmentationTrainingViewModel.AutoSearch.cs")]
    public void LongOperations_UseSharedHub(string file)
    {
        var src = Read("ViewModels", file);
        Assert.Contains("hub.TryBegin(", src);
        Assert.Contains("hub.Finish(", src);
    }

    [Theory]
    [InlineData("ElAssemblyViewModel.cs")]
    [InlineData("ElOcrViewModel.cs")]
    public void ElTraining_LoadsImagesAfterHubBegins(string file)
    {
        var src = Read("ViewModels", file);
        var train = src[src.IndexOf("Task TrainAsync()", StringComparison.Ordinal)..];
        Assert.True(train.IndexOf("LoadFullImage", StringComparison.Ordinal) > train.IndexOf("hub.TryBegin(", StringComparison.Ordinal));
    }

    [Fact]
    public void GeometricMatch_EmptyInput_StillWorks()
    {
        var hits = GeometricMatchEngine.Find(new byte[64], 8, 8, 1, [], new GeometricMatchConfig(), null, CancellationToken.None);
        Assert.Empty(hits);
    }

    private static string Read(string dir, string file)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var path = Path.Combine(d.FullName, "src", "VzAiStudio.App", dir, file);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException(file);
    }
}
