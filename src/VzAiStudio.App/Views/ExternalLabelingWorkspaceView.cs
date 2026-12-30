using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using VzAiStudio.Core.ExternalLabeling;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>
/// 內嵌於主視窗的外部標註交換工作區。
/// 以檔案與 X-AnyLabeling／ISAT 交換，不另開獨立作業視窗。
/// </summary>
public sealed class ExternalLabelingWorkspaceView : UserControl
{
    private readonly StudioSession _session;
    private readonly bool _factoryMode;
    private readonly ComboBox _moduleBox = new() { Margin = new Thickness(0, 0, 0, 8) };
    private readonly ComboBox _toolBox = new() { Margin = new Thickness(0, 0, 0, 8) };
    private readonly CheckBox _linkImages = new() { Content = "影像以連結方式放入（失敗則改複製）", Foreground = Phase14Ui.Text, Margin = new Thickness(0, 0, 0, 8) };
    private readonly CheckBox _openTool = new() { Content = "匯出後開啟外部程式（未設定路徑則只開資料夾）", IsChecked = true, Foreground = Phase14Ui.Text, Margin = new Thickness(0, 0, 0, 8) };
    private readonly TextBox _folderBox = new() { Margin = new Thickness(0, 0, 0, 8), IsReadOnly = true };
    private readonly TextBox _log = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Height = 220,
        Background = Phase14Ui.Panel,
        Foreground = Phase14Ui.Text
    };
    private readonly TextBlock _progress = Phase14Ui.Label("尚未開始。");
    private readonly Button _stopBtn;
    private readonly Button _confirmBtn;
    private CancellationTokenSource? _cts;
    private ExternalLabelingImportPreview? _pendingPreview;
    private string? _pendingNodeId;

    public event Action? RequestClose;

    public ExternalLabelingWorkspaceView(StudioSession session, bool factoryMode, string? preferredNodeId, bool importMode)
    {
        _session = session;
        _factoryMode = factoryMode;
        Background = Phase14Ui.Bg;
        var root = new DockPanel { Margin = new Thickness(16) };
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var close = Phase14Ui.Btn("返回主畫面", (_, _) => RequestClose?.Invoke());
        DockPanel.SetDock(close, Dock.Right);
        top.Children.Add(close);
        top.Children.Add(new TextBlock
        {
            Text = "外部標註工具（X-AnyLabeling／ISAT）",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = Phase14Ui.Text,
            VerticalAlignment = VerticalAlignment.Center
        });
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);

        var panel = new StackPanel();
        panel.Children.Add(Phase14Ui.Label(
            "把目前模組的影像與標註匯出成交換資料夾，用外部 GPL 工具修改後再匯入。" +
            "本程式只讀寫 JSON／影像檔，不內嵌 X-AnyLabeling 或 ISAT。"));
        if (factoryMode)
            panel.Children.Add(Phase14Ui.Label("工廠模式禁止改標註，仍可匯出。"));
        panel.Children.Add(Phase14Ui.Label("來源／目標模組（分割或檢測）"));
        panel.Children.Add(_moduleBox);
        panel.Children.Add(Phase14Ui.Label("外部工具格式"));
        _toolBox.Items.Add("X-AnyLabeling（LabelMe 相容 JSON）");
        _toolBox.Items.Add("ISAT JSON");
        _toolBox.SelectedIndex = 0;
        panel.Children.Add(_toolBox);
        panel.Children.Add(_linkImages);
        panel.Children.Add(_openTool);
        panel.Children.Add(Phase14Ui.Label("交換資料夾"));
        var folderRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var browse = Phase14Ui.Btn("選擇…", (_, _) => BrowseFolder());
        DockPanel.SetDock(browse, Dock.Right);
        folderRow.Children.Add(browse);
        folderRow.Children.Add(_folderBox);
        panel.Children.Add(folderRow);

        var actions = new WrapPanel();
        actions.Children.Add(Phase14Ui.Btn("匯出到外部標註工具", async (_, _) => await ExportAsync()));
        actions.Children.Add(Phase14Ui.Btn("從外部標註工具匯入", async (_, _) => await PreviewImportAsync()));
        _confirmBtn = Phase14Ui.Btn("確認寫入匯入結果", async (_, _) => await ApplyImportAsync());
        _confirmBtn.IsEnabled = false;
        actions.Children.Add(_confirmBtn);
        _stopBtn = Phase14Ui.Btn("停止", (_, _) => _cts?.Cancel());
        _stopBtn.IsEnabled = false;
        actions.Children.Add(_stopBtn);
        panel.Children.Add(actions);
        panel.Children.Add(_progress);
        panel.Children.Add(Phase14Ui.Label("紀錄"));
        panel.Children.Add(_log);
        root.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;

        Loaded += (_, _) => FillModules(preferredNodeId);
        if (importMode)
            _progress.Text = "請選擇交換資料夾後按「從外部標註工具匯入」。";
    }

    private void FillModules(string? preferredNodeId)
    {
        _moduleBox.Items.Clear();
        var project = _session.ActiveProject;
        if (project is null)
            return;
        int selected = 0;
        foreach (var node in project.Flow.Nodes.Where(n => n.TypeId is "segment" or "detection"))
        {
            _moduleBox.Items.Add(new ComboBoxItem
            {
                Content = $"{node.DisplayName}（{(node.TypeId == "segment" ? "分割" : "檢測")}）",
                Tag = node.Id
            });
            if (preferredNodeId is not null && string.Equals(node.Id, preferredNodeId, StringComparison.OrdinalIgnoreCase))
                selected = _moduleBox.Items.Count - 1;
        }

        if (_moduleBox.Items.Count > 0)
            _moduleBox.SelectedIndex = selected;
    }

    private void BrowseFolder()
    {
        var dlg = new OpenFolderDialog { Title = "選擇交換資料夾" };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true)
            _folderBox.Text = dlg.FolderName;
    }

    private (OpenProjectState Project, FlowNodeRecord Node)? CurrentTarget()
    {
        var project = _session.ActiveProject;
        if (project is null)
        {
            Append("請先開啟工程。");
            return null;
        }

        if (_moduleBox.SelectedItem is not ComboBoxItem item || item.Tag is not string id)
        {
            Append("請選擇分割或檢測模組。");
            return null;
        }

        var node = FlowGraph.FindNode(project.Flow, id);
        if (node is null)
        {
            Append("找不到模組。");
            return null;
        }

        return (project, node);
    }

    private async Task ExportAsync()
    {
        var target = CurrentTarget();
        if (target is null)
            return;
        if (string.IsNullOrWhiteSpace(_folderBox.Text))
            BrowseFolder();
        if (string.IsNullOrWhiteSpace(_folderBox.Text))
            return;

        var pref = _session.Preferences.LoadPreferences();
        var tool = _toolBox.SelectedIndex == 1 ? ExternalLabelingTool.Isat : ExternalLabelingTool.XAnyLabeling;
        string dest = Path.Combine(_folderBox.Text, target.Value.Node.DisplayName + (tool == ExternalLabelingTool.Isat ? "-isat" : "-xanylabeling"));
        _cts = new CancellationTokenSource();
        SetBusy(true);
        try
        {
            var progress = new Progress<string>(t => _progress.Text = t);
            var options = new ExternalLabelingExportOptions
            {
                Tool = tool,
                OutputDirectory = dest,
                LinkImages = _linkImages.IsChecked == true,
                OpenExternalTool = _openTool.IsChecked == true,
                ExternalExecutablePath = tool == ExternalLabelingTool.Isat ? pref.IsatExecutablePath : pref.XAnyLabelingExecutablePath,
                CancellationToken = _cts.Token,
                Progress = progress
            };
            var result = await Task.Run(() => ExternalLabelingExchangeService.Export(_session, target.Value.Project, target.Value.Node, options), _cts.Token);
            _folderBox.Text = result.ExchangeDirectory;
            Append(result.Summary);
            _progress.Text = "匯出完成。";
        }
        catch (OperationCanceledException)
        {
            Append("匯出已停止。");
            _progress.Text = "已停止。";
        }
        catch (Exception ex)
        {
            Append("匯出失敗：" + ex.Message);
            _session.Logs.Error("外部標註匯出", ex.Message, ex);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task PreviewImportAsync()
    {
        var target = CurrentTarget();
        if (target is null)
            return;
        if (string.IsNullOrWhiteSpace(_folderBox.Text))
            BrowseFolder();
        if (string.IsNullOrWhiteSpace(_folderBox.Text))
            return;

        _cts = new CancellationTokenSource();
        SetBusy(true);
        _confirmBtn.IsEnabled = false;
        try
        {
            var progress = new Progress<string>(t => _progress.Text = t);
            var preview = await Task.Run(() => ExternalLabelingExchangeService.PreviewImport(
                _session, target.Value.Project, target.Value.Node, _folderBox.Text, _cts.Token, progress), _cts.Token);
            _pendingPreview = preview;
            _pendingNodeId = target.Value.Node.Id;
            Append("匯入預覽：\n" + preview.Summary);
            if (preview.HasConflict)
                Append("偵測到修改或刪除既有標註。請核對統計後按「確認寫入匯入結果」。寫入前會先備份。");
            else
                Append("沒有衝突。可按「確認寫入匯入結果」。寫入前仍會先備份既有標註。");
            _confirmBtn.IsEnabled = !_factoryMode;
            _progress.Text = "預覽完成。";
        }
        catch (OperationCanceledException)
        {
            Append("匯入預覽已停止。");
        }
        catch (Exception ex)
        {
            Append("匯入預覽失敗：" + ex.Message);
            _session.Logs.Error("外部標註匯入", ex.Message, ex);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task ApplyImportAsync()
    {
        if (_pendingPreview is null || _pendingNodeId is null)
        {
            Append("請先做匯入預覽。");
            return;
        }

        var project = _session.ActiveProject;
        var node = project is null ? null : FlowGraph.FindNode(project.Flow, _pendingNodeId);
        if (project is null || node is null)
        {
            Append("工程或模組已變更，請重新預覽。");
            return;
        }

        if (_pendingPreview.HasConflict)
        {
            var ask = MessageBox.Show(
                Window.GetWindow(this),
                "匯入會修改或刪除既有標註。\n" + _pendingPreview.Summary + "\n\n寫入前會先備份。要繼續嗎？",
                "確認匯入衝突",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (ask != MessageBoxResult.Yes)
            {
                Append("已取消匯入，標註未變更。");
                return;
            }
        }

        _cts = new CancellationTokenSource();
        SetBusy(true);
        try
        {
            var progress = new Progress<string>(t => _progress.Text = t);
            var preview = _pendingPreview;
            var result = await Task.Run(() => ExternalLabelingExchangeService.ApplyImport(
                _session, project, node, preview, confirmConflicts: true, _factoryMode, _cts.Token, progress), _cts.Token);
            Append(result.Summary);
            _progress.Text = result.Applied ? "匯入完成。" : "未寫入。";
            _pendingPreview = null;
            _confirmBtn.IsEnabled = false;
        }
        catch (OperationCanceledException)
        {
            Append("匯入已停止。若已開始寫入，請檢查備份資料夾。");
        }
        catch (Exception ex)
        {
            Append("匯入失敗：" + ex.Message);
            _session.Logs.Error("外部標註匯入", ex.Message, ex);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _stopBtn.IsEnabled = busy;
        _moduleBox.IsEnabled = !busy;
        _toolBox.IsEnabled = !busy;
    }

    private void Append(string text)
    {
        _log.AppendText(text + "\n\n");
        _log.ScrollToEnd();
        _session.Logs.Info("外部標註：" + text.Replace('\n', ' '));
    }
}
