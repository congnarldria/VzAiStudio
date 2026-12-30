using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.Templates;

/// <summary>
/// 自訂模板存放在使用者資料夾，例如 %LOCALAPPDATA%\VzAiStudio\templates\。
/// 內建模板只存在程式內，不能刪除。
/// </summary>
public sealed class FlowTemplateStore
{
    private readonly string _directory;

    public FlowTemplateStore(string? userSettingsDirectory = null)
    {
        var root = string.IsNullOrWhiteSpace(userSettingsDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VzAiStudio")
            : userSettingsDirectory;
        _directory = Path.Combine(root, StudioFormat.TemplatesFolderName);
    }

    public string DirectoryPath => _directory;

    public IReadOnlyList<FlowTemplateListItem> List()
    {
        var items = new List<FlowTemplateListItem>();
        foreach (var builtIn in BuiltInFlowTemplates.All())
        {
            items.Add(new FlowTemplateListItem
            {
                Id = builtIn.Id,
                Name = builtIn.Name,
                Description = builtIn.Description,
                BuiltIn = true
            });
        }

        if (!Directory.Exists(_directory))
            return items;

        foreach (var file in Directory.GetFiles(_directory, "*" + StudioFormat.FlowTemplateFileSuffix).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var doc = FlowTemplateSerializer.ReadFile(file);
                if (BuiltInFlowTemplates.IsBuiltInId(doc.Id))
                    continue;
                items.Add(new FlowTemplateListItem
                {
                    Id = doc.Id,
                    Name = doc.Name,
                    Description = doc.Description,
                    BuiltIn = false,
                    FilePath = file
                });
            }
            catch (StudioException)
            {
                items.Add(new FlowTemplateListItem
                {
                    Id = Path.GetFileNameWithoutExtension(file),
                    Name = Path.GetFileName(file),
                    Description = "此檔無法讀取，請檢查 JSON 內容。",
                    BuiltIn = false,
                    FilePath = file
                });
            }
        }

        return items;
    }

    public FlowTemplateDocument Load(string id)
    {
        var builtIn = BuiltInFlowTemplates.Find(id);
        if (builtIn is not null)
            return builtIn.Clone();

        var path = FindCustomPath(id) ?? throw new StudioException($"找不到模板：{id}");
        return FlowTemplateSerializer.ReadFile(path);
    }

    public FlowTemplateDocument SaveCustom(FlowTemplateDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        FlowTemplateSerializer.Normalize(document);
        document.Name = NameRules.ValidateDisplayName(document.Name, "模板");
        if (BuiltInFlowTemplates.IsBuiltInId(document.Id) || document.BuiltIn)
        {
            document.Id = Guid.NewGuid().ToString("N");
            document.BuiltIn = false;
        }

        document.BuiltIn = false;
        document.ModifiedUtc = DateTimeOffset.UtcNow;
        if (document.CreatedUtc == default)
            document.CreatedUtc = document.ModifiedUtc;

        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, SanitizeFileName(document.Id) + StudioFormat.FlowTemplateFileSuffix);
        FlowTemplateSerializer.WriteFile(path, document);
        return document;
    }

    public FlowTemplateDocument Rename(string id, string newName)
    {
        EnsureCustom(id, "重新命名");
        var doc = Load(id);
        doc.Name = NameRules.ValidateDisplayName(newName, "模板");
        return SaveCustom(doc);
    }

    public void Delete(string id)
    {
        EnsureCustom(id, "刪除");
        var path = FindCustomPath(id) ?? throw new StudioException($"找不到自訂模板：{id}");
        File.Delete(path);
    }

    public FlowTemplateDocument Duplicate(string id, string? newName = null)
    {
        var source = Load(id);
        source.Id = Guid.NewGuid().ToString("N");
        source.BuiltIn = false;
        source.Name = NameRules.ValidateDisplayName(
            string.IsNullOrWhiteSpace(newName) ? source.Name + " 複本" : newName, "模板");
        source.CreatedUtc = DateTimeOffset.UtcNow;
        source.ModifiedUtc = source.CreatedUtc;
        return SaveCustom(source);
    }

    public FlowTemplateDocument ImportFile(string path)
    {
        var doc = FlowTemplateSerializer.ReadFile(path);
        doc.BuiltIn = false;
        if (BuiltInFlowTemplates.IsBuiltInId(doc.Id) || FindCustomPath(doc.Id) is not null)
            doc.Id = Guid.NewGuid().ToString("N");
        return SaveCustom(doc);
    }

    public void ExportFile(string id, string path)
    {
        var doc = Load(id);
        doc.BuiltIn = false;
        FlowTemplateSerializer.WriteFile(path, doc);
    }

    public string? FindCustomPath(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !Directory.Exists(_directory))
            return null;
        var direct = Path.Combine(_directory, SanitizeFileName(id) + StudioFormat.FlowTemplateFileSuffix);
        if (File.Exists(direct))
            return direct;

        foreach (var file in Directory.GetFiles(_directory, "*" + StudioFormat.FlowTemplateFileSuffix))
        {
            try
            {
                var doc = FlowTemplateSerializer.ReadFile(file);
                if (string.Equals(doc.Id, id, StringComparison.OrdinalIgnoreCase))
                    return file;
            }
            catch (StudioException)
            {
                // 略過損毀檔，清單仍會列出。
            }
        }

        return null;
    }

    private void EnsureCustom(string id, string action)
    {
        if (BuiltInFlowTemplates.IsBuiltInId(id))
            throw new StudioException($"內建模板不能{action}。請先另存成自訂版本再修改。");
    }

    private static string SanitizeFileName(string id)
    {
        var trimmed = (id ?? "").Trim();
        foreach (var c in Path.GetInvalidFileNameChars())
            trimmed = trimmed.Replace(c, '_');
        return string.IsNullOrWhiteSpace(trimmed) ? Guid.NewGuid().ToString("N") : trimmed;
    }
}
