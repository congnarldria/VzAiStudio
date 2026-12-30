using System.Windows.Controls;
using VzAiStudio.App.Services;

namespace VzAiStudio.App.Controls;

/// <summary>
/// 統一的長時間作業進度區塊：顯示正在做什麼、百分比、目前／總數、已用時間、預估剩餘時間，
/// 並把「停止」按鈕放在進度條同一列右側。所有長流程共用同一個 <see cref="LongOperationHub.Shared"/>。
/// </summary>
public partial class LongOperationProgressPanel : UserControl
{
    public LongOperationProgressPanel()
    {
        InitializeComponent();
        RootBorder.DataContext = LongOperationHub.Shared;
    }
}
