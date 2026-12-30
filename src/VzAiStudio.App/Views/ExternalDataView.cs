using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using VzAiStudio.App.Services;
using VzAiStudio.Core.ExternalData;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Runtime;

namespace VzAiStudio.App.Views;

/// <summary>內嵌在主視窗的「公開資料」頁：評估模式、匯入、混入、預訓練與各模型授權狀態。</summary>
public sealed class ExternalDataView : UserControl
{
    private const string Title = "公開資料";
    private static readonly Brush Warn = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x5E));
    private readonly StudioSession _session;
    private readonly OpenProjectState _project;
    private readonly List<FlowNodeRecord> _nodes;

    private readonly CheckBox _evalMode = Check("評估／實驗模式（允許使用 NC、需付費授權或授權不明的資料）");
    private readonly ComboBox _node = new() { MinWidth = 240, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBox _path = new();
    private readonly ComboBox _format = Combo("自動判斷", "YOLO-seg", "COCO", "遮罩資料夾（images＋masks）");
    private readonly TextBlock _dsInfo = Muted("選擇資料集資料夾後按「讀取」。支援 YOLO-seg 多邊形與 COCO 多邊形／RLE。");
    private readonly StackPanel _form = new() { Visibility = Visibility.Collapsed };
    private readonly TextBox _name = new(), _url = new(), _version = new(), _license = new(), _licenseUrl = new();
    private readonly ComboBox _tier = Combo(DataLicense.SelectableTiers.Select(DataLicense.DisplayName).ToArray());
    private readonly TextBlock _tierWarn = new() { Foreground = Warn, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) };
    private readonly StackPanel _classes = new();
    private readonly List<(string Cls, CheckBox Use, ComboBox Target)> _rows = [];
    private readonly ComboBox _empty = Combo("略過（不匯入）", "當成 OK 圖匯入");
    private readonly CheckBox _skipExcluded = Check("含有未勾選類別的影像整張略過");
    private readonly CheckBox _gray = Check("彩色影像轉成灰階");
    private readonly ComboBox _split = Combo("混入時只放訓練集；空工程沿用原劃分", "一律沿用資料集原劃分", "不加入劃分");
    private readonly TextBox _max = new() { Text = "0" };

    private readonly TextBlock _mixInfo = Muted("");
    private readonly TextBox _ratio = new(), _weight = new(), _seed = new();
    private readonly CheckBox _ownOnly = Check("訓練中的驗證只用自家影像");
    private readonly TextBlock _bySource = Muted("");
    private readonly TextBox _preName = new();
    private readonly StackPanel _models = new();
    private readonly TextBlock _status = Lbl("");
    private readonly StackPanel _body = new() { Margin = new Thickness(16), MaxWidth = 980, HorizontalAlignment = HorizontalAlignment.Left };

    private ExternalDataset? _ds;
    private VzTrainingDataSource? _src;

    public event Action<string?>? RequestBack;
    public event Action<string, ExternalImportResult>? Imported;
    public bool Busy { get; private set; }
    private bool _cancellable;
    /// <summary>頁面被切走時停止背景作業，避免繼續改動圖庫。</summary>
    public void Abandon() { if (Busy && _cancellable) LongOperationHub.Shared.RequestStop(); }

    public ExternalDataView(StudioSession session, OpenProjectState project, string? nodeId)
    {
        _session = session; _project = project;
        _nodes = project.Flow.Nodes.Where(n => n.TypeId == "segment").ToList();
        SetResourceReference(BackgroundProperty, "BgDeepBrush");
        SetResourceReference(ForegroundProperty, "TextPrimaryBrush");

        var top = new DockPanel { Margin = new Thickness(16, 10, 16, 0) };
        var back = Btn("返回", () => { if (!Busy) RequestBack?.Invoke(NodeId); });
        DockPanel.SetDock(back, Dock.Left);
        top.Children.Add(back);
        top.Children.Add(new TextBlock { Text = "公開資料、預訓練與授權", FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

        _evalMode.Click += (_, _) => Run(ToggleEvalMode);
        Card("一、授權模式", _evalMode, Muted("關閉時（預設）只能匯入與訓練可商用的資料。開啟後可用受限資料做實驗，但訓練出的模型一律標示「僅評估」，無法正式匯出。此設定只對本工程有效。"));

        foreach (var n in _nodes) _node.Items.Add($"{n.DisplayName}（{n.Id}）");
        if (_nodes.Count == 0) Card("分割節點", Lbl("本工程沒有分割節點。匯入、混入與預訓練只支援分割模組；其他模組仍可在上方開關評估／實驗模式。"));
        else
        {
            var pathRow = new DockPanel();
            var browse = Btn("選資料夾…", () => { var d = new OpenFolderDialog { Title = "選擇公開資料集資料夾" }; if (d.ShowDialog(Owner) == true) { _path.Text = d.FolderName; _ = LoadAsync(); } });
            var file = Btn("選標註檔…", () => { var d = new OpenFileDialog { Title = "選擇 data.yaml 或 COCO JSON", Filter = "標註設定 (*.yaml;*.yml;*.json)|*.yaml;*.yml;*.json" }; if (d.ShowDialog(Owner) == true) { _path.Text = d.FileName; _ = LoadAsync(); } });
            var read = Btn("讀取", () => _ = LoadAsync());
            foreach (var b in new[] { read, file, browse }) { DockPanel.SetDock(b, Dock.Right); pathRow.Children.Add(b); }
            pathRow.Children.Add(_path);

            _tier.SelectionChanged += (_, _) => ShowTierWarning();
            _license.LostFocus += (_, _) => { if (_tier.IsEnabled && DataLicense.Guess(_license.Text) is var g && (DataLicense.LooksNonCommercial(_license.Text) || !string.IsNullOrWhiteSpace(_license.Text) && (_src?.License ?? "") != _license.Text)) SetTier(g); ShowTierWarning(); };
            _skipExcluded.ToolTip = "例如只想學刮傷，又不想讓凹痕被當成正常背景時勾選。未勾選類別若是正常零件（如整支螺絲），請不要勾。";
            _form.Children.Add(Field("資料集名稱", _name));
            _form.Children.Add(Field("來源網址", _url));
            _form.Children.Add(Field("版本", _version));
            _form.Children.Add(Field("授權名稱", _license));
            _form.Children.Add(Field("授權條款網址", _licenseUrl));
            _form.Children.Add(Field("授權等級", _tier));
            _form.Children.Add(_tierWarn);
            _form.Children.Add(Lbl("類別對照：勾選要匯入的類別，右側選擇或輸入工程內的類別名稱。多個來源類別填同一個名稱就會合併。"));
            _form.Children.Add(Row(Btn("全選", () => _rows.ForEach(r => r.Use.IsChecked = true)), Btn("全不選", () => _rows.ForEach(r => r.Use.IsChecked = false)),
                Btn("勾選的都合併成第一個工程類別", MergeAll)));
            _form.Children.Add(_classes);
            _form.Children.Add(Field("沒有對應標註的影像", _empty));
            _form.Children.Add(_skipExcluded);
            _form.Children.Add(_gray);
            _form.Children.Add(Field("資料劃分", _split));
            _form.Children.Add(Field("最多匯入張數（0＝全部）", _max));
            _form.Children.Add(Row(Btn("開始匯入", () => _ = ImportAsync(), true)));
            Card("二、匯入公開分割資料", Field("分割節點", _node), pathRow, Field("格式", _format), _dsInfo, _form);

            Card("三、混入訓練", _mixInfo,
                Field("公開／自家比例上限", _ratio), Field("公開樣本權重（0～5）", _weight), Field("抽樣種子", _seed), _ownOnly,
                Muted("比例上限留空＝不限；填 0.5 代表自家 100 個樣本時最多混入 50 個公開樣本；填 0 不混入。權重大於 1 會重複抽樣，等同提高公開樣本在訓練中的比重。"),
                Row(Btn("儲存混入設定", () => Run(SaveMix), true), Btn("把測試集裡的公開影像移到訓練集", () => Run(MoveToTrain))),
                Lbl("依來源分開的最近一次評估："), _bySource);

            _preName.Text = project.Document.Name + "-預訓練";
            Card("四、存成預訓練模型", Muted("把此節點目前的模型另存一份，附帶結構設定與來源授權。之後在別的工程訓練時，於「預訓練權重微調」選這個 .pt 檔即可微調。請整個資料夾一起保留。"),
                Field("名稱", _preName), Row(Btn("選擇存放位置並儲存…", () => _ = PublishAsync())));
            _node.SelectionChanged += (_, _) => Run(() => { RefreshNode(); if (_ds is not null) BuildRows(); });
        }
        Card("各模組模型的訓練資料來源", _models);

        _status.Margin = new Thickness(16, 6, 16, 6);
        var root = new DockPanel();
        DockPanel.SetDock(top, Dock.Top); DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(top); root.Children.Add(_status);
        root.Children.Add(new ScrollViewer { Content = _body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;

        _body.MinWidth = 700;
        Run(() =>
        {
            _evalMode.IsChecked = ExternalDataRegistry.Load(_project.RootPath).EvaluationMode;
            if (_nodes.Count > 0) _node.SelectedIndex = Math.Max(0, _nodes.FindIndex(n => n.Id == nodeId));
            else RefreshModels();
        });
    }

    public string? NodeId => _node.SelectedIndex >= 0 ? _nodes[_node.SelectedIndex].Id : null;
    private Window? Owner => Window.GetWindow(this);
    private bool Ask(string t, string m, string? must = null) => new ConfirmDialog(t, m, must) { Owner = Owner }.ShowDialog() == true;
    private void Tell(string m, bool err = false) { _status.Text = m.Split('\n')[0]; var w = Owner ?? Application.Current.MainWindow; if (w is { IsLoaded: true }) new NoticeDialog(Title, m, err) { Owner = w }.ShowDialog(); }
    private void Run(Action a) { try { a(); } catch (Exception ex) { _session.Logs.Error(Title, ex.Message, ex); Tell(ex.Message, true); } }

    private void ToggleEvalMode()
    {
        bool on = _evalMode.IsChecked == true;
        if (on && !Ask("開啟評估／實驗模式", "開啟後，本工程可以匯入並訓練不可商用的資料。\n\n用這些資料訓練或微調出來的模型都會標示「僅評估」，不能正式匯出，也不得交給客戶。\n建議另開一個實驗專用工程，不要和出貨用工程混在一起。確定開啟？"))
        { _evalMode.IsChecked = false; return; }
        ExternalDataRegistry.SetEvaluationMode(_project.RootPath, on);
        _session.Logs.Info($"評估／實驗模式：{(on ? "開啟" : "關閉")}");
        _status.Text = on ? "已開啟評估／實驗模式。" : "已關閉評估／實驗模式。已訓練的受限模型仍維持僅評估。";
        ShowTierWarning();
    }

    private async Task RunBackgroundAsync(string name, string start, Func<LongOperationHub, CancellationToken, Task<(string Outcome, string Message)>> work, bool quiet = false)
    {
        var hub = LongOperationHub.Shared;
        _cancellable = name != "儲存預訓練模型";
        if (Busy || !hub.TryBegin(name, start, out var token)) { Tell("已有長時間作業執行中，請等待完成或先按「停止」。"); return; }
        Busy = true; _body.IsEnabled = false; _status.Text = start;
        string outcome = "完成", msg;
        try { (outcome, msg) = await work(hub, token); _session.Logs.Info(msg); }
        catch (OperationCanceledException) { outcome = "已停止"; msg = name + "已停止。"; }
        catch (Exception ex) { outcome = "失敗"; msg = ex.Message; _session.Logs.Error(Title, ex.Message, ex); }
        hub.Finish(outcome, msg);
        Busy = false; _body.IsEnabled = true;
        _status.Text = msg;
        if (!quiet || outcome == "失敗") Tell(msg, outcome == "失敗");
    }

    private Task LoadAsync()
    {
        var path = _path.Text.Trim().Trim('"');
        var fmt = (ExternalDatasetFormat)Math.Max(0, _format.SelectedIndex);
        _ds = null; _form.Visibility = Visibility.Collapsed;
        return RunBackgroundAsync("讀取公開資料", "正在讀取資料集…", async (_, t) =>
        {
            var ds = await Task.Run(() => ExternalDatasetReader.Read(path, fmt, t), t);
            _ds = ds; _src = ExternalDatasetImporter.SuggestSource(ds);
            _name.Text = _src.Name; _url.Text = _src.Url; _version.Text = _src.Version; _license.Text = _src.License; _licenseUrl.Text = _src.LicenseUrl;
            // 描述檔已宣告受限時鎖住授權欄位。
            bool locked = ds.Descriptor is not null && DataLicense.IsRestricted(_src);
            _tier.IsEnabled = !locked; _license.IsReadOnly = locked;
            SetTier(_src.LicenseTier);
            var splits = string.Join("、", ds.Images.GroupBy(i => i.Split).Select(g => $"{(g.Key.Length == 0 ? "未劃分" : g.Key)} {g.Count()}"));
            _dsInfo.Text = $"{ds.Format}：{ds.Images.Count} 張影像（{splits}），{ds.Classes.Count} 個類別。" +
                (string.IsNullOrEmpty(_src.Note) ? "" : "\n" + _src.Note) + (ds.Warnings.Count > 0 ? "\n注意：" + string.Join(" ", ds.Warnings.Take(5)) : "");
            BuildRows();
            _form.Visibility = Visibility.Visible;
            return ("完成", $"已讀取 {ds.Images.Count} 張影像。");
        }, quiet: true);
    }

    private List<string> Existing() => _session.Segmentations.PeekOrDefault(_project.RootPath, NodeId!).Palette.Classes.Select(c => c.Name).ToList();

    private void BuildRows()
    {
        _classes.Children.Clear(); _rows.Clear();
        var existing = Existing();
        var map = ExternalDatasetImporter.SuggestMapping(_ds!, existing);
        var counts = _ds!.ShapeCounts();
        for (int i = 0; i < _ds.Classes.Count; i++)
        {
            var c = _ds.Classes[i];
            var use = Check($"{c}（{counts[i]}）→");
            use.IsChecked = !string.IsNullOrWhiteSpace(map[c]); use.Width = 240;
            var target = new ComboBox { IsEditable = true, Width = 220, ItemsSource = existing, Text = map[c], Margin = new Thickness(0, 2, 0, 2) };
            target.IsEnabled = use.IsChecked == true;
            use.Checked += (_, _) => { target.IsEnabled = true; if (string.IsNullOrWhiteSpace(target.Text)) target.Text = c; };
            use.Unchecked += (_, _) => target.IsEnabled = false;
            _classes.Children.Add(Row(use, target));
            _rows.Add((c, use, target));
        }
    }

    private void MergeAll()
    {
        var first = Existing().FirstOrDefault() ?? "缺陷";
        foreach (var r in _rows.Where(r => r.Use.IsChecked == true)) { r.Target.SelectedItem = null; r.Target.Text = first; }
    }

    private string Tier => DataLicense.SelectableTiers[Math.Max(0, _tier.SelectedIndex)];
    private void SetTier(string t) { _tier.SelectedIndex = Math.Max(0, DataLicense.SelectableTiers.ToList().IndexOf(t)); ShowTierWarning(); }
    private void ShowTierWarning()
    {
        var eff = DataLicense.Resolve(Tier, _license.Text);
        _tierWarn.Text = !DataLicense.IsRestricted(eff) ? "" : $"「{DataLicense.DisplayName(eff)}」：" + (_evalMode.IsChecked == true ? "匯入後訓練出的模型只能評估。" : "需先開啟上方的評估／實驗模式才能匯入。");
        _tierWarn.Visibility = _tierWarn.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ImportAsync()
    {
        if (_ds is null || _src is null || NodeId is not { } node) return;
        if (!int.TryParse(_max.Text.Trim(), out int max) || max < 0) { Tell("最多匯入張數請填 0 或正整數。", true); return; }
        var src = _src.Clone();
        src.Name = _name.Text; src.Url = _url.Text.Trim(); src.Version = _version.Text.Trim(); src.License = _license.Text; src.LicenseUrl = _licenseUrl.Text.Trim(); src.LicenseTier = Tier;
        if (_ds.Descriptor is null) src.SourceId = _name.Text.Trim();
        var map = _rows.Where(r => r.Use.IsChecked == true).ToDictionary(r => r.Cls, r => r.Target.Text.Trim());
        if (map.Count == 0 || map.Values.Any(v => v.Length == 0)) { Tell("請至少勾選一個類別，並填好對應的工程類別名稱。", true); return; }
        try
        {
            var norm = ExternalDataRegistry.Normalize(src);
            DataLicense.RequireEvaluationMode([norm], ExternalDataRegistry.Load(_project.RootPath).EvaluationMode, "匯入");
            if (!DataLicense.IsRestricted(norm) && _ds.Descriptor is null && !Ask("確認授權", $"你把「{norm.Name}」標記為可商用（{(norm.License.Length == 0 ? "未填授權名稱" : norm.License)}）。\n請確認已讀過授權條款，資料與標註都允許商業使用。")) return;
            if (VzAiStudio.Core.Viewing.DynamicCropResolver.FindActive(_project, node) is not null &&
                !Ask("此節點使用動態裁切", "這個節點的上游有動態裁切，匯入的公開影像會先經過上游模型裁切。若公開影像本身已是裁切好的小圖，請改匯入到沒有動態裁切的節點。仍要繼續？")) return;
        }
        catch (Exception ex) { Tell(ex.Message, true); return; }
        var ds = _ds;
        var opt = new ExternalImportOptions
        {
            Source = src, ClassMap = map, MaxImages = max, ApplyScopeChange = false,
            EmptyImages = _empty.SelectedIndex == 1 ? EmptyImagePolicy.AsOk : EmptyImagePolicy.Skip,
            SkipImagesWithExcludedClasses = _skipExcluded.IsChecked == true, ConvertToGrayscale = _gray.IsChecked == true,
            SplitPolicy = _split.SelectedIndex switch { 1 => ExternalSplitPolicy.KeepSourceSplit, 2 => ExternalSplitPolicy.None, _ => ExternalSplitPolicy.TrainOnlyWhenMixing }
        };
        await RunBackgroundAsync("匯入公開資料", "正在匯入公開資料…", async (hub, t) =>
        {
            var r = await Task.Run(() => ExternalDatasetImporter.Import(_session, _project, node, ds, opt, (i, n, m) => hub.Report(m, i, n, $"{i}/{n}"), t));
            Imported?.Invoke(node, r);
            RefreshNode(); BuildRows();
            return (r.Cancelled ? "已停止" : "完成", r.Summary);
        });
    }

    private void RefreshNode()
    {
        var id = NodeId!;
        var look = new ExternalSourceLookup(_project);
        var imgs = FlowNodeImageScopes.ImagesFor(_project, id);
        var groups = imgs.Select(i => look.Find(i.Id)).Where(s => s is not null).GroupBy(s => s!.SourceId).Select(g => $"{DataLicense.Describe(g.First()!)}：{g.Count()} 張").ToList();
        int own = imgs.Count(i => look.Find(i.Id) is null);
        _mixInfo.Text = $"此節點影像：自家 {own} 張、公開 {imgs.Count - own} 張。" + (groups.Count > 0 ? "\n" + string.Join("\n", groups) : "") + (own == 0 ? "\n沒有自家影像時，比例與權重不會作用。" : "");
        var m = look.Registry.MixFor(id);
        _ratio.Text = m.MaxRatio?.ToString(CultureInfo.InvariantCulture) ?? "";
        _weight.Text = m.Weight.ToString(CultureInfo.InvariantCulture);
        _seed.Text = m.Seed.ToString(CultureInfo.InvariantCulture);
        _ownOnly.IsChecked = m.ValidateOnOwnOnly;
        _bySource.Text = SourceEvaluation.Describe(_session.Training.TryLoadEval(_project.RootPath, id)?.BySource);
        RefreshModels();
    }

    private void SaveMix()
    {
        double? ratio = null;
        if (_ratio.Text.Trim().Length > 0)
        {
            if (!double.TryParse(_ratio.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var r) || !(r >= 0 && r <= 100)) { Tell("比例上限請填 0～100 的數字，或留空。", true); return; }
            ratio = r;
        }
        if (!double.TryParse(_weight.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var w) || !(w >= 0 && w <= 5)) { Tell("權重請填 0～5 的數字。", true); return; }
        if (!int.TryParse(_seed.Text.Trim(), out var s)) { Tell("種子請填整數。", true); return; }
        var m = new ExternalMixSettings { MaxRatio = ratio, Weight = w, Seed = s, ValidateOnOwnOnly = _ownOnly.IsChecked == true };
        ExternalDataRegistry.SetMix(_project.RootPath, NodeId!, m);
        _status.Text = "已儲存混入設定，下次訓練生效：" + m.Describe();
    }

    private void MoveToTrain()
    {
        var id = NodeId!;
        var look = new ExternalSourceLookup(_project);
        var split = _session.Training.LoadSplitOrDefault(_project.RootPath, id);
        var move = split.TestImageIds.Where(i => look.Find(i) is not null).ToList();
        if (move.Count == 0) { Tell("測試集裡沒有公開資料。"); return; }
        if (move.Count == split.TestImageIds.Count || !split.TrainImageIds.Concat(split.TestImageIds).Any(i => look.Find(i) is null)) { Tell("劃分裡沒有自家影像，移動後就沒有測試集，已取消。"); return; }
        if (!Ask(Title, $"要把測試集中的 {move.Count} 張公開影像移到訓練集嗎？自家影像不動。")) return;
        split.TestImageIds.RemoveAll(i => look.Find(i) is not null);
        split.TrainImageIds.AddRange(move.Except(split.TrainImageIds).ToList());
        split.TrainCount = split.TrainImageIds.Count;
        _session.Training.SaveSplit(_project.RootPath, split);
        _status.Text = $"已把 {move.Count} 張公開影像移到訓練集。";
    }

    private async Task PublishAsync()
    {
        var id = NodeId!; var name = _preName.Text;
        if (!File.Exists(SegmentationTrainingService.WeightsPath(_project.RootPath, id))) { Tell("此分割節點尚未訓練出模型。", true); return; }
        var d = new OpenFolderDialog { Title = "選擇預訓練模型的存放位置" };
        if (d.ShowDialog(Owner) != true) return;
        await RunBackgroundAsync("儲存預訓練模型", "正在複製權重…", async (_, _) => ("完成", (await Task.Run(() => PretrainedModelPublisher.Publish(_project, id, d.FolderName, name))).Message));
    }

    private void RefreshModels()
    {
        _models.Children.Clear();
        var root = Path.Combine(_project.RootPath, StudioFormat.ModelsFolderName);
        foreach (var n in _project.Flow.Nodes)
        {
            var dir = Path.Combine(root, n.Id);
            if (!Directory.Exists(dir) || !Directory.EnumerateFiles(dir, "*.pt").Any()) continue;
            var p = TrainingProvenanceStore.TryLoad(dir);
            var t = Lbl($"■ {n.DisplayName}（{n.Id}）\n{TrainingProvenanceStore.Describe(p)}");
            t.Margin = new Thickness(0, 0, 0, 10);
            if (p?.EvaluationOnly == true) { t.Foreground = Warn; t.FontWeight = FontWeights.SemiBold; }
            _models.Children.Add(t);
        }
        if (_models.Children.Count == 0) _models.Children.Add(Muted("本工程還沒有訓練好的模型。"));
    }

    private void Card(string head, params UIElement[] items)
    {
        var s = new StackPanel();
        s.Children.Add(new TextBlock { Text = head, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8), Foreground = Phase14Ui.Accent });
        foreach (var i in items) s.Children.Add(i);
        _body.Children.Add(new Border { Background = Phase14Ui.Panel, CornerRadius = new CornerRadius(6), Padding = new Thickness(14), Margin = new Thickness(0, 0, 0, 12), Child = s });
    }
    private static Button Btn(string text, Action a, bool primary = false)
    {
        var b = new Button { Content = text, Margin = new Thickness(6, 3, 6, 3), Padding = new Thickness(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Left };
        b.SetResourceReference(StyleProperty, primary ? "PrimaryButtonStyle" : "SubtleButtonStyle");
        b.Click += (_, _) => a();
        return b;
    }
    private static TextBlock Lbl(string t) => new() { Text = t, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4), Foreground = Phase14Ui.Text };
    private static TextBlock Muted(string t) { var l = Lbl(t); l.Foreground = Phase14Ui.Muted; return l; }
    private static CheckBox Check(string t) => new() { Content = t, Margin = new Thickness(0, 4, 0, 4), VerticalAlignment = VerticalAlignment.Center, Foreground = Phase14Ui.Text };
    private static ComboBox Combo(params string[] items) => new() { ItemsSource = items, SelectedIndex = 0, MinWidth = 240, HorizontalAlignment = HorizontalAlignment.Left };
    private static WrapPanel Row(params UIElement[] items) { var w = new WrapPanel(); foreach (var i in items) w.Children.Add(i); return w; }
    private static Grid Field(string label, Control c)
    {
        var g = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(460) });
        var l = Lbl(label); l.Margin = new Thickness(0); l.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(c, 1); g.Children.Add(l); g.Children.Add(c);
        return g;
    }
}
