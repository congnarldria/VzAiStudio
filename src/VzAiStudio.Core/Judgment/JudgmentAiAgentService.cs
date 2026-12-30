using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.Judgment;

/// <summary>
/// 3.4 AI Agent：繁體中文自然語言產生綜合判定草稿。
/// 預設使用離線中文規則產生器；可選本機 OpenAI-compatible 端點。未設定或失敗時誠實退回離線產生器。
/// </summary>
public sealed class JudgmentAiAgentService
{
    public const string OfflineHonesty =
        "目前使用離線中文規則產生器（無需網路、無需金鑰）。未連接外部廠商雲端，也未假裝已接 LLM。";

    private readonly string _settingsPath;

    public JudgmentAiAgentService(string userSettingsDirectory)
    {
        Directory.CreateDirectory(userSettingsDirectory);
        _settingsPath = Path.Combine(userSettingsDirectory, "judgment-llm-settings.json");
    }

    public JudgmentLlmSettings LoadSettings()
    {
        if (!File.Exists(_settingsPath))
            return new JudgmentLlmSettings();
        try
        {
            return JsonFileStore.Read<JudgmentLlmSettings>(_settingsPath, "判定 LLM 設定");
        }
        catch
        {
            return new JudgmentLlmSettings();
        }
    }

    public void SaveSettings(JudgmentLlmSettings settings)
    {
        // 只保存 Base URL、模型名稱與環境變數名稱，金鑰本身不寫入。
        JsonFileStore.Write(_settingsPath, new JudgmentLlmSettings
        {
            BaseUrl = settings.BaseUrl?.Trim() ?? "",
            ModelName = settings.ModelName?.Trim() ?? "",
            ApiKeyEnvironmentVariable = string.IsNullOrWhiteSpace(settings.ApiKeyEnvironmentVariable)
                ? "VZ_LLM_API_KEY"
                : settings.ApiKeyEnvironmentVariable.Trim()
        });
    }

    public string DescribeCurrentMode()
    {
        var settings = LoadSettings();
        if (string.IsNullOrWhiteSpace(settings.BaseUrl) || string.IsNullOrWhiteSpace(settings.ModelName))
            return OfflineHonesty;
        return $"已設定本機／自訂 OpenAI-compatible 端點：{settings.BaseUrl}，模型 {settings.ModelName}。金鑰只從環境變數 {settings.ApiKeyEnvironmentVariable} 或本機設定讀取。連線失敗時會退回離線中文規則產生器。";
    }

    public async Task<JudgmentAiDraft> GenerateAsync(
        string chineseDescription,
        FlowDocument? flow,
        CancellationToken cancellationToken = default)
    {
        var settings = LoadSettings();
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) && !string.IsNullOrWhiteSpace(settings.ModelName))
        {
            try
            {
                var llm = await TryLlmAsync(chineseDescription, flow, settings, cancellationToken).ConfigureAwait(false);
                if (llm.Success)
                    return llm;
                var fallback = GenerateOffline(chineseDescription, flow);
                fallback.Message = llm.Message + " 已誠實退回離線中文規則產生器。" + fallback.Message;
                return fallback;
            }
            catch (Exception ex)
            {
                var fallback = GenerateOffline(chineseDescription, flow);
                fallback.Message = $"自訂端點連線失敗：{ex.Message}。已誠實退回離線中文規則產生器。";
                return fallback;
            }
        }

        return GenerateOffline(chineseDescription, flow);
    }

    public JudgmentAiDraft GenerateOffline(string chineseDescription, FlowDocument? flow)
    {
        var text = (chineseDescription ?? "").Trim();
        var document = JudgmentDocument.CreateDefault("draft");
        document.Classes.Clear();

        var modules = flow?.Nodes
            .Where(n => !string.Equals(n.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
            .Select(n => (n.Id, n.DisplayName, n.TypeId))
            .ToList() ?? [];

        string hitClass = ExtractHitClass(text) ?? "NG";
        string elseClass = ExtractElseClass(text) ?? "OK";
        bool useOr = text.Contains('或') && !text.Contains('且');

        var ng = new JudgmentClassRule
        {
            Name = hitClass,
            Color = string.Equals(hitClass, "OK", StringComparison.OrdinalIgnoreCase) ? "#2ECC71" : "#E74C3C",
            Priority = 0,
            BetweenConditions = useOr ? JudgmentLogic.Or : JudgmentLogic.And
        };

        foreach (var clause in SplitClauses(text))
        {
            var condition = ParseClause(clause, modules);
            if (condition is not null)
                ng.Conditions.Add(condition);
        }

        if (ng.Conditions.Count == 0)
        {
            ng.Conditions.Add(new JudgmentCondition
            {
                ModuleDisplayName = modules.FirstOrDefault(m => m.TypeId != ToolRegistry.InputTypeId).DisplayName ?? "分割-1",
                ModuleNodeId = modules.FirstOrDefault(m => m.TypeId != ToolRegistry.InputTypeId).Id ?? "",
                Count = new JudgmentNumericRange { Enabled = true, Op = JudgmentCompareOp.GreaterThan, Min = 0 }
            });
        }

        document.Classes.Add(ng);
        document.Classes.Add(new JudgmentClassRule
        {
            Name = elseClass,
            Color = "#2ECC71",
            Priority = 1,
            IsFallback = true
        });

        var script = JudgmentCSharpGenerator.Generate(document);
        return new JudgmentAiDraft
        {
            Success = true,
            IsDraft = true,
            Mode = JudgmentAiAgentMode.OfflineRuleGenerator,
            ModeHonestyText = OfflineHonesty,
            Message = "已產生草稿。請檢視修改後再套用到條件 UI 或 C# 編輯器。",
            UiDocument = document,
            ScriptSource = script
        };
    }

    private async Task<JudgmentAiDraft> TryLlmAsync(
        string chineseDescription,
        FlowDocument? flow,
        JudgmentLlmSettings settings,
        CancellationToken cancellationToken)
    {
        var key = Environment.GetEnvironmentVariable(settings.ApiKeyEnvironmentVariable);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        if (!string.IsNullOrWhiteSpace(key))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);

        var url = settings.BaseUrl.TrimEnd('/') + "/chat/completions";
        if (!url.Contains("/v1/", StringComparison.OrdinalIgnoreCase) &&
            !settings.BaseUrl.Contains("/chat/completions", StringComparison.OrdinalIgnoreCase))
            url = settings.BaseUrl.TrimEnd('/') + "/v1/chat/completions";

        var payload = new
        {
            model = settings.ModelName,
            messages = new object[]
            {
                new { role = "system", content = "你是工業視覺綜合判定助手。只輸出繁體中文說明，並給出可執行的 C# IntegrationClassifier 腳本。" },
                new { role = "user", content = chineseDescription }
            }
        };

        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(url, content, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return new JudgmentAiDraft
            {
                Success = false,
                Mode = JudgmentAiAgentMode.OpenAiCompatible,
                Message = $"自訂端點回應 {(int)response.StatusCode}：{TrimForDisplay(body)}"
            };
        }

        var script = ExtractScript(body) ?? JudgmentCSharpGenerator.Generate(GenerateOffline(chineseDescription, flow).UiDocument!);
        var offline = GenerateOffline(chineseDescription, flow);
        offline.Mode = JudgmentAiAgentMode.OpenAiCompatible;
        offline.ModeHonestyText = DescribeCurrentMode();
        offline.ScriptSource = script;
        offline.Message = "自訂端點已回傳草稿。請檢視修改後再套用。";
        return offline;
    }

    private static JudgmentCondition? ParseClause(string clause, List<(string Id, string DisplayName, string TypeId)> modules)
    {
        if (string.IsNullOrWhiteSpace(clause))
            return null;

        var condition = new JudgmentCondition();
        var module = ResolveModule(clause, modules);
        condition.ModuleNodeId = module.Id;
        condition.ModuleDisplayName = module.DisplayName;

        if (clause.Contains("沒有") || clause.Contains("未定位") || clause.Contains("沒定位") || clause.Contains('非'))
        {
            condition.Existence = JudgmentExistence.NotExists;
            condition.NegateModule = true;
        }

        condition.ClassName = ExtractClassName(clause);
        ApplyThreshold(clause, "面積", condition.Area);
        ApplyThreshold(clause, "長邊", condition.LongSide);
        ApplyThreshold(clause, "短邊", condition.ShortSide);
        ApplyThreshold(clause, "數量", condition.Count);
        ApplyThreshold(clause, "角度", condition.Angle);
        ApplyThreshold(clause, "分數", condition.Score);
        ApplyThreshold(clause, "灰階", condition.Gray);
        ApplyThreshold(clause, "平均灰階", condition.Gray);
        ApplyThreshold(clause, "對比", condition.Contrast);
        ApplyThreshold(clause, "相對灰度", condition.RelativeGray);
        ApplyThreshold(clause, "圓度", condition.Roundness);

        if (clause.Contains("超過") || clause.Contains("大於"))
        {
            var n = ExtractNumber(clause);
            if (n is not null && !condition.Area.Enabled && !condition.Gray.Enabled && !condition.Count.Enabled)
            {
                if (clause.Contains("數量") || clause.Contains("個"))
                {
                    condition.Count.Enabled = true;
                    condition.Count.Op = JudgmentCompareOp.GreaterThan;
                    condition.Count.Min = n.Value;
                }
            }
        }

        if (condition.NegateModule && !condition.Count.Enabled && !condition.Area.Enabled)
        {
            condition.Count.Enabled = true;
            condition.Count.Op = JudgmentCompareOp.GreaterThan;
            condition.Count.Min = 0;
        }

        return condition;
    }

    private static (string Id, string DisplayName) ResolveModule(string clause, List<(string Id, string DisplayName, string TypeId)> modules)
    {
        foreach (var m in modules)
        {
            if (!string.IsNullOrWhiteSpace(m.DisplayName) && clause.Contains(m.DisplayName, StringComparison.OrdinalIgnoreCase))
                return (m.Id, m.DisplayName);
        }

        string[] names = ["分割", "檢測", "定位", "分類", "字元識別", "OCR", "裝配", "幾何匹配", "非監督分割", "非監督分類"];
        foreach (var name in names)
        {
            if (!clause.Contains(name, StringComparison.OrdinalIgnoreCase))
                continue;
            var numbered = Regex.Match(clause, name + @"\s*-?\s*(\d+)");
            var display = numbered.Success ? $"{name}-{numbered.Groups[1].Value}" : name;
            var hit = modules.FirstOrDefault(m => m.DisplayName.Contains(name, StringComparison.OrdinalIgnoreCase));
            return (hit.Id ?? "", string.IsNullOrWhiteSpace(hit.DisplayName) ? display : hit.DisplayName);
        }

        var fallback = modules.FirstOrDefault(m => m.TypeId != ToolRegistry.InputTypeId);
        return (fallback.Id ?? "", fallback.DisplayName ?? "分割-1");
    }

    private static void ApplyThreshold(string clause, string field, JudgmentNumericRange range)
    {
        if (!clause.Contains(field, StringComparison.Ordinal))
            return;
        var match = Regex.Match(clause, field + @"[^\d\-]{0,8}(大於|超過|小於|低於|等於|>=|<=|>|<)?\s*(-?\d+(?:\.\d+)?)");
        if (!match.Success)
            return;
        range.Enabled = true;
        range.Min = double.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        var op = match.Groups[1].Value;
        range.Op = op switch
        {
            "小於" or "低於" or "<" => JudgmentCompareOp.LessThan,
            "<=" => JudgmentCompareOp.LessOrEqual,
            "等於" => JudgmentCompareOp.Equal,
            ">=" => JudgmentCompareOp.GreaterOrEqual,
            _ => JudgmentCompareOp.GreaterThan
        };
    }

    private static string ExtractClassName(string clause)
    {
        var known = new[] { "刮傷", "缺件", "污點", "異物", "裂痕", "NG", "OK" };
        foreach (var name in known)
        {
            if (clause.Contains(name, StringComparison.OrdinalIgnoreCase) && name is not "NG" and not "OK")
                return name;
        }

        var m = Regex.Match(clause, @"的([\u4e00-\u9fffA-Za-z0-9]+)");
        return m.Success ? m.Groups[1].Value : "";
    }

    private static string? ExtractHitClass(string text)
    {
        var m = Regex.Match(text, @"判\s*([^\s，,；;。]+)");
        if (m.Success)
            return m.Groups[1].Value.Replace("為", "").Trim();
        m = Regex.Match(text, @"就判\s*([^\s，,；;。]+)");
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    private static string? ExtractElseClass(string text)
    {
        var m = Regex.Match(text, @"(其他|否則)\s*([^\s，,；;。]+)");
        return m.Success ? m.Groups[2].Value.Trim() : "OK";
    }

    private static IEnumerable<string> SplitClauses(string text)
    {
        var cleaned = text.Replace("如果", "").Replace("若", "");
        return Regex.Split(cleaned, @"[，,；;]|且|或|就判|則判|判")
            .Select(s => s.Trim())
            .Where(s => s.Length > 0 && !s.StartsWith("其他") && !s.StartsWith("否則") && s is not "NG" and not "OK");
    }

    private static double? ExtractNumber(string text)
    {
        var m = Regex.Match(text, @"-?\d+(?:\.\d+)?");
        return m.Success ? double.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    private static string? ExtractScript(string body)
    {
        var m = Regex.Match(body, @"public static string IntegrationClassifier[\s\S]+");
        return m.Success ? m.Value : null;
    }

    private static string TrimForDisplay(string body) =>
        body.Length <= 180 ? body : body[..180] + "…";
}
