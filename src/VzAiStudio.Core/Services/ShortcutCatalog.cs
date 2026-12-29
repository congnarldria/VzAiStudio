namespace VzAiStudio.Core.Services;

public sealed record ShortcutItem(string Gesture, string Scope, string Action);

/// <summary>第 14 階段完整快捷鍵表。主要快捷鍵已實際綁定。</summary>
public static class ShortcutCatalog
{
    public static IReadOnlyList<ShortcutItem> All { get; } =
    [
        new("Ctrl+O", "檔案", "開啟／匯入單張影像"),
        new("Ctrl+Shift+O", "檔案", "匯入多張影像"),
        new("Ctrl+S", "檔案", "儲存目前專案流程與標注狀態"),
        new("Ctrl+Z", "編輯", "復原"),
        new("Ctrl+Y", "編輯", "重做"),
        new("Space", "畫布", "平移畫布；綜合判定時輪切疊圖"),
        new("Delete", "圖庫／標注", "刪除選取影像或標注"),
        new("F5", "專案", "手動重新整理專案"),
        new("↑ / ↓", "圖庫", "上一張／下一張（主畫布立即更新）"),
        new("PageUp / PageDown", "圖庫", "上一張／下一張"),
        new("Home / End", "圖庫", "第一張／最後一張"),
        new("Ctrl+A", "圖庫", "全選目前顯示的影像"),
        new("Ctrl+0", "畫布", "縮放至適應視窗"),
        new("Ctrl+Shift+1", "畫布", "100% 原始比例"),
        new("Ctrl++ / Ctrl+-", "畫布", "放大／縮小"),
        new("Ctrl+1～Ctrl+9", "Tag", "切換圖像 Tag 槽位"),
        new("A / D", "標注", "畫筆放大／縮小（標注工作區）"),
        new("Esc", "模式", "取消目前操作或關閉對話框"),
        new("F", "工廠模式", "切換工廠／常規模式（選單亦可）"),
        new("Ctrl+L", "檢視", "開關主視窗下方的即時記錄面板"),
        new("F12", "檢視", "開關主視窗下方的即時記錄面板")
    ];

    public static string ToDisplayText() =>
        string.Join(Environment.NewLine, All.Select(i => $"{i.Gesture}　　[{i.Scope}] {i.Action}"));
}
