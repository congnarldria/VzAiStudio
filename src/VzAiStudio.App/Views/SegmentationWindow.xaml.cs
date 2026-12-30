using System.Windows;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>
/// 分割標注工作區的薄外殼視窗：只包住 <see cref="SegmentationWorkspaceView"/>。
/// 主流程已改為在主視窗內嵌顯示工作區；此視窗保留給異常檢測工作台等對話框，以及既有自動化測試使用。
/// </summary>
public partial class SegmentationWindow : Window
{
    private readonly SegmentationWorkspaceView _view;

    public SegmentationWorkspaceView Workspace => _view;

    public SegmentationWindow(StudioSession session, string nodeId)
    {
        InitializeComponent();
        _view = new SegmentationWorkspaceView(session, nodeId);
        WorkspaceHost.Content = _view;
        _view.RequestClose += Close;
        // 關閉視窗前，把目前畫布的標注寫回（與切換圖像時的自動保存行為一致）。
        Closing += (_, _) =>
        {
            _view.FlushPendingAnnotation();
            _view.ReleaseSam();
        };
    }
}
