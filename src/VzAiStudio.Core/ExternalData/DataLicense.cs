using System.Text.RegularExpressions;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Runtime;

namespace VzAiStudio.Core.ExternalData;

/// <summary>訓練資料與權重的授權等級。程式只看等級，不寫死任何資料集。</summary>
public static class DataLicense
{
    public const string Commercial = "Commercial";
    public const string NonCommercial = "NonCommercial";
    public const string PaidRequired = "PaidRequired";
    public const string Unclear = "Unclear";
    /// <summary>本功能上線前訓練的舊模型或未附紀錄的權重。訓練不強制評估模式，但預設阻擋正式匯出。</summary>
    public const string Unrecorded = "Unrecorded";

    public const string EvaluationOnlyLabel = "僅評估";
    public const string EvaluationOnlyAscii = "EVAL-ONLY";

    public static readonly IReadOnlyList<string> SelectableTiers = [Unclear, Commercial, NonCommercial, PaidRequired];

    private static readonly Regex NonCommercialPattern = new(
        @"(^|[^a-z])nc([^a-z]|$)|non[- _]?commercial|noncommercial|非商用|非商業|禁止商用|(^|[^a-z])research[- _]?(purpose|only|use)|academic[- _]?(use[- _]?)?only|僅供(研究|學術|評估)|僅限(研究|學術)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PermissivePattern = new(
        @"^(mit|apache[- ]?(license)?[- ]?(v(ersion)?)?[- ]?2(\.0)?|cc0([- ]?1\.0)?|cc[- ]?by([- ]?sa)?([- ]?[234]\.0)?|bsd([- ]?[23]([- ]?clause)?)?|odc[- ]?by([- ]?1\.0)?|pddl([- ]?1\.0)?|cdla[- ]?permissive([- ]?[12]\.0)?|public[- ]?domain)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>授權文字本身是否表明非商用。</summary>
    public static bool LooksNonCommercial(string? license) =>
        !string.IsNullOrWhiteSpace(license) && NonCommercialPattern.IsMatch(license);

    /// <summary>依授權文字推測等級。不認得的一律視為不明。</summary>
    public static string Guess(string? license)
    {
        var t = (license ?? "").Trim();
        if (LooksNonCommercial(t)) return NonCommercial;
        return PermissivePattern.IsMatch(t) ? Commercial : Unclear;
    }

    /// <summary>決定實際等級：文字是非商用時不能被宣稱為可商用；沒填等級就推測。</summary>
    public static string Resolve(string? tier, string? license)
    {
        var t = (tier ?? "").Trim();
        var known = SelectableTiers.FirstOrDefault(x => string.Equals(x, t, StringComparison.OrdinalIgnoreCase)) ?? Guess(license);
        if (known == Commercial && LooksNonCommercial(license)) return NonCommercial;
        return known;
    }

    public static bool IsRestricted(string? tier) =>
        !string.Equals(tier, Commercial, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(tier, Unrecorded, StringComparison.OrdinalIgnoreCase);

    public static bool IsRestricted(VzTrainingDataSource s) =>
        IsRestricted(s.LicenseTier) || (!string.Equals(s.Kind, "Own", StringComparison.Ordinal) && LooksNonCommercial(s.License));

    public static string DisplayName(string? tier) => tier switch
    {
        Commercial => "可商用",
        NonCommercial => "NC 僅評估",
        PaidRequired => "需付費授權",
        Unrecorded => "未記錄（舊模型或未附紀錄的權重，預設不可正式匯出）",
        _ => "授權不明"
    };

    /// <summary>限制嚴格程度，用來合併同一來源的不同宣告。</summary>
    public static int Severity(string? tier) => tier switch
    {
        Commercial => 0,
        Unrecorded => 1,
        PaidRequired => 2,
        NonCommercial => 4,
        _ => 3
    };

    public static string Describe(VzTrainingDataSource s) =>
        $"{s.Name}（{(string.IsNullOrWhiteSpace(s.License) ? "未填授權" : s.License)}，{DisplayName(s.LicenseTier)}）";

    public static bool HasEvaluationMark(string path)
    {
        var n = Path.GetFileName(path.TrimEnd('/', '\\'));
        return n.Contains(EvaluationOnlyLabel, StringComparison.Ordinal) || n.Contains(EvaluationOnlyAscii, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>在副檔名前加上「_僅評估」。</summary>
    public static string MarkFileName(string path)
    {
        if (Path.GetFileName(path).Contains(EvaluationOnlyLabel, StringComparison.Ordinal)) return path;
        var dir = Path.GetDirectoryName(path) ?? "";
        var name = Path.GetFileNameWithoutExtension(path) + "_" + EvaluationOnlyLabel + Path.GetExtension(path);
        return dir.Length == 0 ? name : Path.Combine(dir, name);
    }

    public static void RequireEvaluationMode(IEnumerable<VzTrainingDataSource> sources, bool evaluationMode, string action)
    {
        var bad = sources.Where(IsRestricted).ToList();
        if (bad.Count == 0 || evaluationMode) return;
        throw new StudioException($"已阻擋{action}：含有不可商用的資料。\n" + string.Join("\n", bad.Select(s => "・" + Describe(s))) +
            "\n這些資料只能在「評估／實驗模式」下使用。請先在「公開資料」頁開啟評估／實驗模式，或移除這些資料。");
    }
}
