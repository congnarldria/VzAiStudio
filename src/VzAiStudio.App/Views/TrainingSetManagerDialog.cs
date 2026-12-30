using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VzAiStudio.Core.Diagnostics;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>
/// 流程節點「管理訓練集」對話框。
/// 直接讀寫該節點 models\節點ID\split.json：可依比例重新劃分，也可逐張勾選訓練集後保存。
/// </summary>
public sealed class TrainingSetManagerDialog : Window
{
    private readonly OpenProjectState _project;
    private readonly string _nodeId;
    private readonly string _nodeName;
    private readonly List<Row> _rows = new();
    private readonly ListBox _list = new();
    private readonly TextBox _ratio = new() { Width = 60, Text = "80" };
    private readonly TextBlock _summary = new() { Foreground = Brushes.LightGray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };

    private sealed class Row
    {
        public required string ImageId { get; init; }
        public required string FileName { get; init; }
        public CheckBox Box { get; } = new() { Foreground = Brushes.White };
    }

    public TrainingSetManagerDialog(OpenProjectState project, string nodeId, string nodeName)
    {
        _project = project;
        _nodeId = nodeId;
        _nodeName = nodeName;
        Title = $"管理訓練集 — {nodeName}";
        Width = 720;
        Height = 620;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x24));
        Foreground = Brushes.White;

        var root = new DockPanel { Margin = new Thickness(14) };
        var top = new StackPanel();
        DockPanel.SetDock(top, Dock.Top);
        top.Children.Add(new TextBlock
        {
            Text = $"節點：{nodeName}（{nodeId}）。勾選代表列入訓練集，未勾選者列入測試集。",
            Foreground = Brushes.White,
            TextWrapping = TextWrapping.Wrap
        });
        var ratioRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        ratioRow.Children.Add(new TextBlock { Text = "訓練集比例（%）", Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        ratioRow.Children.Add(_ratio);
        var applyRatio = new Button { Content = "依比例重新劃分", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(8, 0, 0, 0) };
        applyRatio.Click += (_, _) => ApplyRatio();
        ratioRow.Children.Add(applyRatio);
        top.Children.Add(ratioRow);
        top.Children.Add(_summary);

        var bottom = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(bottom, Dock.Bottom);
        var save = new Button { Content = "保存勾選", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 8, 0) };
        save.Click += (_, _) => SaveChecks();
        var close = new Button { Content = "關閉", Padding = new Thickness(12, 4, 12, 4), IsCancel = true };
        close.Click += (_, _) => Close();
        bottom.Children.Add(save);
        bottom.Children.Add(close);

        _list.Background = new SolidColorBrush(Color.FromRgb(0x28, 0x28, 0x30));
        _list.BorderThickness = new Thickness(0);

        root.Children.Add(top);
        root.Children.Add(bottom);
        root.Children.Add(_list);
        Content = root;
        Reload();
    }

    private void Reload()
    {
        var split = StudioContextSummaryService.LoadSplit(_project.RootPath, _nodeId);
        var train = new HashSet<string>(split.TrainImageIds, StringComparer.OrdinalIgnoreCase);
        _rows.Clear();
        _list.Items.Clear();
        foreach (var image in VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(_project, _nodeId).OrderBy(i => i.DisplayIndex))
        {
            var row = new Row { ImageId = image.Id, FileName = image.FileName };
            row.Box.IsChecked = train.Contains(image.Id);
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(row.Box);
            var membership = train.Contains(image.Id)
                ? "訓練集"
                : split.TestImageIds.Contains(image.Id, StringComparer.OrdinalIgnoreCase) ? "測試集" : "未劃分";
            panel.Children.Add(new TextBlock
            {
                Text = $"#{image.DisplayIndex}  {image.FileName}　［{membership}］",
                Foreground = Brushes.White,
                Margin = new Thickness(6, 0, 0, 0)
            });
            _list.Items.Add(panel);
            _rows.Add(row);
        }

        if (!string.IsNullOrWhiteSpace(split.Error))
            _summary.Text = split.Error;
        else if (!split.Exists)
            _summary.Text = $"尚未建立資料劃分。圖庫共 {VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(_project, _nodeId).Count} 張。";
        else
            _summary.Text = $"訓練集 {split.TrainImageIds.Count} 張、測試集 {split.TestImageIds.Count} 張，訓練比例設定 {split.TrainRatio:P1}。圖庫共 {VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(_project, _nodeId).Count} 張。";
        if (split.Exists && split.TrainRatio > 0)
            _ratio.Text = Math.Round(split.TrainRatio * 100).ToString("0");
    }

    private void ApplyRatio()
    {
        if (!double.TryParse(_ratio.Text, out var percent) || percent < 0 || percent > 100)
        {
            _summary.Text = "訓練集比例請輸入 0 到 100 之間的數字。";
            return;
        }

        try
        {
            var ids = VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(_project, _nodeId).OrderBy(i => i.DisplayIndex).Select(i => i.Id).ToList();
            var message = StudioContextSummaryService.ApplyTrainRatio(_project.RootPath, _nodeId, ids, percent / 100.0);
            StudioLogService.Default.Info($"管理訓練集：節點 {_nodeId}（{_nodeName}）{message}");
            Reload();
            _summary.Text = message + " " + _summary.Text;
        }
        catch (Exception ex)
        {
            StudioLogService.Default.Error("管理訓練集", "依比例重新劃分失敗", ex);
            _summary.Text = "依比例重新劃分失敗：" + ex.Message;
        }
    }

    private void SaveChecks()
    {
        try
        {
            var all = _rows.Select(r => r.ImageId).ToList();
            var checkedIds = _rows.Where(r => r.Box.IsChecked == true).Select(r => r.ImageId).ToList();
            var message = StudioContextSummaryService.SaveCheckedTrainSet(_project.RootPath, _nodeId, all, checkedIds);
            StudioLogService.Default.Info($"管理訓練集：節點 {_nodeId}（{_nodeName}）{message}");
            Reload();
            _summary.Text = message;
        }
        catch (Exception ex)
        {
            StudioLogService.Default.Error("管理訓練集", "保存訓練集勾選失敗", ex);
            _summary.Text = "保存訓練集勾選失敗：" + ex.Message;
        }
    }
}
