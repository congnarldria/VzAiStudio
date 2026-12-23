namespace VzAiStudio.Core.Models;

/// <summary>
/// 工作區描述檔 workspace.vzws.json。
/// </summary>
public sealed class WorkspaceDocument
{
    public string Format { get; set; } = "vzws";
    public int FormatVersion { get; set; } = 1;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset ModifiedUtc { get; set; }
    public List<WorkspaceProjectRef> Projects { get; set; } = new();
}

/// <summary>
/// 工作區內的專案參照。RelativePath 必須是工作區根目錄下的相對路徑。
/// </summary>
public sealed class WorkspaceProjectRef
{
    public string Id { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public string DisplayName { get; set; } = "";
}
