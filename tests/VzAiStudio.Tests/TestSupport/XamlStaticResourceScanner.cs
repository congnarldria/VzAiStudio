using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace VzAiStudio.Tests.TestSupport;

/// <summary>
/// 純 XML 掃描 WPF XAML 的 StaticResource 參照。不載入 WPF，可在 Linux 執行。
/// WPF 的 StaticResource 只能參照同一份 ResourceDictionary 裡已經出現過的 x:Key。
/// </summary>
internal static class XamlStaticResourceScanner
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly Regex StaticResourceRegex = new(
        @"\{StaticResource\s+(?:ResourceKey\s*=\s*)?([^}]+)\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IReadOnlyList<string> ScanDictionaryOrder(string xamlPath)
    {
        var document = Load(xamlPath);
        var defined = new HashSet<string>(StringComparer.Ordinal);
        var issues = new List<string>();
        WalkDictionary(document.Root!, defined, issues, xamlPath, requireDefinedBeforeUse: true);
        return issues;
    }

    public static IReadOnlyCollection<string> CollectDefinedKeys(string xamlPath)
    {
        var document = Load(xamlPath);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in document.Descendants())
        {
            var key = ReadSimpleKey(element);
            if (key is not null)
                keys.Add(key);
        }

        return keys;
    }

    public static IReadOnlyList<string> ScanFileReferences(
        string xamlPath,
        IReadOnlyCollection<string> applicationKeys)
    {
        var document = Load(xamlPath);
        var localDefined = new HashSet<string>(StringComparer.Ordinal);
        var issues = new List<string>();
        var available = new HashSet<string>(applicationKeys, StringComparer.Ordinal);

        WalkFile(document.Root!, available, localDefined, issues, xamlPath);
        return issues;
    }

    public static string FindAppProjectRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "VzAiStudio.App");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(dir.FullName, "VzAiStudio.sln")))
                return candidate;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("找不到 VzAiStudio.App 專案根目錄，無法掃描 XAML。");
    }

    private static XDocument Load(string path)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true
        };
        using var reader = XmlReader.Create(path, settings);
        return XDocument.Load(reader, LoadOptions.SetLineInfo);
    }

    private static void WalkDictionary(
        XElement element,
        HashSet<string> defined,
        List<string> issues,
        string path,
        bool requireDefinedBeforeUse)
    {
        CheckElementReferences(element, defined, issues, path, requireDefinedBeforeUse);

        foreach (var child in element.Elements())
            WalkDictionary(child, defined, issues, path, requireDefinedBeforeUse);

        var key = ReadSimpleKey(element);
        if (key is not null)
            defined.Add(key);
    }

    private static void WalkFile(
        XElement element,
        HashSet<string> applicationKeys,
        HashSet<string> localDefined,
        List<string> issues,
        string path)
    {
        var available = new HashSet<string>(applicationKeys, StringComparer.Ordinal);
        foreach (var key in localDefined)
            available.Add(key);

        CheckElementReferences(element, available, issues, path, requireDefinedBeforeUse: true);

        foreach (var child in element.Elements())
            WalkFile(child, applicationKeys, localDefined, issues, path);

        var localKey = ReadSimpleKey(element);
        if (localKey is not null)
            localDefined.Add(localKey);
    }

    private static void CheckElementReferences(
        XElement element,
        HashSet<string> defined,
        List<string> issues,
        string path,
        bool requireDefinedBeforeUse)
    {
        foreach (var attribute in element.Attributes())
        {
            foreach (var key in ExtractStaticResourceKeys(attribute.Value))
            {
                if (IsBuiltInKey(key))
                    continue;

                if (!requireDefinedBeforeUse)
                    continue;

                if (!defined.Contains(key))
                {
                    var line = (element as IXmlLineInfo).HasLineInfo() ? ((IXmlLineInfo)element).LineNumber : 0;
                    issues.Add($"{Path.GetFileName(path)} 第 {line} 行：StaticResource「{key}」尚未在前面定義，或根本不存在。屬性 {attribute.Name.LocalName}。");
                }
            }
        }
    }

    private static IEnumerable<string> ExtractStaticResourceKeys(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !value.Contains("StaticResource", StringComparison.Ordinal))
            yield break;

        foreach (Match match in StaticResourceRegex.Matches(value))
        {
            var raw = match.Groups[1].Value.Trim().Trim('\'', '"');
            if (!string.IsNullOrWhiteSpace(raw))
                yield return raw;
        }
    }

    private static string? ReadSimpleKey(XElement element)
    {
        var attribute = element.Attribute(XamlNamespace + "Key");
        if (attribute is null)
            return null;

        var value = attribute.Value.Trim();
        if (value.StartsWith('{'))
            return null;
        return value;
    }

    private static bool IsBuiltInKey(string key)
    {
        if (key.StartsWith("SystemColors.", StringComparison.Ordinal) ||
            key.StartsWith("SystemFonts.", StringComparison.Ordinal) ||
            key.StartsWith("SystemParameters.", StringComparison.Ordinal))
            return true;

        if (key.Contains("ComponentResourceKey", StringComparison.Ordinal) ||
            key.Contains("x:Static", StringComparison.Ordinal) ||
            key.Contains("x:Type", StringComparison.Ordinal) ||
            key.StartsWith('{'))
            return true;

        return false;
    }
}
