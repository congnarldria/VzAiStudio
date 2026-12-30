using System.Diagnostics;
using VzAiStudio.Core.Segmentation;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>換圖時只有標注 dirty 才寫檔，且排入存檔不阻塞呼叫端。</summary>
public sealed class AnnotationDirtySaveTests
{
    [Fact]
    public void DirtyGate_SkipsCleanSwitch_AndWritesOnlyAfterEdit()
    {
        var gate = new AnnotationDirtySaveGate();
        var writes = 0;
        for (int i = 0; i < 20; i++)
        {
            if (gate.ShouldSave())
                writes++;
        }

        Assert.Equal(0, writes);
        Assert.Equal(0, gate.WriteCount);
        Assert.Equal(20, gate.SkippedCleanCount);

        gate.MarkDirty();
        Assert.True(gate.ShouldSave());
        gate.RecordSuccessfulWrite();
        Assert.Equal(1, gate.WriteCount);
        Assert.False(gate.IsDirty);
        Assert.False(gate.ShouldSave());
    }

    [Fact]
    public void SaveQueue_DoesNotBlockCaller_AndFlushPersistsDirtyCanvas()
    {
        var dir = Path.Combine(Path.GetTempPath(), "VzAiStudioDirtySave", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "mask.bin");
            var queue = new AnnotationSaveQueue();
            var started = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            var sw = Stopwatch.StartNew();
            queue.Enqueue(() =>
            {
                started.Set();
                release.Wait();
                File.WriteAllText(path, "saved");
            });
            Assert.True(started.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), "排入存檔不應阻塞呼叫端。");
            Assert.False(File.Exists(path));
            release.Set();
            queue.Flush();
            Assert.Equal("saved", File.ReadAllText(path));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
