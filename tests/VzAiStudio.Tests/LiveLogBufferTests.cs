using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>
/// 即時記錄：記憶體環狀緩衝區、等級篩選、關鍵字搜尋、行數上限，以及寫檔後推送。
/// 這些邏輯不依賴 WPF，可在 Linux 建置環境直接跑。
/// </summary>
public sealed class LiveLogBufferTests
{
    [Fact]
    public void MemoryBuffer_KeepsOnlyNewestLinesWhenCapacityExceeded()
    {
        var buffer = new StudioLogMemoryBuffer(capacity: 5);
        for (int i = 1; i <= 8; i++)
            buffer.Publish("資訊", "列" + i, DateTimeOffset.Now);

        var snapshot = buffer.Snapshot();
        Assert.Equal(5, snapshot.Count);
        Assert.Equal("列4", snapshot[0].Message);
        Assert.Equal("列8", snapshot[^1].Message);
        Assert.Equal(8, buffer.Sequence);
        Assert.Equal(3, buffer.SnapshotAfter(5).Count);
    }

    [Fact]
    public void MemoryBuffer_SubscriberReceivesPublishedLinesAndStopsAfterDispose()
    {
        var buffer = new StudioLogMemoryBuffer(capacity: 16);
        var received = new List<string>();
        var sub = buffer.Subscribe(line => received.Add(line.Message));
        buffer.Publish("資訊", "第一筆", DateTimeOffset.Now);
        buffer.Publish("警告", "第二筆", DateTimeOffset.Now);
        sub.Dispose();
        buffer.Publish("錯誤", "第三筆", DateTimeOffset.Now);

        Assert.Equal(new[] { "第一筆", "第二筆" }, received);
    }

    [Fact]
    public void LiveBuffer_FiltersByLevelAndKeyword()
    {
        var live = new StudioLogLiveBuffer();
        live.Append(Line("資訊", "開啟工程：測試工程"));
        live.Append(Line("警告", "磁碟空間偏低"));
        live.Append(Line("錯誤", "訓練失敗：找不到模型"));
        live.Append(Line("BINDING_ERROR", "無法解析屬性 RoiTemplateSummaryText"));

        live.SetLevelFilter(new[] { "警告", "錯誤" });
        var byLevel = live.GetVisibleLines();
        Assert.Equal(2, byLevel.Count);
        Assert.All(byLevel, line => Assert.True(line.Level is "警告" or "錯誤"));

        live.SetLevelFilter(new[] { "全部" });
        live.SetKeyword("訓練");
        var byKeyword = live.GetVisibleLines();
        Assert.Single(byKeyword);
        Assert.Contains("訓練失敗", byKeyword[0].Message);

        live.SetKeyword("roi");
        var caseInsensitive = live.GetVisibleLines();
        Assert.Single(caseInsensitive);
        Assert.Equal("BINDING_ERROR", caseInsensitive[0].Level);
    }

    [Fact]
    public void LiveBuffer_EnforcesDisplayLineLimitAndClearScreenDoesNotNeedFile()
    {
        var live = new StudioLogLiveBuffer(displayLimit: 10);
        for (int i = 0; i < 25; i++)
            live.Append(Line("資訊", "步驟 " + i));

        Assert.Equal(10, live.SourceCount);
        Assert.Equal("步驟 15", live.SourceLines[0].Message);
        Assert.Equal(10, live.GetVisibleLines().Count);

        live.SetKeyword("步驟 2");
        var filtered = live.GetVisibleLines();
        Assert.Contains(filtered, l => l.Message == "步驟 20");
        Assert.DoesNotContain(filtered, l => l.Message == "步驟 15");

        live.ClearScreen();
        Assert.Equal(0, live.SourceCount);
        Assert.Empty(live.GetVisibleLines());
    }

    [Fact]
    public void Parser_MergesExceptionContinuationLinesAndReadsRecentFromRotatedFiles()
    {
        var parsed = StudioLogParser.ParseLines(new[]
        {
            "2026-12-29 11:00:00.000\t資訊\t開始",
            "2026-12-29 11:00:01.000\t錯誤\t[單元測試] 發生錯誤",
            "System.InvalidOperationException: 外層錯誤",
            "   at Demo.Run()",
            "2026-12-29 11:00:02.000\t警告\t結束"
        });
        Assert.Equal(3, parsed.Count);
        Assert.Contains("外層錯誤", parsed[1].Message);
        Assert.Contains("Demo.Run()", parsed[1].DisplayText);

        var root = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "logs"));
        try
        {
            var current = Path.Combine(root, "logs", "studio.log");
            File.WriteAllLines(current + ".1", new[]
            {
                "2026-12-29 10:00:00.000\t資訊\t舊檔一",
                "2026-12-29 10:00:01.000\t資訊\t舊檔二"
            });
            File.WriteAllLines(current, new[]
            {
                "2026-12-29 11:00:00.000\t資訊\t新檔一",
                "2026-12-29 11:00:01.000\t錯誤\t新檔二"
            });

            var recent = StudioLogParser.ReadRecent(current, keepFiles: 5, maxEntries: 3);
            Assert.Equal(3, recent.Count);
            Assert.Equal("舊檔二", recent[0].Message);
            Assert.Equal("新檔二", recent[^1].Message);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void StudioLogService_WriteStillCreatesFileAndPublishesToSharedMemoryBuffer()
    {
        var root = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var log = new StudioLogService(root);
            var other = new StudioLogService(root);
            Assert.Same(log.LiveBuffer, other.LiveBuffer);

            var received = new List<StudioLogLiveLine>();
            using var sub = log.LiveBuffer.Subscribe(line => received.Add(line));
            log.Info("即時推送測試");
            log.Error("即時記錄", "寫檔後應出現在緩衝區");

            Assert.True(File.Exists(log.FilePath));
            var text = File.ReadAllText(log.FilePath);
            Assert.Contains("即時推送測試", text);
            Assert.Contains("寫檔後應出現在緩衝區", text);

            Assert.Equal(2, received.Count);
            Assert.Equal("資訊", received[0].Level);
            Assert.Equal("錯誤", received[1].Level);

            var (recent, sequence) = log.ReadRecentForLiveView(2000);
            Assert.Equal(2, recent.Count);
            Assert.Equal(sequence, log.LiveBuffer.Sequence);
            Assert.Contains(recent, l => l.Message.Contains("即時推送測試"));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void Preferences_ClampAndPersistLiveLogPanelState()
    {
        var pref = new StudioPreferencesDocument
        {
            ShowLiveLogPanel = true,
            LiveLogPanelHeight = 12
        };
        pref.Clamp();
        Assert.True(pref.ShowLiveLogPanel);
        Assert.Equal(StudioLogLiveLimits.MinPanelHeight, pref.LiveLogPanelHeight);

        pref.LiveLogPanelHeight = 9000;
        pref.Clamp();
        Assert.Equal(StudioLogLiveLimits.MaxPanelHeight, pref.LiveLogPanelHeight);

        var root = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var service = new StudioPreferencesService(root);
            service.SavePreferences(new StudioPreferencesDocument
            {
                ShowLiveLogPanel = true,
                LiveLogPanelHeight = 240
            });
            var loaded = service.LoadPreferences();
            Assert.True(loaded.ShowLiveLogPanel);
            Assert.Equal(240, loaded.LiveLogPanelHeight);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void ShortcutCatalog_IncludesLiveLogPanelGestures()
    {
        Assert.Contains(ShortcutCatalog.All, s => s.Gesture == "Ctrl+L" && s.Action.Contains("即時記錄"));
        Assert.Contains(ShortcutCatalog.All, s => s.Gesture == "F12" && s.Action.Contains("即時記錄"));
    }

    private static StudioLogLiveLine Line(string level, string message) => new()
    {
        Time = DateTimeOffset.Now,
        Level = level,
        Message = message,
        DisplayText = StudioLogLiveLine.FormatDisplay(DateTimeOffset.Now, level, message)
    };
}
