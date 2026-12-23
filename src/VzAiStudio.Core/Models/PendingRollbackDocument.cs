namespace VzAiStudio.Core.Models;

/// <summary>
/// 待套用回退標記。回退當下不覆蓋目前工作記憶，重開專案後才套用。
/// </summary>
public sealed class PendingRollbackDocument
{
    public string Format { get; set; } = "vzrollback";
    public int FormatVersion { get; set; } = 1;
    public string TargetVersionId { get; set; } = "";
    public string TargetVersionName { get; set; } = "";
    public DateTimeOffset RequestedUtc { get; set; }
}
