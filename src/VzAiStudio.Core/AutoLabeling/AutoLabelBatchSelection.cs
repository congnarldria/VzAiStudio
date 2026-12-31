using System.Globalization;

namespace VzAiStudio.Core.AutoLabeling;

/// <summary>
/// AI 自動預標批量選圖模式。
/// </summary>
public enum AutoLabelBatchMode
{
    /// <summary>只標目前這張影像。</summary>
    CurrentImage = 0,

    /// <summary>指定編號／範圍，例如 1-10, 15, 22。</summary>
    SpecificIndices = 1,

    /// <summary>隨機抽 N 張（可過濾未標註並優先挑疑似有缺陷的圖）。</summary>
    RandomCount = 2,

    /// <summary>左側圖像清單目前已選的影像（以 ImageId 指定）。</summary>
    SelectedImages = 3
}

/// <summary>
/// 待選圖庫影像項目。
/// </summary>
public sealed class AutoLabelImageCandidate
{
    public string ImageId { get; set; } = "";
    public string FileName { get; set; } = "";

    /// <summary>1-based 顯示編號（與圖庫清單一致）。</summary>
    public int OneBasedIndex { get; set; }

    /// <summary>是否已有標註。</summary>
    public bool IsLabeled { get; set; }

    /// <summary>疑似缺陷分數（0.0～1.0，越高越疑似有缺陷）。</summary>
    public double SuspectedDefectScore { get; set; }
}

/// <summary>
/// 批量選圖請求。
/// </summary>
public sealed class AutoLabelBatchSelectionRequest
{
    public AutoLabelBatchMode Mode { get; set; } = AutoLabelBatchMode.CurrentImage;
    public string? CurrentImageId { get; set; }
    public string? RangeExpression { get; set; }
    public int RandomCount { get; set; } = 10;
    public bool UnlabeledOnly { get; set; } = true;
    public bool PrioritizeDefective { get; set; } = true;
    public int? RandomSeed { get; set; }

    /// <summary>「清單中已選」模式要預標的影像識別碼。順序不拘，選圖時依清單編號排序。</summary>
    public IReadOnlyList<string> SelectedImageIds { get; set; } = Array.Empty<string>();
}

/// <summary>
/// 1-based 範圍解析結果。
/// </summary>
public sealed class RangeParseResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public IReadOnlyList<int> Indices { get; init; } = Array.Empty<int>();

    public static RangeParseResult Ok(IReadOnlyList<int> indices) => new()
    {
        Success = true,
        Message = $"已解析 {indices.Count} 張影像編號。",
        Indices = indices
    };

    public static RangeParseResult Fail(string message) => new()
    {
        Success = false,
        Message = message,
        Indices = Array.Empty<int>()
    };
}

/// <summary>
/// 批量選圖結果。
/// </summary>
public sealed class AutoLabelBatchSelectionResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public IReadOnlyList<AutoLabelImageCandidate> Selected { get; init; } = Array.Empty<AutoLabelImageCandidate>();
    public IReadOnlyList<int> SelectedOneBasedIndices { get; init; } = Array.Empty<int>();

    public static AutoLabelBatchSelectionResult Ok(IReadOnlyList<AutoLabelImageCandidate> selected, string message) => new()
    {
        Success = true,
        Message = message,
        Selected = selected,
        SelectedOneBasedIndices = selected.Select(s => s.OneBasedIndex).ToList()
    };

    public static AutoLabelBatchSelectionResult Fail(string message) => new()
    {
        Success = false,
        Message = message,
        Selected = Array.Empty<AutoLabelImageCandidate>(),
        SelectedOneBasedIndices = Array.Empty<int>()
    };
}

/// <summary>
/// AI 自動預標批量選圖引擎：支援「目前這張」、「指定編號範圍」、「隨機抽 N 張（未標註過濾＋疑似缺陷優先）」與「清單中已選」。
/// </summary>
public static class AutoLabelBatchSelection
{
    /// <summary>
    /// 解析 1-based 編號與區間字串（例如 "1-10, 15, 22"），支援去重、越界檢查與繁體中文錯誤訊息。
    /// </summary>
    public static RangeParseResult ParseOneBasedRanges(string? expression, int totalCount)
    {
        if (totalCount <= 0)
            return RangeParseResult.Fail("目前圖庫沒有任何影像可供選取。");

        if (string.IsNullOrWhiteSpace(expression))
            return RangeParseResult.Fail("請輸入影像編號或範圍，例如：1-10, 15, 22。");

        var normalized = expression
            .Replace('，', ',')
            .Replace('、', ',')
            .Replace('；', ',')
            .Replace(';', ',')
            .Replace('～', '-')
            .Replace('~', '-')
            .Replace('—', '-')
            .Replace('–', '-');

        var tokens = normalized.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
            return RangeParseResult.Fail("請輸入影像編號或範圍，例如：1-10, 15, 22。");

        var set = new SortedSet<int>();
        foreach (var rawToken in tokens)
        {
            var token = rawToken.Trim();
            if (token.Contains('-'))
            {
                var parts = token.Split('-', StringSplitOptions.TrimEntries);
                if (parts.Length != 2 ||
                    !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int start) ||
                    !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int end))
                {
                    return RangeParseResult.Fail($"範圍格式不正確：「{rawToken}」。請使用如 1-10, 15, 22 的格式。");
                }

                if (start > end)
                    return RangeParseResult.Fail($"範圍起點不可大於終點：「{rawToken}」（{start} > {end}）。");

                if (start < 1 || end > totalCount)
                    return RangeParseResult.Fail($"編號超出範圍：「{rawToken}」。目前共有 {totalCount} 張影像，合法範圍為 1～{totalCount}。");

                for (int i = start; i <= end; i++)
                    set.Add(i);
            }
            else
            {
                if (!int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int single))
                    return RangeParseResult.Fail($"包含無法辨識的編號：「{rawToken}」。請只輸入正整數與連字號（例如 1-10, 15, 22）。");

                if (single < 1 || single > totalCount)
                    return RangeParseResult.Fail($"編號超出範圍：{single}。目前共有 {totalCount} 張影像，合法範圍為 1～{totalCount}。");

                set.Add(single);
            }
        }

        if (set.Count == 0)
            return RangeParseResult.Fail("未解析出任何有效的影像編號。");

        return RangeParseResult.Ok(set.ToList());
    }

    /// <summary>
    /// 依指定模式從候選圖庫挑選要進行 AI 預標的影像。
    /// </summary>
    public static AutoLabelBatchSelectionResult Select(
        IReadOnlyList<AutoLabelImageCandidate> candidates,
        AutoLabelBatchSelectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(request);

        if (candidates.Count == 0)
            return AutoLabelBatchSelectionResult.Fail("目前圖庫沒有影像，無法執行預標。");

        // 確保每個候選項目都有合理的 1-based 編號。
        var normalized = new List<AutoLabelImageCandidate>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            normalized.Add(new AutoLabelImageCandidate
            {
                ImageId = c.ImageId,
                FileName = c.FileName,
                OneBasedIndex = c.OneBasedIndex > 0 ? c.OneBasedIndex : i + 1,
                IsLabeled = c.IsLabeled,
                SuspectedDefectScore = double.IsNaN(c.SuspectedDefectScore) ? 0.0 : Math.Clamp(c.SuspectedDefectScore, 0.0, 1.0)
            });
        }

        switch (request.Mode)
        {
            case AutoLabelBatchMode.CurrentImage:
            {
                if (string.IsNullOrWhiteSpace(request.CurrentImageId))
                    return AutoLabelBatchSelectionResult.Fail("尚未選取任何影像，請先在左側清單點選一張影像。");

                var current = normalized.FirstOrDefault(c =>
                    string.Equals(c.ImageId, request.CurrentImageId, StringComparison.OrdinalIgnoreCase));
                if (current is null)
                    return AutoLabelBatchSelectionResult.Fail("在目前圖庫清單中找不到所選影像。");

                return AutoLabelBatchSelectionResult.Ok(
                    new[] { current },
                    $"已選取目前影像（第 {current.OneBasedIndex} 張：{current.FileName}）。");
            }

            case AutoLabelBatchMode.SpecificIndices:
            {
                var parsed = ParseOneBasedRanges(request.RangeExpression, normalized.Count);
                if (!parsed.Success)
                    return AutoLabelBatchSelectionResult.Fail(parsed.Message);

                var byIndex = normalized.ToDictionary(c => c.OneBasedIndex);
                var selected = new List<AutoLabelImageCandidate>(parsed.Indices.Count);
                foreach (var idx in parsed.Indices)
                {
                    if (byIndex.TryGetValue(idx, out var item))
                        selected.Add(item);
                    else if (idx >= 1 && idx <= normalized.Count)
                        selected.Add(normalized[idx - 1]);
                }

                return AutoLabelBatchSelectionResult.Ok(
                    selected,
                    $"已依指定範圍選取 {selected.Count} 張影像。");
            }

            case AutoLabelBatchMode.SelectedImages:
            {
                var ids = (request.SelectedImageIds ?? Array.Empty<string>())
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (ids.Count == 0)
                    return AutoLabelBatchSelectionResult.Fail("清單中沒有已選影像，請先在左側清單選取要預標的影像。");

                var idSet = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
                var selected = normalized
                    .Where(c => idSet.Contains(c.ImageId))
                    .OrderBy(c => c.OneBasedIndex)
                    .ToList();
                if (selected.Count == 0)
                    return AutoLabelBatchSelectionResult.Fail("在目前圖庫清單中找不到已選影像。");

                return AutoLabelBatchSelectionResult.Ok(
                    selected,
                    $"已依清單選取 {selected.Count} 張影像。");
            }

            case AutoLabelBatchMode.RandomCount:
            {
                if (request.RandomCount <= 0)
                    return AutoLabelBatchSelectionResult.Fail("隨機抽樣張數必須大於 0。");

                IEnumerable<AutoLabelImageCandidate> pool = normalized;
                if (request.UnlabeledOnly)
                    pool = pool.Where(c => !c.IsLabeled);

                var poolList = pool.ToList();
                if (poolList.Count == 0)
                {
                    return AutoLabelBatchSelectionResult.Fail(request.UnlabeledOnly
                        ? "目前沒有符合條件的「未標註」影像可供抽取。"
                        : "目前沒有可供抽取的影像。");
                }

                var rng = request.RandomSeed.HasValue ? new Random(request.RandomSeed.Value) : Random.Shared;
                int take = Math.Min(request.RandomCount, poolList.Count);
                List<AutoLabelImageCandidate> chosen;

                if (request.PrioritizeDefective)
                {
                    // 先依疑似缺陷分數由高到低排序；分數相同的組內以亂數打散，確保同時兼顧疑似缺陷優先與隨機性。
                    var keyed = poolList
                        .Select(item => (Item: item, TieBreaker: rng.NextDouble()))
                        .OrderByDescending(x => x.Item.SuspectedDefectScore)
                        .ThenBy(x => x.TieBreaker)
                        .Take(take)
                        .Select(x => x.Item)
                        .ToList();
                    chosen = keyed;
                }
                else
                {
                    // Fisher-Yates 隨機抽樣。
                    for (int i = poolList.Count - 1; i > 0; i--)
                    {
                        int j = rng.Next(i + 1);
                        (poolList[i], poolList[j]) = (poolList[j], poolList[i]);
                    }
                    chosen = poolList.Take(take).OrderBy(c => c.OneBasedIndex).ToList();
                }

                string filterDesc = (request.UnlabeledOnly ? "僅未標註" : "全部圖庫") +
                    (request.PrioritizeDefective ? "、優先挑疑似有缺陷" : "、均勻隨機");
                return AutoLabelBatchSelectionResult.Ok(
                    chosen,
                    $"已抽出 {chosen.Count} 張影像（{filterDesc}）。");
            }

            default:
                return AutoLabelBatchSelectionResult.Fail("不支援的批量選圖模式。");
        }
    }
}
