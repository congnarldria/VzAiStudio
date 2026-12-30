using System.Reflection;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 從組件讀取產品版號。畫面與 studio.log 都走這裡，不要在程式裡寫死版號字串。
/// </summary>
public static class StudioProductVersion
{
    /// <summary>讀取組件的 InformationalVersion；若帶有原始碼修訂後綴則去掉。讀不到時改用 AssemblyVersion。</summary>
    public static string Read(Assembly assembly)
    {
        if (assembly is null)
            throw new ArgumentNullException(nameof(assembly));

        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+');
            var text = plus >= 0 ? informational.Substring(0, plus) : informational;
            if (!string.IsNullOrWhiteSpace(text))
                return text.Trim();
        }

        var file = assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
        if (!string.IsNullOrWhiteSpace(file))
            return file.Trim();

        return assembly.GetName().Version?.ToString() ?? "";
    }

    /// <summary>標題列與關於畫面使用的「VzAiStudio 版號」。</summary>
    public static string DisplayName(Assembly assembly) => "VzAiStudio " + Read(assembly);

    /// <summary>啟動時寫入 studio.log 的列。</summary>
    public static string StartupLogMessage(Assembly assembly) => DisplayName(assembly) + " 啟動。";
}
