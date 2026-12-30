using System.Windows;
using VzAiStudio.App.Services;
using VzAiStudio.Core.ExternalData;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>公開資料頁的開關與「僅評估」橫幅。</summary>
public partial class MainWindow
{
    private void OnOpenExternalData(object sender, RoutedEventArgs e) => OpenExternalData(_embeddedNodeId ?? _vm.FlowEditor.SelectedNodeId);

    private void OpenExternalData(string? nodeId)
    {
        if (_vm.Session.ActiveProject is null) { new NoticeDialog("公開資料", "請先開啟工程。") { Owner = this }.ShowDialog(); return; }
        if (_embeddedModule is ExternalDataView { Busy: true }) return;
        if (!GuardFactoryAnnotation("公開資料") || !PrepareImageScopeChange()) return;
        var previous = _embeddedModule is ExternalDataView ? null : _embeddedNodeId;
        CloseEmbeddedWorkspace();
        _vm.SyncFlowForExternalImport();
        var project = _vm.Session.ActiveProject!;
        ExternalDataView? view = null;
        view = new ExternalDataView(_vm.Session, project, nodeId);
        view.Imported += (id, r) => { if (ReferenceEquals(_vm.Session.ActiveProject, project)) _vm.AfterExternalImport(id, r.PendingScope); };
        view.RequestBack += id =>
        {
            CloseEmbeddedWorkspace();
            var target = id ?? previous;
            if (target is null || _vm.FindFlowNode(target) is null) return;
            _vm.SelectFlowNode(target);
            RefreshFlowCanvas();
            if (id is not null) ShowEmbeddedSegmentationWorkspace(id, openTrainingTab: true);
            else OnOpenNodeShell(target);
        };
        // 借用模組宿主；用不可能對上節點的識別碼，點任何節點都會離開此頁。
        ShowEmbeddedModuleWorkspace("\u0001external-data", () => view);
    }

    private void QueueLicenseBanner() => Dispatcher.BeginInvoke(RefreshLicenseBanner, System.Windows.Threading.DispatcherPriority.Background);

    private void RefreshLicenseBanner()
    {
        string? text = null;
        try
        {
            var project = _vm.Session.ActiveProject;
            if (project is not null && SegmentationWorkspaceHost.Visibility == Visibility.Visible && _embeddedNodeId is { } id)
            {
                var p = _embeddedModule is ExternalDataView ? null : TrainingProvenanceStore.TryLoad(System.IO.Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, id));
                if (p is { EvaluationOnly: true }) text = p.RestrictionNote ?? "【僅評估】";
                else if (ExternalDataRegistry.Load(project.RootPath).EvaluationMode) text = "評估／實驗模式已開啟：本工程可使用受限資料，訓練出的模型將標示「僅評估」。";
            }
        }
        catch (Exception ex) { text = "無法確認授權狀態：" + ex.Message; }
        EvaluationOnlyBannerText.Text = text ?? "";
        EvaluationOnlyBanner.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        SegmentationWorkspaceHost.Margin = new Thickness(0, text is null ? 0 : 24, 0, 0);
    }
}
