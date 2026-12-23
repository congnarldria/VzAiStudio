using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.Services;

public enum TrainingQueueStatus
{
    Pending = 0,
    Running = 1,
    Completed = 2,
    Failed = 3,
    Cancelled = 4
}

public sealed class TrainingQueueItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ProjectRoot { get; set; } = "";
    public string NodeId { get; set; } = "";
    public string TypeId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public int Order { get; set; }
    public TrainingQueueStatus Status { get; set; } = TrainingQueueStatus.Pending;
    public string Message { get; set; } = "";
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class TrainingQueueDocument
{
    public string Format { get; set; } = "vzqueue";
    public int FormatVersion { get; set; } = 1;
    public List<TrainingQueueItem> Items { get; set; } = new();
}

/// <summary>訓練任務佇列：檢視、排序、取消。</summary>
public sealed class TrainingQueueService
{
    private readonly string _path;

    public TrainingQueueService(string userSettingsDirectory)
    {
        Directory.CreateDirectory(userSettingsDirectory);
        _path = Path.Combine(userSettingsDirectory, "training-queue.json");
    }

    public TrainingQueueDocument Load()
    {
        if (!File.Exists(_path))
            return new TrainingQueueDocument();
        var doc = JsonFileStore.Read<TrainingQueueDocument>(_path, "訓練佇列");
        doc.Items ??= new List<TrainingQueueItem>();
        return doc;
    }

    public void Save(TrainingQueueDocument document)
    {
        document.Items = document.Items.OrderBy(i => i.Order).ToList();
        JsonFileStore.Write(_path, document);
    }

    public TrainingQueueItem Enqueue(string projectRoot, string nodeId, string typeId, string displayName)
    {
        var doc = Load();
        var item = new TrainingQueueItem
        {
            ProjectRoot = projectRoot,
            NodeId = nodeId,
            TypeId = typeId,
            DisplayName = displayName,
            Order = doc.Items.Count == 0 ? 1 : doc.Items.Max(i => i.Order) + 1
        };
        doc.Items.Add(item);
        Save(doc);
        return item;
    }

    public void Move(string itemId, int delta)
    {
        var doc = Load();
        var ordered = doc.Items.OrderBy(i => i.Order).ToList();
        int index = ordered.FindIndex(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            throw new StudioException("找不到訓練佇列項目。");
        int target = Math.Clamp(index + delta, 0, ordered.Count - 1);
        (ordered[index], ordered[target]) = (ordered[target], ordered[index]);
        for (int i = 0; i < ordered.Count; i++)
            ordered[i].Order = i + 1;
        doc.Items = ordered;
        Save(doc);
    }

    public void Cancel(string itemId)
    {
        var doc = Load();
        var item = doc.Items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase))
            ?? throw new StudioException("找不到訓練佇列項目。");
        if (item.Status is TrainingQueueStatus.Completed or TrainingQueueStatus.Failed)
            throw new StudioException("已完成或失敗的任務不能取消。");
        item.Status = TrainingQueueStatus.Cancelled;
        item.Message = "使用者已取消。";
        Save(doc);
    }
}
