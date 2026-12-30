using System.Windows.Input;
using System.IO;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.ViewModels;

public sealed partial class MainViewModel
{
    public event Action? RequestSecondaryDev;
    public event Action? RequestLegacyLabelImport;

    public ICommand AnnotateSelectedImagesCommand { get; private set; } = null!;
    public ICommand AddSelectedImagesToTrainSetCommand { get; private set; } = null!;
    public ICommand LegacyLabelImportCommand { get; private set; } = null!;

    public void InitializePhase15()
    {
        SecondaryDevCommand = new RelayCommand(() => RequestSecondaryDev?.Invoke());
        AnnotateSelectedImagesCommand = new RelayCommand(AnnotateSelectedImages, () => HasOpenProject);
        AddSelectedImagesToTrainSetCommand = new RelayCommand(AddSelectedImagesToTrainSet, () => HasOpenProject);
        LegacyLabelImportCommand = new RelayCommand(() => RequestLegacyLabelImport?.Invoke());
        StatusMessage = HasOpenProject
            ? "就緒 — 可使用二次開發 SDK、工廠模式與工具選單。無顯卡時會自動改用 CPU。"
            : "尚未開啟工程 — 請在工程入口新建或打開專案。";
        OnPropertyChanged(nameof(WindowTitle));
    }

    private void AnnotateSelectedImages()
    {
        if (FactoryMode)
        {
            RequestShowNotice?.Invoke("工廠模式", "工廠模式是驗證專用，禁止標注。請切回常規模式後再標注。");
            return;
        }

        var node = ResolveAnnotatableNode();
        if (node is null)
        {
            RequestShowError?.Invoke("標注", "請先在流程圖選取要標注的演算法模組。");
            return;
        }

        _flowEditor.SelectedNodeId = node.Id;
        RequestOpenNodeShell?.Invoke(node.Id);
    }

    private void AddSelectedImagesToTrainSet()
    {
        if (!HasOpenProject || _session.ActiveProject is null)
        {
            RequestShowError?.Invoke("加入訓練集", "請先開啟專案。");
            return;
        }

        var ids = _selectedGalleryImages.Count > 0
            ? _selectedGalleryImages.Select(i => i.ProjectImageId).Where(id => !string.IsNullOrWhiteSpace(id)).Cast<string>().ToList()
            : SelectedImage?.ProjectImageId is string one ? [one] : [];
        if (ids.Count == 0)
        {
            RequestShowError?.Invoke("加入訓練集", "請先在圖庫選取影像。");
            return;
        }

        var node = ResolveTrainableNode();
        if (node is null)
        {
            RequestShowError?.Invoke("加入訓練集", "請先選取支援資料劃分的訓練模組（分割、檢測、分類或非監督）。");
            return;
        }

        ids = VzAiStudio.Core.Flow.FlowNodeImageScopes.Filter(_session.ActiveProject, node.Id, ids);
        if (ids.Count == 0)
        {
            RequestShowError?.Invoke("加入訓練集", $"所選影像不在「{node.DisplayName}」的影像範圍內。");
            return;
        }

        try
        {
            var split = LoadSplit(node);
            foreach (var id in ids)
            {
                if (!split.TrainImageIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                    split.TrainImageIds.Add(id);
                split.TestImageIds.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
            }

            SaveSplit(node, split);
            _session.Logs.Info("設為訓練集：節點 " + node.Id + "（" + node.DisplayName + "），影像 " + ids.Count + " 張。");
            StatusMessage = $"已將 {ids.Count} 張影像加入「{node.DisplayName}」訓練集。";
        }
        catch (Exception ex)
        {
            RequestShowError?.Invoke("加入訓練集", ex.Message);
        }
    }

    private FlowNodeRecord? ResolveAnnotatableNode()
    {
        if (!string.IsNullOrWhiteSpace(_flowEditor.SelectedNodeId))
        {
            var selected = FlowGraph.FindNode(_flowEditor.Document, _flowEditor.SelectedNodeId);
            if (selected is not null &&
                selected.TypeId is not ToolRegistry.InputTypeId and not ToolRegistry.ViewConverterTypeId)
                return selected;
        }

        return _flowEditor.Document.Nodes.FirstOrDefault(n =>
            n.TypeId is not ToolRegistry.InputTypeId and not ToolRegistry.ViewConverterTypeId);
    }

    private FlowNodeRecord? ResolveTrainableNode()
    {
        var node = ResolveAnnotatableNode();
        if (node is null)
            return null;
        return node.TypeId is "segment" or "detection" or "classify" or "unsuper-segment" or "unsuper-classify"
            ? node
            : _flowEditor.Document.Nodes.FirstOrDefault(n =>
                n.TypeId is "segment" or "detection" or "classify" or "unsuper-segment" or "unsuper-classify");
    }

    private DatasetSplitDocument LoadSplit(FlowNodeRecord node)
    {
        var root = _session.ActiveProject!.RootPath;
        return node.TypeId switch
        {
            "detection" => _session.DetectionTraining.LoadSplitOrDefault(root, node.Id),
            "classify" => _session.ClassificationTraining.LoadSplitOrDefault(root, node.Id),
            "unsuper-segment" => _session.UnsuperSegTraining.LoadSplitOrDefault(root, node.Id),
            "unsuper-classify" => LoadUnsuperClsSplit(root, node.Id),
            _ => _session.Training.LoadSplitOrDefault(root, node.Id)
        };
    }

    private void SaveSplit(FlowNodeRecord node, DatasetSplitDocument split)
    {
        split.NodeId = node.Id;
        var root = _session.ActiveProject!.RootPath;
        switch (node.TypeId)
        {
            case "detection":
                _session.DetectionTraining.SaveSplit(root, split);
                break;
            case "classify":
                _session.ClassificationTraining.SaveSplit(root, split);
                break;
            case "unsuper-segment":
                _session.UnsuperSegTraining.SaveSplit(root, split);
                break;
            case "unsuper-classify":
                SaveUnsuperClsSplit(root, split);
                break;
            default:
                _session.Training.SaveSplit(root, split);
                break;
        }
    }

    private static DatasetSplitDocument LoadUnsuperClsSplit(string projectRoot, string nodeId)
    {
        var path = Path.Combine(UnsupervisedClsTrainingService.NodeDir(projectRoot, nodeId), StudioFormat.SplitFileName);
        if (!File.Exists(path))
            return new DatasetSplitDocument { NodeId = nodeId };
        var doc = JsonFileStore.Read<DatasetSplitDocument>(path, "資料劃分檔");
        doc.TrainImageIds ??= [];
        doc.TestImageIds ??= [];
        doc.RecommendedImageIds ??= [];
        return doc;
    }

    private static void SaveUnsuperClsSplit(string projectRoot, DatasetSplitDocument document)
    {
        document.Format = StudioFormat.SplitFormatId;
        document.FormatVersion = StudioFormat.CurrentFormatVersion;
        var dir = UnsupervisedClsTrainingService.NodeDir(projectRoot, document.NodeId);
        Directory.CreateDirectory(dir);
        JsonFileStore.Write(Path.Combine(dir, StudioFormat.SplitFileName), document);
    }
}
