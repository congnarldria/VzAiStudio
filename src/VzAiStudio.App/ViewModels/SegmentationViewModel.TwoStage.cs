using VzAiStudio.Core.Flow;

namespace VzAiStudio.App.ViewModels;

/// <summary>兩段式流程相關：節點角色與動態裁切視圖。</summary>
public sealed partial class SegmentationViewModel
{
    private bool _isLocateTarget;
    private bool _isJudgmentTarget;

    /// <summary>定位目標節點找到個體。</summary>
    public bool IsJudgmentTarget { get => _isJudgmentTarget; private set => SetProperty(ref _isJudgmentTarget, value); }

    public void RefreshNodeRole()
    {
        var project = _session.ActiveProject;
        if (project is null) return;
        _isLocateTarget = FlowNodeRoles.IsLocateTarget(project, _nodeId);
        if (CurrentBitmap is not null && SelectedImage is not null)
            RefreshPredictionOverlayForCurrentImage(project.RootPath, SelectedImage.ImageId, CurrentBitmap.PixelWidth, CurrentBitmap.PixelHeight);
        StatusText = _isLocateTarget
            ? "此節點角色為「定位目標」：找到的區域代表個體，不算缺陷。"
            : "此節點角色為「找缺陷」：找到區域即判 NG。";
    }
}
