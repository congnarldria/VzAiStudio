namespace VzAiStudio.Core.Models;

/// <summary>
/// 工作區本機設定 workspace-settings.json：最近作用中專案與已開啟清單。
/// </summary>
public sealed class WorkspaceSettingsDocument
{
    public string Format { get; set; } = "vzwsset";
    public int FormatVersion { get; set; } = 1;
    public string? LastActiveProjectId { get; set; }
    public List<string> OpenedProjectIds { get; set; } = new();
}
