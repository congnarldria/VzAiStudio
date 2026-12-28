using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Judgment;

namespace VzAiStudio.App.ViewModels;

/// <summary>第 11 階段：主畫布綜合判定疊圖、空白鍵輪切與左下角最終類別。</summary>
public sealed partial class MainViewModel
{
    private BitmapSource? _rawBitmap;
    private JudgmentSample? _judgmentSample;
    private int _judgmentOverlayIndex;
    private string _judgmentBadgeText = "未判定 (--)";
    private Brush _judgmentBadgeBrush = Brushes.Gray;
    private string _judgmentOverlayCaption = "尚未執行綜合判定";

    public event Action? RequestOpenJudgmentWorkbench;
    public event Action? RequestOpenJudgmentLibrary;

    public ICommand OpenJudgmentWorkbenchCommand { get; private set; } = null!;
    public ICommand OpenJudgmentLibraryCommand { get; private set; } = null!;
    public ICommand EvaluateJudgmentCommand { get; private set; } = null!;
    public ICommand CycleJudgmentOverlayCommand { get; private set; } = null!;

    public string JudgmentBadgeText
    {
        get => _judgmentBadgeText;
        private set => SetProperty(ref _judgmentBadgeText, value);
    }

    public Brush JudgmentBadgeBrush
    {
        get => _judgmentBadgeBrush;
        private set => SetProperty(ref _judgmentBadgeBrush, value);
    }

    public string JudgmentOverlayCaption
    {
        get => _judgmentOverlayCaption;
        private set => SetProperty(ref _judgmentOverlayCaption, value);
    }

    private void InitializeJudgmentCommands()
    {
        OpenJudgmentWorkbenchCommand = new RelayCommand(OpenJudgmentWorkbench, () => HasOpenProject);
        OpenJudgmentLibraryCommand = new RelayCommand(() => RequestOpenJudgmentLibrary?.Invoke());
        EvaluateJudgmentCommand = new RelayCommand(EvaluateActiveJudgment, () => HasOpenProject && SelectedImage is not null);
        CycleJudgmentOverlayCommand = new RelayCommand(CycleJudgmentOverlay, () => _judgmentSample is not null);
    }

    public void RememberRawBitmap(BitmapSource? bitmap) => _rawBitmap = bitmap;

    public string? FindJudgmentNodeId()
    {
        var selected = string.IsNullOrWhiteSpace(_flowEditor.SelectedNodeId)
            ? null
            : FlowGraph.FindNode(_flowEditor.Document, _flowEditor.SelectedNodeId);
        if (selected is not null && string.Equals(selected.TypeId, ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase))
            return selected.Id;
        return _flowEditor.Document.Nodes.FirstOrDefault(n =>
            string.Equals(n.TypeId, ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private void OpenJudgmentWorkbench()
    {
        if (!HasOpenProject)
        {
            RequestShowNotice?.Invoke("綜合判定", "請先開啟或建立專案。");
            return;
        }

        if (FindJudgmentNodeId() is null)
        {
            RequestShowNotice?.Invoke("綜合判定", "流程中還沒有綜合判定節點。請先用「綜合判定工具」新增。");
            return;
        }

        _session.Logs.Info("開啟綜合判定：節點 " + FindJudgmentNodeId());
        RequestOpenJudgmentWorkbench?.Invoke();
    }

    public void EvaluateActiveJudgment()
    {
        // 切換工程尚未完成時不做判定，避免拿到一半舊、一半新的狀態。
        if (_isSwitchingProject)
            return;

        var project = _session.ActiveProject;
        var nodeId = FindJudgmentNodeId();
        if (project is null || nodeId is null || SelectedImage is null || _rawBitmap is null)
        {
            JudgmentBadgeText = "未判定 (--)";
            JudgmentBadgeBrush = Brushes.Gray;
            return;
        }

        try
        {
            // 綜合判定是唯讀評估，不可把流程編輯器內容寫回專案流程。
            // 流程編輯器只在使用者真正編輯流程時（PersistFlowSoon）才同步到專案並存檔；
            // 若在這裡覆寫，切換工程時殘留的舊流程會污染新工程，並連帶封存新工程原本的節點資料。
            var doc = _session.Judgments.LoadOrCreate(project, nodeId);
            var imageId = SelectedImage.ProjectImageId ?? SelectedImage.FileName;
            var image = JudgmentBitmapHelper.ToJudgmentImage(_rawBitmap);
            var library = _session.JudgmentFunctions.LoadShared();
            var result = _session.Judgments.Evaluate(project, doc, imageId, image, library);
            _session.Judgments.Save(project.RootPath, doc);
            _judgmentSample = _session.Judgments.BuildSample(project, doc, imageId, image);
            _judgmentOverlayIndex = 0;
            ApplyJudgmentBadge(result.FinalClass, result.FinalColor);
            ApplyJudgmentOverlay();
            StatusMessage = result.Message;
            _session.Logs.Info("執行綜合判定：節點 " + nodeId + "，影像 " + imageId + "，結果 " + result.FinalClass);
        }
        catch (Exception ex)
        {
            JudgmentBadgeText = "未判定 (--)";
            JudgmentBadgeBrush = Brushes.Gray;
            _session.Logs.Error("綜合判定", "執行綜合判定失敗：" + ex.Message, ex);
            StatusMessage = "綜合判定失敗：" + ex.Message;
        }
    }

    public void CycleJudgmentOverlay()
    {
        if (_judgmentSample is null || _rawBitmap is null)
            return;
        var nodes = JudgmentBitmapHelper.OverlayNodes(_judgmentSample);
        int total = nodes.Count + 1;
        _judgmentOverlayIndex = (_judgmentOverlayIndex + 1) % Math.Max(1, total);
        ApplyJudgmentOverlay();
    }

    public void ApplyJudgmentBadge(string finalClass, string color)
    {
        JudgmentBadgeText = string.IsNullOrWhiteSpace(finalClass) ? "未判定 (--)" : finalClass;
        try
        {
            JudgmentBadgeBrush = (Brush)new BrushConverter().ConvertFromString(color)!;
        }
        catch
        {
            JudgmentBadgeBrush = Brushes.Gray;
        }
    }

    private void ApplyJudgmentOverlay()
    {
        if (_rawBitmap is null)
            return;
        if (_judgmentSample is null)
        {
            CurrentBitmap = _rawBitmap;
            JudgmentOverlayCaption = "尚未執行綜合判定";
            return;
        }

        var nodes = JudgmentBitmapHelper.OverlayNodes(_judgmentSample);
        CurrentBitmap = JudgmentBitmapHelper.ComposeOverlay(_rawBitmap, _judgmentSample, _judgmentOverlayIndex);
        if (_judgmentOverlayIndex <= 0)
            JudgmentOverlayCaption = nodes.Count == 0 ? "全部疊圖（目前沒有可疊合的模組結果）" : "全部疊圖（空白鍵切換單模組）";
        else
        {
            var node = nodes[Math.Clamp(_judgmentOverlayIndex - 1, 0, nodes.Count - 1)];
            JudgmentOverlayCaption = $"單模組：{node.DisplayName}（空白鍵切換）";
        }
    }
}
