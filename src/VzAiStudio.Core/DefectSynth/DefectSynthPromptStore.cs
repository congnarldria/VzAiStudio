using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.DefectSynth;

/// <summary>使用者自訂提示詞。存在使用者設定目錄，下次可直接選。</summary>
public sealed class DefectSynthPromptStore
{
    public const string FileName = "defect-synth-prompts.json";

    private readonly string _path;

    public DefectSynthPromptStore(string? settingsDirectory)
    {
        var dir = string.IsNullOrWhiteSpace(settingsDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VzAiStudio")
            : settingsDirectory;
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, FileName);
    }

    public List<string> Load()
    {
        if (!File.Exists(_path))
            return [];
        try
        {
            var doc = JsonFileStore.Read<PromptDocument>(_path, "缺陷生成提示詞");
            return doc.Prompts
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public List<string> Save(string prompt)
    {
        var text = (prompt ?? "").Trim();
        var list = Load();
        if (text.Length == 0)
            return list;
        list.RemoveAll(p => string.Equals(p, text, StringComparison.Ordinal));
        list.Insert(0, text);
        JsonFileStore.Write(_path, new PromptDocument { Prompts = list });
        return list;
    }

    private sealed class PromptDocument
    {
        public List<string> Prompts { get; set; } = [];
    }
}
