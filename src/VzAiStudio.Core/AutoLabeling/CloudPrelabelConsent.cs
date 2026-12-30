using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.AutoLabeling;

/// <summary>每個工程第一次把影像送出本機前的同意紀錄，寫在 project.vzproj.json。</summary>
public sealed class CloudPrelabelConsent
{
    public bool Granted { get; set; }
    public string Endpoint { get; set; } = "";
    public DateTimeOffset GrantedUtc { get; set; }
}

public static class CloudPrelabelConsentStore
{
    public static bool NeedsConsent(ProjectDocument? document, string endpoint)
    {
        var consent = document?.CloudPrelabelConsent;
        if (consent is null || !consent.Granted)
            return true;
        return !string.Equals((consent.Endpoint ?? "").Trim(), (endpoint ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static void Grant(OpenProjectState project, string endpoint)
    {
        ArgumentNullException.ThrowIfNull(project);
        project.Document.CloudPrelabelConsent = new CloudPrelabelConsent
        {
            Granted = true,
            Endpoint = (endpoint ?? "").Trim(),
            GrantedUtc = DateTimeOffset.UtcNow
        };
        new ProjectService().SaveDocument(project.RootPath, project.Document);
    }

    public static string BuildConsentMessage(string endpoint, bool paid)
    {
        var cost = paid
            ? "這是付費雲端模型，呼叫可能產生費用，金額依供應商與所選模型計算。"
            : "這是免付費額度的雲端模型，仍可能受供應商額度與計費規則限制。";
        return
            "即將把本工程的影像送出這台電腦。\n\n" +
            $"送往端點：{endpoint}\n\n" +
            cost + "\n" +
            "影像內容會離開本機。客戶件、未公開缺陷或圖面上的客戶名稱，請先確認合約與資安。\n\n" +
            "同意後會記錄在這個工程裡。若之後改了端點，會再詢問一次。\n" +
            "產生的仍是草稿，必須人工按「接受草稿」才會寫入標注。";
    }
}
