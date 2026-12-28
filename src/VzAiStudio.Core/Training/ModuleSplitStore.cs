using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Training;

/// <summary>定位／OCR／裝配檢查共用的訓練／驗證集切分讀寫。</summary>
public static class ModuleSplitStore
{
    /// <summary>讀取 split.json；不存在時回傳空白劃分。</summary>
    public static DatasetSplitDocument LoadOrDefault(string nodeDir, string nodeId)
    {
        var path = Path.Combine(nodeDir, StudioFormat.SplitFileName);
        if (!File.Exists(path))
            return new DatasetSplitDocument { NodeId = nodeId };
        var doc = JsonFileStore.Read<DatasetSplitDocument>(path, "資料劃分檔");
        doc.TrainImageIds ??= [];
        doc.TestImageIds ??= [];
        doc.RecommendedImageIds ??= [];
        return doc;
    }

    /// <summary>寫入 split.json。</summary>
    public static void Save(string nodeDir, DatasetSplitDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        document.NodeId = SegmentationService.ValidateId(document.NodeId, "節點識別碼");
        document.Format = StudioFormat.SplitFormatId;
        Directory.CreateDirectory(nodeDir);
        JsonFileStore.Write(Path.Combine(nodeDir, StudioFormat.SplitFileName), document);
    }
}
