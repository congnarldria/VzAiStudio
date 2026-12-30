using VzAiStudio.Core.Services;

namespace VzAiStudio.ClassWeight.Tests;

/// <summary>每個測試使用獨立暫存目錄。</summary>
internal sealed class TempWorkspace : IDisposable
{
    public string Root { get; }
    public StudioSession Session { get; }

    public TempWorkspace()
    {
        Root = Path.Combine(Path.GetTempPath(), "VzAiStudioClassWeightTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Session = new StudioSession(Path.Combine(Root, "_user-settings"));
    }

    public void CreateWorkspaceFolder(string name = "測試工作區")
    {
        var path = Path.Combine(Root, name);
        Session.CreateWorkspace(path, name);
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, true); } catch { }
    }
}
