using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using VzAiStudio.App.Services;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;

namespace VzAiStudio.App.Views;

/// <summary>
/// VzAiStudio 主視窗。保留畫布、工程與圖庫能力，並接上第 4 階段流程節點與算法畫布。
/// </summary>
public partial class MainWindow : Window
{
    private bool _closeAfterLongOperation;
    private bool _closeScheduled;

    /// <summary>長時間作業安全結束後再關閉主視窗。</summary>
    private bool _leaveConfirmed;

    /// <summary>
    /// 關閉、切換工程或回歡迎頁前的保存詢問。
    /// 若標注與設定都已自動儲存，只詢問是否離開；否則提供「儲存並離開」「不儲存離開」「取消」。
    /// </summary>
    private bool ConfirmSaveBeforeLeave(string reason)
    {
        if (!_vm.HasOpenProject)
        {
            if (reason == "關閉")
                _leaveConfirmed = true;
            return true;
        }

        bool dirty = _embeddedSegmentation?.HasUnsavedChanges ?? false;
        var tracker = new VzAiStudio.Core.Services.UnsavedChangeTracker();
        if (dirty)
            tracker.MarkDirty("workspace", "分割標注或訓練／推理參數");
        var moduleSave = EmbeddedModuleAutoSave;
        if (moduleSave is not null && EmbeddedModuleNodeAlive() && moduleSave.HasUnsavedChanges)
            tracker.MarkDirty("module", moduleSave.Description);

        // 切換工程或回歡迎頁時，若沒有任何未儲存修改，直接放行不跳詢問視窗。
        if (tracker.IsClean && reason != "關閉")
            return true;

        var dialog = new SaveBeforeLeaveDialog(tracker.BuildCloseMessage(), tracker.IsClean) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Choice == VzAiStudio.Core.Services.CloseSaveChoice.Cancel)
        {
            _vm.StatusMessage = "已取消" + reason + "。";
            return false;
        }

        try
        {
            if (dialog.Choice == VzAiStudio.Core.Services.CloseSaveChoice.LeaveWithoutSaving)
            {
                _embeddedSegmentation?.DiscardBeforeLeave();
                if (moduleSave is not null)
                {
                    // 記憶體中的文件也要一併丟棄，回來時重新從磁碟載入。
                    moduleSave.Discard();
                    CloseEmbeddedWorkspace();
                }
            }
            else
            {
                if (moduleSave is not null)
                {
                    if (EmbeddedModuleNodeAlive()) moduleSave.Flush();
                    else moduleSave.Discard();
                }
                _embeddedSegmentation?.SaveBeforeLeave();
                _embeddedJudgment?.SaveRulesQuietly();
                if (_vm.HasOpenProject)
                {
                    _vm.Session.SaveActiveProjectFlow();
                    _vm.Session.SaveActiveProjectCatalog();
                }
            }
        }
        catch (Exception ex)
        {
            _vm.Session.Logs.Error("離開前保存", reason + "前保存失敗：\n" + ex, ex);
            new NoticeDialog("保存失敗", "保存失敗，已取消" + reason + "。\n" + ex.Message, isError: true) { Owner = this }.ShowDialog();
            return false;
        }

        if (reason == "關閉")
            _leaveConfirmed = true;
        return true;
    }

    private void OnLongOperationFinishedBeforeClose()
    {
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (hub.HasActiveOperation) return;
        hub.OperationFinished -= OnLongOperationFinishedBeforeClose;
        Dispatcher.BeginInvoke(() => { _closeAfterLongOperation = true; Close(); });
    }
    private const string HandoverPlanPath = @"D:\VzAiStudio\BOT交接計劃.md";

    private readonly MainViewModel _vm;
    private readonly FlowNodeJobController _flowJobs = new();
    private bool _liveLogPanelAppliedVisible;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;
        Loaded += (_, _) => WindowFit.FitToWorkArea(this);

        ImageCanvas.ZoomChanged += z => _vm.Zoom = z;
        ImageCanvas.CursorPixelChanged += (x, y, val) => _vm.UpdateCursorPixel(x, y, val);
        ImageCanvas.FilesDropped += files => _vm.AddImages(files, selectFirstNew: true);

        SizeChanged += (_, _) => _vm.IsMixedFormatWarningCompact = ActualWidth < 1500;
        _vm.RequestFitToWindow += () => ImageCanvas.FitToWindow();
        _vm.RequestZoom100 += () => ImageCanvas.ZoomActualSize();
        _vm.RequestZoomIn += () => ImageCanvas.ZoomIn();
        _vm.RequestZoomOut += () => ImageCanvas.ZoomOut();

        _vm.RequestShowNotice += (title, msg) =>
        {
            var dlg = new NoticeDialog(title, msg, isError: false) { Owner = this };
            dlg.ShowDialog();
        };

        _vm.RequestShowError += (title, msg) =>
        {
            var dlg = new NoticeDialog(title, msg, isError: true) { Owner = this };
            dlg.ShowDialog();
        };

        _vm.RequestShowImageProperties += (body, path) =>
        {
            var props = new ImagePropertiesDialog(body, path) { Owner = this };
            props.ShowDialog();
        };

        _vm.RequestShowInfo += (title, body) =>
        {
            var dlg = new InfoDialog(title, body) { Owner = this };
            dlg.ShowDialog();
        };

        _vm.RequestConfirm += (title, message, requiredName) =>
        {
            var dlg = new ConfirmDialog(title, message, requiredName) { Owner = this };
            return dlg.ShowDialog() == true;
        };

        _vm.RequestTextInput += (title, hint, initial, secondHint, secondInitial) =>
        {
            var dlg = new TextInputDialog(title, hint, initial, secondHint, secondInitial) { Owner = this };
            bool ok = dlg.ShowDialog() == true;
            return (ok, dlg.Value, dlg.SecondValue);
        };

        _vm.RequestRollbackNotice += message =>
        {
            var dlg = new RollbackNoticeDialog(message) { Owner = this };
            dlg.ShowDialog();
            if (dlg.RequestReopen)
                _vm.ReopenProject();
        };

        _vm.RequestOpenSingleImageDialog += OnOpenSingleImage;
        _vm.RequestImportMultipleImagesDialog += OnImportMultipleImages;
        _vm.RequestImportFolderDialog += OnImportFolder;
        _vm.RequestImportAddressDialog += OnImportAddress;
        _vm.RequestCreateWorkspace += OnCreateWorkspace;
        _vm.RequestLoadWorkspace += OnLoadWorkspace;
        _vm.RequestOpenProjectFolder += OnOpenProjectFolder;
        _vm.RequestWorkspaceManager += OnWorkspaceManager;
        _vm.RequestRecentProjects += OnRecentProjects;
        WireWelcomeHome();
        _vm.RequestManageVersionsDialog += OnManageVersions;
        _vm.RequestOpenAboutDialog += () =>
        {
            var dlg = new AboutDialog { Owner = this };
            dlg.ShowDialog();
        };
        _vm.RequestOpenShortcutsDialog += () =>
        {
            var dlg = new ShortcutsDialog { Owner = this };
            dlg.ShowDialog();
        };
        _vm.RequestOpenGalleryFilterDialog += OnOpenGalleryFilter;
        _vm.RequestOpenTagManagerDialog += OnOpenTagManager;
        _vm.RequestExportFolderDialog += OnExportSelectedImages;
        _vm.RequestRemoveSelectedImages += OnRemoveSelectedImages;
        _vm.RequestCopyText += text =>
        {
            try { Clipboard.SetText(text); }
            catch (Exception ex) { new NoticeDialog("複製失敗", ex.Message, isError: true) { Owner = this }.ShowDialog(); }
        };
        _vm.RequestRevealPath += RevealPathInExplorer;
        _vm.RequestOpenReferenceLinksDialog += () =>
        {
            var dlg = new ReferenceLinksDialog { Owner = this };
            dlg.ShowDialog();
        };
        _vm.RequestExitApp += Close;
        WirePhase14();
        WireLiveLogPanel();
        WireFlowCanvas();

        DragOver += OnWindowDragOver;
        Drop += OnWindowDrop;
        RefreshFlowCanvas();
    }

    private void WirePhase14()
    {
        _vm.RequestOpenFactoryMode += () =>
        {
            if (_vm.Session.ActiveProject is null)
            {
                new NoticeDialog("工廠模式", "請先開啟專案。", isError: true) { Owner = this }.ShowDialog();
                return;
            }

            new FactoryModeWindow(_vm.Session) { Owner = this }.ShowDialog();
            _vm.RefreshProjectCommand.Execute(null);
        };
        _vm.RequestExportReport += () => new ReportExportDialog(_vm.Session) { Owner = this }.ShowDialog();
        _vm.RequestDataPackage += () => new DataPackageDialog(_vm.Session) { Owner = this }.ShowDialog();
        _vm.RequestAnnotationConvert += () => new AnnotationConvertDialog(_vm.Session, _vm.FactoryMode) { Owner = this }.ShowDialog();
        _vm.RequestThirdPartyImport += () => new ThirdPartyImportDialog(_vm.Session, _vm.FactoryMode) { Owner = this }.ShowDialog();
        _vm.RequestLabelmeExport += () => new LabelmeExportDialog(_vm.Session) { Owner = this }.ShowDialog();
        _vm.RequestAnnotationInterchange += () => new AnnotationInterchangeDialog(_vm.Session, _vm.FactoryMode) { Owner = this }.ShowDialog();
        _vm.RequestExternalLabelingExport += () => OpenExternalLabelingWorkspace(_vm.FlowEditor.SelectedNodeId, importMode: false);
        _vm.RequestExternalLabelingImport += () => OpenExternalLabelingWorkspace(_vm.FlowEditor.SelectedNodeId, importMode: true);
        _vm.RequestTrainingQueue += () => new TrainingQueueDialog(_vm.Session) { Owner = this }.ShowDialog();
        _vm.RequestModelExport += () => new ModelExportDialog(_vm.Session) { Owner = this }.ShowDialog();
        _vm.RequestModelInsight += () => new ModelInsightDialog(_vm.Session) { Owner = this }.ShowDialog();
        _vm.RequestHardwareSettings += () => new HardwareSettingsDialog(_vm.Session) { Owner = this }.ShowDialog();
        _vm.RequestPreferences += () => new PreferencesDialog(_vm.Session) { Owner = this }.ShowDialog();
        _vm.RequestCleanupScan += () =>
        {
            if (_vm.Session.ActiveProject is null)
            {
                new NoticeDialog("專案體積最佳化", "請先開啟專案。", isError: true) { Owner = this }.ShowDialog();
                return;
            }

            new CleanupScanDialog(_vm.Session) { Owner = this }.ShowDialog();
        };
        _vm.RequestDeviceWidget += () => new DeviceWidgetDialog(_vm.Session) { Owner = this }.ShowDialog();
        _vm.RequestLogViewer += () => new LogViewerDialog(_vm.Session) { Owner = this }.ShowDialog();
        _vm.RequestParameterPreview += () => new ParameterPreviewDialog { Owner = this }.ShowDialog();
        _vm.RequestOpenLocalHelp += OpenOperationManual;
        _vm.RequestSampleProject += OpenSampleProject;
        _vm.RequestSecondaryDev += () => new SecondaryDevWindow(_vm.Session) { Owner = this }.ShowDialog();
        _vm.RequestLegacyLabelImport += () => new AqlabelImportDialog(_vm.Session, _vm.FactoryMode) { Owner = this }.ShowDialog();
    }

    private void OpenOperationManual()
    {
        var localHelp = FindLocalHelpPage();
        if (localHelp is not null)
        {
            OpenLocalPath(localHelp, "操作手冊");
            return;
        }

        const string missing = "找不到內建說明頁 docs/help/index.html。請確認程式輸出目錄已包含該檔。";
        VzAiStudio.Core.Services.StudioLogService.Default.Warn("操作手冊：" + missing);
        new NoticeDialog("操作手冊", missing, isError: true) { Owner = this }.ShowDialog();
    }

    private void OpenSampleProject()
    {
        var candidates = new[]
        {
            @"D:\VzAiStudio\samples",
            System.IO.Path.Combine(AppContext.BaseDirectory, "samples"),
            System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "samples"))
        };
        foreach (var path in candidates)
        {
            if (Directory.Exists(path))
            {
                OpenLocalPath(path, "範例專案資料夾");
                return;
            }
        }

        new NoticeDialog("範例專案", "本機尚未安裝範例專案。VzAiStudio 不會假裝已內建其他軟體的範例工程。", isError: false) { Owner = this }.ShowDialog();
    }

    private static string? FindLocalHelpPage()
    {
        var candidates = new[]
        {
            System.IO.Path.Combine(AppContext.BaseDirectory, "docs", "help", "index.html"),
            System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "help", "index.html")),
            System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "docs", "help", "index.html")),
            @"D:\VzAiStudio\docs\help\index.html"
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private bool GuardFactoryAnnotation(string title)
    {
        if (!_vm.FactoryMode)
            return true;
        new NoticeDialog(title, "工廠模式是驗證專用，禁止標注。請切回常規模式後再標注。", isError: false) { Owner = this }.ShowDialog();
        return false;
    }

    private void WireFlowCanvas()
    {
        FlowCanvas.NodeSelected += OnFlowCanvasNodeSelected;
        FlowCanvas.NodeLeftClicked += OnFlowNodeLeftClicked;
        FlowCanvas.FillImageScopeMenu += FillImageScopeMenu;
        VzAiStudio.App.Services.LongOperationHub.Shared.OperationFinished += QueueLicenseBanner;
        FlowCanvas.RequestSetRole += (id, role) =>
        {
            _vm.SetFlowNodeRole(id, role);
            _embeddedSegmentation?.RefreshNodeRole();
        };
        FlowCanvas.RequestSetLabelDecisionMode += (id, mode) => _vm.SetFlowNodeLabelDecisionMode(id, mode);
        _vm.ConfirmLeaveWorkspace = reason => ConfirmSaveBeforeLeave(reason);
        _vm.BeforeActiveProjectChanged += CloseEmbeddedWorkspace;
        _vm.ActiveProjectChanged += CloseEmbeddedWorkspace;
        _vm.WelcomeHomeShown += () => { FlushModuleAutoSave(); _embeddedSegmentation?.FlushPendingAnnotation(); _embeddedJudgment?.SaveRulesQuietly(); };
        FlowCanvas.RequestAddNode += OnAddFlowNode;
        FlowCanvas.RequestAddChild += OnAddFlowChild;
        FlowCanvas.RequestAddIntegration += OnAddIntegration;
        FlowCanvas.RequestRename += OnRenameFlowNode;
        FlowCanvas.RequestNotes += OnFlowNodeNotes;
        FlowCanvas.RequestToggleEnabled += id => _vm.ToggleFlowNodeEnabled(id);
        FlowCanvas.RequestManageLinks += OnManageFlowLinks;
        FlowCanvas.RequestDelete += OnDeleteFlowNode;
        FlowCanvas.RequestDeletePair += OnDeleteFlowPair;
        FlowCanvas.RequestOpenShell += OnOpenNodeShell;
        FlowCanvas.RequestOpenTraining += OnOpenSegmentationTraining;
        FlowCanvas.RequestStartTrain += OnFlowNodeStartTrain;
        FlowCanvas.RequestStartInfer += OnFlowNodeStartInfer;
        FlowCanvas.RequestStopJob += OnFlowNodeStopJob;
        FlowCanvas.QueryJobVisual += QueryFlowJobVisual;
        _flowJobs.Changed += () => Dispatcher.BeginInvoke(RefreshFlowJobChrome);
        // 節點進度與剩餘時間跟 stage5 共用進度中樞同步，不另做一套計時。
        LongOperationHub.Shared.PropertyChanged += (_, _) => Dispatcher.BeginInvoke(RefreshFlowJobChrome);
        _flowJobs.RequestNotice += (title, message) =>
        {
            new NoticeDialog(title, message, isError: false) { Owner = this }.ShowDialog();
        };
        FlowCanvas.RequestNodeProperties += OnShowFlowNodeProperties;
        FlowCanvas.RequestManageTrainingSet += OnManageFlowNodeTrainingSet;
        FlowCanvas.RequestExportExternalLabeling += id => OpenExternalLabelingWorkspace(id, importMode: false);
        FlowCanvas.RequestImportExternalLabeling += id => OpenExternalLabelingWorkspace(id, importMode: true);
        FlowCanvas.RequestConnect += (from, to) => _vm.HandleFlowConnect(from, to);
        FlowCanvas.RequestUndo += () => { FlushModuleAutoSave(); _vm.UndoFlow(); };
        FlowCanvas.RequestRedo += () => { FlushModuleAutoSave(); _vm.RedoFlow(); };
        FlowCanvas.RequestAutoLayout += () => _vm.AutoLayoutFlow();
        FlowCanvas.RequestOpenTemplates += OpenFlowTemplatesWorkspace;
        FlowCanvas.RequestAddFromTemplate += OpenFlowTemplatesWorkspace;
        _vm.RequestOpenFlowTemplates += OpenFlowTemplatesWorkspace;
        _vm.RequestNewProject += hint =>
        {
            var result = NewProjectDialog.Prompt(this, hint, _vm.Session.Templates.List());
            return result is null ? null : (result.Name, result.Notes, result.TemplateId);
        };
        FlowCanvas.RequestAddNodeOfType += typeId =>
            _vm.AddFlowNodeOfType(typeId, _vm.FlowEditor.SelectedNodeId);
        FlowCanvas.RequestOpenToolCatalog += OnAddFlowNode;
        FlowCanvas.RequestOpenPreferences += () => _vm.PreferencesCommand.Execute(null);
        FlowCanvas.RequestOpenProjectInfo += () => _vm.ProjectInfoCommand.Execute(null);
        FlowCanvas.RequestOpenHardwareSettings += () => _vm.HardwareSettingsCommand.Execute(null);
        FlowCanvas.RequestToggleFactoryMode += () => _vm.ToggleFactoryModeCommand.Execute(null);
        FlowCanvas.FlowTemplateFeatureAvailable = true;
        FlowCanvas.DocumentEdited += () => _vm.HandleFlowEdited();
        FlowCanvas.StatusHint += hint => _vm.StatusMessage = hint;

        _vm.RequestRefreshFlowCanvas += RefreshFlowCanvas;
        _vm.RequestAddFlowNodeDialog += OnAddFlowNode;
        _vm.RequestAddIntegrationDialog += OnAddIntegration;
        _vm.RequestOpenNodeShell += OnOpenNodeShell;
        _vm.RequestOpenViewConverterAfterAdd += vcId => Dispatcher.BeginInvoke(() => OnOpenViewConverter(vcId));
        _vm.RequestOpenSegmentationTraining += OnOpenSegmentationTraining;
        _vm.RequestOpenJudgmentWorkbench += () => OnOpenJudgmentWorkbench(null);
        _vm.RequestOpenDefectSynth += OnOpenDefectSynth;
        _vm.RequestOpenJudgmentLibrary += OnOpenJudgmentLibrary;
        PreviewKeyDown += OnMainPreviewKeyDown;
        _vm.RequestSyncGallerySelection += SyncGallerySelectionFromViewModel;
        _vm.RequestPrepareGalleryNavigation += PrepareGalleryNavigation;
        _vm.GalleryViewModeChanged += () => Dispatcher.BeginInvoke(UpdateGalleryVisibleRange);
        // 關閉主視窗時，若內嵌分割標注工作區仍開著，先把目前畫布標注寫回。
        _vm.RequestOpenAiGatewaySettings += () =>
        {
            var dlg = new AiGatewaySettingsDialog(_vm) { Owner = this };
            dlg.ShowDialog();
        };
        _vm.RequestConfirmStopLongOperation = message =>
            MessageBox.Show(this, message, "長時間作業執行中", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
        Closing += (_, e) =>
        {
            var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
            if (hub.HasActiveOperation && !_closeAfterLongOperation)
            {
                var answer = MessageBox.Show(this,
                    "目前正在執行「" + hub.OperationName + "」。關閉前需要先停止該作業。\n\n要停止並在作業安全結束後關閉嗎？",
                    "長時間作業執行中", MessageBoxButton.YesNo, MessageBoxImage.Question);
                e.Cancel = true;
                if (answer != MessageBoxResult.Yes)
                    return;
                hub.RequestStop();
                _vm.StatusMessage = "正在停止「" + hub.OperationName + "」，安全結束後會關閉視窗…";
                if (!_closeScheduled)
                {
                    _closeScheduled = true;
                    hub.OperationFinished += OnLongOperationFinishedBeforeClose;
                }
                return;
            }
            if (!_leaveConfirmed && !ConfirmSaveBeforeLeave("關閉"))
            {
                e.Cancel = true;
                return;
            }
            _embeddedJudgment?.SaveRulesQuietly();
            if (_vm.ShowLiveLogPanel && LiveLogPanelRow.ActualHeight > 0)
                _vm.LiveLogPanelHeight = LiveLogPanelRow.ActualHeight;
            LiveLogPanelHost.StopLiveUpdates();
            _vm.ShutdownAiGateway();
            _vm.ShutdownHardwareUsage();
        };
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.StatusMessage)
                or nameof(MainViewModel.HardwareUsageRamText)
                or nameof(MainViewModel.HardwareUsageVramText)
                or nameof(MainViewModel.ShowCoordinates)
                or nameof(MainViewModel.GalleryCountText)
                or nameof(MainViewModel.HardwareUsageTabMode))
            {
                Dispatcher.BeginInvoke(UpdateStatusBarHardwareLayout);
            }
        };
        // 只在確認關閉後執行；使用者取消關閉時仍保留螢幕鍵盤。
        Closed += (_, _) => VzAiStudio.App.ScreenKeyboard.OnScreenKeyboardService.Current?.Stop();
        Loaded += (_, _) => UpdateStatusBarHardwareLayout();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(UpdateStatusBarHardwareLayout);
    }

    private void RefreshFlowCanvas()
    {
        _flowJobs.Bind(_vm.Session);
        FlowCanvas.Bind(_vm.FlowEditor, _vm.FlowHintText);
        FlowCanvas.ProjectSettingsAvailable = _vm.HasOpenProject;
    }

    private void RefreshFlowJobChrome()
    {
        _flowJobs.Bind(_vm.Session);
        FlowCanvas.Rebuild();
        var caption = _flowJobs.ActiveJob()?.ProgressCaption;
        if (!string.IsNullOrWhiteSpace(caption))
            _vm.StatusMessage = caption;
    }

    private FlowNodeJobVisual? QueryFlowJobVisual(FlowNodeRecord node)
    {
        _flowJobs.Bind(_vm.Session);
        return _flowJobs.Query(node);
    }

    private void OnFlowNodeStartTrain(string nodeId)
    {
        var node = _vm.FindFlowNode(nodeId);
        if (node is null)
            return;
        if (!string.Equals(node.TypeId, "segment", StringComparison.OrdinalIgnoreCase))
        {
            new NoticeDialog("開始訓練", "此模組的流程列訓練捷徑尚未接上既有指令。請從訓練視窗操作。", isError: false) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _flowJobs.Bind(_vm.Session);
            AttachEmbeddedTrainingVm(nodeId);
            _flowJobs.StartTrain(nodeId);
        }
        catch (Exception ex)
        {
            new NoticeDialog("開始訓練", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnFlowNodeStartInfer(string nodeId)
    {
        var node = _vm.FindFlowNode(nodeId);
        if (node is null)
            return;
        if (!string.Equals(node.TypeId, "segment", StringComparison.OrdinalIgnoreCase))
        {
            new NoticeDialog("執行推論", "此模組的流程列推論捷徑尚未接上既有指令。請從訓練視窗操作。", isError: false) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _flowJobs.Bind(_vm.Session);
            AttachEmbeddedTrainingVm(nodeId);
            _flowJobs.StartInfer(nodeId);
        }
        catch (Exception ex)
        {
            new NoticeDialog("執行推論", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnFlowNodeStopJob(string nodeId) => _flowJobs.Stop(nodeId);

    /// <summary>若目前內嵌的就是這個分割節點，圖示與右側按鈕共用同一份訓練狀態。</summary>
    private void AttachEmbeddedTrainingVm(string nodeId)
    {
        if (_embeddedSegmentation is null || !string.Equals(_embeddedNodeId, nodeId, StringComparison.OrdinalIgnoreCase))
            return;
        _flowJobs.AttachSegmentationViewModel(_embeddedSegmentation.TrainingViewModel);
    }

    private void OnAddFlowNode()
    {
        var fromId = _vm.FlowEditor.SelectedNodeId ?? _vm.FlowEditor.Document.Nodes.FirstOrDefault()?.Id;
        OnAddFlowChild(fromId ?? "");
    }

    private void OnAddFlowChild(string fromNodeId)
    {
        var dlg = new ToolPickerDialog { Owner = this };
        if (dlg.ShowDialog() != true || dlg.SelectedTool is null)
            return;
        _vm.AddFlowNodeOfType(dlg.SelectedTool.TypeId, fromNodeId);
    }

    private void OnAddIntegration(string fromNodeId)
    {
        var scope = new IntegrationScopeDialog(_vm.FlowEditor.Document, integrationNodeId: null, preselected: new[] { fromNodeId })
        {
            Owner = this
        };
        if (scope.ShowDialog() == true)
            _vm.AddIntegrationWithScope(fromNodeId, scope.SelectedUpstreamIds);
    }

    private void OnEditIntegrationScope(string nodeId)
    {
        var current = VzAiStudio.Core.Flow.FlowGraph.Incoming(_vm.FlowEditor.Document, nodeId).Select(e => e.FromNodeId);
        var scope = new IntegrationScopeDialog(_vm.FlowEditor.Document, nodeId, current) { Owner = this };
        if (scope.ShowDialog() == true)
            _vm.ApplyIntegrationScope(nodeId, scope.SelectedUpstreamIds);
    }

    private void OnRenameFlowNode(string nodeId)
    {
        var node = _vm.FindFlowNode(nodeId);
        if (node is null) return;
        var input = new TextInputDialog("重新命名節點", "請輸入節點顯示名稱：", node.DisplayName) { Owner = this };
        if (input.ShowDialog() == true)
            _vm.RenameFlowNode(nodeId, input.Value);
    }

    private void OnFlowNodeNotes(string nodeId)
    {
        var node = _vm.FindFlowNode(nodeId);
        if (node is null) return;
        var input = new TextInputDialog("節點備註", "請輸入備註（可空白）：", node.Notes) { Owner = this };
        if (input.ShowDialog() == true)
            _vm.SetFlowNodeNotes(nodeId, input.Value);
    }

    private void OnManageFlowLinks(string nodeId)
    {
        var node = _vm.FindFlowNode(nodeId);
        if (node is null) return;
        if (string.Equals(node.TypeId, VzAiStudio.Core.Flow.ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase))
        {
            OnEditIntegrationScope(nodeId);
            return;
        }

        var dlg = new UpstreamLinksDialog(_vm.FlowEditor, nodeId) { Owner = this };
        dlg.ShowDialog();
        if (dlg.Changed)
            _vm.HandleFlowEdited();
    }

    private void OnDeleteFlowNode(string nodeId)
    {
        FlushModuleAutoSave();
        var node = _vm.FindFlowNode(nodeId);
        if (node is null) return;
        var dlg = new DeleteNodeDialog(node.DisplayName) { Owner = this };
        if (dlg.ShowDialog() == true)
            _vm.DeleteFlowNode(nodeId, dlg.SelectedMode);
    }

    private void OnDeleteFlowPair(string nodeId)
    {
        FlushModuleAutoSave();
        var pair = VzAiStudio.Core.Flow.FlowPairing.FindPairForNode(_vm.FlowEditor.Document, nodeId);
        if (pair is null)
        {
            OnDeleteFlowNode(nodeId);
            return;
        }

        var dlg = new DeleteNodeDialog($"整組「{pair.ViewConverter.DisplayName} ＋ {pair.Module.DisplayName}」") { Owner = this };
        if (dlg.ShowDialog() == true)
            _vm.DeleteFlowPair(nodeId, dlg.SelectedMode);
    }

    private void OnOpenNodeShell(string nodeId)
    {
        var node = _vm.FindFlowNode(nodeId);
        if (node is null) return;
        if (!VzAiStudio.Core.Flow.ToolRegistry.TryGet(node.TypeId, out var descriptor))
        {
            new NoticeDialog("節點面板", "此節點類型不在統一註冊表中。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        if (string.Equals(node.TypeId, VzAiStudio.Core.Flow.ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
        {
            OnOpenViewConverter(node.Id);
            return;
        }

        if (string.Equals(node.TypeId, "segment", StringComparison.OrdinalIgnoreCase))
        {
            if (!GuardFactoryAnnotation("分割標注")) return;
            OnOpenSegmentation(node.Id);
            return;
        }

        if (string.Equals(node.TypeId, "detection", StringComparison.OrdinalIgnoreCase))
        {
            OnOpenDetection(node.Id);
            return;
        }

        if (string.Equals(node.TypeId, "vlm-detection", StringComparison.OrdinalIgnoreCase))
        {
            OnOpenVlmDetection(node.Id);
            return;
        }

        if (string.Equals(node.TypeId, "classify", StringComparison.OrdinalIgnoreCase))
        {
            OnOpenClassification(node.Id);
            return;
        }

        if (string.Equals(node.TypeId, "location", StringComparison.OrdinalIgnoreCase))
        {
            OnOpenLocation(node.Id, assembly: false);
            return;
        }

        if (string.Equals(node.TypeId, "assembly-check", StringComparison.OrdinalIgnoreCase))
        {
            OnOpenLocation(node.Id, assembly: true);
            return;
        }

        if (string.Equals(node.TypeId, "geometry-match", StringComparison.OrdinalIgnoreCase))
        {
            OnOpenGeometricMatch(node.Id);
            return;
        }

        if (string.Equals(node.TypeId, "ocr", StringComparison.OrdinalIgnoreCase))
        {
            OnOpenOcr(node.Id);
            return;
        }

        if (string.Equals(node.TypeId, "el-assembly-check", StringComparison.OrdinalIgnoreCase))
        {
            OnOpenElAssembly(node.Id);
            return;
        }

        if (string.Equals(node.TypeId, "el-ocr", StringComparison.OrdinalIgnoreCase))
        {
            OnOpenElOcr(node.Id);
            return;
        }

        if (IsPhase10Type(node.TypeId))
        {
            OnOpenPhase10(node.Id, node.TypeId);
            return;
        }

        if (string.Equals(node.TypeId, VzAiStudio.Core.Flow.ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase))
        {
            OnOpenJudgmentWorkbench(node.Id);
            return;
        }

        if (VzAiStudio.Core.Services.VisionToolService.IsVisionTool(node.TypeId))
        {
            OnOpenVisionTool(node.Id);
            return;
        }

        var up = VzAiStudio.Core.Flow.FlowGraph.Incoming(_vm.FlowEditor.Document, node.Id).Count;
        var down = VzAiStudio.Core.Flow.FlowGraph.Outgoing(_vm.FlowEditor.Document, node.Id).Count;
        var dlg = new NodeShellDialog(node, descriptor, up, down) { Owner = this };
        dlg.ShowDialog();
    }


    private void OnShowFlowNodeProperties(string nodeId)
    {
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null)
        {
            new NoticeDialog("節點內容／屬性", "請先開啟或建立專案。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            var text = VzAiStudio.Core.Diagnostics.StudioContextSummaryService.DescribeNode(
                _vm.Session.ActiveProject,
                _vm.FlowEditor.Document,
                nodeId);
            _vm.Session.Logs.Info("查看節點內容：節點 " + nodeId);
            new InfoDialog("節點內容／屬性", text) { Owner = this }.ShowDialog();
        }
        catch (Exception ex)
        {
            _vm.Session.Logs.Error("節點內容／屬性", ex.Message, ex);
            new NoticeDialog("節點內容／屬性", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnManageFlowNodeTrainingSet(string nodeId)
    {
        FlushModuleAutoSave();
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null)
        {
            new NoticeDialog("管理訓練集", "請先開啟或建立專案。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        var node = _vm.FindFlowNode(nodeId);
        if (node is null || !VzAiStudio.Core.Diagnostics.StudioContextSummaryService.IsTrainableNode(node.TypeId))
        {
            new NoticeDialog("管理訓練集", "這個節點沒有訓練集／測試集劃分。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _vm.Session.Logs.Info("開啟管理訓練集：節點 " + node.Id + "（" + node.DisplayName + "，" + node.TypeId + "）");
            var dlg = new TrainingSetManagerDialog(_vm.Session.ActiveProject, node.Id, node.DisplayName) { Owner = this };
            dlg.ShowDialog();
        }
        catch (Exception ex)
        {
            _vm.Session.Logs.Error("管理訓練集", ex.Message, ex);
            new NoticeDialog("管理訓練集", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }
    private void OnOpenSegmentationTraining(string nodeId)
    {
        FlushModuleAutoSave();
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null)
        {
            new NoticeDialog("訓練評估", "請先開啟或建立專案，才能訓練與評估模型。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _vm.Session.ActiveProject.Flow = VzAiStudio.Core.Flow.FlowGraph.Clone(_vm.FlowEditor.Document);
            _vm.Session.SaveActiveProjectFlow();
            var node = _vm.FindFlowNode(nodeId);
            if (node is not null && string.Equals(node.TypeId, "detection", StringComparison.OrdinalIgnoreCase))
            {
                ShowEmbeddedModuleWorkspace(nodeId, () => new DetectionWindow(_vm.Session, nodeId), openTraining: true);
                return;
            }

            if (node is not null && string.Equals(node.TypeId, "vlm-detection", StringComparison.OrdinalIgnoreCase))
            {
                OnOpenVlmDetection(nodeId);
                return;
            }

            if (node is not null && string.Equals(node.TypeId, "classify", StringComparison.OrdinalIgnoreCase))
            {
                ShowEmbeddedModuleWorkspace(nodeId, () => new ClassificationWindow(_vm.Session, nodeId), openTraining: true);
                return;
            }

            if (node is not null && (string.Equals(node.TypeId, "location", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(node.TypeId, "assembly-check", StringComparison.OrdinalIgnoreCase)))
            {
                ShowEmbeddedModuleWorkspace(nodeId, () => new LocationWindow(_vm.Session, nodeId, string.Equals(node.TypeId, "assembly-check", StringComparison.OrdinalIgnoreCase)), openTraining: true);
                return;
            }

            if (node is not null && string.Equals(node.TypeId, "ocr", StringComparison.OrdinalIgnoreCase))
            {
                ShowEmbeddedModuleWorkspace(nodeId, () => new OcrWindow(_vm.Session, nodeId), openTraining: true);
                return;
            }

            if (node is not null && string.Equals(node.TypeId, "geometry-match", StringComparison.OrdinalIgnoreCase))
            {
                OnOpenGeometricMatch(nodeId);
                return;
            }

            if (node is not null && string.Equals(node.TypeId, "el-assembly-check", StringComparison.OrdinalIgnoreCase))
            {
                OnOpenElAssembly(nodeId);
                return;
            }

            if (node is not null && string.Equals(node.TypeId, "el-ocr", StringComparison.OrdinalIgnoreCase))
            {
                OnOpenElOcr(nodeId);
                return;
            }

            if (node is not null && IsPhase10Type(node.TypeId))
            {
                OnOpenPhase10(nodeId, node.TypeId);
                return;
            }

            if (node is not null && VzAiStudio.Core.Services.VisionToolService.IsVisionTool(node.TypeId))
            {
                OnOpenVisionTool(nodeId);
                return;
            }

            // 單一主視窗內嵌：直接切到分割工作區的「訓練參數」分頁，不再彈獨立視窗。
            ShowEmbeddedSegmentationWorkspace(nodeId, openTrainingTab: true);
        }
        catch (Exception ex)
        {
            new NoticeDialog("訓練評估", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnOpenVlmDetection(string nodeId)
    {
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null)
        {
            new NoticeDialog("VLM 檢測", "請先開啟或建立專案，才能永久儲存 VLM 檢測標注。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _vm.Session.ActiveProject.Flow = VzAiStudio.Core.Flow.FlowGraph.Clone(_vm.FlowEditor.Document);
            _vm.Session.SaveActiveProjectFlow();
            ShowEmbeddedModuleWorkspace(nodeId, () => new VlmDetectionWindow(_vm.Session, nodeId));
        }
        catch (Exception ex)
        {
            new NoticeDialog("VLM 檢測", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnOpenDetection(string nodeId)
    {
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null)
        {
            new NoticeDialog("檢測標注", "請先開啟或建立專案，才能永久儲存檢測標注。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _vm.Session.ActiveProject.Flow = VzAiStudio.Core.Flow.FlowGraph.Clone(_vm.FlowEditor.Document);
            _vm.Session.SaveActiveProjectFlow();
            ShowEmbeddedModuleWorkspace(nodeId, () => new DetectionWindow(_vm.Session, nodeId));
        }
        catch (Exception ex)
        {
            new NoticeDialog("檢測標注", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnOpenClassification(string nodeId)
    {
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null)
        {
            new NoticeDialog("分類標注", "請先開啟或建立專案，才能永久儲存分類標注。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _vm.Session.ActiveProject.Flow = VzAiStudio.Core.Flow.FlowGraph.Clone(_vm.FlowEditor.Document);
            _vm.Session.SaveActiveProjectFlow();
            ShowEmbeddedModuleWorkspace(nodeId, () => new ClassificationWindow(_vm.Session, nodeId));
        }
        catch (Exception ex)
        {
            new NoticeDialog("分類標注", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnOpenLocation(string nodeId, bool assembly)
    {
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null)
        {
            new NoticeDialog(assembly ? "裝配檢查" : "定位標注", "請先開啟或建立專案，才能永久儲存標注。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _vm.Session.ActiveProject.Flow = VzAiStudio.Core.Flow.FlowGraph.Clone(_vm.FlowEditor.Document);
            _vm.Session.SaveActiveProjectFlow();
            ShowEmbeddedModuleWorkspace(nodeId, () => new LocationWindow(_vm.Session, nodeId, assembly));
        }
        catch (Exception ex)
        {
            new NoticeDialog(assembly ? "裝配檢查" : "定位標注", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnOpenVisionTool(string nodeId)
    {
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null)
        {
            new NoticeDialog("傳統視覺工具", "請先開啟或建立專案。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _vm.Session.ActiveProject.Flow = VzAiStudio.Core.Flow.FlowGraph.Clone(_vm.FlowEditor.Document);
            _vm.Session.SaveActiveProjectFlow();
            ShowEmbeddedModuleWorkspace(nodeId, () => new VisionToolWorkbenchWindow(_vm.Session, nodeId));
        }
        catch (Exception ex)
        {
            new NoticeDialog("傳統視覺工具", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnOpenGeometricMatch(string nodeId)
    {
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null)
        {
            new NoticeDialog("幾何匹配", "請先開啟或建立專案。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _vm.Session.ActiveProject.Flow = VzAiStudio.Core.Flow.FlowGraph.Clone(_vm.FlowEditor.Document);
            _vm.Session.SaveActiveProjectFlow();
            ShowEmbeddedModuleWorkspace(nodeId, () => new GeometricMatchWindow(_vm.Session, nodeId));
        }
        catch (Exception ex)
        {
            new NoticeDialog("幾何匹配", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnOpenOcr(string nodeId)
    {
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null)
        {
            new NoticeDialog("字元識別", "請先開啟或建立專案，才能永久儲存 OCR 標注。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _vm.Session.ActiveProject.Flow = VzAiStudio.Core.Flow.FlowGraph.Clone(_vm.FlowEditor.Document);
            _vm.Session.SaveActiveProjectFlow();
            ShowEmbeddedModuleWorkspace(nodeId, () => new OcrWindow(_vm.Session, nodeId));
        }
        catch (Exception ex)
        {
            new NoticeDialog("字元識別", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnOpenElAssembly(string nodeId)
    {
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null)
        {
            new NoticeDialog("EL 裝配檢查", "請先開啟或建立專案。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _vm.Session.ActiveProject.Flow = VzAiStudio.Core.Flow.FlowGraph.Clone(_vm.FlowEditor.Document);
            _vm.Session.SaveActiveProjectFlow();
            ShowEmbeddedModuleWorkspace(nodeId, () => new ElAssemblyWindow(_vm.Session, nodeId));
        }
        catch (Exception ex)
        {
            new NoticeDialog("EL 裝配檢查", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private static bool IsPhase10Type(string typeId) =>
        typeId is "unsuper-segment" or "unsuper-classify" or "el-unsuper-segment"
            or "el-classify" or "el-unsuper-classify" or "el-anomaly-classify";

    private void OnMainPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (TryHandleGalleryNavigationKey(e))
            return;

        // 內嵌分割標注工作區顯示中：先把快捷鍵轉交給工作區（Ctrl+Z／Ctrl+Y／A／D／Enter／Esc），
        // 並擋下主流程的 Delete（刪除選取影像），避免在標注時誤刪影像。
        if (_embeddedSegmentation is not null && SegmentationWorkspaceHost.Visibility == Visibility.Visible)
        {
            if (_embeddedSegmentation.HandleShortcut(e))
                return;
            if (e.Key == Key.Delete && Keyboard.FocusedElement is not System.Windows.Controls.TextBox
                && Keyboard.FocusedElement is not System.Windows.Controls.ComboBox)
            {
                e.Handled = true;
                return;
            }
        }

        if (_embeddedViewConverter is not null && SegmentationWorkspaceHost.Visibility == Visibility.Visible)
        {
            if (_embeddedViewConverter.HandleShortcut(e))
                return;
        }

        if (_embeddedJudgment is not null && SegmentationWorkspaceHost.Visibility == Visibility.Visible && e.Key == Key.Space && Keyboard.FocusedElement is not System.Windows.Controls.TextBox)
        {
            _embeddedJudgment.CycleOverlay();
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Space)
            return;
        if (Keyboard.FocusedElement is System.Windows.Controls.TextBox)
            return;
        _vm.CycleJudgmentOverlay();
        e.Handled = true;
    }

    private void OnOpenJudgmentLibrary()
    {
        new JudgmentFunctionLibraryWindow(_vm.Session) { Owner = this }.ShowDialog();
    }

    private void OnOpenJudgmentWorkbench(string? explicitNodeId = null)
    {
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null)
        {
            new NoticeDialog("綜合判定", "請先開啟或建立專案。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        var nodeId = string.IsNullOrWhiteSpace(explicitNodeId) ? _vm.FindJudgmentNodeId() : explicitNodeId;
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            new NoticeDialog("綜合判定", "流程中還沒有綜合判定節點。請先新增綜合判定工具。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _vm.Session.ActiveProject.Flow = VzAiStudio.Core.Flow.FlowGraph.Clone(_vm.FlowEditor.Document);
            _vm.Session.SaveActiveProjectFlow();
            ShowEmbeddedJudgmentWorkspace(nodeId);
        }
        catch (Exception ex)
        {
            _vm.Session.Logs.Error("綜合判定", "開啟內嵌綜合判定工作區失敗：" + ex.Message, ex);
            new NoticeDialog("綜合判定", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnOpenPhase10(string nodeId, string typeId)
    {
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null)
        {
            new NoticeDialog("非監督與 EL 異常分析", "請先開啟或建立專案。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _vm.Session.ActiveProject.Flow = VzAiStudio.Core.Flow.FlowGraph.Clone(_vm.FlowEditor.Document);
            _vm.Session.SaveActiveProjectFlow();
            System.Windows.Controls.UserControl view = typeId switch
            {
                "unsuper-segment" => new UnsupervisedSegWindow(_vm.Session, nodeId),
                "unsuper-classify" => new UnsupervisedClsWindow(_vm.Session, nodeId),
                "el-unsuper-segment" => new ElUnsupervisedSegWindow(_vm.Session, nodeId),
                "el-classify" => new ElClassifyWindow(_vm.Session, nodeId),
                "el-unsuper-classify" => new ElUnsupervisedClsWindow(_vm.Session, nodeId),
                _ => new ElAnomalyClsWindow(_vm.Session, nodeId)
            };
            ShowEmbeddedModuleWorkspace(nodeId, () => view);
        }
        catch (Exception ex)
        {
            new NoticeDialog("非監督與 EL 異常分析", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnOpenElOcr(string nodeId)
    {
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null)
        {
            new NoticeDialog("EL 字元識別", "請先開啟或建立專案。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _vm.Session.ActiveProject.Flow = VzAiStudio.Core.Flow.FlowGraph.Clone(_vm.FlowEditor.Document);
            _vm.Session.SaveActiveProjectFlow();
            ShowEmbeddedModuleWorkspace(nodeId, () => new ElOcrWindow(_vm.Session, nodeId));
        }
        catch (Exception ex)
        {
            new NoticeDialog("EL 字元識別", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnOpenSegmentation(string nodeId)
    {
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null)
        {
            new NoticeDialog("分割標注", "請先開啟或建立專案，才能永久儲存分割標注。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _vm.Session.ActiveProject.Flow = VzAiStudio.Core.Flow.FlowGraph.Clone(_vm.FlowEditor.Document);
            _vm.Session.SaveActiveProjectFlow();
            // 單一主視窗：直接在主視窗內嵌切換到分割標注工作區，不再另開獨立視窗。
            ShowEmbeddedSegmentationWorkspace(nodeId);
        }
        catch (Exception ex)
        {
            new NoticeDialog("分割標注", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnOpenViewConverter(string nodeId)
    {
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null)
        {
            new NoticeDialog("視圖轉換器", "請先開啟或建立專案，才能永久儲存視圖轉換器設定。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            _vm.Session.ActiveProject.Flow = VzAiStudio.Core.Flow.FlowGraph.Clone(_vm.FlowEditor.Document);
            _vm.Session.SaveActiveProjectFlow();
            ShowEmbeddedViewConverterWorkspace(nodeId);
        }
        catch (Exception ex)
        {
            _vm.Session.Logs.Error("視圖轉換器", "開啟內嵌視圖轉換工作區失敗：" + ex.Message, ex);
            new NoticeDialog("視圖轉換器", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnOpenSingleImage()
    {
        var dlg = new OpenFileDialog
        {
            Title = _vm.HasOpenProject ? "匯入單張影像到專案" : "開啟影像（單張）",
            Filter = ImageLoaderService.OpenFileDialogFilter,
            Multiselect = false
        };
        if (dlg.ShowDialog(this) == true)
            _vm.AddImages(new[] { dlg.FileName }, selectFirstNew: true);
    }

    private void OnImportMultipleImages()
    {
        var dlg = new OpenFileDialog
        {
            Title = _vm.HasOpenProject ? "匯入多張影像到專案" : "匯入多張影像到圖庫",
            Filter = ImageLoaderService.OpenFileDialogFilter,
            Multiselect = true
        };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
            _vm.AddImages(dlg.FileNames, selectFirstNew: true);
    }

    private void OnImportFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = _vm.HasOpenProject ? "匯入資料夾影像到專案" : "選擇包含影像的資料夾"
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            _vm.AddImages(new[] { dlg.FolderName }, selectFirstNew: true);
    }

    private void OnImportAddress()
    {
        var input = new TextInputDialog(
            "匯入影像位址",
            "請輸入本機路徑、UNC（\\\\主機\\分享\\檔名）或 https 網址。專案只保存位址，不會複製正本。",
            "")
        {
            Owner = this
        };
        if (input.ShowDialog() == true && !string.IsNullOrWhiteSpace(input.Value))
            _vm.AddImages(new[] { input.Value.Trim() }, selectFirstNew: true);
    }

    private void OnCreateWorkspace()
    {
        var folderDlg = new OpenFolderDialog { Title = "選擇要建立工作區的資料夾" };
        ProjectDialogDefaults.Apply(folderDlg);
        if (folderDlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(folderDlg.FolderName))
            return;

        var nameDlg = new TextInputDialog("建立工作區", "請輸入工作區名稱：", Path.GetFileName(folderDlg.FolderName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
        {
            Owner = this
        };
        if (nameDlg.ShowDialog() == true)
            _vm.CreateWorkspaceAt(folderDlg.FolderName, nameDlg.Value);
    }

    private void OnLoadWorkspace()
    {
        var dlg = new OpenFolderDialog { Title = "選擇要載入的工作區資料夾" };
        ProjectDialogDefaults.Apply(dlg);
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            _vm.LoadWorkspaceFrom(dlg.FolderName);
    }

    private void OnOpenProjectFolder()
    {
        var dlg = new OpenFolderDialog { Title = "選擇要打開的專案資料夾" };
        ProjectDialogDefaults.Apply(dlg);
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            _vm.OpenProjectFrom(dlg.FolderName);
    }

    private void OnWorkspaceManager()
    {
        if (!_vm.HasWorkspace)
        {
            // 尚未載入工作區時自動使用預設專案目錄（執行檔旁 Projects），成功後直接開啟工作區管理。
            if (!EnsureWorkspaceInteractive("工程管理"))
                return;
        }

        var dlg = new WorkspaceManagerDialog { Owner = this };
        void Refresh()
        {
            dlg.Bind(_vm.Session.Workspace!.Name, _vm.Session.WorkspaceRoot!, _vm.ListWorkspaceProjects(),
                _vm.DefaultProjectDirectory, _vm.DefaultProjectDirectoryUsedFallback);
        }

        dlg.RequestSwitchToDefaultDirectory += () =>
        {
            var error = _vm.SwitchToDefaultProjectDirectory();
            if (error is not null)
                new NoticeDialog("回到預設 Projects 目錄", error, isError: true) { Owner = dlg }.ShowDialog();
            Refresh();
        };
        dlg.RequestOpenDefaultDirectory += () =>
        {
            var dir = _vm.DefaultProjectDirectory;
            try { Directory.CreateDirectory(dir); } catch { /* 建立失敗時由開啟動作如實提示 */ }
            RevealPathInExplorer(dir);
        };
        dlg.RequestCreateProject += () =>
        {
            var input = NewProjectDialog.Prompt(dlg, $"請輸入專案名稱（將建立在 {_vm.Session.WorkspaceRoot}）：", _vm.Session.Templates.List());
            if (input is null) return;
            try
            {
                _vm.Session.CreateProject(input.Name, input.Notes, input.TemplateId);
                _vm.OpenProjectFrom(_vm.Session.ActiveProject!.RootPath);
                Refresh();
            }
            catch (Exception ex)
            {
                new NoticeDialog("新建專案", ex.Message, isError: true) { Owner = dlg }.ShowDialog();
            }
        };
        dlg.RequestOpenProject += item =>
        {
            if (item.IsMissing || item.DescriptorCorrupt)
            {
                new NoticeDialog("打開專案", item.Error ?? "此專案目前無法打開。", isError: true) { Owner = dlg }.ShowDialog();
                return;
            }

            _vm.OpenProjectFrom(item.FullPath);
            Refresh();
        };
        dlg.RequestOpenAll += () =>
        {
            _vm.OpenAllProjects();
            Refresh();
        };
        dlg.RequestRefresh += Refresh;
        dlg.RequestRename += () =>
        {
            _vm.RenameWorkspaceInteractive();
            Refresh();
        };
        dlg.RequestSaveAs += () =>
        {
            var parentDlg = new OpenFolderDialog { Title = "選擇另存工作區的父資料夾" };
            // 另存目標不可位於來源工作區內；目前工作區若是預設 Projects，預設改指向其上一層（執行檔目錄）。
            var saveAsParent = _vm.DefaultProjectDirectory;
            if (VzAiStudio.Core.Services.DefaultProjectPaths.IsDefaultDirectory(_vm.Session.WorkspaceRoot))
                saveAsParent = Path.GetDirectoryName(_vm.DefaultProjectDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? saveAsParent;
            ProjectDialogDefaults.Apply(parentDlg, saveAsParent);
            if (parentDlg.ShowDialog(dlg) != true) return;
            var nameDlg = new TextInputDialog("另存工作區", "請輸入新工作區名稱：", _vm.Session.Workspace!.Name + " 複本") { Owner = dlg };
            if (nameDlg.ShowDialog() == true)
                _vm.SaveWorkspaceAsInteractive(parentDlg.FolderName, nameDlg.Value);
        };
        dlg.RequestInfo += () => _vm.ShowWorkspaceInfo();
        dlg.RequestDelete += () =>
        {
            _vm.DeleteWorkspaceInteractive();
            if (!_vm.HasWorkspace)
                dlg.Close();
            else
                Refresh();
        };

        Refresh();
        dlg.ShowDialog();

        // 在工作區管理中刪除工作區等操作可能使所有工程關閉，此時回到歡迎首頁。
        if (!_vm.HasOpenProject)
            _vm.ShowWelcomeHome();
        RefreshWelcomeHome();
    }

    private void OnRecentProjects()
    {
        var items = _vm.ListRecentProjects();
        if (items.Count == 0)
        {
            new NoticeDialog("最近開啟專案", "目前沒有最近開啟的專案。", isError: false) { Owner = this }.ShowDialog();
            return;
        }

        var dlg = new RecentProjectsDialog(items) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.SelectedEntry is RecentProjectEntry entry)
            _vm.OpenProjectFrom(entry.Path);
    }

    private void OnManageVersions()
    {
        if (!_vm.HasOpenProject)
        {
            new NoticeDialog("管理已有版本", "目前沒有開啟中的專案。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        var dlg = new VersionManagerDialog(_vm.ListVersions()) { Owner = this };
        dlg.RequestRollback += version =>
        {
            _vm.RollbackToVersion(version.Id);
            dlg.Close();
        };
        dlg.RequestEdit += version =>
        {
            _vm.EditVersion(version);
            dlg.Bind(_vm.ListVersions());
        };
        dlg.RequestDelete += version =>
        {
            _vm.DeleteVersion(version);
            dlg.Bind(_vm.ListVersions());
        };
        dlg.ShowDialog();
    }

    private bool _syncingGallerySelection;

    private void OnGallerySelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingGallerySelection)
            return;
        _vm.SetSelectedGalleryImages(GalleryListBox.SelectedItems.OfType<VzAiStudio.App.Models.ImageItem>());
        if (GalleryListBox.SelectedItem is VzAiStudio.App.Models.ImageItem current &&
            !ReferenceEquals(_vm.SelectedImage, current))
        {
            if (!PrepareGalleryNavigation())
            {
                _syncingGallerySelection = true;
                try
                {
                    GalleryListBox.SelectedItem = _vm.SelectedImage;
                }
                finally
                {
                    _syncingGallerySelection = false;
                }
                return;
            }

            _vm.SelectedImage = current;
            SyncEmbeddedWorkspaceToGallery();
        }
    }

    private void OnGalleryListLoaded(object sender, RoutedEventArgs e) => UpdateGalleryVisibleRange();

    private void OnGalleryScrollChanged(object sender, System.Windows.Controls.ScrollChangedEventArgs e) =>
        UpdateGalleryVisibleRange();

    private void UpdateGalleryVisibleRange()
    {
        if (GalleryListBox.Items.Count == 0)
        {
            _vm.NotifyVisibleGalleryRange(0, -1);
            return;
        }

        int first = int.MaxValue;
        int last = -1;
        for (int i = 0; i < GalleryListBox.Items.Count; i++)
        {
            if (GalleryListBox.ItemContainerGenerator.ContainerFromIndex(i) is System.Windows.Controls.ListBoxItem)
            {
                if (i < first) first = i;
                if (i > last) last = i;
            }
        }

        if (last < 0)
        {
            first = 0;
            last = Math.Min(GalleryListBox.Items.Count - 1, 11);
        }

        _vm.NotifyVisibleGalleryRange(first, last);
    }

    private void SyncGallerySelectionFromViewModel()
    {
        _syncingGallerySelection = true;
        try
        {
            if (_vm.GallerySelectAll)
            {
                GalleryListBox.SelectedItems.Clear();
                foreach (var item in _vm.GalleryImages)
                    GalleryListBox.SelectedItems.Add(item);
            }
            else if (_vm.SelectedImage is not null)
            {
                GalleryListBox.SelectedItem = _vm.SelectedImage;
                GalleryListBox.ScrollIntoView(_vm.SelectedImage);
            }

            _vm.SetSelectedGalleryImages(GalleryListBox.SelectedItems.OfType<VzAiStudio.App.Models.ImageItem>());
        }
        finally
        {
            _syncingGallerySelection = false;
        }

        SyncEmbeddedWorkspaceToGallery();
        UpdateGalleryVisibleRange();
    }

    /// <summary>切換圖庫影像前，先把內嵌工作區尚未寫入的標注存檔。</summary>
    private bool PrepareGalleryNavigation()
    {
        try
        {
            if (_embeddedSegmentation is not null && SegmentationWorkspaceHost.Visibility == Visibility.Visible)
                _embeddedSegmentation.FlushPendingAnnotation();
            var saver = EmbeddedModuleAutoSave;
            if (saver is not null && EmbeddedModuleNodeAlive() && saver.HasUnsavedChanges)
                saver.Flush();
            return true;
        }
        catch (Exception ex)
        {
            _vm.Session.Logs.Error("圖庫切換", "切換影像前自動儲存標注失敗：" + ex.Message, ex);
            new NoticeDialog("自動儲存", "切換影像前保存標注失敗，已取消切換。\n" + ex.Message, isError: true) { Owner = this }.ShowDialog();
            return false;
        }
    }

    private void SyncEmbeddedWorkspaceToGallery()
    {
        if (_vm.SelectedImage?.ProjectImageId is not string imageId)
            return;
        if (_embeddedSegmentation is not null && SegmentationWorkspaceHost.Visibility == Visibility.Visible)
            _embeddedSegmentation.TrySelectImageByProjectId(imageId);
    }

    private bool TryHandleGalleryNavigationKey(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        bool ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        if (ctrl && key == Key.A && Keyboard.FocusedElement is not System.Windows.Controls.TextBox)
        {
            _vm.SelectAllVisibleGallery();
            e.Handled = true;
            return true;
        }

        if (key is not (Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End))
            return false;
        if (Keyboard.FocusedElement is System.Windows.Controls.TextBox or System.Windows.Controls.ComboBox)
            return false;
        if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase)
            return false;
        // 畫布正在畫筆劃時，上下鍵不切圖，避免標到一半跳走。
        if (_embeddedSegmentation is not null &&
            SegmentationWorkspaceHost.Visibility == Visibility.Visible &&
            _embeddedSegmentation.IsCanvasStrokeInProgress)
            return false;

        int page = Math.Max(1, CountVisibleGalleryItems());
        bool moved = key switch
        {
            Key.Up or Key.PageUp when key == Key.Up => _vm.TryNavigateGallery(-1),
            Key.Down => _vm.TryNavigateGallery(1),
            Key.PageUp => _vm.TryNavigateGallery(-page),
            Key.PageDown => _vm.TryNavigateGallery(page),
            Key.Home => _vm.TryNavigateGallery(0, absolute: true, absoluteIndex: 0),
            Key.End => _vm.TryNavigateGallery(0, absolute: true, absoluteIndex: Math.Max(0, _vm.GalleryImages.Count - 1)),
            _ => false
        };
        if (!moved)
            return false;
        e.Handled = true;
        return true;
    }

    private int CountVisibleGalleryItems()
    {
        int count = 0;
        for (int i = 0; i < GalleryListBox.Items.Count; i++)
        {
            if (GalleryListBox.ItemContainerGenerator.ContainerFromIndex(i) is not null)
                count++;
        }

        return Math.Max(1, count);
    }

    private void OnOpenGalleryFilter()
    {
        var tags = _vm.Session.ActiveProject?.Tags.Tags.Where(t => t.Kind == VzAiStudio.Core.Models.TagKind.Image).ToList()
            ?? [];
        var dlg = new GalleryFilterDialog(_vm.GalleryQuery, _vm.GetSourceSnapshots(), tags) { Owner = this };
        if (dlg.ShowDialog() == true)
            _vm.ApplyFilterFromDialog(dlg.Keyword, dlg.ResultExpression);
    }

    private void OnOpenTagManager()
    {
        var dlg = new TagManagerDialog(_vm.Session, _vm.GetSelectedProjectImageIds(), _vm.HasOpenProject) { Owner = this };
        dlg.ShowDialog();
        if (dlg.Changed)
            _vm.RefreshGalleryTags();
    }

    private void OnExportSelectedImages()
    {
        var dlg = new OpenFolderDialog { Title = "選擇匯出選取影像的目標資料夾" };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            _ = _vm.ExportSelectedImagesAsync(dlg.FolderName);
    }

    private void OnRemoveSelectedImages()
    {
        var ids = _vm.GetSelectedProjectImageIds();
        if (ids.Count == 0)
        {
            new NoticeDialog("從專案移除", "請先選取至少一張影像。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        var dlg = new RemoveImagesDialog(ids.Count) { Owner = this };
        if (dlg.ShowDialog() == true)
            _ = _vm.RemoveSelectedImagesAsync(dlg.DeleteProjectCopies);
    }

    private void RevealPathInExplorer(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                return;
            }

            var folder = File.Exists(path) ? Path.GetDirectoryName(path) : Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            {
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
                return;
            }

            new NoticeDialog("在檔案總管中顯示", $"找不到路徑：\n{path}", isError: true) { Owner = this }.ShowDialog();
        }
        catch (Exception ex)
        {
            new NoticeDialog("在檔案總管中顯示", $"無法開啟檔案總管：\n{ex.Message}", isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            _vm.AddImages(files, selectFirstNew: true);
            e.Handled = true;
        }
    }

    private void OnOpenLocalDevelopDocsClick(object sender, RoutedEventArgs e)
    {
        var candidates = new[]
        {
            System.IO.Path.Combine(AppContext.BaseDirectory, "docs", "SECONDARY_DEVELOPMENT.md"),
            System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "SECONDARY_DEVELOPMENT.md")),
            @"D:\VzAiStudio\docs\SECONDARY_DEVELOPMENT.md"
        };
        var path = candidates.FirstOrDefault(File.Exists);
        if (path is null)
        {
            const string missing = "找不到內建開發文件 docs/SECONDARY_DEVELOPMENT.md。";
            VzAiStudio.Core.Services.StudioLogService.Default.Warn("開發文件：" + missing);
            new NoticeDialog("開發文件", missing, isError: true) { Owner = this }.ShowDialog();
            return;
        }

        OpenLocalPath(path, "開發文件");
    }

    private void OnOpenHandoverPlanClick(object sender, RoutedEventArgs e)
    {
        OpenLocalPath(HandoverPlanPath, "交接計劃 (BOT交接計劃.md)");
    }

    private void OpenLocalPath(string path, string label)
    {
        if (!Directory.Exists(path) && !File.Exists(path))
        {
            var dlg = new NoticeDialog(label, $"找不到本機路徑：\n{path}", isError: true) { Owner = this };
            dlg.ShowDialog();
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            var dlg = new NoticeDialog(label, $"開啟本機路徑失敗：\n{path}\n\n{ex.Message}", isError: true) { Owner = this };
            dlg.ShowDialog();
        }
    }

    // ==================== 內嵌分割標注工作區 ====================

    /// <summary>流程畫布選取節點時只更新選取與摘要，保留目前的內嵌工作區。</summary>
    private void OnFlowCanvasNodeSelected(string nodeId) => _vm.SelectFlowNode(nodeId);

    /// <summary>雙擊流程節點切換內嵌工作區；同一節點正顯示訓練畫面時回到標注畫面。</summary>
    private void OnFlowNodeLeftClicked(string nodeId)
    {
        var wasCurrentNode = string.Equals(_embeddedNodeId, nodeId, StringComparison.OrdinalIgnoreCase);
        OnFlowNodeSelected(nodeId);
        if (!wasCurrentNode)
            return;

        if (!string.Equals(_embeddedNodeId, nodeId, StringComparison.OrdinalIgnoreCase))
            return;
        if (_embeddedSegmentation is not null)
        {
            _embeddedSegmentation.ReturnToAnnotationStep();
            return;
        }
        if (_embeddedModule is not null && !ReferenceEquals(SegmentationWorkspaceHost.Content, _embeddedModule))
        {
            SegmentationWorkspaceHost.Content = _embeddedModule;
            SegmentationWorkspaceHost.Visibility = Visibility.Visible;
        }
    }


    private SegmentationWorkspaceView? _embeddedSegmentation;
    private ViewConverterWorkspaceView? _embeddedViewConverter;
    private JudgmentWorkspaceView? _embeddedJudgment;
    private string? _embeddedNodeId;

    /// <summary>目前是否正在主視窗內顯示分割標注工作區。</summary>
    public bool IsSegmentationWorkspaceEmbedded => _embeddedSegmentation is not null && SegmentationWorkspaceHost.Visibility == Visibility.Visible;

    /// <summary>雙擊流程節點或由流程操作導覽時，切換流程列下方的內嵌工作區（不再彈出獨立視窗、也不需要返回主流程鍵）。</summary>
    private void OnFlowNodeSelected(string nodeId)
    {
        _vm.SelectFlowNode(nodeId);
        if (!_vm.HasOpenProject || _vm.Session.ActiveProject is null || string.IsNullOrWhiteSpace(nodeId))
        {
            CloseEmbeddedWorkspace();
            return;
        }

        var node = _vm.FindFlowNode(nodeId);
        if (node is null)
        {
            CloseEmbeddedWorkspace();
            return;
        }

        if (string.Equals(node.TypeId, VzAiStudio.Core.Flow.ToolRegistry.InputTypeId, StringComparison.OrdinalIgnoreCase))
        {
            CloseEmbeddedWorkspace();
            return;
        }

        if (string.Equals(node.TypeId, VzAiStudio.Core.Flow.ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
        {
            if (_embeddedViewConverter is not null && string.Equals(_embeddedNodeId, node.Id, StringComparison.OrdinalIgnoreCase))
                return;
            OnOpenViewConverter(node.Id);
            return;
        }

        if (string.Equals(node.TypeId, "segment", StringComparison.OrdinalIgnoreCase))
        {
            if (_embeddedSegmentation is not null && string.Equals(_embeddedNodeId, node.Id, StringComparison.OrdinalIgnoreCase))
                return;
            if (!GuardFactoryAnnotation("分割標注"))
                return;
            OnOpenSegmentation(node.Id);
            return;
        }

        if (string.Equals(node.TypeId, VzAiStudio.Core.Flow.ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase))
        {
            if (_embeddedJudgment is not null && string.Equals(_embeddedNodeId, node.Id, StringComparison.OrdinalIgnoreCase))
                return;
            OnOpenJudgmentWorkbench(node.Id);
            return;
        }

        // 其他流程大項目（檢測、分類、定位、裝配檢查、OCR、VLM、非監督／EL、傳統視覺工具、幾何匹配）
        // 也在雙擊節點時直接內嵌顯示於流程列下方，不再彈出獨立視窗。
        if (_embeddedModule is not null && string.Equals(_embeddedNodeId, node.Id, StringComparison.OrdinalIgnoreCase))
            return;
        if (IsEmbeddableModuleType(node.TypeId))
            OnOpenNodeShell(node.Id);
        else
            CloseEmbeddedWorkspace();
    }

    private static bool IsEmbeddableModuleType(string typeId) =>
        typeId is "detection" or "classify" or "location" or "assembly-check" or "ocr" or "vlm-detection"
            or "geometry-match" or "el-assembly-check" or "el-ocr"
        || IsPhase10Type(typeId)
        || VzAiStudio.Core.Services.VisionToolService.IsVisionTool(typeId);

    private System.Windows.Controls.UserControl? _embeddedModule;
    private string? _embeddedModuleNodeId;

    /// <summary>在主視窗工作區開啟外部標註交換，不另開獨立視窗。</summary>
    private void OpenExternalLabelingWorkspace(string? nodeId, bool importMode)
    {
        if (_vm.Session.ActiveProject is null)
        {
            new NoticeDialog("外部標註工具", "請先開啟工程。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        if (importMode && !GuardFactoryAnnotation("從外部標註工具匯入"))
            return;

        var view = new ExternalLabelingWorkspaceView(_vm.Session, _vm.FactoryMode, nodeId, importMode);
        view.RequestClose += () => CloseEmbeddedWorkspace();
        CloseEmbeddedWorkspace();
        ShowEmbeddedModuleWorkspace(importMode ? "\u0001external-labeling-import" : "\u0001external-labeling-export", () => view);
    }

    /// <summary>在流程列下方內嵌開啟模板清單、預覽、套用與存檔。</summary>
    internal void OpenFlowTemplatesWorkspace()
    {
        if (!PrepareTemplateWorkspaceSwitch())
            return;

        var view = new TemplateWorkspaceView(
            _vm.Session,
            () =>
            {
                _vm.AfterFlowTemplateApplied();
                RefreshFlowCanvas();
            },
            TryApplyFlowTemplate,
            TryRestoreFlowTemplate);
        ShowEmbeddedModuleWorkspace("\u0001flow-templates", () => view);
        _vm.Session.Logs.Info("開啟流程模板工作區。");
    }

    /// <summary>切到模板工作區前：結束半筆、長時間作業中禁止、未存檔先詢問。</summary>
    private bool PrepareTemplateWorkspaceSwitch()
    {
        FinishAnnotationStrokeIfNeeded("切換到流程模板");
        if (!EnsureNoLongOperationForTemplate("切換到流程模板"))
            return false;
        return ConfirmUnsavedBeforeTemplate("切換到流程模板");
    }

    private bool TryApplyFlowTemplate(VzAiStudio.Core.Templates.FlowTemplateDocument template)
    {
        FinishAnnotationStrokeIfNeeded("套用流程模板");
        if (!EnsureNoLongOperationForTemplate("套用流程模板"))
            return false;
        if (!ConfirmUnsavedBeforeTemplate("套用流程模板"))
            return false;

        var project = _vm.Session.ActiveProject;
        if (project is null)
        {
            new NoticeDialog("套用模板", "請先開啟或新建工程，再套用模板。", isError: true) { Owner = this }.ShowDialog();
            return false;
        }

        var preview = _vm.Session.FlowTemplates.DescribeOverwrite(project, template);
        var message = preview.Summary + "\n\n" + string.Join("\n", preview.Items.Select(i => "· " + i));
        var missing = _vm.Session.FlowTemplates.MissingExternalWeightMessages(template);
        if (missing.Count > 0)
            message += "\n\n外部權重提示：\n" + string.Join("\n", missing);

        var confirm = new ConfirmDialog("套用模板", message) { Owner = this };
        if (confirm.ShowDialog() != true)
        {
            _vm.Session.Logs.Info("取消套用流程模板：" + template.Name);
            return false;
        }

        var options = new VzAiStudio.Core.Templates.FlowTemplateApplyOptions { BackupExisting = true };
        var conflicts = _vm.Session.FlowTemplates.DescribeClassConflicts(project, template);
        if (conflicts.Count > 0)
        {
            var classDlg = new TemplateClassConflictDialog(conflicts) { Owner = this };
            if (classDlg.ShowDialog() != true || classDlg.Choice == TemplateClassConflictChoice.Cancel)
            {
                _vm.Session.Logs.Info("取消套用流程模板：類別對應未確認。");
                return false;
            }

            if (classDlg.Choice == TemplateClassConflictChoice.ApplySuggestedMapping)
            {
                options.ClassPolicy = VzAiStudio.Core.Templates.FlowTemplateClassPolicy.ApplyConfirmedMapping;
                foreach (var conflict in conflicts)
                    options.ConfirmedMappings[conflict.NodeId] = conflict.SuggestedMapping;
                _vm.Session.Logs.Info("套用流程模板前已確認類別對應表：" + template.Name);
            }
            else
            {
                options.ClassPolicy = VzAiStudio.Core.Templates.FlowTemplateClassPolicy.KeepExistingAndAddMissing;
                _vm.Session.Logs.Info("套用流程模板時保留既有類別，只新增模板類別：" + template.Name);
            }
        }

        var result = _vm.Session.FlowTemplates.Apply(project, template, options);
        if (!result.Success)
        {
            new NoticeDialog("套用模板", result.Message, isError: true) { Owner = this }.ShowDialog();
            return false;
        }

        new NoticeDialog("套用模板", result.Message, isError: false) { Owner = this }.ShowDialog();
        return true;
    }

    private bool TryRestoreFlowTemplate()
    {
        FinishAnnotationStrokeIfNeeded("還原流程模板");
        if (!EnsureNoLongOperationForTemplate("還原流程模板"))
            return false;
        if (!ConfirmUnsavedBeforeTemplate("還原流程模板"))
            return false;

        var project = _vm.Session.ActiveProject;
        if (project is null)
            return false;
        var backup = _vm.Session.FlowTemplates.LastBackupPath(project.RootPath);
        if (string.IsNullOrWhiteSpace(backup))
        {
            new NoticeDialog("還原上次套用", "目前沒有可還原的套用前備份。", isError: true) { Owner = this }.ShowDialog();
            return false;
        }

        var confirm = new ConfirmDialog("還原上次套用", "將把流程、參數與標註還原到這次備份：\n" + backup + "\n圖片不會被改動。") { Owner = this };
        if (confirm.ShowDialog() != true)
        {
            _vm.Session.Logs.Info("取消還原流程模板備份。");
            return false;
        }

        var result = _vm.Session.FlowTemplates.RestoreLastBackup(project);
        new NoticeDialog("還原上次套用", result.Message, isError: !result.Success) { Owner = this }.ShowDialog();
        return result.Success;
    }

    private void FinishAnnotationStrokeIfNeeded(string reason)
    {
        if (_embeddedSegmentation is null || !_embeddedSegmentation.IsCanvasStrokeInProgress)
            return;
        _embeddedSegmentation.FinishOrCancelStroke();
        _vm.Session.Logs.Info(reason + "前已結束或取消尚未放開的標註筆劃。");
    }

    private bool EnsureNoLongOperationForTemplate(string reason)
    {
        var hub = LongOperationHub.Shared;
        if (!FlowTemplateApplyGuard.IsBlocked(hub.HasActiveOperation, hub.IsRunning))
            return true;
        var text = FlowTemplateApplyGuard.BlockMessage(hub.OperationName, reason);
        _vm.Session.Logs.Info("拒絕" + reason + "：" + text);
        new NoticeDialog("流程模板", text, isError: true) { Owner = this }.ShowDialog();
        return false;
    }

    private bool ConfirmUnsavedBeforeTemplate(string reason)
    {
        bool dirty = (_embeddedSegmentation?.HasUnsavedChanges ?? false)
            || (EmbeddedModuleAutoSave is { } saver && EmbeddedModuleNodeAlive() && saver.HasUnsavedChanges);
        if (!dirty)
            return true;

        var dialog = new TemplateApplySaveDialog("目前有尚未儲存的標註修改。\n儲存：先寫入再" + reason + "。\n不儲存：放棄未存修改，但備份仍會留下當下標註狀態。\n取消：完全不" + reason + "。")
        {
            Owner = this
        };
        dialog.ShowDialog();
        if (dialog.Choice == VzAiStudio.Core.Services.CloseSaveChoice.Cancel)
        {
            _vm.Session.Logs.Info("取消" + reason + "：未存檔標註尚未決定。");
            return false;
        }

        if (dialog.Choice == VzAiStudio.Core.Services.CloseSaveChoice.SaveAndLeave)
        {
            _embeddedSegmentation?.SaveBeforeLeave();
            if (EmbeddedModuleAutoSave is { } save && EmbeddedModuleNodeAlive())
                save.Flush();
            ClearUnsavedTemplateSnapshot();
            _vm.Session.Logs.Info(reason + "前已儲存未存檔標註。");
            return true;
        }

        // 不儲存：先把當下畫面落地並放進快照，再把工程 labels 還原成修改前，讓後續備份仍含當下標註。
        SnapshotUnsavedAnnotationsThenRevertLive();
        _skipFlushOnClose = true;
        _embeddedSegmentation?.DiscardBeforeLeave();
        EmbeddedModuleAutoSave?.Discard();
        _vm.Session.Logs.Info(reason + "前選擇不儲存未存檔標註；備份會包含當下標註狀態。");
        return true;
    }

    private bool _skipFlushOnClose;

    private void SnapshotUnsavedAnnotationsThenRevertLive()
    {
        var project = _vm.Session.ActiveProject;
        if (project is null)
            return;

        var labels = Path.Combine(project.RootPath, "labels");
        var committed = Path.Combine(project.RootPath, "temp", "template-committed-labels");
        if (Directory.Exists(committed))
            Directory.Delete(committed, true);
        if (Directory.Exists(labels))
            CopyDirectory(labels, committed);

        _embeddedSegmentation?.FlushPendingAnnotation();
        if (EmbeddedModuleAutoSave is { } saver && EmbeddedModuleNodeAlive())
            saver.Flush();

        var snap = Path.Combine(project.RootPath, "temp", "template-unsaved-snapshot", "labels");
        if (Directory.Exists(Path.GetDirectoryName(snap)!))
            Directory.Delete(Path.GetDirectoryName(snap)!, true);
        if (Directory.Exists(labels))
            CopyDirectory(labels, snap);

        if (Directory.Exists(labels))
            Directory.Delete(labels, true);
        if (Directory.Exists(committed))
            CopyDirectory(committed, labels);
    }

    private void ClearUnsavedTemplateSnapshot()
    {
        var project = _vm.Session.ActiveProject;
        if (project is null)
            return;
        try
        {
            var snap = Path.Combine(project.RootPath, "temp", "template-unsaved-snapshot");
            if (Directory.Exists(snap))
                Directory.Delete(snap, true);
        }
        catch
        {
            // 暫存快照清不掉不影響後續操作。
        }
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(dest, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }

    /// <summary>
    /// 在流程列下方內嵌顯示模組工作區。<paramref name="openTraining"/> 為 true 時，
    /// 直接在同一個位置切到該模組的訓練／測試／評估畫面（不再另開訓練視窗）。
    /// </summary>
    private void ShowEmbeddedModuleWorkspace(string nodeId, Func<System.Windows.Controls.UserControl> factory, bool openTraining = false)
    {
        QueueLicenseBanner();
        if (_embeddedModule is not null && string.Equals(_embeddedModuleNodeId, nodeId, StringComparison.OrdinalIgnoreCase)
            && SegmentationWorkspaceHost.Visibility == Visibility.Visible)
        {
            if (openTraining)
                ShowEmbeddedModuleTraining(nodeId);
            return;
        }

        CloseEmbeddedWorkspace();
        if (!string.Equals(nodeId, "\u0001flow-templates", StringComparison.OrdinalIgnoreCase))
            ClearUnsavedTemplateSnapshot();
        var view = factory();
        _embeddedModule = view;
        _embeddedModuleNodeId = nodeId;
        _embeddedNodeId = nodeId;

        switch (view)
        {
            case DetectionWindow d:
                d.RequestOpenTrainingView += () => ShowEmbeddedModuleTraining(nodeId);
                break;
            case ClassificationWindow c:
                c.RequestOpenTrainingView += () => ShowEmbeddedModuleTraining(nodeId);
                break;
            case LocationWindow l:
                l.RequestOpenTrainingView += () => ShowEmbeddedModuleTraining(nodeId);
                break;
            case OcrWindow o:
                o.RequestOpenTrainingView += () => ShowEmbeddedModuleTraining(nodeId);
                break;
        }

        SegmentationWorkspaceHost.Content = view;
        SegmentationWorkspaceHost.Visibility = Visibility.Visible;
        _vm.Session.Logs.Info("內嵌顯示模組工作區：節點 " + nodeId);
        if (openTraining)
            ShowEmbeddedModuleTraining(nodeId);
        view.Focus();
    }


    /// <summary>在內嵌模組工作區的位置改顯示訓練／測試／評估畫面；按「回到標注」回到標注畫面。</summary>
    private void ShowEmbeddedModuleTraining(string nodeId)
    {
        var node = _vm.FindFlowNode(nodeId);
        if (node is null || _embeddedModule is null)
            return;
        FlushModuleAutoSave();
        System.Windows.Controls.UserControl? training = node.TypeId switch
        {
            "detection" => new DetectionTrainingWindow(_vm.Session, nodeId),
            "classify" => new ClassificationTrainingWindow(_vm.Session, nodeId),
            "location" => new LocationTrainingWindow(_vm.Session, nodeId, false),
            "assembly-check" => new LocationTrainingWindow(_vm.Session, nodeId, true),
            "ocr" => new OcrTrainingWindow(_vm.Session, nodeId),
            _ => null
        };
        if (training is null)
            return;

        var annotation = _embeddedModule;
        void Back()
        {
            SegmentationWorkspaceHost.Content = annotation;
        }

        switch (training)
        {
            case DetectionTrainingWindow t: t.RequestCloseView += Back; break;
            case ClassificationTrainingWindow t: t.RequestCloseView += Back; break;
            case LocationTrainingWindow t: t.RequestCloseView += Back; break;
            case OcrTrainingWindow t: t.RequestCloseView += Back; break;
        }

        SegmentationWorkspaceHost.Content = training;
        SegmentationWorkspaceHost.Visibility = Visibility.Visible;
        _vm.Session.Logs.Info("內嵌顯示訓練／測試／評估：節點 " + nodeId);
    }

    /// <summary>在流程列下方內嵌顯示視圖轉換器工作區。</summary>
    private void ShowEmbeddedViewConverterWorkspace(string nodeId)
    {
        CloseEmbeddedWorkspace();

        var pairedBefore = VzAiStudio.Core.Flow.FlowPairing.FindPairForNode(_vm.FlowEditor.Document, nodeId);
        var view = new ViewConverterWorkspaceView(_vm.Session, nodeId, suppressAppliedPopup: pairedBefore is not null);
        view.AppliedCompleted += () =>
        {
            var pairedAfter = VzAiStudio.Core.Flow.FlowPairing.FindPairForNode(_vm.FlowEditor.Document, nodeId);
            if (pairedAfter is not null)
            {
                var targetModuleId = pairedAfter.Module.Id;
                _vm.SelectFlowNode(targetModuleId);
                RefreshFlowCanvas();
                Dispatcher.BeginInvoke(() => OnFlowNodeSelected(targetModuleId));
            }
            else
            {
                var downstream = VzAiStudio.Core.Flow.FlowGraph.Outgoing(_vm.FlowEditor.Document, nodeId).FirstOrDefault();
                if (downstream is not null)
                {
                    _vm.SelectFlowNode(downstream.ToNodeId);
                    RefreshFlowCanvas();
                    Dispatcher.BeginInvoke(() => OnFlowNodeSelected(downstream.ToNodeId));
                }
            }
        };

        _embeddedViewConverter = view;
        _embeddedNodeId = nodeId;
        SegmentationWorkspaceHost.Content = view;
        SegmentationWorkspaceHost.Visibility = Visibility.Visible;
        view.Focus();
    }

    /// <summary>在主視窗流程列下方內嵌顯示指定分割節點的標注工作區（不另開視窗）。</summary>
    private void ShowEmbeddedSegmentationWorkspace(string nodeId) =>
        ShowEmbeddedSegmentationWorkspace(nodeId, openTrainingTab: false);

    private void ShowEmbeddedSegmentationWorkspace(string nodeId, bool openTrainingTab)
    {
        if (_embeddedSegmentation is not null && string.Equals(_embeddedNodeId, nodeId, StringComparison.OrdinalIgnoreCase))
        {
            if (openTrainingTab)
                _embeddedSegmentation.SelectTrainingTab();
            return;
        }

        CloseEmbeddedWorkspace();

        var view = new SegmentationWorkspaceView(_vm.Session, nodeId, _vm.SharedFullImages);
        _flowJobs.Bind(_vm.Session);
        view.TrainingViewModelReady += vm => _flowJobs.AttachSegmentationViewModel(vm);
        if (_flowJobs.TryGetSegmentationViewModel(nodeId, out var existingTrain))
            view.UseTrainingViewModel(existingTrain);
        view.RequestClose += CloseEmbeddedWorkspace;
        view.RequestOpenExternalData += () => OpenExternalData(nodeId);
        QueueLicenseBanner();
        _embeddedSegmentation = view;
        _embeddedNodeId = nodeId;
        SegmentationWorkspaceHost.Content = view;
        SegmentationWorkspaceHost.Visibility = Visibility.Visible;
        if (openTrainingTab)
            view.SelectTrainingTab();
        view.Focus();
    }

    /// <summary>在流程列下方內嵌顯示綜合判定工作區（右側直接編輯自定義缺陷）。</summary>
    private void ShowEmbeddedJudgmentWorkspace(string nodeId)
    {
        CloseEmbeddedWorkspace();

        var images = new List<JudgmentWorkbenchImage>();
        int index = 0;
        var scoped = _vm.Session.ActiveProject is { } proj && VzAiStudio.Core.Flow.FlowNodeImageScopes.AnyDefined(proj.Flow)
            ? VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesForJudgment(proj, nodeId) : null;
        foreach (var item in _vm.GalleryImages)
        {
            if (item.IsMissing || !File.Exists(item.FilePath))
                continue;
            if (scoped is not null && !scoped.Contains(item.ProjectImageId ?? item.FileName))
                continue;
            if (_vm.SelectedImage is not null && item.Id == _vm.SelectedImage.Id)
                index = images.Count;
            images.Add(new JudgmentWorkbenchImage(item.FileName, item.ProjectImageId ?? item.FileName, item.FilePath));
        }

        var view = new JudgmentWorkspaceView(_vm.Session, nodeId, images, index);
        view.JudgmentEvaluated += (finalClass, finalColor) =>
        {
            if (!string.IsNullOrWhiteSpace(finalClass))
                _vm.ApplyJudgmentBadge(finalClass, finalColor ?? "#7D8798");
        };

        _embeddedJudgment = view;
        _embeddedNodeId = nodeId;
        SegmentationWorkspaceHost.Content = view;
        SegmentationWorkspaceHost.Visibility = Visibility.Visible;
        view.Focus();
    }

    /// <summary>離開目前內嵌工作區：先安全寫回分割標注或綜合判定規則，再釋放工作區並顯示主畫布。</summary>
    private VzAiStudio.Core.Services.ModuleAnnotationAutoSaver? EmbeddedModuleAutoSave =>
        (_embeddedModule?.DataContext as VzAiStudio.Core.Services.IAutoSaveWorkspace)?.AutoSave;

    // 節點已被刪除時不再寫回，避免重建已封存的標注資料夾。
    private bool EmbeddedModuleNodeAlive() =>
        _embeddedModuleNodeId is not null && _vm.FindFlowNode(_embeddedModuleNodeId) is not null;

    private void FlushModuleAutoSave()
    {
        var saver = EmbeddedModuleAutoSave;
        if (saver is null) return;
        if (EmbeddedModuleNodeAlive()) saver.TryFlush();
        else saver.Discard();
    }

    private void CloseEmbeddedWorkspace()
    {
        (_embeddedModule as ExternalDataView)?.Abandon();
        var saver = EmbeddedModuleAutoSave;
        if (saver is not null)
        {
            try { if (EmbeddedModuleNodeAlive()) saver.Flush(); }
            catch (Exception ex)
            {
                _vm.Session.Logs.Error("自動儲存", "切換工作區時保存" + saver.Description + "失敗：" + ex.Message, ex);
                new NoticeDialog("自動儲存", "切換工作區時保存" + saver.Description + "失敗：" + ex.Message, isError: true) { Owner = this }.ShowDialog();
            }
            saver.Discard();
        }

        var seg = _embeddedSegmentation;
        if (seg is not null)
        {
            try
            {
                if (_skipFlushOnClose)
                    _skipFlushOnClose = false;
                else
                    seg.FlushPendingAnnotation();
                seg.ReleaseDisplayLease();
                seg.ReleaseSam();
            }
            catch (Exception ex)
            {
                _vm.Session.Logs.Error("分割標注", "切換節點時保存標注失敗：" + ex.Message, ex);
                new NoticeDialog("分割標注", "切換工作區時保存標注失敗：" + ex.Message, isError: true) { Owner = this }.ShowDialog();
            }

            // 切換流程節點會釋放分割工作區。訓練／推理參數若只留在記憶體，切走再按 X 會被當成「全部已儲存」，修改就這樣消失。
            // 與標注一樣，離開節點時先寫入 train-ui-config.json。
            try
            {
                // 節點已被刪除時不寫，免得重建它的模型資料夾。
                if (_embeddedNodeId is not null && _vm.FindFlowNode(_embeddedNodeId) is not null)
                    seg.SaveParametersIfDirty();
            }
            catch (Exception ex)
            {
                _vm.Session.Logs.Error("訓練參數", "切換節點時保存訓練／推理參數失敗：" + ex.Message, ex);
                new NoticeDialog("訓練參數", "切換工作區時保存訓練／推理參數失敗：" + ex.Message, isError: true) { Owner = this }.ShowDialog();
            }
        }

        _embeddedJudgment?.SaveRulesQuietly();

        bool hadEmbedded = _embeddedSegmentation is not null || _embeddedViewConverter is not null || _embeddedJudgment is not null || _embeddedModule is not null;
        _embeddedModule = null;
        _embeddedModuleNodeId = null;
        _embeddedSegmentation = null;
        _embeddedViewConverter = null;
        _embeddedJudgment = null;
        _embeddedNodeId = null;
        QueueLicenseBanner();
        SegmentationWorkspaceHost.Visibility = Visibility.Collapsed;
        SegmentationWorkspaceHost.Content = null;

        if (hadEmbedded && _vm.HasOpenProject)
            RefreshFlowCanvas();
    }

    /// <summary>把即時記錄面板接到工作階段記錄服務，並依偏好設定還原開關與高度。</summary>
    private void WireLiveLogPanel()
    {
        LiveLogPanelHost.Attach(_vm.Session.Logs);
        LiveLogPanelHost.RequestClose += () => _vm.ShowLiveLogPanel = false;
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.ShowLiveLogPanel) or nameof(MainViewModel.LiveLogPanelHeight))
                ApplyLiveLogPanelLayout();
        };
        ApplyLiveLogPanelLayout();
    }

    /// <summary>依開關狀態顯示或收合即時記錄列。流程列仍留在上方，不改 Row 1。</summary>
    private void ApplyLiveLogPanelLayout()
    {
        bool show = _vm.ShowLiveLogPanel;
        if (show)
        {
            double height = VzAiStudio.Core.Services.StudioLogLiveLimits.ClampPanelHeight(_vm.LiveLogPanelHeight);
            LiveLogSplitterRow.Height = new GridLength(4);
            LiveLogPanelRow.MinHeight = VzAiStudio.Core.Services.StudioLogLiveLimits.MinPanelHeight;
            LiveLogPanelRow.Height = new GridLength(height);
            LiveLogSplitter.Visibility = Visibility.Visible;
            LiveLogPanelHost.Visibility = Visibility.Visible;
            if (!_liveLogPanelAppliedVisible)
                LiveLogPanelHost.StartLiveUpdates();
            _liveLogPanelAppliedVisible = true;
        }
        else
        {
            LiveLogPanelHost.StopLiveUpdates();
            LiveLogPanelHost.Visibility = Visibility.Collapsed;
            LiveLogSplitter.Visibility = Visibility.Collapsed;
            LiveLogSplitterRow.Height = new GridLength(0);
            LiveLogPanelRow.MinHeight = 0;
            LiveLogPanelRow.Height = new GridLength(0);
            _liveLogPanelAppliedVisible = false;
        }
    }

    private void OnLiveLogSplitterDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (!_vm.ShowLiveLogPanel)
            return;
        _vm.LiveLogPanelHeight = LiveLogPanelRow.ActualHeight;
    }

    private const double DefaultFlowCanvasHeight = 248;
    private const double MinFlowCanvasHeight = 80;

    private void OnFlowWorkspaceSplitterDragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        if (FlowCanvasHostBorder is null)
            return;
        double current = double.IsNaN(FlowCanvasHostBorder.Height) ? DefaultFlowCanvasHeight : FlowCanvasHostBorder.Height;
        double maxHeight = Math.Max(220, ActualHeight - 280);
        FlowCanvasHostBorder.Height = Math.Clamp(current + e.VerticalChange, MinFlowCanvasHeight, maxHeight);
    }

    private void OnFlowWorkspaceSplitterDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (FlowCanvasHostBorder is null)
            return;
        FlowCanvasHostBorder.Height = DefaultFlowCanvasHeight;
        e.Handled = true;
    }

    /// <summary>開啟缺陷圖生成獨立視窗。不改既有分割標注工作區。</summary>
    private void OnOpenDefectSynth()
    {
        var vm = new DefectSynthViewModel(_vm.Session);
        var win = new DefectSynthWindow(vm) { Owner = this };
        win.Show();
    }
}
