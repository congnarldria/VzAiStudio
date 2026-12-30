using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.ViewModels;

/// <summary>兩段式流程下的個體樣本。</summary>
public sealed partial class SegmentationTrainingViewModel
{
    /// <summary>評估清單顯示用：個體樣本會標出是第幾個個體。</summary>
    private string DescribeSample(string id)
    {
        var origin = InstancePredictionStore.OriginId(id);
        var img = _session.ActiveProject?.Catalog.Images.FirstOrDefault(i => i.Id == id)
            ?? _session.ActiveProject?.Catalog.Images.FirstOrDefault(i => i.Id == origin);
        if (img is null) return id;
        return img.FileName + (img.Id == id ? "" : "｜個體 " + id[(img.Id.Length + 6)..]) + "  (" + id + ")";
    }
}
