using VzAiStudio.Core.AutoLabeling;
using Xunit;

namespace VzAiStudio.Tests;

public sealed class AutoPixelLabelDisplayNameTests
{
    [Fact]
    public void LocalEdgeFeatureMask_ShowsNewDisplayName_AndKeepsProviderId()
    {
        var provider = AutoLabelProviderCatalog.FindById("local-edge-feature-mask");

        Assert.NotNull(provider);
        Assert.Equal("local-edge-feature-mask", provider!.Id);
        Assert.Equal("自動像素標記（免訓練，CPU）", provider.DisplayName);
        Assert.Equal("[本地可用] 自動像素標記（免訓練，CPU）（不規則遮罩）", provider.ComboDisplayText);
        Assert.False(provider.RequiresInternet);
        Assert.True(provider.SupportsPixelIrregularMask);
    }
}
