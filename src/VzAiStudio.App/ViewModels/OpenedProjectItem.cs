namespace VzAiStudio.App.ViewModels;

/// <summary>
/// 工具列「目前工程」下拉清單項目。
/// </summary>
public sealed class OpenedProjectItem
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Path { get; init; }
    public string DisplayText => Name;
}
