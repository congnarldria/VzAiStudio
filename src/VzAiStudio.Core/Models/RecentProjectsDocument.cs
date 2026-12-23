namespace VzAiStudio.Core.Models;

/// <summary>
/// 最近開啟專案清單。
/// </summary>
public sealed class RecentProjectsDocument
{
    public string Format { get; set; } = "vzrecent";
    public int FormatVersion { get; set; } = 1;
    public List<RecentProjectEntry> Items { get; set; } = new();
}

public sealed class RecentProjectEntry
{
    public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public DateTimeOffset LastOpenedUtc { get; set; }
    public bool IsMissing { get; set; }
}
