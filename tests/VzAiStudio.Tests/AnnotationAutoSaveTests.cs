using VzAiStudio.Core.IO;
using VzAiStudio.Core.Services;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>標注自動儲存的去抖動合併、原子寫入與離開前髒狀態判斷。</summary>
public sealed class AnnotationAutoSaveTests
{
    [Fact]
    public async Task 連續編輯會合併成一次寫入()
    {
        var coordinator = new DebouncedSaveCoordinator(TimeSpan.FromMilliseconds(400));
        int writes = 0;
        int last = 0;
        for (int i = 1; i <= 5; i++)
        {
            int value = i;
            coordinator.NotifyChanged("image-a", () =>
            {
                Interlocked.Increment(ref writes);
                last = value;
                return Task.CompletedTask;
            });
            await Task.Delay(40);
        }

        await coordinator.FlushAsync();
        Assert.Equal(1, writes);
        Assert.Equal(5, last);
    }

    [Fact]
    public async Task 同一張圖的寫入不會並發()
    {
        var coordinator = new DebouncedSaveCoordinator(TimeSpan.FromMilliseconds(20));
        int concurrent = 0;
        int maxConcurrent = 0;
        async Task Write()
        {
            int now = Interlocked.Increment(ref concurrent);
            maxConcurrent = Math.Max(maxConcurrent, now);
            await Task.Delay(80);
            Interlocked.Decrement(ref concurrent);
        }

        coordinator.NotifyChanged("same", Write);
        await Task.Delay(40);
        coordinator.NotifyChanged("same", Write);
        await coordinator.FlushAsync();
        Assert.Equal(1, maxConcurrent);
    }

    [Fact]
    public void 原子寫入會覆蓋目標且不留下暫存檔()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vz-autosave-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "mask.bin");
            AtomicFileWriter.WriteAllBytes(path, [1, 2, 3]);
            AtomicFileWriter.WriteAllBytes(path, [9, 8]);
            Assert.Equal(new byte[] { 9, 8 }, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void 髒狀態決定離開前的提示文字()
    {
        var tracker = new UnsavedChangeTracker();
        Assert.True(tracker.IsClean);
        Assert.Equal("所有標註與設定都已自動儲存，確定要離開嗎？", tracker.BuildCloseMessage());

        tracker.MarkDirty("seg", "分割標注");
        Assert.False(tracker.IsClean);
        Assert.Contains("分割標注", tracker.BuildCloseMessage());
        Assert.Contains("尚未儲存", tracker.BuildCloseMessage());

        tracker.MarkClean("seg");
        Assert.True(tracker.IsClean);
        Assert.Equal("所有標註與設定都已自動儲存，確定要離開嗎？", tracker.BuildCloseMessage());
    }

    [Fact]
    public async Task 丟棄尚未寫入的內容後不會再寫入()
    {
        var coordinator = new DebouncedSaveCoordinator(TimeSpan.FromMilliseconds(300));
        int writes = 0;
        coordinator.NotifyChanged("image-a", () =>
        {
            Interlocked.Increment(ref writes);
            return Task.CompletedTask;
        });
        coordinator.DiscardPending();
        await Task.Delay(450);
        Assert.Equal(0, writes);
    }
}
