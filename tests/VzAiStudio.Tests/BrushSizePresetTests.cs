using VzAiStudio.Core.Segmentation;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>筆刷四檔預設大小與自訂顯示。</summary>
public sealed class BrushSizePresetTests
{
    [Fact]
    public void 四檔預設為小中大特大()
    {
        Assert.Equal(new[] { 5, 15, 30, 60 }, BrushSizePresets.All.Select(p => p.Size).ToArray());
        Assert.Equal(new[] { "小", "中", "大", "特大" }, BrushSizePresets.All.Select(p => p.Name).ToArray());
    }

    [Theory]
    [InlineData(5, "小 5 px")]
    [InlineData(15, "中 15 px")]
    [InlineData(30, "大 30 px")]
    [InlineData(60, "特大 60 px")]
    [InlineData(8, "自訂 8 px")]
    [InlineData(512, "自訂 512 px")]
    public void 顯示文字在四檔與自訂之間正確(int size, string expected)
    {
        Assert.Equal(expected, BrushSizePresets.DisplayText(size));
        Assert.Equal(BrushSizePresets.All.Any(p => p.Size == size), BrushSizePresets.IsPreset(size));
    }

    [Fact]
    public void 工作區下拉選單與偏好設定有接上()
    {
        var root = FindRepoRoot();
        var xaml = File.ReadAllText(Path.Combine(root, "src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml"));
        Assert.Contains("BrushSizePresetCombo", xaml);
        var combo = xaml.IndexOf("BrushSizePresetCombo", StringComparison.Ordinal);
        var brush = xaml.IndexOf("ToolCircleBrushButton", StringComparison.Ordinal);
        Assert.True(combo > brush, "預設大小下拉選單應放在筆刷 icon 附近。");
        var vm = File.ReadAllText(Path.Combine(root, "src", "VzAiStudio.App", "ViewModels", "SegmentationViewModel.cs"));
        Assert.Contains("SyncBrushSizePresetItems", vm);
        Assert.Contains("SegmentationBrushSize", vm);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "VzAiStudio.sln")) && !Directory.Exists(Path.Combine(dir.FullName, "src")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到專案根目錄。");
    }
}
