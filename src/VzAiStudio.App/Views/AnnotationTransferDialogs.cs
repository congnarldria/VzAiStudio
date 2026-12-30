using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>Labelme 標注匯出對話框：選擇分割或檢測模組與輸出資料夾，逐張輸出標準 Labelme JSON。</summary>
public sealed class LabelmeExportDialog : Window
{
    public LabelmeExportDialog(StudioSession session)
    {
        Title = "Labelme 標注匯出";
        Width = 600;
        Height = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        Foreground = Phase14Ui.Text;
        var panel = new StackPanel { Margin = new Thickness(16) };
        var moduleBox = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        panel.Children.Add(Phase14Ui.Label("將分割模組的遮罩轉成多邊形（polygon）、檢測模組的框轉成矩形（rectangle），逐張輸出標準 Labelme JSON（imageData 為 null）。輸出的 JSON 可用「Labelme／LabelImg 標注匯入」讀回。"));
        panel.Children.Add(Phase14Ui.Label("來源模組（分割／檢測）"));
        panel.Children.Add(moduleBox);
        panel.Children.Add(Phase14Ui.Btn("選擇輸出資料夾並匯出", (_, _) =>
        {
            try
            {
                var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
                if (moduleBox.SelectedItem is not ComboBoxItem item || item.Tag is not string id)
                    throw new InvalidOperationException("請選擇分割或檢測模組。");
                var node = FlowGraph.FindNode(project.Flow, id) ?? throw new InvalidOperationException("找不到模組。");
                var folder = new OpenFolderDialog { Title = "選擇 Labelme JSON 輸出資料夾" };
                if (folder.ShowDialog(this) != true) return;
                var dest = Path.Combine(folder.FolderName, node.DisplayName + "-labelme");
                var result = LabelmeExportService.ExportModule(session, project, node, dest);
                Phase14Ui.Info(this, "Labelme 標注匯出", result.Summary + "\n輸出位置：\n" + dest);
            }
            catch (Exception ex)
            {
                Phase14Ui.Info(this, "Labelme 標注匯出", ex.Message, true);
            }
        }));
        Content = panel;
        Loaded += (_, _) =>
        {
            var project = session.ActiveProject;
            if (project is null) return;
            foreach (var node in project.Flow.Nodes.Where(n => n.TypeId is "segment" or "detection"))
                moduleBox.Items.Add(new ComboBoxItem { Content = $"{node.DisplayName}（{(node.TypeId == "segment" ? "分割" : "檢測")}）", Tag = node.Id });
            if (moduleBox.Items.Count > 0) moduleBox.SelectedIndex = 0;
        };
    }
}

/// <summary>
/// 舊版 aqlabel 目錄匯入對話框：選擇含 source 與 label 同層資料夾的根目錄、目標模組（預設輸入節點後第一個模組）、
/// 是否經前置視圖轉換器套用預設視圖，執行後顯示成功／略過摘要。
/// </summary>
public sealed class AqlabelImportDialog : Window
{
    public AqlabelImportDialog(StudioSession session, bool factoryMode)
    {
        Title = "舊版 aqlabel 目錄匯入";
        Width = 680;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        Foreground = Phase14Ui.Text;
        var panel = new StackPanel { Margin = new Thickness(16) };
        var rootBox = new TextBox { Margin = new Thickness(0, 0, 0, 8), IsReadOnly = true };
        var moduleBox = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        var applyView = new CheckBox { Content = "經前置視圖轉換器套用預設視圖", IsChecked = true, Foreground = Phase14Ui.Text, Margin = new Thickness(0, 0, 0, 8) };
        var summary = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Height = 220,
            Margin = new Thickness(0, 8, 0, 0),
            Background = Phase14Ui.Panel,
            Foreground = Phase14Ui.Text
        };

        panel.Children.Add(Phase14Ui.Label(
            "選擇同時包含 source 與 label 同層資料夾的根目錄。source 內的影像（png／jpg／jpeg／bmp／tif／tiff）會匯入專案圖庫；" +
            "label 內同名的標注檔會寫入目標模組。支援遮罩 PNG／BMP、Labelme 或多邊形／框 JSON、LabelImg XML 與簡單文字標注。\n" +
            "阿丘專有的 .aqlabel 或其他二進位格式不會被讀取或解析，會在摘要中如實列為略過並說明原因。"));
        if (factoryMode)
            panel.Children.Add(Phase14Ui.Label("工廠模式是驗證專用，禁止標注。請切回常規模式後再匯入。"));
        panel.Children.Add(Phase14Ui.Label("根目錄（含 source 與 label）"));
        var rootRow = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var browse = Phase14Ui.Btn("瀏覽…", (_, _) =>
        {
            var folder = new OpenFolderDialog { Title = "選擇含 source 與 label 同層資料夾的根目錄" };
            if (folder.ShowDialog(this) == true)
                rootBox.Text = folder.FolderName;
        });
        DockPanel.SetDock(browse, Dock.Right);
        rootRow.Children.Add(browse);
        rootRow.Children.Add(rootBox);
        panel.Children.Add(rootRow);
        panel.Children.Add(Phase14Ui.Label("目標模組"));
        panel.Children.Add(moduleBox);
        panel.Children.Add(applyView);
        panel.Children.Add(Phase14Ui.Btn("開始匯入", (_, _) =>
        {
            try
            {
                var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
                if (string.IsNullOrWhiteSpace(rootBox.Text))
                    throw new InvalidOperationException("請先選擇根目錄。");
                string? targetId = (moduleBox.SelectedItem as ComboBoxItem)?.Tag as string;
                var result = new AqlabelImportService(session).Import(project, new AqlabelImportOptions
                {
                    RootDirectory = rootBox.Text,
                    TargetNodeId = targetId,
                    ApplyViewConverter = applyView.IsChecked == true
                }, factoryMode);
                summary.Text = result.Summary;
            }
            catch (Exception ex)
            {
                summary.Text = "匯入失敗：" + ex.Message;
                Phase14Ui.Info(this, "舊版 aqlabel 目錄匯入", ex.Message, true);
            }
        }));
        panel.Children.Add(Phase14Ui.Label("匯入摘要"));
        panel.Children.Add(summary);
        Content = new ScrollViewer { Content = panel };
        Loaded += (_, _) =>
        {
            var project = session.ActiveProject;
            if (project is null) return;
            var def = AqlabelImportService.FindDefaultTarget(project.Flow);
            int selected = -1;
            foreach (var node in project.Flow.Nodes.Where(n => n.TypeId is not ToolRegistry.InputTypeId and not ToolRegistry.ViewConverterTypeId))
            {
                bool isDefault = def is not null && string.Equals(def.Id, node.Id, StringComparison.OrdinalIgnoreCase);
                moduleBox.Items.Add(new ComboBoxItem { Content = node.DisplayName + (isDefault ? "（輸入後第一個模組）" : ""), Tag = node.Id });
                if (isDefault) selected = moduleBox.Items.Count - 1;
            }

            if (moduleBox.Items.Count > 0)
                moduleBox.SelectedIndex = selected >= 0 ? selected : 0;
        };
    }
}
