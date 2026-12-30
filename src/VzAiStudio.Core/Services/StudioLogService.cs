namespace VzAiStudio.Core.Services;

public sealed class StudioLogEntry
{
    public DateTimeOffset TimeUtc { get; set; } = DateTimeOffset.UtcNow;
    public string Level { get; set; } = "資訊";
    public string Message { get; set; } = "";
}

/// <summary>內建日誌。可篩選層級並匯出。</summary>
public sealed class StudioLogService
{
    private readonly string _directory;
    private readonly string _file;
    private readonly object _gate = new();

    public StudioLogService(string userSettingsDirectory)
    {
        _directory = Path.Combine(userSettingsDirectory, "logs");
        Directory.CreateDirectory(_directory);
        _file = Path.Combine(_directory, "studio.log");
    }

    public string DirectoryPath => _directory;
    public string FilePath => _file;

    public void Info(string message) => Write("資訊", message);

    public void Error(string title, string message, Exception? exception = null)
    {
        var detail = exception is null ? message : message + "\n" + exception;
        Write("錯誤", string.IsNullOrWhiteSpace(title) ? detail : title + "：" + detail);
    }

    public void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}\t{level}\t{message}{Environment.NewLine}";
        lock (_gate)
            File.AppendAllText(_file, line);
    }

    public List<StudioLogEntry> Read(string? levelFilter = null)
    {
        if (!File.Exists(_file))
            return new List<StudioLogEntry>();
        var list = new List<StudioLogEntry>();
        foreach (var line in File.ReadAllLines(_file))
        {
            var parts = line.Split('\t');
            if (parts.Length < 3)
                continue;
            var entry = new StudioLogEntry
            {
                TimeUtc = DateTimeOffset.TryParse(parts[0], out var t) ? t : DateTimeOffset.Now,
                Level = parts[1],
                Message = string.Join('\t', parts.Skip(2))
            };
            if (!string.IsNullOrWhiteSpace(levelFilter) &&
                !string.Equals(levelFilter, "全部", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(entry.Level, levelFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            list.Add(entry);
        }

        return list;
    }

    public string Export(string destinationPath, string? levelFilter = null)
    {
        var lines = Read(levelFilter).Select(e => $"{e.TimeUtc:yyyy-MM-dd HH:mm:ss}\t{e.Level}\t{e.Message}");
        File.WriteAllLines(destinationPath, lines);
        return destinationPath;
    }
}
