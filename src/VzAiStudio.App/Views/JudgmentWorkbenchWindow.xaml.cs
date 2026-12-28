using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Controls;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>
/// 第 11 階段綜合判定工作區：最終類別、條件 UI、圖形化編輯、C# 腳本與 AI Agent。
/// </summary>
public partial class JudgmentWorkbenchWindow : Window
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly IReadOnlyList<JudgmentWorkbenchImage> _images;
    private readonly int _imageIndex;
    private JudgmentDocument _document = null!;
    private JudgmentAiDraft? _draft;
    private JudgmentCondition? _selectedCondition;
    private bool _suppressMode;

    public JudgmentWorkbenchWindow(
        StudioSession session,
        string nodeId,
        IReadOnlyList<JudgmentWorkbenchImage> images,
        int imageIndex)
    {
        InitializeComponent();
        _session = session;
        _nodeId = nodeId;
        _images = images;
        _imageIndex = imageIndex;
        var project = session.ActiveProject ?? throw new InvalidOperationException("尚未開啟專案。");
        _document = session.Judgments.LoadOrCreate(project, nodeId);
        session.Logs.Info("開啟綜合判定工作區：節點 " + nodeId);
        TitleText.Text = "綜合判定 — " + (FlowGraph.FindNode(project.Flow, nodeId)?.DisplayName ?? nodeId);
        AgentModeText.Text = session.JudgmentAgent.DescribeCurrentMode();
        GraphEditor.DocumentChanged += OnGraphChanged;
        GraphEditor.RequestApplyCSharp += script =>
        {
            ScriptBox.Text = script;
            StatusText.Text = "已從圖形化編輯產生 C# 腳本草稿，請切換到腳本模式後再啟用。";
        };
        ReloadAll();
    }

    public JudgmentDocument Document => _document;
    public string? LastFinalClass { get; private set; }
    public string? LastFinalColor { get; private set; }

    private void ReloadAll()
    {
        _suppressMode = true;
        UiModeRadio.IsChecked = _document.Mode == JudgmentMode.UiConditions;
        ScriptModeRadio.IsChecked = _document.Mode == JudgmentMode.CSharpScript;
        _suppressMode = false;
        ReloadClasses();
        ReloadParticipants();
        ReloadRegisteredFunctions();
        ScriptBox.Text = _document.ScriptSource;
        GraphEditor.Bind(_document);
        ApplyModeVisibility();
    }

    private void ReloadClasses()
    {
        ClassList.Items.Clear();
        foreach (var cls in _document.Classes.OrderBy(c => c.Priority))
            ClassList.Items.Add(new ClassItem(cls));
        if (ClassList.Items.Count > 0)
            ClassList.SelectedIndex = 0;
    }

    private void ReloadParticipants()
    {
        ParticipantList.Items.Clear();
        foreach (var p in _document.Participants)
        {
            var box = new CheckBox
            {
                Content = p.DisplayName + (p.IsInputLocked ? "（輸入，固定參與）" : ""),
                IsChecked = p.Participates || p.IsInputLocked,
                IsEnabled = !p.IsInputLocked,
                Tag = p,
                Foreground = (Brush)FindResource("TextPrimaryBrush"),
                Margin = new Thickness(0, 2, 0, 2)
            };
            box.Checked += OnParticipantChanged;
            box.Unchecked += OnParticipantChanged;
            ParticipantList.Items.Add(box);
        }
    }

    private void ReloadRegisteredFunctions()
    {
        RegisteredFunctionBox.Items.Clear();
        foreach (var fn in _session.JudgmentFunctions.Registered(_session.JudgmentFunctions.LoadShared()))
            RegisteredFunctionBox.Items.Add(fn.Name);
        if (RegisteredFunctionBox.Items.Count > 0)
            RegisteredFunctionBox.SelectedIndex = 0;
    }

    private JudgmentClassRule? SelectedClass => (ClassList.SelectedItem as ClassItem)?.Rule;

    private void OnClassSelected(object sender, SelectionChangedEventArgs e) => ReloadConditions();

    private void ReloadConditions()
    {
        ConditionList.Items.Clear();
        var cls = SelectedClass;
        if (cls is null) return;
        foreach (var condition in cls.Conditions)
            ConditionList.Items.Add(new ConditionItem(condition));
        if (ConditionList.Items.Count > 0)
            ConditionList.SelectedIndex = 0;
        else
            BuildConditionEditor(null);
    }

    private void OnConditionSelected(object sender, SelectionChangedEventArgs e)
    {
        _selectedCondition = (ConditionList.SelectedItem as ConditionItem)?.Condition;
        BuildConditionEditor(_selectedCondition);
    }

    private void BuildConditionEditor(JudgmentCondition? condition)
    {
        ConditionEditor.Children.Clear();
        if (condition is null)
        {
            ConditionEditor.Children.Add(new TextBlock { Text = "請選擇或新增條件。條件內屬性預設為且（AND）。", Foreground = (Brush)FindResource("TextMutedBrush") });
            return;
        }

        AddLabel("1. 模組（已連入節點）");
        var moduleBox = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        foreach (var p in _document.Participants.Where(x => x.Participates || x.IsInputLocked))
            moduleBox.Items.Add(p);
        moduleBox.DisplayMemberPath = "DisplayName";
        moduleBox.SelectedItem = _document.Participants.FirstOrDefault(p => p.NodeId == condition.ModuleNodeId);
        moduleBox.SelectionChanged += (_, _) =>
        {
            if (moduleBox.SelectedItem is JudgmentParticipant p)
            {
                condition.ModuleNodeId = p.NodeId;
                condition.ModuleDisplayName = p.DisplayName;
                ReloadConditionsKeep(condition);
            }
        };
        ConditionEditor.Children.Add(moduleBox);

        AddLabel("2. 類別（依所選模組動態帶出）");
        var classBox = new ComboBox { IsEditable = true, Margin = new Thickness(0, 0, 0, 8), Text = condition.ClassName };
        foreach (var name in LoadClassNames(condition.ModuleNodeId))
            classBox.Items.Add(name);
        classBox.LostFocus += (_, _) => condition.ClassName = classBox.Text.Trim();
        ConditionEditor.Children.Add(classBox);

        AddLabel("存在／非");
        var existBox = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        existBox.Items.Add("存在");
        existBox.Items.Add("非");
        existBox.SelectedIndex = condition.IsNegated ? 1 : 0;
        existBox.SelectionChanged += (_, _) =>
        {
            bool negate = existBox.SelectedIndex == 1;
            condition.NegateModule = negate;
            condition.Existence = negate ? JudgmentExistence.NotExists : JudgmentExistence.Exists;
        };
        ConditionEditor.Children.Add(existBox);

        AddRange("3. 面積", condition.Area);
        AddRange("4. 長邊", condition.LongSide);
        AddRange("5. 短邊", condition.ShortSide);
        AddRange("6. 數量", condition.Count);
        AddRange("7. 角度", condition.Angle);
        AddRange("8. 分數", condition.Score);
        AddRange("9. 灰階（平均灰階）", condition.Gray);

        AddLabel("10. 位置（可畫多區，判斷落入／重疊）");
        var posEnable = new CheckBox { Content = "啟用位置條件", IsChecked = condition.PositionEnabled, Foreground = (Brush)FindResource("TextPrimaryBrush") };
        posEnable.Checked += (_, _) => condition.PositionEnabled = true;
        posEnable.Unchecked += (_, _) => condition.PositionEnabled = false;
        ConditionEditor.Children.Add(posEnable);
        var posMode = new ComboBox { Margin = new Thickness(0, 4, 0, 4) };
        posMode.Items.Add("落入");
        posMode.Items.Add("重疊");
        posMode.SelectedIndex = condition.PositionMode == JudgmentPositionMode.Overlap ? 1 : 0;
        posMode.SelectionChanged += (_, _) => condition.PositionMode = posMode.SelectedIndex == 1 ? JudgmentPositionMode.Overlap : JudgmentPositionMode.Inside;
        ConditionEditor.Children.Add(posMode);
        var drawPos = new Button { Content = $"繪製位置區域（目前 {condition.PositionRegions.Count} 區）", Style = (Style)FindResource("SubtleButtonStyle"), Margin = new Thickness(0, 0, 0, 8) };
        drawPos.Click += (_, _) => DrawRegions(condition, cluster: false);
        ConditionEditor.Children.Add(drawPos);

        AddLabel("11. 聚集度（兩點圓定義半徑）");
        var clusterEnable = new CheckBox { Content = "啟用聚集度", IsChecked = condition.ClusterEnabled, Foreground = (Brush)FindResource("TextPrimaryBrush") };
        clusterEnable.Checked += (_, _) => condition.ClusterEnabled = true;
        clusterEnable.Unchecked += (_, _) => condition.ClusterEnabled = false;
        ConditionEditor.Children.Add(clusterEnable);
        AddRange("聚集數量", condition.ClusterCount);
        var drawCluster = new Button { Content = "繪製兩點圓", Style = (Style)FindResource("SubtleButtonStyle"), Margin = new Thickness(0, 0, 0, 8) };
        drawCluster.Click += (_, _) => DrawRegions(condition, cluster: true);
        ConditionEditor.Children.Add(drawCluster);

        AddRange("12. 對比（區域對比度）", condition.Contrast);
        AddRange("13. 相對灰度", condition.RelativeGray);
        AddRange("14. 圓度（4π × 面積 / 周長²）", condition.Roundness);
    }

    private void ReloadConditionsKeep(JudgmentCondition condition)
    {
        ReloadConditions();
        foreach (ConditionItem item in ConditionList.Items)
        {
            if (item.Condition.Id == condition.Id)
            {
                ConditionList.SelectedItem = item;
                break;
            }
        }
    }

    private IEnumerable<string> LoadClassNames(string moduleNodeId)
    {
        var project = _session.ActiveProject;
        if (project is null || _images.Count == 0)
            return [];
        try
        {
            var image = _images[Math.Clamp(_imageIndex, 0, _images.Count - 1)];
            var sample = _session.Judgments.BuildSample(project, _document, image.ImageId, JudgmentBitmapHelper.ToJudgmentImage(image.GetBitmap()));
            return sample.Resolve(moduleNodeId)?.ClassNames ?? [];
        }
        catch
        {
            return [];
        }
    }

    private void DrawRegions(JudgmentCondition condition, bool cluster)
    {
        // 繪製位置／群聚範圍時才按需解碼全部影像，開啟綜合判定時不再一次載入整個圖庫。
        var images = _images.Select(i => (i.Name, i.GetBitmap())).ToList();
        var existing = cluster
            ? (condition.ClusterCircle is null ? [] : new List<JudgmentRegionShape> { condition.ClusterCircle })
            : condition.PositionRegions;
        var dlg = new JudgmentDrawDialog(existing, images, _imageIndex, cluster) { Owner = this };
        if (dlg.ShowDialog() != true)
            return;
        if (cluster)
        {
            condition.ClusterEnabled = true;
            condition.ClusterCircle = dlg.Regions.LastOrDefault();
        }
        else
        {
            condition.PositionEnabled = true;
            condition.PositionRegions = dlg.Regions.ToList();
        }

        BuildConditionEditor(condition);
    }

    private void AddLabel(string text) =>
        ConditionEditor.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 4) });

    private void AddRange(string label, JudgmentNumericRange range)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var enable = new CheckBox { Content = label, IsChecked = range.Enabled, Width = 180, Foreground = (Brush)FindResource("TextPrimaryBrush") };
        enable.Checked += (_, _) => range.Enabled = true;
        enable.Unchecked += (_, _) => range.Enabled = false;
        var op = new ComboBox { Width = 90, Margin = new Thickness(6, 0, 6, 0) };
        foreach (var name in new[] { "大於", "大於等於", "小於", "小於等於", "等於", "介於", "區間外" })
            op.Items.Add(name);
        op.SelectedIndex = (int)range.Op;
        op.SelectionChanged += (_, _) => range.Op = (JudgmentCompareOp)op.SelectedIndex;
        var min = new TextBox { Width = 70, Text = range.Min.ToString("0.###") };
        min.LostFocus += (_, _) => { if (double.TryParse(min.Text, out var v)) range.Min = v; };
        var max = new TextBox { Width = 70, Text = range.Max.ToString("0.###"), Margin = new Thickness(6, 0, 0, 0) };
        max.LostFocus += (_, _) => { if (double.TryParse(max.Text, out var v)) range.Max = v; };
        row.Children.Add(enable);
        row.Children.Add(op);
        row.Children.Add(min);
        row.Children.Add(max);
        ConditionEditor.Children.Add(row);
    }

    private void OnAddClass(object sender, RoutedEventArgs e)
    {
        var input = new TextInputDialog("新增最終類別", "請輸入類別名稱：", "新類別") { Owner = this };
        if (input.ShowDialog() != true) return;
        _document.Classes.Add(new JudgmentClassRule { Name = input.Value, Color = "#E67E22", Priority = _document.Classes.Count });
        JudgmentEvaluator.EnsureDefaults(_document);
        ReloadClasses();
        GraphEditor.SyncFromUi(_document);
    }

    private void OnDeleteClass(object sender, RoutedEventArgs e)
    {
        var cls = SelectedClass;
        if (cls is null || cls.IsFallback) return;
        _document.Classes.Remove(cls);
        JudgmentEvaluator.EnsureDefaults(_document);
        ReloadClasses();
        GraphEditor.SyncFromUi(_document);
    }

    private void OnRenameClass(object sender, RoutedEventArgs e)
    {
        var cls = SelectedClass;
        if (cls is null) return;
        var input = new TextInputDialog("重新命名類別", "請輸入新名稱：", cls.Name) { Owner = this };
        if (input.ShowDialog() != true) return;
        cls.Name = input.Value;
        ReloadClasses();
        GraphEditor.SyncFromUi(_document);
    }

    private void OnMoveClassUp(object sender, RoutedEventArgs e) => MoveClass(-1);
    private void OnMoveClassDown(object sender, RoutedEventArgs e) => MoveClass(1);

    private void MoveClass(int delta)
    {
        var cls = SelectedClass;
        if (cls is null) return;
        var graph = new GraphicalRuleEditor();
        graph.Bind(_document);
        graph.MoveClass(cls.Id, delta);
        ReloadClasses();
        GraphEditor.SyncFromUi(_document);
    }

    private void OnChangeColor(object sender, RoutedEventArgs e)
    {
        var cls = SelectedClass;
        if (cls is null) return;
        var input = new TextInputDialog("顯示色", "請輸入 #RRGGBB：", cls.Color) { Owner = this };
        if (input.ShowDialog() != true) return;
        cls.Color = input.Value;
        ReloadClasses();
    }

    private void OnAddCondition(object sender, RoutedEventArgs e)
    {
        var cls = SelectedClass;
        if (cls is null || cls.IsFallback) return;
        var module = _document.Participants.FirstOrDefault(p => !p.IsInputLocked) ?? _document.Participants.FirstOrDefault();
        cls.Conditions.Add(new JudgmentCondition
        {
            ModuleNodeId = module?.NodeId ?? "",
            ModuleDisplayName = module?.DisplayName ?? ""
        });
        ReloadConditions();
        GraphEditor.SyncFromUi(_document);
    }

    private void OnDeleteCondition(object sender, RoutedEventArgs e)
    {
        var cls = SelectedClass;
        if (cls is null || _selectedCondition is null) return;
        cls.Conditions.Remove(_selectedCondition);
        ReloadConditions();
        GraphEditor.SyncFromUi(_document);
    }

    private void OnToggleBetween(object sender, RoutedEventArgs e)
    {
        var cls = SelectedClass;
        if (cls is null) return;
        cls.BetweenConditions = cls.BetweenConditions == JudgmentLogic.And ? JudgmentLogic.Or : JudgmentLogic.And;
        StatusText.Text = cls.BetweenConditions == JudgmentLogic.And ? "條件之間改為且（AND）。" : "條件之間改為或（OR）。";
        GraphEditor.SyncFromUi(_document);
    }

    private void OnParticipantChanged(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { Tag: JudgmentParticipant p } box && !p.IsInputLocked)
            p.Participates = box.IsChecked == true;
        JudgmentEvaluator.EnsureInputParticipates(_document);
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        // XAML 初始化時 RadioButton 預設勾選就會觸發此事件，此時 _document 尚未載入，必須直接略過。
        if (_suppressMode || _document is null) return;
        _document.Mode = ScriptModeRadio.IsChecked == true ? JudgmentMode.CSharpScript : JudgmentMode.UiConditions;
        ApplyModeVisibility();
        StatusText.Text = _document.Mode == JudgmentMode.CSharpScript
            ? "已啟用 C# 腳本，條件 UI 不會同時執行。"
            : "已啟用條件 UI，C# 腳本不會同時執行。";
    }

    private void ApplyModeVisibility()
    {
        bool script = _document.Mode == JudgmentMode.CSharpScript;
        UiPanel.IsEnabled = !script;
        GraphEditor.IsEnabled = !script;
        ScriptBox.IsEnabled = script;
    }

    private void OnShowUiTab(object sender, RoutedEventArgs e)
    {
        UiPanel.Visibility = Visibility.Visible;
        GraphEditor.Visibility = Visibility.Collapsed;
        ScriptPanel.Visibility = Visibility.Collapsed;
        GraphEditor.SyncFromUi(_document);
    }

    private void OnShowGraphTab(object sender, RoutedEventArgs e)
    {
        UiPanel.Visibility = Visibility.Collapsed;
        GraphEditor.Visibility = Visibility.Visible;
        ScriptPanel.Visibility = Visibility.Collapsed;
        GraphEditor.SyncFromUi(_document);
    }

    private void OnShowScriptTab(object sender, RoutedEventArgs e)
    {
        UiPanel.Visibility = Visibility.Collapsed;
        GraphEditor.Visibility = Visibility.Collapsed;
        ScriptPanel.Visibility = Visibility.Visible;
        ReloadRegisteredFunctions();
    }

    private void OnGenerateScript(object sender, RoutedEventArgs e)
    {
        ScriptBox.Text = _session.Judgments.GenerateScriptFromUi(_document);
        StatusText.Text = "已從 UI 條件自動產生 C# 腳本。若要執行腳本，請切換到 C# 腳本模式。";
        OnShowScriptTab(sender, e);
    }

    private void OnEvaluate(object sender, RoutedEventArgs e)
    {
        var project = _session.ActiveProject;
        if (project is null || _images.Count == 0)
        {
            StatusText.Text = "沒有可判定的影像。";
            return;
        }

        _document.ScriptSource = ScriptBox.Text;
        var image = _images[Math.Clamp(_imageIndex, 0, _images.Count - 1)];
        var library = _session.JudgmentFunctions.LoadShared();
        var result = _session.Judgments.Evaluate(project, _document, image.ImageId, JudgmentBitmapHelper.ToJudgmentImage(image.GetBitmap()), library);
        _session.Logs.Info("執行綜合判定：節點 " + _nodeId + "，影像 " + image.ImageId + "，結果 " + result.FinalClass);
        LastFinalClass = result.FinalClass;
        LastFinalColor = result.FinalColor;
        StatusText.Text = result.Message + $" 最終類別：{result.FinalClass}";
        _session.Judgments.Save(project.RootPath, _document);
    }

    private void OnOpenLibrary(object sender, RoutedEventArgs e)
    {
        new JudgmentFunctionLibraryWindow(_session) { Owner = this }.ShowDialog();
        ReloadRegisteredFunctions();
    }

    private void OnInsertFunction(object sender, RoutedEventArgs e)
    {
        if (RegisteredFunctionBox.SelectedItem is not string name)
            return;
        var fn = _session.JudgmentFunctions.LoadShared().Functions.FirstOrDefault(f => f.Name == name);
        if (fn is null) return;
        ScriptBox.Text += Environment.NewLine + _session.JudgmentFunctions.InsertCallTemplate(fn);
    }

    private async void OnGenerateDraft(object sender, RoutedEventArgs e)
    {
        var project = _session.ActiveProject;
        AgentModeText.Text = _session.JudgmentAgent.DescribeCurrentMode();
        _draft = await _session.JudgmentAgent.GenerateAsync(AgentPromptBox.Text, project?.Flow);
        AgentModeText.Text = _draft.ModeHonestyText;
        AgentDraftBox.Text = (_draft.IsDraft ? "【草稿】" : "") + _draft.Message + Environment.NewLine + Environment.NewLine + _draft.ScriptSource;
        StatusText.Text = "已產生草稿，請檢視修改後再套用。";
    }

    private void OnApplyDraftUi(object sender, RoutedEventArgs e)
    {
        if (_draft?.UiDocument is null)
        {
            StatusText.Text = "目前沒有可套用的草稿。";
            return;
        }

        _document.Classes = _draft.UiDocument.Classes.Select(c => c.Clone()).ToList();
        _document.Mode = JudgmentMode.UiConditions;
        ReloadAll();
        StatusText.Text = "草稿已套用到條件 UI，仍可繼續修改。";
    }

    private void OnApplyDraftScript(object sender, RoutedEventArgs e)
    {
        if (_draft is null)
        {
            StatusText.Text = "目前沒有可套用的草稿。";
            return;
        }

        ScriptBox.Text = string.IsNullOrWhiteSpace(AgentDraftBox.Text) ? _draft.ScriptSource : ExtractScript(AgentDraftBox.Text, _draft.ScriptSource);
        _document.ScriptSource = ScriptBox.Text;
        _document.Mode = JudgmentMode.CSharpScript;
        ReloadAll();
        OnShowScriptTab(sender, e);
        StatusText.Text = "草稿已套用到 C# 編輯器，仍可繼續修改。";
    }

    private void OnEditLlm(object sender, RoutedEventArgs e)
    {
        var settings = _session.JudgmentAgent.LoadSettings();
        var input = new TextInputDialog("本機／自訂 OpenAI-compatible 端點", "Base URL（空白表示只用離線規則產生器）：", settings.BaseUrl, "模型名稱：", settings.ModelName) { Owner = this };
        if (input.ShowDialog() != true) return;
        settings.BaseUrl = input.Value;
        settings.ModelName = input.SecondValue;
        _session.JudgmentAgent.SaveSettings(settings);
        AgentModeText.Text = _session.JudgmentAgent.DescribeCurrentMode();
    }

    private void OnGraphChanged()
    {
        _document = GraphEditor.SyncToUi();
        ReloadClasses();
        ReloadConditions();
    }

    private void OnSaveClose(object sender, RoutedEventArgs e)
    {
        var project = _session.ActiveProject;
        if (project is not null)
        {
            _document.ScriptSource = ScriptBox.Text;
            _session.Judgments.Save(project.RootPath, _document);
            JudgmentFunctionLibrary.SaveProjectSnapshot(project.RootPath, _session.JudgmentFunctions.LoadShared());
        }

        DialogResult = true;
        Close();
    }

    private static string ExtractScript(string text, string fallback)
    {
        int idx = text.IndexOf("public static string IntegrationClassifier", StringComparison.Ordinal);
        return idx >= 0 ? text[idx..] : fallback;
    }

    private sealed class ClassItem
    {
        public ClassItem(JudgmentClassRule rule) => Rule = rule;
        public JudgmentClassRule Rule { get; }
        public string Display => $"{Rule.Priority + 1}. {Rule.Name}" + (Rule.IsFallback ? "（兜底）" : "") + $"  {Rule.Color}";
    }

    private sealed class ConditionItem
    {
        public ConditionItem(JudgmentCondition condition) => Condition = condition;
        public JudgmentCondition Condition { get; }
        public override string ToString() =>
            (Condition.IsNegated ? "非 " : "") +
            (string.IsNullOrWhiteSpace(Condition.ModuleDisplayName) ? Condition.ModuleNodeId : Condition.ModuleDisplayName) +
            (string.IsNullOrWhiteSpace(Condition.ClassName) ? "" : "／" + Condition.ClassName);
    }
}

    /// <summary>
    /// 綜合判定工作區的影像項目。只保存路徑，第一次真正需要像素時才解碼完整原圖並快取，
    /// 避免開啟綜合判定時一口氣把整個圖庫（例如 451 張）的完整原圖全部讀進記憶體。
    /// </summary>
    public sealed class JudgmentWorkbenchImage
    {
        private BitmapSource? _bitmap;

        public JudgmentWorkbenchImage(string name, string imageId, string filePath)
        {
            Name = name;
            ImageId = imageId;
            FilePath = filePath;
        }

        public string Name { get; }
        public string ImageId { get; }
        public string FilePath { get; }

        /// <summary>按需解碼完整原圖；解碼失敗時擲出例外，由呼叫端處理。</summary>
        public BitmapSource GetBitmap()
        {
            _bitmap ??= new ImageLoaderService().LoadFullImage(FilePath);
            return _bitmap;
        }
    }