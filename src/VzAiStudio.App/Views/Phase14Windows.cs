using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Factory;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.VlmDetection;

namespace VzAiStudio.App.Views;

/// <summary>第 14 階段共用深色對話框樣式。</summary>
internal static class Phase14Ui
{
    public static readonly Brush Bg = new SolidColorBrush(Color.FromRgb(0x1B, 0x1F, 0x24));
    public static readonly Brush Panel = new SolidColorBrush(Color.FromRgb(0x24, 0x2A, 0x32));
    public static readonly Brush Text = new SolidColorBrush(Color.FromRgb(0xE8, 0xED, 0xF2));
    public static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0x9A, 0xA7, 0xB5));
    public static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(0x7E, 0xC8, 0xFF));

    public static Window Shell(string title, double width, double height)
    {
        return new Window
        {
            Title = title,
            Width = width,
            Height = height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Bg,
            Foreground = Text
        };
    }

    public static Button Btn(string text, RoutedEventHandler click)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 8), Padding = new Thickness(10, 4, 10, 4) };
        b.Click += click;
        return b;
    }

    public static TextBlock Label(string text) =>
        new() { Text = text, Foreground = Text, Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap };

    public static void Info(Window owner, string title, string message, bool error = false) =>
        new NoticeDialog(title, message, error) { Owner = owner }.ShowDialog();
}

/// <summary>工廠模式驗證視窗。禁止標注。</summary>
public sealed class FactoryModeWindow : Window
{
    private readonly StudioSession _session;
    private readonly ListBox _list = new();
    private readonly TextBox _nameFilter = new();
    private readonly TextBox _tagFilter = new();
    private readonly TextBox _viewTagFilter = new();
    private readonly CheckBox _inferred = new() { Content = "已推理", Foreground = Phase14Ui.Text, Margin = new Thickness(0, 0, 8, 0) };
    private readonly CheckBox _ok = new() { Content = "預測 OK", Foreground = Phase14Ui.Text, Margin = new Thickness(0, 0, 8, 0) };
    private readonly CheckBox _ng = new() { Content = "預測 NG", Foreground = Phase14Ui.Text, Margin = new Thickness(0, 0, 8, 0) };
    private readonly Menu _classFilterMenu = new() { Margin = new Thickness(0, 0, 8, 0) };
    private readonly MenuItem _classFilterRoot = new() { Header = "預測類別：全部" };
    private string _selectedPredictedClass = "";
    private string _selectedClassModuleId = "";
    private readonly TextBox _minScore = new() { Width = 60 };
    private readonly TextBox _maxScore = new() { Width = 60 };
    private readonly TextBox _minArea = new() { Width = 60 };
    private readonly TextBox _maxArea = new() { Width = 60 };
    private readonly TextBox _minCount = new() { Width = 50 };
    private readonly TextBox _maxCount = new() { Width = 50 };
    private readonly ComboBox _moduleBox = new() { Width = 220 };
    private readonly TextBox _stats = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, Height = 140, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBox _matrix = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, Height = 90, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly CheckBox _regionLevel = new() { Content = "區域級", Foreground = Phase14Ui.Text, Margin = new Thickness(0, 0, 8, 0) };
    private readonly CheckBox _probability = new() { Content = "機率", Foreground = Phase14Ui.Text };
    private readonly TextBlock _status = new() { Foreground = Phase14Ui.Muted, TextWrapping = TextWrapping.Wrap };

    public FactoryModeWindow(StudioSession session)
    {
        _session = session;
        Title = "工廠模式（驗證專用，禁止標注）";
        Width = 1180;
        Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        Foreground = Phase14Ui.Text;

        var root = new DockPanel { Margin = new Thickness(12) };
        var toolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        toolbar.Children.Add(Phase14Ui.Btn("從本機匯入", (_, _) => ImportLocal()));
        toolbar.Children.Add(Phase14Ui.Btn("從常規 Input 挑選", (_, _) => ImportRegular()));
        toolbar.Children.Add(Phase14Ui.Btn("整批設定 Tag", (_, _) => BatchTags()));
        toolbar.Children.Add(Phase14Ui.Btn("分支推理", (_, _) => Infer(FactoryInferScope.Branch)));
        toolbar.Children.Add(Phase14Ui.Btn("全域推理", (_, _) => Infer(FactoryInferScope.Global)));
        toolbar.Children.Add(Phase14Ui.Btn("套用篩選", (_, _) => Refresh()));
        toolbar.Children.Add(new TextBlock { Text = "模組", Foreground = Phase14Ui.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 6, 8) });
        toolbar.Children.Add(_moduleBox);
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);

        DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(_status);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _list.SelectionMode = SelectionMode.Extended;
        _list.Background = Phase14Ui.Panel;
        _list.Foreground = Phase14Ui.Text;
        _list.MouseRightButtonUp += OnListRightClick;
        Grid.SetColumn(_list, 0);
        grid.Children.Add(_list);

        var right = new StackPanel();
        right.Children.Add(Phase14Ui.Label("篩選面板"));
        right.Children.Add(FilterRow("名稱檢索", _nameFilter));
        right.Children.Add(FilterRow("圖像 Tag", _tagFilter));
        right.Children.Add(FilterRow("視圖 Tag", _viewTagFilter));
        var flags = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        flags.Children.Add(_inferred);
        flags.Children.Add(_ok);
        flags.Children.Add(_ng);
        flags.Children.Add(new TextBlock { Text = "預測類別", Foreground = Phase14Ui.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        _classFilterMenu.Items.Add(_classFilterRoot);
        flags.Children.Add(_classFilterMenu);
        right.Children.Add(flags);
        right.Children.Add(FilterRow("最小／最大得分", _minScore, _maxScore));
        right.Children.Add(FilterRow("最小／最大面積", _minArea, _maxArea));
        right.Children.Add(FilterRow("最小／最大檢出數", _minCount, _maxCount));
        right.Children.Add(Phase14Ui.Label("結果統計"));
        _stats.Background = Phase14Ui.Panel;
        _stats.Foreground = Phase14Ui.Text;
        right.Children.Add(_stats);
        var matrixFlags = new WrapPanel { Margin = new Thickness(0, 8, 0, 6) };
        matrixFlags.Children.Add(new TextBlock { Text = "預測混淆矩陣（僅預測軸）", Foreground = Phase14Ui.Text, Margin = new Thickness(0, 0, 8, 0) });
        matrixFlags.Children.Add(_regionLevel);
        matrixFlags.Children.Add(_probability);
        matrixFlags.Children.Add(Phase14Ui.Btn("重算矩陣", (_, _) => Refresh()));
        right.Children.Add(matrixFlags);
        _matrix.Background = Phase14Ui.Panel;
        _matrix.Foreground = Phase14Ui.Text;
        right.Children.Add(_matrix);
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);
        root.Children.Add(grid);
        Content = root;

        Loaded += (_, _) =>
        {
            LoadModules();
            Refresh();
        };
    }

    private static DockPanel FilterRow(string label, params TextBox[] boxes)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        row.Children.Add(new TextBlock { Text = label, Width = 110, Foreground = Phase14Ui.Muted, VerticalAlignment = VerticalAlignment.Center });
        foreach (var box in boxes)
        {
            box.Margin = new Thickness(0, 0, 6, 0);
            row.Children.Add(box);
        }
        return row;
    }

    private OpenProjectState Project => _session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");

    private void LoadModules()
    {
        _moduleBox.Items.Clear();
        foreach (var node in Project.Flow.Nodes.Where(n =>
                     n.TypeId is not ToolRegistry.InputTypeId and not ToolRegistry.ViewConverterTypeId))
            _moduleBox.Items.Add($"{node.DisplayName}|{node.Id}");
        if (_moduleBox.Items.Count > 0)
            _moduleBox.SelectedIndex = 0;
    }

    private FactoryFilterQuery CurrentQuery()
    {
        var q = new FactoryFilterQuery
        {
            NameContains = _nameFilter.Text,
            Inferred = _inferred.IsChecked == true ? true : null,
            PredictedOk = _ok.IsChecked == true ? true : null,
            PredictedNg = _ng.IsChecked == true ? true : null,
            PredictedClass = string.IsNullOrWhiteSpace(_selectedPredictedClass) ? null : _selectedPredictedClass
        };
        if (!string.IsNullOrWhiteSpace(_tagFilter.Text))
            q.ImageTagIds.AddRange(_tagFilter.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (!string.IsNullOrWhiteSpace(_viewTagFilter.Text))
            q.ViewTagIds.AddRange(_viewTagFilter.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (double.TryParse(_minScore.Text, out var minScore)) q.MinScore = minScore;
        if (double.TryParse(_maxScore.Text, out var maxScore)) q.MaxScore = maxScore;
        if (double.TryParse(_minArea.Text, out var minArea)) q.MinArea = minArea;
        if (double.TryParse(_maxArea.Text, out var maxArea)) q.MaxArea = maxArea;
        if (int.TryParse(_minCount.Text, out var minCount)) q.MinDetectCount = minCount;
        if (int.TryParse(_maxCount.Text, out var maxCount)) q.MaxDetectCount = maxCount;
        return q;
    }

    private void Refresh()
    {
        var catalog = _session.Factory.LoadCatalog(Project.RootPath);
        var results = _session.Factory.LoadResults(Project.RootPath);
        var query = CurrentQuery();
        var filtered = FactoryFilterEngine.Apply(catalog.Images, query);
        _list.Items.Clear();
        foreach (var image in filtered)
        {
            _list.Items.Add(new ListBoxItem
            {
                Content = $"{image.FileName}  {(image.Inferred ? (image.PredictedOk ? "OK" : "NG") : "未推理")}  {image.PredictedClass}  得分 {image.MaxScore:0.###}  面積 {image.TotalArea:0.#}  檢出 {image.DetectCount}",
                Tag = image.Id,
                Foreground = Phase14Ui.Text
            });
        }

        RebuildClassFilterMenu(results);

        var node = SelectedNode();
        var typeId = node?.TypeId ?? "segment";
        var items = results.Results
            .Where(r => string.IsNullOrWhiteSpace(_selectedClassModuleId) ? node is null || r.NodeId == node.Id : r.NodeId == _selectedClassModuleId)
            .SelectMany(r => r.Items);
        var stats = FactoryStatisticsEngine.Build(typeId, items);
        _stats.Text = stats.Count == 0
            ? "尚無統計資料。"
            : string.Join(Environment.NewLine, stats.Select(s => $"{s.Dimension} / {s.Key}  數量 {s.Count}  最小 {s.Min:0.###}  最大 {s.Max:0.###}  平均 {s.Mean:0.###}"));

        var matrix = FactoryConfusionEngine.Build(catalog.Images, results.Results, query, _regionLevel.IsChecked == true, _probability.IsChecked == true);
        _matrix.Text = matrix.PredictedLabels.Count == 0
            ? "尚無預測資料。"
            : string.Join("    ", matrix.PredictedLabels.Zip(matrix.Values, (l, v) => $"{l}: {v:0.###}")) + $"    合計 {matrix.Total}";
        _status.Text = $"工廠模式影像 {catalog.Images.Count} 張，篩選後 {filtered.Count} 張。此模式只做驗證，禁止標注。右鍵可把問題影像加回常規模式 Input。";
    }

    /// <summary>預測類別二級選單：第一級為模組，第二級為該模組的預測類別。</summary>
    private void RebuildClassFilterMenu(FactoryResultDocument results)
    {
        _classFilterRoot.Items.Clear();
        var all = new MenuItem { Header = "全部" };
        all.Click += (_, _) =>
        {
            _selectedPredictedClass = "";
            _selectedClassModuleId = "";
            _classFilterRoot.Header = "預測類別：全部";
            Refresh();
        };
        _classFilterRoot.Items.Add(all);

        foreach (var node in Project.Flow.Nodes.Where(n =>
                     n.TypeId is not ToolRegistry.InputTypeId and not ToolRegistry.ViewConverterTypeId))
        {
            var moduleItem = new MenuItem { Header = node.DisplayName };
            var classes = results.Results
                .Where(r => string.Equals(r.NodeId, node.Id, StringComparison.OrdinalIgnoreCase))
                .SelectMany(r => r.Items.Select(i => i.ClassName).Append(r.PredictedClass))
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c)
                .ToList();
            if (classes.Count == 0)
            {
                moduleItem.Items.Add(new MenuItem { Header = "（尚無預測類別）", IsEnabled = false });
            }
            else
            {
                foreach (var className in classes)
                {
                    var capturedNode = node;
                    var capturedClass = className;
                    var classItem = new MenuItem { Header = capturedClass };
                    classItem.Click += (_, _) =>
                    {
                        _selectedPredictedClass = capturedClass;
                        _selectedClassModuleId = capturedNode.Id;
                        _classFilterRoot.Header = $"預測類別：{capturedNode.DisplayName}／{capturedClass}";
                        Refresh();
                    };
                    moduleItem.Items.Add(classItem);
                }
            }

            _classFilterRoot.Items.Add(moduleItem);
        }
    }

    private FlowNodeRecord? SelectedNode()
    {
        if (_moduleBox.SelectedItem is not string text) return null;
        var id = text.Split('|').Last();
        return FlowGraph.FindNode(Project.Flow, id);
    }

    private List<string> SelectedIds() =>
        _list.SelectedItems.OfType<ListBoxItem>().Select(i => i.Tag as string).Where(id => !string.IsNullOrWhiteSpace(id)).Cast<string>().ToList();

    private IEnumerable<string>? AskTags()
    {
        var tags = _session.Tags.List(Project.Tags, TagKind.Image);
        if (tags.Count == 0) return null;
        var input = new TextInputDialog("整批圖像 Tag", "請輸入要套用的 Tag 名稱，多個以逗號分隔（可空白）：", "") { Owner = this };
        if (input.ShowDialog() != true || string.IsNullOrWhiteSpace(input.Value))
            return null;
        var names = input.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return tags.Where(t => names.Any(n => string.Equals(n, t.Name, StringComparison.OrdinalIgnoreCase) || string.Equals(n, t.Id, StringComparison.OrdinalIgnoreCase)))
            .Select(t => t.Id)
            .ToList();
    }

    private bool AskInferNow()
    {
        var dlg = new ConfirmDialog("匯入後推理", "是否立即推理？選「是」立即推理，選「否」稍後再推理。", null) { Owner = this };
        return dlg.ShowDialog() == true;
    }

    private void ImportLocal()
    {
        var dlg = new OpenFileDialog { Title = "從本機挑選工廠模式影像", Multiselect = true, Filter = "影像|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff" };
        if (dlg.ShowDialog(this) != true) return;
        var tags = AskTags();
        var imported = _session.Factory.ImportLocalFiles(Project, dlg.FileNames, tags);
        Refresh();
        if (imported.Count > 0 && AskInferNow())
            Infer(FactoryInferScope.Global, imported.Select(i => i.Id).ToList());
    }

    private void ImportRegular()
    {
        var images = Project.Catalog.Images;
        if (images.Count == 0)
        {
            Phase14Ui.Info(this, "從常規 Input 挑選", "常規模式 Input 目前沒有影像。", true);
            return;
        }

        var picker = Phase14Ui.Shell("從常規模式 Input 挑選（可多選／全選）", 520, 480);
        picker.Owner = this;
        var list = new ListBox { SelectionMode = SelectionMode.Extended, Margin = new Thickness(12) };
        foreach (var image in images)
            list.Items.Add(new ListBoxItem { Content = image.FileName, Tag = image.Id });
        var buttons = new WrapPanel { Margin = new Thickness(12, 0, 12, 12) };
        bool accepted = false;
        buttons.Children.Add(Phase14Ui.Btn("全選", (_, _) => list.SelectAll()));
        buttons.Children.Add(Phase14Ui.Btn("確定", (_, _) => { accepted = true; picker.Close(); }));
        buttons.Children.Add(Phase14Ui.Btn("取消", (_, _) => picker.Close()));
        var dock = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        dock.Children.Add(buttons);
        dock.Children.Add(list);
        picker.Content = dock;
        picker.ShowDialog();
        if (!accepted) return;
        var ids = list.SelectedItems.OfType<ListBoxItem>().Select(i => (string)i.Tag!).ToList();
        if (ids.Count == 0) return;
        var tags = AskTags();
        var imported = _session.Factory.ImportFromRegularInput(Project, ids, tags);
        Refresh();
        if (imported.Count > 0 && AskInferNow())
            Infer(FactoryInferScope.Global, imported.Select(i => i.Id).ToList());
    }

    private void BatchTags()
    {
        var ids = SelectedIds();
        if (ids.Count == 0)
        {
            Phase14Ui.Info(this, "整批設定 Tag", "請先選取工廠模式影像。", true);
            return;
        }
        var tags = AskTags();
        if (tags is null) return;
        _session.Factory.ApplyBatchTags(Project.RootPath, ids, tags);
        Refresh();
    }

    private void Infer(FactoryInferScope scope, List<string>? onlyIds = null)
    {
        try
        {
            var node = SelectedNode();
            var nodes = FactoryModeService.ResolveInferNodes(Project.Flow, scope, node?.Id);
            var catalog = _session.Factory.LoadCatalog(Project.RootPath);
            var targets = onlyIds is null
                ? catalog.Images
                : catalog.Images.Where(i => onlyIds.Contains(i.Id)).ToList();
            int ok = 0, fail = 0;
            foreach (var image in targets)
            {
                foreach (var module in nodes)
                {
                    var mapped = InferOne(image, module);
                    _session.Factory.SaveImageResult(Project.RootPath, mapped);
                    if (mapped.Success) ok++;
                    else fail++;
                }
            }

            Refresh();
            Phase14Ui.Info(this, scope == FactoryInferScope.Global ? "全域推理" : "分支推理",
                $"完成：成功 {ok}、失敗 {fail}。失敗通常是尚未訓練或原生引擎未就緒，不會假裝成功。");
        }
        catch (Exception ex)
        {
            Phase14Ui.Info(this, "工廠推理", ex.Message, true);
        }
    }

    private FactoryImageResult InferOne(FactoryImageRecord image, FlowNodeRecord node)
    {
        var path = System.IO.Path.Combine(Project.RootPath, image.RelativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
        if (!File.Exists(path))
            return new FactoryImageResult { ImageId = image.Id, NodeId = node.Id, TypeId = node.TypeId, Success = false, Message = "工廠影像缺檔。" };
        var bytes = File.ReadAllBytes(path);
        int w = Math.Max(1, image.Width);
        int h = Math.Max(1, image.Height);
        NativeCallResult infer = node.TypeId switch
        {
            "segment" => _session.Training.InferImage(Project, node.Id, image.Id, bytes, w, h, 3, new SegmentationInferConfig()),
            "detection" => _session.DetectionTraining.InferImage(Project, node.Id, image.Id, bytes, w, h, 3, new DetectionInferConfig()),
            "classify" => _session.ClassificationTraining.InferImage(Project, node.Id, image.Id, bytes, w, h, 3, new ClassificationInferConfig()),
            "location" or "assembly-check" => _session.LocationTraining.Infer(Project.RootPath, node.Id, new LocationTrainConfig(), new LocationInferConfig(), bytes, w, h, 3),
            "ocr" => _session.OcrTraining.Infer(Project.RootPath, node.Id, new OcrTrainConfig(), new OcrInferConfig(), bytes, w, h, 3),
            "unsuper-segment" => _session.UnsuperSegTraining.InferImage(Project, node.Id, image.Id, bytes, w, h, 3, new UnsupervisedSegInferConfig()),
            "unsuper-classify" => _session.UnsuperClsTraining.InferImage(Project, node.Id, image.Id, bytes, w, h, 3, new UnsupervisedClsInferConfig()),
            "vlm-detection" => InferVlm(image, node, bytes, w, h),
            _ => new NativeCallResult { Success = false, Message = $"模組 {node.DisplayName} 目前無法在工廠模式推理。" }
        };
        return FactoryResultMapper.FromInference(_session, Project, node, image.Id, infer);
    }

    private NativeCallResult InferVlm(FactoryImageRecord image, FlowNodeRecord node, byte[] bytes, int w, int h)
    {
        var palette = _session.VlmDetections.LoadOrCreate(Project, node.Id).Palette;
        var infer = new VlmInferConfig { Backend = VlmBackendKind.LocalLibTorchAdapter };
        var raw = _session.VlmTraining.InferLocalRaw(Project, node.Id, bytes, w, h, 3, palette, infer);
        if (raw.Success)
        {
            _session.VlmTraining.SavePrediction(Project.RootPath, node.Id, new VzAiStudio.Core.VlmDetection.VlmPredictionCache
            {
                ImageId = image.Id,
                Width = w,
                Height = h,
                Backend = "local-libtorch-adapter",
                RawBoxes = string.IsNullOrWhiteSpace(raw.Json)
                    ? []
                    : System.Text.Json.JsonSerializer.Deserialize<List<VzAiStudio.Core.VlmDetection.VlmBox>>(raw.Json) ?? []
            });
        }

        return raw;
    }

    private void OnListRightClick(object sender, MouseButtonEventArgs e)
    {
        if (_list.SelectedItem is not ListBoxItem item || item.Tag is not string id)
            return;
        var menu = new ContextMenu();
        var add = new MenuItem { Header = "加入常規模式" };
        add.Click += (_, _) =>
        {
            try
            {
                var added = _session.Factory.AddBackToRegularInput(Project, id, _session.Imports);
                Phase14Ui.Info(this, "加入常規模式", $"已把問題影像加回常規模式 Input：{added.FileName}");
            }
            catch (Exception ex)
            {
                Phase14Ui.Info(this, "加入常規模式", ex.Message, true);
            }
        };
        menu.Items.Add(add);
        menu.IsOpen = true;
    }
}
