using VzAiStudio.Core.AutoLabeling;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>清單已選模式：依 ImageId 選出對應影像，並依清單編號排序。</summary>
public sealed class AutoLabelSelectedImagesTests
{
    [Fact]
    public void Select_SelectedImages_ReturnsMatchingIdsInListOrder()
    {
        var candidates = Enumerable.Range(1, 6)
            .Select(i => new AutoLabelImageCandidate { ImageId = $"id-{i}", FileName = $"f{i}.png", OneBasedIndex = i })
            .ToList();

        var result = AutoLabelBatchSelection.Select(candidates, new AutoLabelBatchSelectionRequest
        {
            Mode = AutoLabelBatchMode.SelectedImages,
            SelectedImageIds = ["id-5", "id-2", "id-2"]
        });

        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { "id-2", "id-5" }, result.Selected.Select(x => x.ImageId));
        Assert.Equal(new[] { 2, 5 }, result.SelectedOneBasedIndices);
    }

    [Fact]
    public void Select_SelectedImages_EmptyIds_FailsWithTraditionalChinese()
    {
        var candidates = new[]
        {
            new AutoLabelImageCandidate { ImageId = "id-1", FileName = "f1.png", OneBasedIndex = 1 }
        };

        var result = AutoLabelBatchSelection.Select(candidates, new AutoLabelBatchSelectionRequest
        {
            Mode = AutoLabelBatchMode.SelectedImages,
            SelectedImageIds = []
        });

        Assert.False(result.Success);
        Assert.Contains("清單中沒有已選影像", result.Message);
    }
}
