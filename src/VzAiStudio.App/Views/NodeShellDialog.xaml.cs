using System.Windows;
using VzAiStudio.Core.Flow;

namespace VzAiStudio.App.Views;

/// <summary>
/// 共用節點外殼預覽。已完成的節點會引導使用者開啟對應工作區。
/// </summary>
public partial class NodeShellDialog : Window
{
    public NodeShellDialog(FlowNodeRecord node, ToolDescriptor descriptor, int upstreamCount, int downstreamCount)
    {
        InitializeComponent();
        TitleText.Text = $"{node.DisplayName}（{descriptor.DisplayName}）";
        var curve = descriptor.SupportsTrainingCurve
            ? "後續會有深度學習訓練曲線面板"
            : descriptor.TrainingKind == FlowTrainingKind.TrainingFree
                ? "傳統／幾何／工具類面板，不套用深度學習訓練曲線"
                : "結構節點，沒有訓練曲線";

        BodyBox.Text =
            $"顯示名稱：{node.DisplayName}\n" +
            $"類型：{descriptor.DisplayName}（{descriptor.TypeId}）\n" +
            $"分類：{descriptor.CategoryDisplayName}\n" +
            $"版本來源：{descriptor.VersionSourceDisplayName}\n" +
            $"輸出形態：{descriptor.OutputKindDisplayName}\n" +
            $"訓練需求：{descriptor.TrainingKindDisplayName}\n" +
            $"面板類型：{curve}\n" +
            $"強制前置視圖轉換器：{(descriptor.RequiresPrecedingViewConverter ? "是" : "否")}\n" +
            $"上游數量：{upstreamCount}    下游數量：{downstreamCount}\n" +
            $"啟用狀態：{(node.Enabled ? "啟用" : "已停用（Bypass）")}\n" +
            $"備註：{(string.IsNullOrWhiteSpace(node.Notes) ? "（無）" : node.Notes)}\n\n" +
            $"{descriptor.Description}\n\n" +
            (descriptor.AlgorithmImplemented
                ? (string.Equals(descriptor.TypeId, "segment", StringComparison.OrdinalIgnoreCase)
                    ? "此節點的標注與第 7 階段訓練／推理／評估已完成，請從流程畫布開啟分割標注工作區或訓練視窗。\n"
                    : string.Equals(descriptor.TypeId, "detection", StringComparison.OrdinalIgnoreCase)
                        ? "此節點的第 8 階段檢測標注、訓練、推理、閾值與評估已完成，請從流程畫布開啟檢測工作區。\n"
                        : string.Equals(descriptor.TypeId, "classify", StringComparison.OrdinalIgnoreCase)
                            ? "此節點的第 8 階段分類標注、樣本分佈、訓練、CAM 熱力圖與評估已完成，請從流程畫布開啟分類工作區。\n"
                            : "此節點的本階段功能已完成，請從流程畫布開啟對應工作區。\n")
                : "此節點目前沒有可執行的演算法面板。\n") +
            $"{descriptor.PlannedStageText}。\n" +
            "請從流程畫布開啟對應工作區。外部 API 未設定或無 LibTorch 時，會誠實顯示環境狀態，不會假裝已經推理成功。";
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
