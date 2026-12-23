using VzAiStudio.Core.Services;

namespace VzAiStudio.Tests.TestSupport;

/// <summary>
/// 每個測試使用獨立暫存目錄，結束後盡力刪除。
/// </summary>
internal sealed class TempWorkspace : IDisposable
{
    public string Root { get; }
    public string SettingsDir { get; }
    public StudioSession Session { get; }

    public TempWorkspace()
    {
        Root = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", Guid.NewGuid().ToString("N"));
        SettingsDir = Path.Combine(Root, "_user-settings");
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(SettingsDir);
        Session = new StudioSession(SettingsDir);
    }

    public string CreateWorkspaceFolder(string name = "測試工作區")
    {
        var path = Path.Combine(Root, name);
        Session.CreateWorkspace(path, name);
        return path;
    }

    public string WriteDummyImage(string fileName, byte[]? content = null)
    {
        var path = Path.Combine(Root, "_sources", fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content ?? CreatePngLikeBytes(fileName));
        return path;
    }

    public static byte[] CreatePngLikeBytes(string seed)
    {
        // 測試不依賴真正解碼，只要內容可區分即可。
        var payload = System.Text.Encoding.UTF8.GetBytes("VZIMG:" + seed + ":" + Guid.NewGuid().ToString("N"));
        return payload;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
        catch
        {
            // 測試清理失敗不影響結果判定。
        }
    }
}
