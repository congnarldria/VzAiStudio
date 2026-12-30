using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.Views;

public sealed class ReportExportDialog : Window
{
    public ReportExportDialog(StudioSession session)
    {
        var win = this;
        Title = "匯出報表";
        Width = 520;
        Height = 240;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(Phase14Ui.Label("為目前專案／模組產出可開啟的 HTML 報表與 CSV 明細。純 C# 實作，不依賴外部授權套件。"));
        panel.Children.Add(Phase14Ui.Btn("選擇資料夾並匯出", (_, _) =>
        {
            var folder = new OpenFolderDialog { Title = "選擇報表輸出資料夾" };
            if (folder.ShowDialog(win) != true) return;
            try
            {
                var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
                var node = project.Flow.Nodes.FirstOrDefault(n => n.TypeId is not ToolRegistry.InputTypeId and not ToolRegistry.ViewConverterTypeId);
                var request = session.Reports.BuildFromProject(project, node, session.Factory);
                var result = session.Reports.Export(folder.FolderName, request);
                Phase14Ui.Info(win, "匯出報表", $"已寫入：\n{result.HtmlPath}\n{result.CsvPath}");
                win.Close();
            }
            catch (Exception ex)
            {
                Phase14Ui.Info(win, "匯出報表", ex.Message, true);
            }
        }));
        Content = panel;
    }
}

public sealed class DataPackageDialog : Window
{
    public DataPackageDialog(StudioSession session)
    {
        Title = "匯入／匯出模組資料包";
        Width = 640;
        Height = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        Foreground = Phase14Ui.Text;
        var panel = new StackPanel { Margin = new Thickness(16) };
        var moduleBox = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        var includeImages = new CheckBox { Content = "包含原圖", IsChecked = true, Foreground = Phase14Ui.Text };
        var includeLabels = new CheckBox { Content = "包含標注", IsChecked = true, Foreground = Phase14Ui.Text };
        var includeRendered = new CheckBox { Content = "包含渲染圖（原圖疊加標注與推理結果的 PNG）", Foreground = Phase14Ui.Text };
        var asZip = new CheckBox { Content = "匯出為 ZIP", Foreground = Phase14Ui.Text, Margin = new Thickness(0, 0, 0, 8) };
        var importImages = new CheckBox { Content = "匯入原圖", IsChecked = true, Foreground = Phase14Ui.Text };
        var importLabels = new CheckBox { Content = "匯入標注", IsChecked = true, Foreground = Phase14Ui.Text };
        var labelsOnly = new CheckBox { Content = "只匯入標注並自動對應已有影像名稱", Foreground = Phase14Ui.Text };
        var tag1 = new TextBox { Margin = new Thickness(0, 4, 0, 4) };
        var tag2 = new TextBox { Margin = new Thickness(0, 0, 0, 4) };
        var tag3 = new TextBox { Margin = new Thickness(0, 0, 0, 8) };

        void FillModules()
        {
            moduleBox.Items.Clear();
            var project = session.ActiveProject;
            if (project is null) return;
            foreach (var node in project.Flow.Nodes.Where(n => n.TypeId is not ToolRegistry.InputTypeId and not ToolRegistry.ViewConverterTypeId))
                moduleBox.Items.Add($"{node.DisplayName}|{node.Id}|{node.TypeId}");
            if (moduleBox.Items.Count > 0) moduleBox.SelectedIndex = 0;
        }

        panel.Children.Add(Phase14Ui.Label("以模組為單位匯出／匯入資料包。匯入 Tag 篩選最多 3 個「且」條件。"));
        panel.Children.Add(moduleBox);
        panel.Children.Add(includeImages);
        panel.Children.Add(includeLabels);
        panel.Children.Add(includeRendered);
        panel.Children.Add(asZip);
        panel.Children.Add(Phase14Ui.Btn("匯出資料包", (_, _) =>
        {
            try
            {
                var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
                if (moduleBox.SelectedItem is not string text) throw new InvalidOperationException("請選擇模組。");
                var parts = text.Split('|');
                string dest;
                if (asZip.IsChecked == true)
                {
                    var save = new SaveFileDialog { Filter = "ZIP|*.zip", FileName = parts[0] + ".zip" };
                    if (save.ShowDialog(this) != true) return;
                    dest = save.FileName;
                }
                else
                {
                    var folder = new OpenFolderDialog { Title = "選擇資料包輸出資料夾" };
                    if (folder.ShowDialog(this) != true) return;
                    dest = System.IO.Path.Combine(folder.FolderName, parts[0] + "-資料包");
                }

                var path = session.Packages.Export(project, parts[1], parts[2], parts[0], dest, new ModulePackageExportOptions
                {
                    IncludeImages = includeImages.IsChecked == true,
                    IncludeLabels = includeLabels.IsChecked == true,
                    IncludeRendered = includeRendered.IsChecked == true,
                    AsZip = asZip.IsChecked == true
                });
                Phase14Ui.Info(this, "匯出資料包", "已匯出：\n" + path);
            }
            catch (Exception ex)
            {
                Phase14Ui.Info(this, "匯出資料包", ex.Message, true);
            }
        }));
        panel.Children.Add(Phase14Ui.Label("匯入 Tag 且條件（可空白，最多 3 個）"));
        panel.Children.Add(tag1);
        panel.Children.Add(tag2);
        panel.Children.Add(tag3);
        panel.Children.Add(importImages);
        panel.Children.Add(importLabels);
        panel.Children.Add(labelsOnly);
        panel.Children.Add(Phase14Ui.Btn("匯入資料包", (_, _) =>
        {
            try
            {
                var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
                if (moduleBox.SelectedItem is not string text) throw new InvalidOperationException("請選擇目標模組。");
                var parts = text.Split('|');
                var pick = new OpenFileDialog { Title = "選擇資料包 ZIP 或取消後改選資料夾", Filter = "ZIP|*.zip" };
                string? package = null;
                if (pick.ShowDialog(this) == true) package = pick.FileName;
                else
                {
                    var folder = new OpenFolderDialog { Title = "選擇資料包資料夾" };
                    if (folder.ShowDialog(this) != true) return;
                    package = folder.FolderName;
                }

                var tags = new[] { tag1.Text, tag2.Text, tag3.Text }.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
                int count = session.Packages.Import(project, package!, parts[1], new ModulePackageImportOptions
                {
                    ImportImages = importImages.IsChecked == true,
                    ImportLabels = importLabels.IsChecked == true,
                    LabelsOnlyMatchExistingNames = labelsOnly.IsChecked == true,
                    AndTagIds = tags
                }, session.Imports);
                Phase14Ui.Info(this, "匯入資料包", $"已處理 {count} 筆。");
            }
            catch (Exception ex)
            {
                Phase14Ui.Info(this, "匯入資料包", ex.Message, true);
            }
        }));
        Content = new ScrollViewer { Content = panel };
        Loaded += (_, _) => FillModules();
    }
}

public sealed class AnnotationConvertDialog : Window
{
    public AnnotationConvertDialog(StudioSession session, bool factoryMode)
    {
        Title = "標注互轉";
        Width = 560;
        Height = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        var panel = new StackPanel { Margin = new Thickness(16) };
        var source = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        var target = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        var direction = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        foreach (var item in new[] { "分割→檢測", "檢測→分割", "OCR→檢測", "檢測→OCR", "檢測→定位", "定位→檢測", "檢測→裝配檢查", "裝配檢查→檢測" })
            direction.Items.Add(item);
        direction.SelectedIndex = 0;
        panel.Children.Add(Phase14Ui.Label("支援分割↔檢測、OCR↔檢測、檢測↔定位／裝配檢查。工廠模式禁止標注互轉。"));
        panel.Children.Add(Phase14Ui.Label("來源模組"));
        panel.Children.Add(source);
        panel.Children.Add(Phase14Ui.Label("目標模組"));
        panel.Children.Add(target);
        panel.Children.Add(direction);
        panel.Children.Add(Phase14Ui.Btn("開始轉換", (_, _) =>
        {
            try
            {
                FactoryModeService.EnsureNotAnnotating(factoryMode);
                var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
                var src = Find(project, source.SelectedItem as string);
                var dst = Find(project, target.SelectedItem as string);
                int n = AnnotationProjectConversionService.ConvertProjectImages(session, project, src, dst, direction.SelectedItem as string ?? "", factoryMode);
                Phase14Ui.Info(this, "標注互轉", $"已轉換 {n} 張影像。");
            }
            catch (Exception ex)
            {
                Phase14Ui.Info(this, "標注互轉", ex.Message, true);
            }
        }));
        Content = panel;
        Loaded += (_, _) =>
        {
            var project = session.ActiveProject;
            if (project is null) return;
            foreach (var node in project.Flow.Nodes.Where(n => n.TypeId is "segment" or "detection" or "ocr" or "location" or "assembly-check"))
            {
                var text = $"{node.DisplayName}|{node.Id}";
                source.Items.Add(text);
                target.Items.Add(text);
            }
            if (source.Items.Count > 0) source.SelectedIndex = 0;
            if (target.Items.Count > 1) target.SelectedIndex = 1;
            else if (target.Items.Count > 0) target.SelectedIndex = 0;
        };
    }

    private static FlowNodeRecord Find(OpenProjectState project, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("請選擇模組。");
        var id = text.Split('|').Last();
        return FlowGraph.FindNode(project.Flow, id) ?? throw new InvalidOperationException("找不到模組。");
    }
}

public sealed class ThirdPartyImportDialog : Window
{
    public ThirdPartyImportDialog(StudioSession session, bool factoryMode)
    {
        Title = "Labelme／LabelImg 標注匯入";
        Width = 560;
        Height = 280;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        var panel = new StackPanel { Margin = new Thickness(16) };
        var moduleBox = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        panel.Children.Add(Phase14Ui.Label("支援 Labelme JSON（分割／檢測）與 LabelImg XML／JSON（檢測）。"));
        panel.Children.Add(moduleBox);
        panel.Children.Add(Phase14Ui.Btn("選擇標注檔並匯入", (_, _) =>
        {
            try
            {
                FactoryModeService.EnsureNotAnnotating(factoryMode);
                var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
                if (moduleBox.SelectedItem is not string text) throw new InvalidOperationException("請選擇目標模組。");
                var id = text.Split('|').Last();
                var node = FlowGraph.FindNode(project.Flow, id) ?? throw new InvalidOperationException("找不到模組。");
                var dlg = new OpenFileDialog { Filter = "標注|*.json;*.xml", Multiselect = true };
                if (dlg.ShowDialog(this) != true) return;
                int total = 0;
                foreach (var file in dlg.FileNames)
                {
                    ThirdPartyImportResult imported = file.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                        ? ThirdPartyAnnotationImportService.ImportLabelImgXml(file)
                        : file.Contains("labelimg", StringComparison.OrdinalIgnoreCase)
                            ? ThirdPartyAnnotationImportService.ImportLabelImgJson(file)
                            : ThirdPartyAnnotationImportService.ImportLabelme(file);
                    if (string.IsNullOrWhiteSpace(imported.ImageFileName))
                        imported.ImageFileName = System.IO.Path.GetFileNameWithoutExtension(file) + ".png";
                    total += ThirdPartyAnnotationImportService.ApplyToProject(session, project, node, imported, factoryMode);
                }
                Phase14Ui.Info(this, "第三方標注匯入", $"已寫入 {total} 筆標注。");
            }
            catch (Exception ex)
            {
                Phase14Ui.Info(this, "第三方標注匯入", ex.Message, true);
            }
        }));
        Content = panel;
        Loaded += (_, _) =>
        {
            var project = session.ActiveProject;
            if (project is null) return;
            foreach (var node in project.Flow.Nodes.Where(n => n.TypeId is "segment" or "detection" or "vlm-detection"))
                moduleBox.Items.Add($"{node.DisplayName}|{node.Id}");
            if (moduleBox.Items.Count > 0) moduleBox.SelectedIndex = 0;
        };
    }
}

public sealed class TrainingQueueDialog : Window
{
    public TrainingQueueDialog(StudioSession session)
    {
        Title = "訓練任務管理（佇列）";
        Width = 720;
        Height = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        var list = new ListBox { Margin = new Thickness(12), Background = Phase14Ui.Panel, Foreground = Phase14Ui.Text };
        void Refresh()
        {
            list.Items.Clear();
            foreach (var item in session.TrainingQueue.Load().Items.OrderBy(i => i.Order))
                list.Items.Add(new ListBoxItem { Content = $"{item.Order}. {item.DisplayName}  [{item.Status}]  {item.Message}", Tag = item.Id, Foreground = Phase14Ui.Text });
        }

        var buttons = new WrapPanel { Margin = new Thickness(12, 0, 12, 12) };
        buttons.Children.Add(Phase14Ui.Btn("加入目前模組", (_, _) =>
        {
            var project = session.ActiveProject;
            var node = project?.Flow.Nodes.FirstOrDefault(n => n.TypeId is not ToolRegistry.InputTypeId and not ToolRegistry.ViewConverterTypeId);
            if (project is null || node is null)
            {
                Phase14Ui.Info(this, "訓練佇列", "請先開啟專案並準備模組。", true);
                return;
            }
            session.TrainingQueue.Enqueue(project.RootPath, node.Id, node.TypeId, node.DisplayName);
            Refresh();
        }));
        buttons.Children.Add(Phase14Ui.Btn("上移", (_, _) => Move(-1)));
        buttons.Children.Add(Phase14Ui.Btn("下移", (_, _) => Move(1)));
        buttons.Children.Add(Phase14Ui.Btn("取消", (_, _) =>
        {
            if (list.SelectedItem is ListBoxItem item && item.Tag is string id)
            {
                try { session.TrainingQueue.Cancel(id); Refresh(); }
                catch (Exception ex) { Phase14Ui.Info(this, "訓練佇列", ex.Message, true); }
            }
        }));
        buttons.Children.Add(Phase14Ui.Btn("開啟目前模組訓練", (_, _) =>
        {
            Phase14Ui.Info(this, "訓練佇列", "請回到主畫面，使用「訓練推理 → 訓練目前模組」啟動真實訓練。佇列只負責檢視、排序與取消，不會假裝已訓練完成。");
        }));

        void Move(int delta)
        {
            if (list.SelectedItem is ListBoxItem item && item.Tag is string id)
            {
                session.TrainingQueue.Move(id, delta);
                Refresh();
            }
        }

        var dock = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        dock.Children.Add(buttons);
        dock.Children.Add(list);
        Content = dock;
        Loaded += (_, _) => Refresh();
    }
}

public sealed class ModelExportDialog : Window
{
    public ModelExportDialog(StudioSession session)
    {
        Title = "模型匯出";
        Width = 560;
        Height = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(Phase14Ui.Label("把整條流程打包成一個 .vzmodel。產線程式呼叫一次 Run 就會跑完整條流程。"));
        var summary = Phase14Ui.Label("正在檢查流程…");
        panel.Children.Add(summary);
        var warn = Phase14Ui.Label("");
        warn.Foreground = Brushes.Orange;
        warn.Visibility = Visibility.Collapsed;
        panel.Children.Add(warn);
        var export = Phase14Ui.Btn("匯出整條流程 .vzmodel", async (_, _) => await FlowExportRunner.RunAsync(session, this, Close));
        export.IsEnabled = false;
        export.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(export);
        var note = Phase14Ui.Label(ModelExportService.HonestyNote + "。");
        note.Foreground = Phase14Ui.Muted;
        panel.Children.Add(note);
        Loaded += async (_, _) =>
        {
            var project = session.ActiveProject;
            if (project is null) { summary.Text = "請先開啟專案。"; return; }
            var plan = await Task.Run(() => VzAiStudio.Core.Deployment.VzFlowModelExporter.Inspect(project));
            summary.Text = plan.Describe();
            warn.Text = plan.CanExport ? plan.ConfirmationText : "";
            if (plan.CanExport && plan.BlocksReleaseExport)
            {
                warn.Text = VzAiStudio.Core.ExternalData.TrainingProvenanceStore.BlockMessage(plan.TrainingData!) + (warn.Text.Length > 0 ? "\n" + warn.Text : "");
                warn.Foreground = Brushes.Tomato;
                export.Content = "評估用匯出（僅評估）…";
            }
            warn.Visibility = warn.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            export.IsEnabled = plan.CanExport;
        };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
}

public sealed class ModelInsightDialog : Window
{
    public ModelInsightDialog(StudioSession session)
    {
        Title = "訓練過程曲線／模型耗時／模型資訊";
        Width = 720;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        var canvas = new Canvas { Height = 180, Background = Phase14Ui.Panel, Margin = new Thickness(0, 0, 0, 8) };
        var text = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 240, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Phase14Ui.Panel, Foreground = Phase14Ui.Text };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(Phase14Ui.Label("直接讀取真實訓練紀錄。沒有紀錄時誠實顯示尚無資料，絕不畫假曲線。"));
        panel.Children.Add(canvas);
        panel.Children.Add(text);
        Content = panel;
        Loaded += (_, _) =>
        {
            var project = session.ActiveProject;
            var node = project?.Flow.Nodes.FirstOrDefault(n => n.TypeId is not ToolRegistry.InputTypeId and not ToolRegistry.ViewConverterTypeId);
            if (project is null || node is null)
            {
                text.Text = "尚無資料：請先開啟專案並選取模組。";
                return;
            }

            var snap = session.ModelInsight.Load(project.RootPath, node.Id);
            if (!snap.HasCurves)
            {
                text.Text = string.IsNullOrWhiteSpace(snap.HonestyMessage) ? "尚無訓練曲線資料。" : snap.HonestyMessage;
            }
            else
            {
                DrawCurves(canvas, snap);
                text.Text = "訓練曲線點數：" + snap.Curves.Count + Environment.NewLine;
            }

            text.Text += snap.HasTiming
                ? $"耗時：總計 {snap.TotalMs:0.##} ms，平均 {snap.MeanMs:0.##} ms，最大 {snap.MaxMs:0.##} ms{Environment.NewLine}"
                : "尚無模型耗時資料。" + Environment.NewLine;
            text.Text += snap.HasInfo ? snap.InfoText : "尚無模型資訊。";
            try
            {
                if (VzAiStudio.Core.ExternalData.TrainingProvenanceStore.TryLoad(System.IO.Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, node.Id)) is { } prov)
                    text.Text += Environment.NewLine + Environment.NewLine + VzAiStudio.Core.ExternalData.TrainingProvenanceStore.Describe(prov);
            }
            catch (VzAiStudio.Core.Exceptions.StudioException ex) { text.Text += Environment.NewLine + ex.Message; }
        };
    }

    private static void DrawCurves(Canvas canvas, ModelInsightSnapshot snap)
    {
        canvas.Children.Clear();
        if (snap.Curves.Count == 0) return;
        double maxLoss = Math.Max(1e-6, snap.Curves.Max(p => p.Loss));
        double w = Math.Max(10, canvas.ActualWidth > 0 ? canvas.ActualWidth : 660);
        double h = 160;
        var poly = new Polyline { Stroke = Phase14Ui.Accent, StrokeThickness = 2 };
        for (int i = 0; i < snap.Curves.Count; i++)
        {
            double x = snap.Curves.Count == 1 ? 10 : 10 + i * (w - 20) / (snap.Curves.Count - 1);
            double y = h - snap.Curves[i].Loss / maxLoss * (h - 20);
            poly.Points.Add(new Point(x, y));
        }
        canvas.Children.Add(poly);
    }
}

public sealed class ParameterPreviewDialog : Window
{
    public ParameterPreviewDialog()
    {
        Title = "參數預覽輔助";
        Width = 720;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        var canvas = new Canvas { Height = 280, Background = Phase14Ui.Panel };
        var summary = Phase14Ui.Label("");
        var angle = new Slider { Minimum = -45, Maximum = 45, Value = 0, Margin = new Thickness(0, 8, 0, 8) };
        var rotateMin = new Slider { Minimum = -90, Maximum = 0, Value = -15 };
        var rotateMax = new Slider { Minimum = 0, Maximum = 90, Value = 15 };
        var scale = new Slider { Minimum = 0.2, Maximum = 3, Value = 1 };
        var roiX = new Slider { Minimum = 0, Maximum = 400, Value = 40 };
        var roiY = new Slider { Minimum = 0, Maximum = 300, Value = 40 };
        var roiW = new Slider { Minimum = 20, Maximum = 600, Value = 240 };
        var roiH = new Slider { Minimum = 20, Maximum = 400, Value = 180 };

        void Redraw()
        {
            var result = ParameterPreviewEngine.Preview(new ParameterPreviewRequest
            {
                ImageWidth = 640,
                ImageHeight = 480,
                RotateMinDeg = rotateMin.Value,
                RotateMaxDeg = rotateMax.Value,
                Scale = scale.Value,
                RoiX = roiX.Value,
                RoiY = roiY.Value,
                RoiWidth = roiW.Value,
                RoiHeight = roiH.Value
            }, angle.Value);
            canvas.Children.Clear();
            canvas.Children.Add(new Rectangle { Width = 640 * 0.6, Height = 480 * 0.6, Stroke = Phase14Ui.Muted, StrokeThickness = 1 });
            var roi = new Rectangle
            {
                Width = result.RoiWidth * 0.6,
                Height = result.RoiHeight * 0.6,
                Stroke = Phase14Ui.Accent,
                StrokeThickness = 2
            };
            Canvas.SetLeft(roi, result.RoiX * 0.6);
            Canvas.SetTop(roi, result.RoiY * 0.6);
            canvas.Children.Add(roi);
            var poly = new Polygon { Stroke = Brushes.Orange, StrokeThickness = 2 };
            foreach (var (x, y) in result.RotatedCorners)
                poly.Points.Add(new Point(x * 0.6, y * 0.6));
            canvas.Children.Add(poly);
            summary.Text = result.Summary;
        }

        foreach (var slider in new[] { angle, rotateMin, rotateMax, scale, roiX, roiY, roiW, roiH })
            slider.ValueChanged += (_, _) => Redraw();

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(Phase14Ui.Label("可調整並即時預覽旋轉角度範圍、ROI 與縮放。"));
        panel.Children.Add(canvas);
        panel.Children.Add(summary);
        panel.Children.Add(Phase14Ui.Label("預覽角度"));
        panel.Children.Add(angle);
        panel.Children.Add(Phase14Ui.Label("旋轉最小／最大"));
        panel.Children.Add(rotateMin);
        panel.Children.Add(rotateMax);
        panel.Children.Add(Phase14Ui.Label("縮放"));
        panel.Children.Add(scale);
        panel.Children.Add(Phase14Ui.Label("ROI X／Y／寬／高"));
        panel.Children.Add(roiX);
        panel.Children.Add(roiY);
        panel.Children.Add(roiW);
        panel.Children.Add(roiH);
        Content = new ScrollViewer { Content = panel };
        Loaded += (_, _) => Redraw();
    }
}

public sealed class HardwareSettingsDialog : Window
{
    public HardwareSettingsDialog(StudioSession session)
    {
        Title = "硬體選擇";
        Width = 680;
        Height = 640;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        Foreground = Phase14Ui.Text;
        var settings = session.Hardware.Load(session.WorkspaceRoot);
        var probe = new NativeSegmentationBridge().Probe();
        var probeText = session.Hardware.DescribeProbe(probe);
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(Phase14Ui.Label("CPU 是一等公民。沒有 NVIDIA 顯卡或沒有 nvcuda.dll 也必須能啟動、訓練與推理。最大 GPU 數量設為 0 時強制 CPU（FP32，停用 FP16）。"));
        panel.Children.Add(Phase14Ui.Label("原生偵測：" + probeText));

        ComboBox ModeBox(ComputeDeviceMode mode)
        {
            var box = new ComboBox { Margin = new Thickness(0, 0, 0, 6) };
            box.Items.Add("Auto");
            box.Items.Add("CUDA");
            box.Items.Add("CPU");
            box.SelectedItem = mode == ComputeDeviceMode.Cuda ? "CUDA" : mode == ComputeDeviceMode.Cpu ? "CPU" : "Auto";
            return box;
        }

        var trainMode = ModeBox(settings.Train.DeviceMode);
        var inferMode = ModeBox(settings.Infer.DeviceMode);
        var trainGpu = new TextBox { Text = settings.Train.MaxGpuCount.ToString(), Margin = new Thickness(0, 0, 0, 6) };
        var inferGpu = new TextBox { Text = settings.Infer.MaxGpuCount.ToString(), Margin = new Thickness(0, 0, 0, 6) };
        var trainPriority = new TextBox { Text = string.Join(",", settings.Train.GpuPriority), Margin = new Thickness(0, 0, 0, 6) };
        var inferPriority = new TextBox { Text = string.Join(",", settings.Infer.GpuPriority), Margin = new Thickness(0, 0, 0, 6) };
        var trainThreads = new TextBox { Text = settings.Train.CpuThreads.ToString(), Margin = new Thickness(0, 0, 0, 6) };
        var inferThreads = new TextBox { Text = settings.Infer.CpuThreads.ToString(), Margin = new Thickness(0, 0, 0, 6) };

        panel.Children.Add(Phase14Ui.Label("訓練裝置模式"));
        panel.Children.Add(trainMode);
        panel.Children.Add(Phase14Ui.Label("訓練最大 GPU 數量（0＝強制 CPU）"));
        panel.Children.Add(trainGpu);
        panel.Children.Add(Phase14Ui.Label("訓練多卡優先權（例如 0,1）"));
        panel.Children.Add(trainPriority);
        panel.Children.Add(Phase14Ui.Label("訓練 CPU 執行緒數（0＝自動偵測）"));
        panel.Children.Add(trainThreads);
        panel.Children.Add(Phase14Ui.Label("推理裝置模式"));
        panel.Children.Add(inferMode);
        panel.Children.Add(Phase14Ui.Label("推理最大 GPU 數量（0＝強制 CPU）"));
        panel.Children.Add(inferGpu);
        panel.Children.Add(Phase14Ui.Label("推理多卡優先權"));
        panel.Children.Add(inferPriority);
        panel.Children.Add(Phase14Ui.Label("推理 CPU 執行緒數（0＝自動：實體核心÷CPU 模型數）"));
        panel.Children.Add(inferThreads);
        panel.Children.Add(Phase14Ui.Btn("儲存並套用", (_, _) =>
        {
            settings.Train.DeviceMode = ParseMode(trainMode.SelectedItem as string);
            settings.Infer.DeviceMode = ParseMode(inferMode.SelectedItem as string);
            settings.Train.MaxGpuCount = int.TryParse(trainGpu.Text, out var tg) ? tg : 1;
            settings.Infer.MaxGpuCount = int.TryParse(inferGpu.Text, out var ig) ? ig : 1;
            settings.Train.GpuPriority = ParsePriority(trainPriority.Text);
            settings.Infer.GpuPriority = ParsePriority(inferPriority.Text);
            settings.Train.CpuThreads = int.TryParse(trainThreads.Text, out var tt) ? tt : 0;
            settings.Infer.CpuThreads = int.TryParse(inferThreads.Text, out var it) ? it : 0;
            session.Hardware.Save(session.WorkspaceRoot, settings);
            Phase14Ui.Info(this, "硬體選擇", "已儲存並套用到後續訓練與推理。");
            Close();
        }));
        Content = new ScrollViewer { Content = panel };
    }

    private static ComputeDeviceMode ParseMode(string? text) => text switch
    {
        "CUDA" => ComputeDeviceMode.Cuda,
        "CPU" => ComputeDeviceMode.Cpu,
        _ => ComputeDeviceMode.Auto
    };

    private static List<int> ParsePriority(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, out var n) ? n : -1)
            .Where(n => n >= 0)
            .ToList();
}

public sealed class PreferencesDialog : Window
{
    public PreferencesDialog(StudioSession session)
    {
        Title = "偏好設定";
        Width = 560;
        Height = 820;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        var pref = session.Preferences.LoadPreferences();
        var theme = new TextBox { Text = pref.ThemeName, Margin = new Thickness(0, 0, 0, 6) };
        var device = new ComboBox { Margin = new Thickness(0, 0, 0, 6) };
        device.Items.Add("Auto");
        device.Items.Add("CUDA");
        device.Items.Add("CPU");
        device.SelectedItem = pref.DefaultDeviceMode == ComputeDeviceMode.Cuda ? "CUDA" : pref.DefaultDeviceMode == ComputeDeviceMode.Cpu ? "CPU" : "Auto";
        var hint = new CheckBox { Content = "顯示自動儲存版本提示", IsChecked = pref.ShowAutoSaveVersionHint, Foreground = Phase14Ui.Text, Margin = new Thickness(0, 0, 0, 6) };
        var workspace = new TextBox { Text = pref.DefaultWorkspaceFolder, Margin = new Thickness(0, 0, 0, 6) };
        var project = new TextBox { Text = pref.DefaultProjectFolder, Margin = new Thickness(0, 0, 0, 6) };
        var log = new ComboBox { Margin = new Thickness(0, 0, 0, 6) };
        foreach (var level in new[] { "除錯", "資訊", "警告", "錯誤" }) log.Items.Add(level);
        log.SelectedItem = pref.LogLevel;
        var keyboardAuto = new CheckBox
        {
            Content = "螢幕鍵盤自動彈出",
            IsChecked = pref.OnScreenKeyboardAutoShow,
            Foreground = Phase14Ui.Text,
            Margin = new Thickness(0, 0, 0, 6),
            ToolTip = "開啟後，文字或數字輸入欄取得焦點時立刻跳出螢幕鍵盤；關閉則不再自動彈出。"
        };
        var keyboardLang = new ComboBox { Margin = new Thickness(0, 0, 0, 6) };
        keyboardLang.Items.Add("中文");
        keyboardLang.Items.Add("英文");
        keyboardLang.SelectedItem = pref.OnScreenKeyboardDefaultLanguage == "英文" ? "英文" : "中文";
        var allowUnrecorded = new CheckBox
        {
            Content = "允許未記錄授權的外部權重用於正式匯出（預設關閉）",
            IsChecked = pref.AllowUnrecordedWeightsForReleaseExport,
            Foreground = Phase14Ui.Text,
            Margin = new Thickness(0, 8, 0, 6)
        };
        var unrecordedHint = Phase14Ui.Label("沒有授權紀錄的外部權重預設不可正式匯出。開啟後會記錄時間，出貨前仍須自行確認授權。受限（NC／僅研究）資料訓練出的模型仍一律只能評估用匯出。");
        unrecordedHint.TextWrapping = TextWrapping.Wrap;
        unrecordedHint.Foreground = Phase14Ui.Muted;
        var batchLog = new CheckBox
        {
            Content = "詳細 batch 進度記錄",
            IsChecked = pref.LogDetailedBatchProgress,
            Foreground = Phase14Ui.Text,
            Margin = new Thickness(0, 0, 0, 6),
            ToolTip = "開啟後，訓練與批次推論會把節流後的 batch 進度寫入 studio.log。關閉後仍記錄每輪結束、停止、失敗與 CPU 回退。"
        };
        var xanyPath = new TextBox { Text = pref.XAnyLabelingExecutablePath, Margin = new Thickness(0, 0, 0, 6) };
        var isatPath = new TextBox { Text = pref.IsatExecutablePath, Margin = new Thickness(0, 0, 0, 6) };
        var memoryCache = new CheckBox
        {
            Content = "開專案與匯入後，把影像預先載入記憶體",
            IsChecked = pref.ImageMemoryCacheEnabled,
            Foreground = Phase14Ui.Text,
            Margin = new Thickness(0, 8, 0, 6)
        };
        var memoryLimit = new TextBox
        {
            Text = pref.ImageMemoryCacheLimitMb.ToString(),
            Margin = new Thickness(0, 0, 0, 6)
        };
        var externalHint = Phase14Ui.Label("X-AnyLabeling 與 ISAT 為 GPL 外部程式，本軟體只以檔案交換，不會內嵌或散布它們。路徑空白時，匯出後只開啟交換資料夾。");
        externalHint.TextWrapping = TextWrapping.Wrap;
        externalHint.Foreground = Phase14Ui.Muted;
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(Phase14Ui.Label("主題資訊"));
        panel.Children.Add(theme);
        panel.Children.Add(Phase14Ui.Label("預設裝置模式"));
        panel.Children.Add(device);
        panel.Children.Add(hint);
        panel.Children.Add(Phase14Ui.Label("預設工作區資料夾"));
        panel.Children.Add(workspace);
        panel.Children.Add(Phase14Ui.Label("預設專案資料夾"));
        panel.Children.Add(project);
        panel.Children.Add(Phase14Ui.Label("日誌層級"));
        panel.Children.Add(log);
        panel.Children.Add(Phase14Ui.Label("螢幕鍵盤"));
        panel.Children.Add(keyboardAuto);
        panel.Children.Add(Phase14Ui.Label("螢幕鍵盤預設語言（中文使用微軟注音）"));
        panel.Children.Add(keyboardLang);
        var cpuMode = new ComboBox { Margin = new Thickness(0, 0, 0, 6) };
        cpuMode.Items.Add("自動（核心÷模型數）");
        cpuMode.Items.Add("固定 N");
        cpuMode.SelectedIndex = string.Equals(pref.CpuThreadMode, "fixed", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        var cpuThreads = new TextBox { Text = pref.CpuThreads > 0 ? pref.CpuThreads.ToString() : "1", Margin = new Thickness(0, 0, 0, 6) };
        panel.Children.Add(Phase14Ui.Label("CPU 執行緒"));
        panel.Children.Add(cpuMode);
        panel.Children.Add(Phase14Ui.Label("固定執行緒數 N（僅「固定 N」時生效）"));
        panel.Children.Add(cpuThreads);
        panel.Children.Add(allowUnrecorded);
        panel.Children.Add(unrecordedHint);
        panel.Children.Add(batchLog);
        panel.Children.Add(Phase14Ui.Label("X-AnyLabeling 執行檔路徑"));
        panel.Children.Add(xanyPath);
        panel.Children.Add(Phase14Ui.Label("ISAT 執行檔路徑"));
        panel.Children.Add(isatPath);
        panel.Children.Add(externalHint);
        panel.Children.Add(memoryCache);
        panel.Children.Add(Phase14Ui.Label("影像記憶體上限（MB，0＝自動，使用可用 RAM 的 50%）"));
        panel.Children.Add(memoryLimit);
        var imgPref = session.ImageSources.Load();
        var gpuUint8 = new CheckBox
        {
            Content = "GPU 訓練時把整批 uint8 原始資料放在顯存（預設關閉）",
            IsChecked = imgPref.KeepUint8DatasetOnGpu,
            Foreground = Phase14Ui.Text,
            Margin = new Thickness(0, 8, 0, 6)
        };
        var cacheCap = new TextBox { Text = Math.Max(1, imgPref.CloudCacheCapacityBytes / (1024 * 1024)).ToString(), Margin = new Thickness(0, 0, 0, 6) };
        var cacheHint = Phase14Ui.Label("雲端影像會快取到本機，並標示為非正本。容量單位為 MiB。");
        cacheHint.TextWrapping = TextWrapping.Wrap;
        cacheHint.Foreground = Phase14Ui.Muted;
        panel.Children.Add(gpuUint8);
        panel.Children.Add(Phase14Ui.Label("雲端影像快取容量（MiB）"));
        panel.Children.Add(cacheCap);
        panel.Children.Add(cacheHint);
        panel.Children.Add(Phase14Ui.Btn("清除雲端影像快取", (_, _) =>
        {
            int n = VzAiStudio.Core.Imaging.Sources.ImagePathResolver.Factory.Cache.Clear();
            Phase14Ui.Info(this, "雲端影像快取", "已清除 " + n + " 個快取檔。這些檔案不是正本。");
        }));
        panel.Children.Add(Phase14Ui.Btn("儲存", (_, _) =>
        {
            pref.ThemeName = theme.Text;
            pref.DefaultDeviceMode = device.SelectedItem as string == "CUDA" ? ComputeDeviceMode.Cuda : device.SelectedItem as string == "CPU" ? ComputeDeviceMode.Cpu : ComputeDeviceMode.Auto;
            pref.ShowAutoSaveVersionHint = hint.IsChecked == true;
            pref.DefaultWorkspaceFolder = workspace.Text;
            pref.DefaultProjectFolder = project.Text;
            pref.LogLevel = log.SelectedItem as string ?? "資訊";
            pref.OnScreenKeyboardAutoShow = keyboardAuto.IsChecked == true;
            pref.OnScreenKeyboardDefaultLanguage = keyboardLang.SelectedItem as string ?? "中文";
            pref.CpuThreadMode = cpuMode.SelectedIndex == 1 ? "fixed" : "auto";
            pref.CpuThreads = int.TryParse(cpuThreads.Text, out var cn) ? cn : 0;
            if (pref.CpuThreadMode == "fixed" && pref.CpuThreads > 0)
                VzAiStudio.Runtime.VzCpuShare.SetFixedThreads(pref.CpuThreads);
            else
                VzAiStudio.Runtime.VzCpuShare.SetFixedThreads(0);
            bool allow = allowUnrecorded.IsChecked == true;
            if (allow && !pref.AllowUnrecordedWeightsForReleaseExport)
            {
                pref.AllowUnrecordedWeightsEnabledUtc = DateTimeOffset.UtcNow;
                pref.AllowUnrecordedWeightsNote = "使用者在偏好設定明確允許未記錄授權的外部權重用於正式匯出。";
                session.Logs.Warn("授權：" + pref.AllowUnrecordedWeightsNote + " 時間：" + pref.AllowUnrecordedWeightsEnabledUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
            }
            pref.AllowUnrecordedWeightsForReleaseExport = allow;
            pref.LogDetailedBatchProgress = batchLog.IsChecked == true;
            pref.XAnyLabelingExecutablePath = xanyPath.Text.Trim();
            pref.IsatExecutablePath = isatPath.Text.Trim();
            pref.ImageMemoryCacheEnabled = memoryCache.IsChecked == true;
            pref.ImageMemoryCacheLimitMb = int.TryParse(memoryLimit.Text, out var memoryMb) ? memoryMb : 0;
            pref.Clamp();
            session.Preferences.SavePreferences(pref);
            VzAiStudio.App.ScreenKeyboard.OnScreenKeyboardService.Current?.ReloadSettings();
            imgPref.KeepUint8DatasetOnGpu = gpuUint8.IsChecked == true;
            if (long.TryParse(cacheCap.Text, out var mib) && mib > 0)
                imgPref.CloudCacheCapacityBytes = mib * 1024L * 1024L;
            session.ImageSources.Save(imgPref);
            VzAiStudio.Core.Training.TrainRuntimeOptions.KeepUint8DatasetOnGpu = imgPref.KeepUint8DatasetOnGpu;
            VzAiStudio.Core.Imaging.Sources.ImagePathResolver.Factory.Cache.CapacityBytes = imgPref.CloudCacheCapacityBytes;
            VzAiStudio.Core.Training.NativeProgressLog.DetailedBatchProgressOverride = pref.LogDetailedBatchProgress;
            var hw = session.Hardware.Load(session.WorkspaceRoot);
            hw.Train.DeviceMode = pref.DefaultDeviceMode;
            hw.Infer.DeviceMode = pref.DefaultDeviceMode;
            session.Hardware.Save(session.WorkspaceRoot, hw);
            Phase14Ui.Info(this, "偏好設定", "已儲存偏好設定。");
            Close();
        }));
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
}

public sealed class CleanupScanDialog : Window
{
    public CleanupScanDialog(StudioSession session)
    {
        Title = "專案體積最佳化";
        Width = 680;
        Height = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        var text = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(12), Background = Phase14Ui.Panel, Foreground = Phase14Ui.Text };
        var scan = session.ScanActiveProjectCleanup();
        text.Text = scan.Items.Count == 0
            ? "沒有可清理的暫存檔。"
            : $"可清理 {scan.Items.Count} 個檔案，合計 {scan.TotalBytes} 位元組。\n\n" +
              string.Join(Environment.NewLine, scan.Items.Select(i => $"{i.Kind}  {i.RelativePath}  {i.Bytes}"));
        var buttons = new WrapPanel { Margin = new Thickness(12) };
        buttons.Children.Add(Phase14Ui.Btn("確認清理", (_, _) =>
        {
            var confirm = new ConfirmDialog("確認清理", "只會刪除縮圖快取、暫存渲染圖與中斷殘檔，不會刪除原圖、標注與正式模型。是否繼續？", null) { Owner = this };
            if (confirm.ShowDialog() != true) return;
            var result = session.CleanupActiveProject();
            Phase14Ui.Info(this, "專案體積最佳化", $"已刪除 {result.DeletedFileCount} 個暫存檔，釋放 {result.FreedBytes} 位元組。");
            Close();
        }));
        buttons.Children.Add(Phase14Ui.Btn("關閉", (_, _) => Close()));
        var dock = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        dock.Children.Add(buttons);
        dock.Children.Add(text);
        Content = dock;
    }
}

public sealed class DeviceWidgetDialog : Window
{
    public DeviceWidgetDialog(StudioSession session)
    {
        Title = "顯示卡／裝置資訊小工具";
        Width = 560;
        Height = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        var text = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12), Background = Phase14Ui.Panel, Foreground = Phase14Ui.Text };
        void Refresh()
        {
            var probe = new NativeSegmentationBridge().Probe();
            var proc = Process.GetCurrentProcess();
            text.Text =
                $"邏輯處理器：{Environment.ProcessorCount}\n" +
                $"行程記憶體：{proc.WorkingSet64 / (1024 * 1024)} MB\n" +
                $"原生 DLL：{(probe.DllLoaded ? "已載入" : "未載入")}\n" +
                $"LibTorch：{(probe.HasLibTorch ? probe.TorchVersion : "未連結")}\n" +
                $"CUDA：{(probe.CudaAvailable ? "可用" : "不可用")}\n" +
                $"裝置：{(string.IsNullOrWhiteSpace(probe.DeviceName) ? "CPU" : probe.DeviceName)}\n" +
                session.Hardware.DescribeProbe(probe);
        }

        var buttons = new WrapPanel { Margin = new Thickness(12, 0, 12, 12) };
        buttons.Children.Add(Phase14Ui.Btn("重新整理", (_, _) => Refresh()));
        var dock = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        dock.Children.Add(buttons);
        dock.Children.Add(text);
        Content = dock;
        Loaded += (_, _) => Refresh();
    }
}

public sealed class LogViewerDialog : Window
{
    public LogViewerDialog(StudioSession session)
    {
        Title = "檢視日誌";
        Width = 760;
        Height = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        var level = new ComboBox { Width = 120, Margin = new Thickness(12, 12, 8, 8) };
        foreach (var item in new[] { "全部", "除錯", "資訊", "警告", "錯誤" }) level.Items.Add(item);
        level.SelectedIndex = 0;
        var text = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(12), Background = Phase14Ui.Panel, Foreground = Phase14Ui.Text };
        void Refresh()
        {
            var entries = session.Logs.Read(level.SelectedItem as string);
            text.Text = entries.Count == 0 ? "目前沒有日誌。" : string.Join(Environment.NewLine, entries.Select(e => $"{e.TimeUtc:yyyy-MM-dd HH:mm:ss}  [{e.Level}]  {e.Message}"));
        }

        var buttons = new WrapPanel { Margin = new Thickness(12, 0, 12, 12) };
        buttons.Children.Add(level);
        buttons.Children.Add(Phase14Ui.Btn("篩選", (_, _) => Refresh()));
        buttons.Children.Add(Phase14Ui.Btn("匯出", (_, _) =>
        {
            var save = new SaveFileDialog { Filter = "文字|*.txt", FileName = "vz-studio-log.txt" };
            if (save.ShowDialog(this) != true) return;
            session.Logs.Export(save.FileName, level.SelectedItem as string);
            Phase14Ui.Info(this, "檢視日誌", "已匯出：" + save.FileName);
        }));
        buttons.Children.Add(Phase14Ui.Btn("開啟日誌資料夾", (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(session.Logs.DirectoryPath) { UseShellExecute = true }); }
            catch (Exception ex) { Phase14Ui.Info(this, "檢視日誌", ex.Message, true); }
        }));
        var dock = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Top);
        dock.Children.Add(buttons);
        dock.Children.Add(text);
        Content = dock;
        Loaded += (_, _) => Refresh();
    }
}
