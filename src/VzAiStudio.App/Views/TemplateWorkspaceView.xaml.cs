using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Templates;

namespace VzAiStudio.App.Views;

/// <summary>內嵌在流程列下方的模板管理、預覽、套用與存檔工作區。</summary>
public partial class TemplateWorkspaceView : UserControl
{
    private readonly StudioSession _session;
    private readonly Action _afterApplied;
    private readonly Func<FlowTemplateDocument, bool>? _applyRequested;
    private readonly Func<bool>? _restoreRequested;
    private FlowTemplateListItem? _selected;

    public TemplateWorkspaceView(
        StudioSession session,
        Action afterApplied,
        Func<FlowTemplateDocument, bool>? applyRequested = null,
        Func<bool>? restoreRequested = null)
    {
        InitializeComponent();
        _session = session;
        _afterApplied = afterApplied;
        _applyRequested = applyRequested;
        _restoreRequested = restoreRequested;
        ReloadList();
        _session.Logs.Info("開啟流程模板工作區。");
    }

    /// <summary>測試用：模板清單控制項。</summary>
    public System.Windows.Controls.ListBox ItemsList => TemplateList;

    /// <summary>測試用：還原上次套用按鈕。</summary>
    public System.Windows.Controls.Button RestoreButton => TemplateRestoreButton;

    /// <summary>依識別碼選取模板，供畫面測試核對預覽。</summary>
    public void SelectTemplate(string id) => SelectById(id);

    public void ReloadList()
    {
        var items = _session.Templates.List();
        TemplateList.ItemsSource = items;
        if (items.Count > 0)
            TemplateList.SelectedIndex = 0;
        else
            PreviewBox.Text = "目前沒有模板。";
    }

    private void OnTemplateSelected(object sender, SelectionChangedEventArgs e)
    {
        _selected = TemplateList.SelectedItem as FlowTemplateListItem;
        if (_selected is null)
        {
            PreviewBox.Text = "請選擇一個模板。";
            return;
        }

        try
        {
            var doc = _session.Templates.Load(_selected.Id);
            PreviewBox.Text = _session.FlowTemplates.BuildPreviewText(doc);
        }
        catch (Exception ex)
        {
            PreviewBox.Text = "無法預覽此模板：\n" + ex.Message;
        }
    }

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if (_session.ActiveProject is null)
        {
            Notice("套用模板", "請先開啟或新建工程，再套用模板。", true);
            return;
        }

        if (_selected is null)
        {
            Notice("套用模板", "請先選擇要套用的模板。", true);
            return;
        }

        try
        {
            var template = _session.Templates.Load(_selected.Id);
            if (_applyRequested is not null)
            {
                if (_applyRequested(template))
                    _afterApplied();
                return;
            }

            var preview = _session.FlowTemplates.DescribeOverwrite(_session.ActiveProject, template);
            var message = preview.Summary + "\n\n" + string.Join("\n", preview.Items.Select(i => "· " + i));
            var missing = _session.FlowTemplates.MissingExternalWeightMessages(template);
            if (missing.Count > 0)
                message += "\n\n外部權重提示：\n" + string.Join("\n", missing);

            var confirm = new ConfirmDialog("套用模板", message) { Owner = OwnerWindow() };
            if (confirm.ShowDialog() != true)
            {
                _session.Logs.Info("取消套用流程模板：" + template.Name);
                return;
            }

            var result = _session.FlowTemplates.Apply(_session.ActiveProject, template, backupExisting: true);
            if (!result.Success)
            {
                Notice("套用模板", result.Message, true);
                return;
            }

            _afterApplied();
            Notice("套用模板", result.Message, false);
        }
        catch (Exception ex)
        {
            _session.Logs.Error("流程模板", "套用模板失敗：\n" + ex, ex);
            Notice("套用模板", ex.Message, true);
        }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (_session.ActiveProject is null)
        {
            Notice("存成模板", "請先開啟工程，才能把目前流程存成模板。", true);
            return;
        }

        var input = new TextInputDialog("存成模板", "請輸入模板名稱：", _session.ActiveProject.Document.Name + " 模板", "說明（可空白）：", "")
        {
            Owner = OwnerWindow()
        };
        if (input.ShowDialog() != true)
            return;

        try
        {
            var captured = _session.FlowTemplates.Capture(_session.ActiveProject, input.Value, input.SecondValue);
            var saved = _session.Templates.SaveCustom(captured);
            _session.Logs.Info("已存成自訂流程模板：" + saved.Name + "（" + saved.Id + "）");
            ReloadList();
            SelectById(saved.Id);
            Notice("存成模板", "已把目前工程的流程和參數存成自訂模板「" + saved.Name + "」。模板不含圖片、標註、遮罩或權重。", false);
        }
        catch (Exception ex)
        {
            _session.Logs.Error("流程模板", "存成模板失敗：\n" + ex, ex);
            Notice("存成模板", ex.Message, true);
        }
    }

    private void OnImportClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "匯入流程模板",
            Filter = "流程模板 (*.vzflowtpl.json)|*.vzflowtpl.json|JSON (*.json)|*.json"
        };
        if (dlg.ShowDialog(OwnerWindow()) != true)
            return;

        try
        {
            var imported = _session.Templates.ImportFile(dlg.FileName);
            _session.Logs.Info("已匯入流程模板：" + imported.Name + " 來自 " + dlg.FileName);
            ReloadList();
            SelectById(imported.Id);
        }
        catch (Exception ex)
        {
            _session.Logs.Error("流程模板", "匯入模板失敗：\n" + ex, ex);
            Notice("匯入模板", ex.Message, true);
        }
    }

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            Notice("匯出模板", "請先選擇要匯出的模板。", true);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "匯出流程模板",
            Filter = "流程模板 (*.vzflowtpl.json)|*.vzflowtpl.json",
            FileName = _selected.Name + ".vzflowtpl.json"
        };
        if (dlg.ShowDialog(OwnerWindow()) != true)
            return;

        try
        {
            _session.Templates.ExportFile(_selected.Id, dlg.FileName);
            _session.Logs.Info("已匯出流程模板：" + _selected.Name + " 到 " + dlg.FileName);
            Notice("匯出模板", "已匯出到：" + dlg.FileName, false);
        }
        catch (Exception ex)
        {
            _session.Logs.Error("流程模板", "匯出模板失敗：\n" + ex, ex);
            Notice("匯出模板", ex.Message, true);
        }
    }

    private void OnRenameClick(object sender, RoutedEventArgs e)
    {
        if (!RequireCustom("重新命名"))
            return;
        var input = new TextInputDialog("重新命名模板", "請輸入新的模板名稱：", _selected!.Name) { Owner = OwnerWindow() };
        if (input.ShowDialog() != true)
            return;
        try
        {
            var renamed = _session.Templates.Rename(_selected.Id, input.Value);
            _session.Logs.Info("已重新命名流程模板：" + renamed.Name);
            ReloadList();
            SelectById(renamed.Id);
        }
        catch (Exception ex)
        {
            Notice("重新命名模板", ex.Message, true);
        }
    }

    private void OnDuplicateClick(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            Notice("複製模板", "請先選擇要複製的模板。", true);
            return;
        }

        try
        {
            var copy = _session.Templates.Duplicate(_selected.Id);
            _session.Logs.Info("已複製流程模板：" + _selected.Name + " → " + copy.Name);
            ReloadList();
            SelectById(copy.Id);
        }
        catch (Exception ex)
        {
            Notice("複製模板", ex.Message, true);
        }
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (!RequireCustom("刪除"))
            return;
        var confirm = new ConfirmDialog("刪除模板", "確定刪除自訂模板「" + _selected!.Name + "」？此動作無法復原。內建模板不能刪除。")
        {
            Owner = OwnerWindow()
        };
        if (confirm.ShowDialog() != true)
            return;
        try
        {
            _session.Templates.Delete(_selected.Id);
            _session.Logs.Info("已刪除自訂流程模板：" + _selected.Name);
            ReloadList();
        }
        catch (Exception ex)
        {
            Notice("刪除模板", ex.Message, true);
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => ReloadList();

    private void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        if (_session.ActiveProject is null)
        {
            Notice("還原上次套用", "請先開啟工程。", true);
            return;
        }

        if (_restoreRequested is not null)
        {
            if (_restoreRequested())
                _afterApplied();
            return;
        }

        var backup = _session.FlowTemplates.LastBackupPath(_session.ActiveProject.RootPath);
        if (string.IsNullOrWhiteSpace(backup))
        {
            Notice("還原上次套用", "目前沒有可還原的套用前備份。", true);
            return;
        }

        var confirm = new ConfirmDialog("還原上次套用", "將把流程、參數與標註還原到這次備份：\n" + backup + "\n圖片不會被改動。")
        {
            Owner = OwnerWindow()
        };
        if (confirm.ShowDialog() != true)
        {
            _session.Logs.Info("取消還原流程模板備份。");
            return;
        }

        var result = _session.FlowTemplates.RestoreLastBackup(_session.ActiveProject);
        if (!result.Success)
        {
            Notice("還原上次套用", result.Message, true);
            return;
        }

        _afterApplied();
        Notice("還原上次套用", result.Message, false);
    }

    private bool RequireCustom(string action)
    {
        if (_selected is null)
        {
            Notice(action + "模板", "請先選擇模板。", true);
            return false;
        }

        if (_selected.BuiltIn)
        {
            Notice(action + "模板", "內建模板不能" + action + "。請先按「複製」另存成自訂版本再修改。", true);
            return false;
        }

        return true;
    }

    private void SelectById(string id)
    {
        if (TemplateList.ItemsSource is not IEnumerable<FlowTemplateListItem> items)
            return;
        var match = items.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            TemplateList.SelectedItem = match;
    }

    private Window? OwnerWindow() => Window.GetWindow(this);

    private void Notice(string title, string message, bool error) =>
        new NoticeDialog(title, message, error) { Owner = OwnerWindow() }.ShowDialog();
}
