using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Services.Export;

namespace VzAiStudio.App.Views;

/// <summary>批量標註匯入／匯出：分割 Mask PNG／COCO 分割／YOLO 分割、檢測 YOLO／COCO，並提供 DETR 訓練包一鍵匯出入口。</summary>
public sealed class AnnotationInterchangeDialog : Window
{
    public AnnotationInterchangeDialog(StudioSession session, bool factoryMode)
    {
        Title = "批量標註匯入／匯出（Mask PNG／YOLO／COCO）";
        Width = 640;
        Height = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        Foreground = Phase14Ui.Text;
        var panel = new StackPanel { Margin = new Thickness(16) };
        var moduleBox = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        var formatBox = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        formatBox.Items.Add("Mask PNG（分割）");
        formatBox.Items.Add("YOLO（檢測）");
        formatBox.Items.Add("COCO（檢測）");
        formatBox.Items.Add("COCO 分割（Mask 轉多邊形／RLE）");
        formatBox.Items.Add("YOLO 分割（多邊形）");
        formatBox.SelectedIndex = 0;
        panel.Children.Add(Phase14Ui.Label("選擇模組與格式後，可匯出目前專案標註，或從資料夾／JSON 匯入。工廠模式禁止改標註。"));
        panel.Children.Add(Phase14Ui.Label("目標模組"));
        panel.Children.Add(moduleBox);
        panel.Children.Add(Phase14Ui.Label("格式"));
        panel.Children.Add(formatBox);
        panel.Children.Add(Phase14Ui.Btn("匯出", (_, _) =>
        {
            try
            {
                var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
                if (moduleBox.SelectedItem is not ComboBoxItem item || item.Tag is not string id)
                    throw new InvalidOperationException("請選擇模組。");
                var node = FlowGraph.FindNode(project.Flow, id) ?? throw new InvalidOperationException("找不到模組。");
                int format = formatBox.SelectedIndex;
                if (format == 0)
                {
                    if (node.TypeId != "segment")
                        throw new InvalidOperationException("Mask PNG 僅適用分割模組。");
                    var folder = new OpenFolderDialog { Title = "選擇 Mask PNG 輸出資料夾" };
                    if (folder.ShowDialog(this) != true) return;
                    var result = AnnotationInterchangeService.ExportMaskPng(session, project, node.Id, folder.FolderName);
                    Phase14Ui.Info(this, "批量標註匯出", result.Summary + "\n" + folder.FolderName);
                }
                else if (format == 1)
                {
                    if (node.TypeId != "detection")
                        throw new InvalidOperationException("YOLO 僅適用檢測模組。");
                    var folder = new OpenFolderDialog { Title = "選擇 YOLO 輸出資料夾" };
                    if (folder.ShowDialog(this) != true) return;
                    var result = AnnotationInterchangeService.ExportYolo(session, project, node.Id, folder.FolderName);
                    Phase14Ui.Info(this, "批量標註匯出", result.Summary + "\n" + folder.FolderName);
                }
                else if (format == 2)
                {
                    if (node.TypeId != "detection")
                        throw new InvalidOperationException("COCO 僅適用檢測模組。");
                    var folder = new OpenFolderDialog { Title = "選擇 COCO 輸出資料夾" };
                    if (folder.ShowDialog(this) != true) return;
                    var result = AnnotationInterchangeService.ExportCoco(session, project, node.Id, folder.FolderName);
                    Phase14Ui.Info(this, "批量標註匯出", result.Summary + "\n" + folder.FolderName);
                }
                else if (format == 3)
                {
                    if (node.TypeId != "segment")
                        throw new InvalidOperationException("COCO 分割僅適用分割模組。");
                    var folder = new OpenFolderDialog { Title = "選擇 COCO 分割輸出資料夾" };
                    if (folder.ShowDialog(this) != true) return;
                    var result = MultiFormatAnnotationExportService.Export(session, project, node.Id, AnnotationExportFormat.CocoSegmentation, folder.FolderName);
                    Phase14Ui.Info(this, "批量標註匯出", result.Summary + "\n" + result.OutputPath);
                }
                else
                {
                    if (node.TypeId != "segment")
                        throw new InvalidOperationException("YOLO 分割僅適用分割模組。");
                    var folder = new OpenFolderDialog { Title = "選擇 YOLO 分割輸出資料夾" };
                    if (folder.ShowDialog(this) != true) return;
                    var result = MultiFormatAnnotationExportService.Export(session, project, node.Id, AnnotationExportFormat.YoloSegmentation, folder.FolderName);
                    Phase14Ui.Info(this, "批量標註匯出", result.Summary + "\n" + result.OutputPath);
                }
            }
            catch (Exception ex)
            {
                Phase14Ui.Info(this, "批量標註匯出", ex.Message, true);
            }
        }));
        panel.Children.Add(Phase14Ui.Btn("匯入", (_, _) =>
        {
            try
            {
                FactoryModeService.EnsureNotAnnotating(factoryMode);
                var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
                if (moduleBox.SelectedItem is not ComboBoxItem item || item.Tag is not string id)
                    throw new InvalidOperationException("請選擇模組。");
                var node = FlowGraph.FindNode(project.Flow, id) ?? throw new InvalidOperationException("找不到模組。");
                int format = formatBox.SelectedIndex;
                if (format == 0)
                {
                    if (node.TypeId != "segment")
                        throw new InvalidOperationException("Mask PNG 僅適用分割模組。");
                    var folder = new OpenFolderDialog { Title = "選擇 Mask PNG 資料夾" };
                    if (folder.ShowDialog(this) != true) return;
                    var result = AnnotationInterchangeService.ImportMaskPng(session, project, node.Id, folder.FolderName);
                    Phase14Ui.Info(this, "批量標註匯入", result.Summary);
                }
                else if (format == 1)
                {
                    if (node.TypeId != "detection")
                        throw new InvalidOperationException("YOLO 僅適用檢測模組。");
                    var folder = new OpenFolderDialog { Title = "選擇 YOLO 標註資料夾" };
                    if (folder.ShowDialog(this) != true) return;
                    var result = AnnotationInterchangeService.ImportYolo(session, project, node.Id, folder.FolderName);
                    Phase14Ui.Info(this, "批量標註匯入", result.Summary);
                }
                else if (format == 2)
                {
                    if (node.TypeId != "detection")
                        throw new InvalidOperationException("COCO 僅適用檢測模組。");
                    var dlg = new OpenFileDialog { Filter = "COCO JSON|*.json", Title = "選擇 COCO instances.json" };
                    if (dlg.ShowDialog(this) != true) return;
                    var result = AnnotationInterchangeService.ImportCoco(session, project, node.Id, dlg.FileName);
                    Phase14Ui.Info(this, "批量標註匯入", result.Summary);
                }
                else
                {
                    throw new InvalidOperationException("目前僅 Mask PNG、YOLO（檢測）與 COCO（檢測）支援匯入；分割多邊形格式僅提供匯出。");
                }
            }
            catch (Exception ex)
            {
                Phase14Ui.Info(this, "批量標註匯入", ex.Message, true);
            }
        }));
        panel.Children.Add(Phase14Ui.Btn("一鍵匯出 DETR 訓練包...", (_, _) =>
        {
            new DetrTrainingPackageExportDialog(session) { Owner = this }.ShowDialog();
        }));
        var roboflowBtn = Phase14Ui.Btn("Roboflow 雲端訓練／標註串接（規劃中，暫不可用）", (_, _) => { });
        roboflowBtn.IsEnabled = false;
        roboflowBtn.ToolTip = "Roboflow（規劃中，暫不可用）：預留日後串接 Roboflow API 匯出／同步標註與雲端訓練。";
        ToolTipService.SetShowOnDisabled(roboflowBtn, true);
        panel.Children.Add(roboflowBtn);
        Content = panel;
        Loaded += (_, _) =>
        {
            var project = session.ActiveProject;
            if (project is null) return;
            foreach (var node in project.Flow.Nodes.Where(n => n.TypeId is "segment" or "detection"))
            {
                moduleBox.Items.Add(new ComboBoxItem
                {
                    Content = $"{node.DisplayName}（{(node.TypeId == "segment" ? "分割" : "檢測")}）",
                    Tag = node.Id
                });
            }
            if (moduleBox.Items.Count > 0) moduleBox.SelectedIndex = 0;
        };
    }
}
