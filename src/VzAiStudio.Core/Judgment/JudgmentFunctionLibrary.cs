using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.Judgment;

/// <summary>
/// 判定標準函數庫。支援新增、命名、編輯、刪除、註冊／取消註冊。
/// 保存於軟體共用設定路徑，並可隨專案序列化快照。
/// </summary>
public sealed class JudgmentFunctionLibrary
{
    public const string SharedFileName = "judgment-functions.vzjfn.json";

    private readonly string _sharedPath;

    public JudgmentFunctionLibrary(string userSettingsDirectory)
    {
        if (string.IsNullOrWhiteSpace(userSettingsDirectory))
            throw new ArgumentException("使用者設定目錄不可為空白。", nameof(userSettingsDirectory));
        Directory.CreateDirectory(userSettingsDirectory);
        _sharedPath = Path.Combine(userSettingsDirectory, SharedFileName);
    }

    public string SharedPath => _sharedPath;

    public JudgmentFunctionLibraryDocument LoadShared()
    {
        if (!File.Exists(_sharedPath))
            return new JudgmentFunctionLibraryDocument();
        var doc = JsonFileStore.Read<JudgmentFunctionLibraryDocument>(_sharedPath, "判定標準函數庫");
        Normalize(doc);
        return doc;
    }

    public void SaveShared(JudgmentFunctionLibraryDocument document)
    {
        Normalize(document);
        JsonFileStore.Write(_sharedPath, document);
    }

    public JudgmentLibraryFunction Add(JudgmentFunctionLibraryDocument document, string name, string source)
    {
        var fn = new JudgmentLibraryFunction
        {
            Name = ValidateName(document, name, exceptId: null),
            Source = source ?? "",
            Registered = true
        };
        document.Functions.Add(fn);
        return fn;
    }

    public void Rename(JudgmentFunctionLibraryDocument document, string id, string newName)
    {
        var fn = Require(document, id);
        fn.Name = ValidateName(document, newName, id);
    }

    public void UpdateSource(JudgmentFunctionLibraryDocument document, string id, string source)
    {
        Require(document, id).Source = source ?? "";
    }

    public void Delete(JudgmentFunctionLibraryDocument document, string id)
    {
        var fn = Require(document, id);
        document.Functions.Remove(fn);
    }

    public void SetRegistered(JudgmentFunctionLibraryDocument document, string id, bool registered)
    {
        Require(document, id).Registered = registered;
    }

    public IReadOnlyList<JudgmentLibraryFunction> Registered(JudgmentFunctionLibraryDocument document) =>
        document.Functions.Where(f => f.Registered).ToList();

    public string BuildCompileUnitPrefix(JudgmentFunctionLibraryDocument document)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var fn in Registered(document))
        {
            sb.AppendLine($"// 已註冊函數：{fn.Name}");
            sb.AppendLine(fn.Source);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public string InsertCallTemplate(JudgmentLibraryFunction function)
    {
        var name = function.Name.Trim();
        if (name.Contains('('))
            return name.EndsWith(';') ? name : name + ";";
        return $"{name}();";
    }

    public static void SaveProjectSnapshot(string projectRoot, JudgmentFunctionLibraryDocument document)
    {
        Normalize(document);
        var dir = Path.Combine(projectRoot, StudioFormat.JudgmentsFolderName);
        Directory.CreateDirectory(dir);
        JsonFileStore.Write(Path.Combine(dir, StudioFormat.JudgmentFunctionSnapshotFileName), document);
    }

    public static JudgmentFunctionLibraryDocument LoadProjectSnapshot(string projectRoot)
    {
        var path = Path.Combine(projectRoot, StudioFormat.JudgmentsFolderName, StudioFormat.JudgmentFunctionSnapshotFileName);
        if (!File.Exists(path))
            return new JudgmentFunctionLibraryDocument();
        var doc = JsonFileStore.Read<JudgmentFunctionLibraryDocument>(path, "專案判定函數庫快照");
        Normalize(doc);
        return doc;
    }

    private static void Normalize(JudgmentFunctionLibraryDocument document)
    {
        document.Format = StudioFormat.JudgmentFunctionFormatId;
        document.FormatVersion = StudioFormat.CurrentFormatVersion;
        document.Functions ??= new List<JudgmentLibraryFunction>();
        foreach (var fn in document.Functions)
        {
            fn.Id = string.IsNullOrWhiteSpace(fn.Id) ? Guid.NewGuid().ToString("N") : fn.Id;
            fn.Name ??= "未命名函數";
            fn.Source ??= "";
        }
    }

    private static JudgmentLibraryFunction Require(JudgmentFunctionLibraryDocument document, string id) =>
        document.Functions.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? throw new StudioException("找不到指定的判定函數。");

    private static string ValidateName(JudgmentFunctionLibraryDocument document, string name, string? exceptId)
    {
        var trimmed = NameRules.ValidateDisplayName(name, "判定函數");
        if (!IsIdentifier(trimmed))
            throw new StudioException("判定函數名稱必須是合法的 C# 識別名稱，且不可含空白。");
        if (document.Functions.Any(f =>
                !string.Equals(f.Id, exceptId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(f.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
            throw new StudioException($"判定函數名稱重複：{trimmed}");
        return trimmed;
    }

    private static bool IsIdentifier(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !(char.IsLetter(name[0]) || name[0] == '_'))
            return false;
        return name.All(ch => char.IsLetterOrDigit(ch) || ch == '_');
    }
}
