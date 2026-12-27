using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VzAiStudio.Core.Factory;

namespace VzAiStudio.App.Views;

/// <summary>
/// P2-5：工廠模式視窗的「產線漂移與回饋」分頁。
/// 顯示由 &lt;projectDir&gt;\monitoring\records.jsonl 真實計算的漂移狀態、PSI、NG 率與均分比較、誤報／漏報統計，
/// 並提供建立基線、重新整理、標記誤報／漏報與回流訓練集操作。
/// </summary>
public sealed partial class FactoryModeWindow
{
    private readonly TextBlock _driftLevel = new() { FontSize = 20, FontWeight = FontWeights.Bold, Foreground = Phase14Ui.Accent, Margin = new Thickness(0, 0, 0, 6) };
    private readonly TextBox _driftSummary = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, Height = 170, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly ListBox _driftRecords = new();
    private readonly TextBlock _driftStatus = new() { Foreground = Phase14Ui.Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBox _driftWindow = new() { Width = 50, Text = "50", Margin = new Thickness(0, 0, 8, 8) };
    private readonly TextBox _driftBaselineSamples = new() { Width = 50, Text = "200", Margin = new Thickness(0, 0, 8, 8) };

    private static readonly Brush DriftNormalBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x6B, 0xD6, 0x8A));
    private static readonly Brush DriftWarningBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF2, 0xC0, 0x4C));
    private static readonly Brush DriftAlertBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF2, 0x6B, 0x6B));

    private ProductionDriftMonitorService DriftMonitor => new(Project.RootPath);

    /// <summary>把原本的工廠模式驗證畫面與「產線漂移與回饋」分頁放在同一個 TabControl。</summary>
    private TabControl BuildDriftTabs(UIElement factoryContent)
    {
        var tabs = new TabControl { Background = Phase14Ui.Bg, BorderThickness = new Thickness(0) };
        tabs.Items.Add(new TabItem { Header = "工廠模式驗證", Content = factoryContent });
        var driftTab = new TabItem { Header = "產線漂移與回饋", Content = BuildDriftPanel() };
        driftTab.GotFocus += (_, _) => RefreshDrift();
        tabs.Items.Add(driftTab);
        return tabs;
    }

    private UIElement BuildDriftPanel()
    {
        var root = new DockPanel { Margin = new Thickness(12) };

        var toolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        toolbar.Children.Add(Phase14Ui.Btn("以近期紀錄建立基線", (_, _) => CreateDriftBaseline()));
        toolbar.Children.Add(Phase14Ui.Btn("重新整理", (_, _) => RefreshDrift()));
        toolbar.Children.Add(new TextBlock { Text = "近期視窗筆數", Foreground = Phase14Ui.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 6, 8) });
        toolbar.Children.Add(_driftWindow);
        toolbar.Children.Add(new TextBlock { Text = "基線最多筆數", Foreground = Phase14Ui.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 6, 8) });
        toolbar.Children.Add(_driftBaselineSamples);
        toolbar.Children.Add(Phase14Ui.Btn("標記誤報（實際 OK）", (_, _) => SubmitDriftFeedback(ProductionFeedbackKind.FalsePositiveActualOk)));
        toolbar.Children.Add(Phase14Ui.Btn("標記漏報（實際 NG）", (_, _) => SubmitDriftFeedback(ProductionFeedbackKind.FalseNegativeActualNg)));
        toolbar.Children.Add(Phase14Ui.Btn("加入訓練集回流", (_, _) => AddDriftSampleToTraining()));
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);

        DockPanel.SetDock(_driftStatus, Dock.Bottom);
        root.Children.Add(_driftStatus);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });

        var left = new DockPanel();
        var head = new StackPanel();
        head.Children.Add(Phase14Ui.Label("即時漂移狀態"));
        head.Children.Add(_driftLevel);
        DockPanel.SetDock(head, Dock.Top);
        left.Children.Add(head);
        _driftSummary.Background = Phase14Ui.Panel;
        _driftSummary.Foreground = Phase14Ui.Text;
        left.Children.Add(_driftSummary);
        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        var right = new DockPanel();
        var rightLabel = Phase14Ui.Label("近期推論紀錄（工廠模式推論成功後自動記錄；選取一筆後可標記誤報／漏報或回流訓練集）");
        DockPanel.SetDock(rightLabel, Dock.Top);
        right.Children.Add(rightLabel);
        _driftRecords.Background = Phase14Ui.Panel;
        _driftRecords.Foreground = Phase14Ui.Text;
        right.Children.Add(_driftRecords);
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);

        root.Children.Add(grid);
        return root;
    }

    private int ReadPositiveInt(TextBox box, int fallback, string name)
    {
        if (string.IsNullOrWhiteSpace(box.Text))
            return fallback;
        if (!int.TryParse(box.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) || v <= 0)
            throw new InvalidOperationException($"{name}必須是大於 0 的整數。");
        return v;
    }

    private void RefreshDrift()
    {
        try
        {
            var monitor = DriftMonitor;
            int window = ReadPositiveInt(_driftWindow, 50, "近期視窗筆數");
            var report = monitor.EvaluateDrift(window);
            var baseline = monitor.TryLoadBaseline();

            _driftLevel.Text = "漂移狀態：" + report.AlertLevelText;
            _driftLevel.Foreground = report.AlertLevel switch
            {
                DriftAlertLevel.Normal => DriftNormalBrush,
                DriftAlertLevel.Warning => DriftWarningBrush,
                DriftAlertLevel.Alert => DriftAlertBrush,
                _ => Phase14Ui.Muted
            };

            var lines = new List<string> { report.SummaryText, "" };
            lines.Add(baseline is null
                ? "基線：尚未建立"
                : string.Create(CultureInfo.InvariantCulture, $"基線：{baseline.SampleCount} 筆，建立於 {baseline.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}，平均分數 {baseline.MeanScore:0.000}，標準差 {baseline.StdDevScore:0.000}，NG 率 {baseline.NgRate.ToString("P1", CultureInfo.InvariantCulture)}"));
            if (report.AlertLevel != DriftAlertLevel.InsufficientData)
            {
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"PSI：{report.Psi:0.0000}"));
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"平均缺陷分數：基線 {report.BaselineMeanScore:0.000}／近期 {report.RecentMeanScore:0.000}（Z 分數 {report.MeanShiftZScore:+0.00;-0.00;0.00}）"));
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"NG 率：基線 {report.BaselineNgRate.ToString("P1", CultureInfo.InvariantCulture)}／近期 {report.RecentNgRate.ToString("P1", CultureInfo.InvariantCulture)}"));
            }
            lines.Add($"推論紀錄總數：{report.TotalRecordCount} 筆，近期視窗：{report.RecentWindowCount} 筆");
            lines.Add($"誤報（實際 OK）：{report.FalsePositiveCount} 筆　漏報（實際 NG）：{report.FalseNegativeCount} 筆　已回流訓練集：{report.AddedToTrainingCount} 筆");
            lines.Add("");
            lines.AddRange(report.Reasons.Select(r => "・" + r));
            _driftSummary.Text = string.Join(Environment.NewLine, lines);

            string? selected = SelectedDriftRecordId();
            var records = monitor.LoadRecords(out int skipped);
            _driftRecords.Items.Clear();
            foreach (var r in records.AsEnumerable().Reverse().Take(500))
            {
                var item = new ListBoxItem
                {
                    Content = string.Create(CultureInfo.InvariantCulture,
                        $"{r.TimestampUtc.ToLocalTime():MM-dd HH:mm:ss}  {Path.GetFileName(r.SourceImagePath)}  [{r.ModuleType}]  {(r.PredictedNg ? "NG" : "OK")}  最高分 {r.MaxDefectScore:0.000}  缺陷 {r.DefectCount}  {ProductionDriftMonitorService.FeedbackKindText(r.FeedbackKind)}{(r.AddedToTrainingSet ? "  已回流" : "")}"),
                    Tag = r.RecordId,
                    Foreground = Phase14Ui.Text,
                    ToolTip = r.SourceImagePath
                };
                _driftRecords.Items.Add(item);
                if (selected is not null && string.Equals(selected, r.RecordId, StringComparison.OrdinalIgnoreCase))
                    _driftRecords.SelectedItem = item;
            }
            _driftStatus.Text = $"監控資料：{monitor.RecordsPath}。紀錄 {records.Count} 筆" + (skipped > 0 ? $"，略過損毀行 {skipped} 行。" : "。");
        }
        catch (Exception ex)
        {
            _driftStatus.Text = "讀取產線漂移資料失敗：" + ex.Message;
        }
    }

    private string? SelectedDriftRecordId() =>
        _driftRecords.SelectedItem is ListBoxItem item ? item.Tag as string : null;

    private void CreateDriftBaseline()
    {
        try
        {
            int max = ReadPositiveInt(_driftBaselineSamples, 200, "基線最多筆數");
            var baseline = DriftMonitor.CreateBaselineFromRecent(max, "由工廠模式「以近期紀錄建立基線」建立");
            RefreshDrift();
            _driftStatus.Text = string.Create(CultureInfo.InvariantCulture,
                $"已用近期 {baseline.SampleCount} 筆紀錄建立基線：平均分數 {baseline.MeanScore:0.000}，NG 率 {baseline.NgRate.ToString("P1", CultureInfo.InvariantCulture)}。");
        }
        catch (Exception ex)
        {
            _driftStatus.Text = "建立基線失敗：" + ex.Message;
        }
    }

    private void SubmitDriftFeedback(ProductionFeedbackKind kind)
    {
        string label = ProductionDriftMonitorService.FeedbackKindText(kind);
        try
        {
            var id = SelectedDriftRecordId() ?? throw new InvalidOperationException("請先在右側清單選取一筆推論紀錄。");
            var rec = DriftMonitor.SubmitFeedback(id, kind);
            RefreshDrift();
            _driftStatus.Text = $"已將「{Path.GetFileName(rec.SourceImagePath)}」標記為{label}。";
        }
        catch (Exception ex)
        {
            _driftStatus.Text = $"標記{label}失敗：" + ex.Message;
        }
    }

    private void AddDriftSampleToTraining()
    {
        try
        {
            var id = SelectedDriftRecordId() ?? throw new InvalidOperationException("請先在右側清單選取一筆推論紀錄。");
            var result = DriftMonitor.AddFeedbackSampleToTrainingSet(Project, id);
            RefreshDrift();
            _driftStatus.Text = result.Message;
        }
        catch (Exception ex)
        {
            _driftStatus.Text = "加入訓練集回流失敗：" + ex.Message;
        }
    }
}
