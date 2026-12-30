using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Services.Export;

namespace VzAiStudio.App.Views;

/// <summary>一鍵匯出 DETR 訓練包對話框（RF-DETR 與 D-FINE／DEIM／RT-DETR）。</summary>
public sealed class DetrTrainingPackageExportDialog : Window
{
    public DetrTrainingPackageExportDialog(StudioSession session)
    {
        Title = "一鍵匯出 DETR 訓練包";
        Width = 620;
        Height = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        Foreground = Phase14Ui.Text;

        var panel = new StackPanel { Margin = new Thickness(16) };
        var moduleBox = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        var targetBox = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        targetBox.Items.Add("RF-DETR / RF-DETR-Seg（train / valid / test + _annotations.coco.json）");
        targetBox.Items.Add("D-FINE / DEIM / RT-DETRv2 / RT-DETRv4（COCO 目錄 + custom_detection.yml）");
        targetBox.SelectedIndex = 0;

        var trainRatioBox = new TextBox { Text = "0.8", Margin = new Thickness(0, 0, 0, 8) };
        var testRatioBox = new TextBox { Text = "0.0", Margin = new Thickness(0, 0, 0, 8) };
        var seedBox = new TextBox { Text = "42", Margin = new Thickness(0, 0, 0, 12) };

        panel.Children.Add(Phase14Ui.Label("將專案影像與標註打包為可直接訓練的資料夾。僅唯讀專案標註，不改動內部存檔格式。"));
        panel.Children.Add(Phase14Ui.Label("來源模組（檢測或分割）"));
        panel.Children.Add(moduleBox);
        panel.Children.Add(Phase14Ui.Label("目標訓練框架結構"));
        panel.Children.Add(targetBox);
        panel.Children.Add(Phase14Ui.Label("訓練集比例（0 < 比例 < 1，例如 0.8 代表 80% 訓練）"));
        panel.Children.Add(trainRatioBox);
        panel.Children.Add(Phase14Ui.Label("測試集比例（僅 RF-DETR 適用；填 0 時自動將 valid 鏡像為 test）"));
        panel.Children.Add(testRatioBox);
        panel.Children.Add(Phase14Ui.Label("隨機種子（固定種子可重現相同切分）"));
        panel.Children.Add(seedBox);

        panel.Children.Add(Phase14Ui.Btn("選擇輸出資料夾並匯出", (_, _) =>
        {
            try
            {
                var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
                if (moduleBox.SelectedItem is not ComboBoxItem item || item.Tag is not string nodeId)
                    throw new InvalidOperationException("請選擇來源模組。");

                if (!double.TryParse(trainRatioBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double trainRatio))
                    throw new InvalidOperationException("訓練集比例格式不正確。");
                if (!double.TryParse(testRatioBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double testRatio))
                    throw new InvalidOperationException("測試集比例格式不正確。");
                if (!int.TryParse(seedBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int seed))
                    throw new InvalidOperationException("隨機種子必須為整數。");

                var folder = new OpenFolderDialog { Title = "選擇 DETR 訓練包輸出資料夾" };
                if (folder.ShowDialog(this) != true)
                    return;

                var options = new DetrTrainingPackageOptions
                {
                    Target = targetBox.SelectedIndex == 0
                        ? DetrTrainingTarget.RfDetr
                        : DetrTrainingTarget.DFineDeimRtDetr,
                    TrainRatio = trainRatio,
                    TestRatio = testRatio,
                    Seed = seed
                };

                var result = DetrTrainingPackageExportService.Export(session, project, nodeId, folder.FolderName, options);
                string extra = result.GeneratedConfigPath is not null
                    ? $"\n已產生設定檔：{result.GeneratedConfigPath}"
                    : "";
                Phase14Ui.Info(this, "一鍵匯出 DETR 訓練包", result.Summary + "\n輸出路徑：" + result.OutputDir + extra);
            }
            catch (Exception ex)
            {
                Phase14Ui.Info(this, "一鍵匯出 DETR 訓練包", ex.Message, true);
            }
        }));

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
            if (moduleBox.Items.Count > 0)
                moduleBox.SelectedIndex = 0;
        };
    }
}
