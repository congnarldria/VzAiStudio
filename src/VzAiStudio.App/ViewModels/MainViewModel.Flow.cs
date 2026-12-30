using System.Windows.Input;
using VzAiStudio.Core.Flow;

namespace VzAiStudio.App.ViewModels;

/// <summary>
/// 第 4 階段流程畫布的 ViewModel。檔案讀寫交給 StudioSession，規則交給 FlowEditorState。
/// </summary>
public sealed partial class MainViewModel
{
    private FlowEditorState _flowEditor = new();
    private string _flowHintText = "請先開啟或建立專案以永久儲存流程圖。目前為記憶體預覽。";
    private string _flowSelectionSummary = "尚未選取流程節點";
    private CancellationTokenSource? _flowSaveCts;

    public event Action? RequestRefreshFlowCanvas;
    public event Action? RequestOpenFlowTemplates;
    public event Action? RequestAddFlowNodeDialog;
    public event Action<string>? RequestAddIntegrationDialog;
    public event Action<string>? RequestOpenNodeShell;
    public event Action<string>? RequestOpenViewConverterAfterAdd;
    public event Action<string>? RequestOpenSegmentationTraining;

    public ICommand AddFlowNodeCommand { get; private set; } = null!;
    public ICommand AutoLayoutFlowCommand { get; private set; } = null!;
    public ICommand UndoFlowCommand { get; private set; } = null!;
    public ICommand RedoFlowCommand { get; private set; } = null!;
    public ICommand OpenToolCatalogCommand { get; private set; } = null!;
    public ICommand AddToolFromMenuCommand { get; private set; } = null!;
    public ICommand OpenSelectedNodeShellCommand { get; private set; } = null!;
    public ICommand OpenSegmentationTrainingCommand { get; private set; } = null!;
    public ICommand OpenFlowTemplatesCommand { get; private set; } = null!;

    public FlowEditorState FlowEditor => _flowEditor;

    public string FlowHintText
    {
        get => _flowHintText;
        private set => SetProperty(ref _flowHintText, value);
    }

    public string FlowSelectionSummary
    {
        get => _flowSelectionSummary;
        private set => SetProperty(ref _flowSelectionSummary, value);
    }

    public IReadOnlyList<ToolDescriptor> MenuFlowTools => ToolRegistry.FlowNodeTypes
        .Where(t => !t.IsSingletonInput)
        .ToList();

    private void InitializeFlowCommands()
    {
        AddFlowNodeCommand = new RelayCommand(() => RequestAddFlowNodeDialog?.Invoke());
        AutoLayoutFlowCommand = new RelayCommand(AutoLayoutFlow);
        UndoFlowCommand = new RelayCommand(UndoFlow);
        RedoFlowCommand = new RelayCommand(RedoFlow);
        OpenToolCatalogCommand = new RelayCommand(() => RequestAddFlowNodeDialog?.Invoke());
        AddToolFromMenuCommand = new RelayCommand(AddToolFromMenu);
        OpenSelectedNodeShellCommand = new RelayCommand(OpenSelectedNodeShell, () => !string.IsNullOrWhiteSpace(_flowEditor.SelectedNodeId));
        OpenSegmentationTrainingCommand = new RelayCommand(OpenSegmentationTraining);
        OpenFlowTemplatesCommand = new RelayCommand(() => RequestOpenFlowTemplates?.Invoke());
        ReloadFlowFromSession();
    }

    public void ReloadFlowFromSession()
    {
        if (_session.ActiveProject is not null)
        {
            _flowEditor = new FlowEditorState(_session.ActiveProject.Flow);
            _flowEditor.SelectedNodeId = FlowGraph.FindInputNode(_flowEditor.Document)?.Id;
            FlowHintText = $"專案流程：{_session.ActiveProject.Document.Name}";
        }
        else
        {
            _flowEditor = new FlowEditorState();
            _flowEditor.SelectedNodeId = FlowGraph.FindInputNode(_flowEditor.Document)?.Id;
            FlowHintText = "請先開啟或建立專案以永久儲存流程圖。目前為記憶體預覽。";
        }

        RefreshFlowSummary();
        RequestRefreshFlowCanvas?.Invoke();
    }

    public void SelectFlowNode(string? nodeId)
    {
        _flowEditor.SelectedNodeId = string.IsNullOrWhiteSpace(nodeId) ? null : nodeId;
        RefreshFlowSummary();
        if (!string.IsNullOrWhiteSpace(_flowEditor.SelectedNodeId))
        {
            var node = FlowGraph.FindNode(_flowEditor.Document, _flowEditor.SelectedNodeId);
            _session.Logs.Info("點選流程節點：" + _flowEditor.SelectedNodeId + "（" + (node?.DisplayName ?? "") + "，類型 " + (node?.TypeId ?? "") + "）");
        }
    }

    public void HandleFlowConnect(string fromNodeId, string toNodeId)
    {
        ApplyFlowResult(_flowEditor.Connect(fromNodeId, toNodeId));
    }

    public void HandleFlowEdited()
    {
        PersistFlowSoon();
        RefreshFlowSummary();
        RequestRefreshFlowCanvas?.Invoke();
    }

    public void AddFlowNodeOfType(string typeId, string? fromNodeId, IReadOnlyList<string>? integrationScope = null)
    {
        if (string.Equals(typeId, ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase))
        {
            RequestAddIntegrationDialog?.Invoke(fromNodeId ?? _flowEditor.SelectedNodeId ?? FlowGraph.FindInputNode(_flowEditor.Document)?.Id ?? "");
            return;
        }

        var result = _flowEditor.AddNode(typeId, fromNodeId ?? _flowEditor.SelectedNodeId);
        ApplyFlowResult(result);

        // 照 AIDI 成對動線：在已開啟專案的狀態下新增任何需要前置視圖轉換器的 AI 模組時，
        // 自動先開啟它的前置視圖轉換器，讓使用者調整或直接套用後跳進該模組工作區。
        if (result.Success &&
            _session.ActiveProject is not null &&
            !string.IsNullOrWhiteSpace(result.NodeId) &&
            ToolRegistry.TryGet(typeId, out var descriptor) &&
            descriptor.RequiresPrecedingViewConverter)
        {
            var vcId = FlowPairing.FindPairForNode(_flowEditor.Document, result.NodeId)?.ViewConverter.Id
                ?? FlowGraph.Incoming(_flowEditor.Document, result.NodeId)
                    .Select(e => FlowGraph.FindNode(_flowEditor.Document, e.FromNodeId))
                    .FirstOrDefault(n => n is not null && string.Equals(n.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
                    ?.Id;
            if (!string.IsNullOrWhiteSpace(vcId))
                RequestOpenViewConverterAfterAdd?.Invoke(vcId);
        }
    }

    public void AddIntegrationWithScope(string fromNodeId, IReadOnlyList<string> upstreamIds)
    {
        ApplyFlowResult(_flowEditor.AddNode(ToolRegistry.IntegrationTypeId, fromNodeId, integrationUpstreamIds: upstreamIds));
    }

    public void ApplyIntegrationScope(string nodeId, IReadOnlyList<string> upstreamIds)
    {
        ApplyFlowResult(_flowEditor.SetIntegrationScope(nodeId, upstreamIds));
    }

    public void RenameFlowNode(string nodeId, string name) => ApplyFlowResult(_flowEditor.RenameNode(nodeId, name));

    public void SetFlowNodeRole(string nodeId, FlowNodeRole? role) => ApplyFlowResult(_flowEditor.SetNodeRole(nodeId, role));

    public void SetFlowNodeLabelDecisionMode(string nodeId, VzAiStudio.Core.Training.SegmentationLabelDecisionMode? mode)
    {
        ApplyFlowResult(_flowEditor.SetNodeLabelDecisionMode(nodeId, mode));
        if (_session.ActiveProject is { } project)
        {
            // 立刻寫檔，避免 LoadThresholdsOrDefault 讀到尚未落盤的舊流程。
            _session.Flows.Save(project.RootPath, project.Flow);
            var infer = _session.Training.LoadThresholdsOrDefault(project.RootPath, nodeId);
            if (mode.HasValue)
                infer.LabelDecisionMode = mode.Value;
            _session.Training.SaveThresholds(project.RootPath, nodeId, infer);
        }
    }

    public void SetFlowNodeImageScope(string nodeId, VzAiStudio.Core.Flow.FlowNodeImageScope? scope) => ApplyFlowResult(_flowEditor.SetNodeImageScope(nodeId, scope));

    /// <summary>公開資料匯入後同步流程範圍與圖庫。</summary>
    public void SyncFlowForExternalImport() { if (_session.ActiveProject is { } p) p.Flow = FlowGraph.Clone(_flowEditor.Document); }
    public void AfterExternalImport(string nodeId, VzAiStudio.Core.Flow.FlowNodeImageScope? scope)
    {
        if (scope is not null) SetFlowNodeImageScope(nodeId, scope);
        ReloadGalleryFromProject();
        RefreshProjectUi();
        RefreshFlowSummary();
        RequestRefreshFlowCanvas?.Invoke();
    }

    /// <summary>把舊式兩段工程轉為動態裁切。流程復原紀錄會清掉，避免只復原一半。</summary>
    public string ConvertLegacyTwoStage(string viewConverterId)
    {
        var project = _session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        project.Flow = FlowGraph.Clone(_flowEditor.Document);
        var doc = _session.ViewConverters.LoadOrCreate(project, viewConverterId);
        var message = VzAiStudio.Core.Viewing.LegacyTwoStageConverter.Convert(project, viewConverterId, doc);
        _session.ViewConverters.Save(project.RootPath, doc);
        _flowEditor.ReplaceDocument(project.Flow);
        _flowSaveCts?.Cancel();
        _session.SaveActiveProjectFlow();
        _session.Logs.Info(message);
        RefreshFlowSummary();
        RequestRefreshFlowCanvas?.Invoke();
        StatusMessage = "已轉為動態裁切流程。";
        return message;
    }

    public IReadOnlyList<string> SelectedGalleryImageIds() => _selectedGalleryImages.Count > 0
        ? _selectedGalleryImages.Select(i => i.ProjectImageId).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).ToList()
        : [];

    public void SetFlowNodeNotes(string nodeId, string notes) => ApplyFlowResult(_flowEditor.SetNodeNotes(nodeId, notes));

    public void ToggleFlowNodeEnabled(string nodeId)
    {
        var node = FlowGraph.FindNode(_flowEditor.Document, nodeId);
        if (node is null)
            return;
        ApplyFlowResult(_flowEditor.SetNodeEnabled(nodeId, !node.Enabled));
    }

    public void DeleteFlowNode(string nodeId, FlowDeleteMode mode) => ApplyFlowResult(_flowEditor.DeleteNode(nodeId, mode));

    public void DeleteFlowPair(string nodeId, FlowDeleteMode mode) => ApplyFlowResult(_flowEditor.DeletePair(nodeId, mode));

    public void AutoLayoutFlow() => ApplyFlowResult(_flowEditor.AutoLayout());

    public void UndoFlow() => ApplyFlowResult(_flowEditor.Undo());

    public void RedoFlow() => ApplyFlowResult(_flowEditor.Redo());

    public FlowNodeRecord? FindFlowNode(string nodeId) => FlowGraph.FindNode(_flowEditor.Document, nodeId);

    private void AddToolFromMenu(object? parameter)
    {
        var typeId = parameter?.ToString();
        if (string.IsNullOrWhiteSpace(typeId))
        {
            RequestAddFlowNodeDialog?.Invoke();
            return;
        }

        if (!ToolRegistry.TryGet(typeId, out var descriptor))
        {
            RequestShowError?.Invoke("工具選單", $"未知的工具類型：{typeId}");
            return;
        }

        if (descriptor.Role != ToolItemRole.FlowNode)
        {
            RequestShowNotice?.Invoke(
                descriptor.DisplayName,
                string.Equals(descriptor.TypeId, ToolRegistry.SmartLabelTypeId, StringComparison.OrdinalIgnoreCase)
                    ? "「智能標注」是附屬能力，不能作為獨立流程節點。請開啟分割或檢測標注工作區使用純影像智能標注。"
                    : "「AI Agent」是附屬能力，不能作為獨立流程節點。請開啟綜合判定工作區，使用離線中文規則產生器或圖形化編輯。");
            return;
        }

        AddFlowNodeOfType(typeId, _flowEditor.SelectedNodeId);
    }

    private void OpenSelectedNodeShell()
    {
        if (FactoryMode)
        {
            RequestShowNotice?.Invoke("工廠模式", "工廠模式是驗證專用，禁止標注。請切回常規模式後再標注。");
            return;
        }

        if (!string.IsNullOrWhiteSpace(_flowEditor.SelectedNodeId))
            RequestOpenNodeShell?.Invoke(_flowEditor.SelectedNodeId);
    }

    private void OpenSegmentationTraining()
    {
        var selected = string.IsNullOrWhiteSpace(_flowEditor.SelectedNodeId)
            ? null
            : FlowGraph.FindNode(_flowEditor.Document, _flowEditor.SelectedNodeId);
        if (selected is not null &&
            (string.Equals(selected.TypeId, "segment", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(selected.TypeId, "detection", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(selected.TypeId, "vlm-detection", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(selected.TypeId, "classify", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(selected.TypeId, "location", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(selected.TypeId, "assembly-check", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(selected.TypeId, "ocr", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(selected.TypeId, "geometry-match", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(selected.TypeId, "el-assembly-check", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(selected.TypeId, "el-ocr", StringComparison.OrdinalIgnoreCase)))
        {
            RequestOpenSegmentationTraining?.Invoke(selected.Id);
            return;
        }

        var first = _flowEditor.Document.Nodes.FirstOrDefault(n =>
            string.Equals(n.TypeId, "segment", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(n.TypeId, "detection", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(n.TypeId, "vlm-detection", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(n.TypeId, "classify", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(n.TypeId, "location", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(n.TypeId, "assembly-check", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(n.TypeId, "ocr", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(n.TypeId, "geometry-match", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(n.TypeId, "el-assembly-check", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(n.TypeId, "el-ocr", StringComparison.OrdinalIgnoreCase));
        if (first is null)
        {
            RequestShowNotice?.Invoke("訓練評估", "目前流程沒有可開啟的模組。請先新增分割、檢測、分類、定位、裝配、OCR 或幾何匹配節點。");
            return;
        }

        RequestOpenSegmentationTraining?.Invoke(first.Id);
    }

    private void ApplyFlowResult(FlowOperationResult result)
    {
        if (!result.Success)
        {
            RequestShowError?.Invoke("流程操作", result.Message);
            RequestRefreshFlowCanvas?.Invoke();
            return;
        }

        StatusMessage = result.Message;
        PersistFlowSoon();
        RefreshFlowSummary();
        RequestRefreshFlowCanvas?.Invoke();
    }

    private void PersistFlowSoon()
    {
        if (_session.ActiveProject is null)
        {
            FlowHintText = "請先開啟或建立專案以永久儲存流程圖。目前為記憶體預覽。";
            return;
        }

        _session.ActiveProject.Flow = FlowGraph.Clone(_flowEditor.Document);
        _flowSaveCts?.Cancel();
        _flowSaveCts = new CancellationTokenSource();
        var token = _flowSaveCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, token).ConfigureAwait(false);
                if (token.IsCancellationRequested)
                    return;
                _session.SaveActiveProjectFlow();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                RequestShowError?.Invoke("儲存流程圖", ex.Message);
            }
        }, token);
    }

    private void RefreshFlowSummary()
    {
        var report = _flowEditor.Validate();
        var node = string.IsNullOrWhiteSpace(_flowEditor.SelectedNodeId)
            ? null
            : FlowGraph.FindNode(_flowEditor.Document, _flowEditor.SelectedNodeId);

        if (node is null || !ToolRegistry.TryGet(node.TypeId, out var descriptor))
        {
            FlowSelectionSummary = $"未選取節點 ｜ 節點 {_flowEditor.Document.Nodes.Count} ｜ 連線 {_flowEditor.Document.Edges.Count} ｜ {report.SummaryText}";
            return;
        }

        int up = FlowGraph.Incoming(_flowEditor.Document, node.Id).Count;
        int down = FlowGraph.Outgoing(_flowEditor.Document, node.Id).Count;
        FlowSelectionSummary =
            $"{node.DisplayName}（{descriptor.DisplayName}／{descriptor.VersionSourceDisplayName}）｜ 上游 {up} ｜ 下游 {down} ｜ {report.SummaryText}";
    }
}

