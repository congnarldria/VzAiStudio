using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>
/// 內嵌於主視窗流程列下方的綜合判定工作區（UserControl，對齊 AIDI 右側「自定義缺陷」動線）。
/// </summary>
public partial class JudgmentWorkspaceView : UserControl
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly IReadOnlyList<JudgmentWorkbenchImage> _images;
    private int _imageIndex;
    private JudgmentDocument? _document;
    private JudgmentAiDraft? _draft;
    private JudgmentCondition? _selectedCondition;
    private BitmapSource? _currentRawBitmap;
    private JudgmentSample? _currentSample;
    private int _overlayIndex;
    private bool _suppressMode;
    private List<JudgmentInstance> _instances = [];
    private bool _suppressImageSelection;

    /// <summary>判定完成後通知主視窗同步右下角統計與徽章。</summary>
    public event Action<string, string>? JudgmentEvaluated;

    public JudgmentDocument? Document => _document;
    public string? LastFinalClass { get; private set; }
    public string? LastFinalColor { get; private set; }

    public JudgmentWorkspaceView(
        StudioSession session,
        string nodeId,
        IReadOnlyList<JudgmentWorkbenchImage> images,
        int imageIndex)
    {
        InitializeComponent();
        _session = session;
        _nodeId = nodeId;
        _images = images;
        _imageIndex = images.Count == 0 ? 0 : Math.Clamp(imageIndex, 0, images.Count - 1);

        var project = session.ActiveProject ?? throw new InvalidOperationException("尚未開啟專案。");
        _document = session.Judgments.LoadOrCreate(project, nodeId);
        session.Logs.Info("開啟內嵌綜合判定工作區：節點 " + nodeId);

        TitleText.Text = "綜合判定 — " + (FlowGraph.FindNode(project.Flow, nodeId)?.DisplayName ?? nodeId);
        AgentModeText.Text = session.JudgmentAgent.DescribeCurrentMode();
        GraphEditor.DocumentChanged += OnGraphChanged;
        GraphEditor.RequestApplyCSharp += script =>
        {
            ScriptBox.Text = script;
            StatusText.Text = "已從圖形化編輯產生 C# 腳本草稿，請切換到腳本模式後再啟用。";
        };

        _suppressImageSelection = true;
        ImageGalleryList.ItemsSource = _images;
        if (_images.Count > 0)
            ImageGalleryList.SelectedIndex = _imageIndex;
        _suppressImageSelection = false;

        ReloadAll();
        Loaded += (_, _) =>
        {
            if (_images.Count > 0 && _currentRawBitmap is null)
                EvaluateCurrentImage();
        };
    }

    private Window? OwnerWindow() => Window.GetWindow(this);

    /// <summary>切換節點或關閉工程前安靜寫回目前規則，不跳視窗。</summary>
    public void SaveRulesQuietly()
    {
        var project = _session.ActiveProject;
        if (project is null || _document is null)
            return;
        try
        {
            _document.ScriptSource = ScriptBox.Text;
            _session.Judgments.Save(project.RootPath, _document);
            JudgmentFunctionLibrary.SaveProjectSnapshot(project.RootPath, _session.JudgmentFunctions.LoadShared());
        }
        catch (Exception ex)
        {
            _session.Logs.Error("綜合判定", "自動儲存綜合判定規則失敗：" + ex.Message, ex);
        }
    }

    /// <summary>對目前選取影像執行綜合判定並更新中央疊圖畫布與左下角徽章。</summary>
    public void EvaluateCurrentImage()
    {
        var project = _session.ActiveProject;
        if (project is null || _document is null || _images.Count == 0)
        {
            StatusText.Text = "沒有可判定的影像。";
            UpdateBadge("未判定 (--)", "#7D8798", "尚未執行綜合判定");
            return;
        }

        try
        {
            _document.ScriptSource = ScriptBox.Text;
            var image = _images[Math.Clamp(_imageIndex, 0, _images.Count - 1)];
            _currentRawBitmap = image.GetBitmap();
            var jImg = JudgmentBitmapHelper.ToJudgmentImage(_currentRawBitmap);
            var library = _session.JudgmentFunctions.LoadShared();
            var result = _session.Judgments.Evaluate(project, _document, image.ImageId, jImg, library);
            _currentSample = _session.Judgments.BuildSample(project, _document, image.ImageId, jImg);
            _overlayIndex = 0;
            ShowInstances(result.Instances, _currentSample.HasInstanceFlow);

            _session.Logs.Info("執行綜合判定：節點 " + _nodeId + "，影像 " + image.ImageId + "，結果 " + result.FinalClass);
            LastFinalClass = result.FinalClass;
            LastFinalColor = result.FinalColor;
            StatusText.Text = result.Message + $" 最終類別：{result.FinalClass}";
            _session.Judgments.Save(project.RootPath, _document);

            RenderOverlay();
            UpdateBadge(result.FinalClass, result.FinalColor, OverlayCaptionText.Text);
            JudgmentEvaluated?.Invoke(result.FinalClass, result.FinalColor);
        }
        catch (Exception ex)
        {
            ShowInstances([], false);
            _session.Logs.Error("綜合判定", "執行綜合判定失敗：" + ex.Message, ex);
            StatusText.Text = "綜合判定失敗：" + ex.Message;
            UpdateBadge("判定失敗", "#E05252", ex.Message);
        }
    }

    /// <summary>切換全部疊圖／單模組疊圖（可供空白鍵呼叫）。</summary>
    public void CycleOverlay()
    {
        if (_currentSample is null || _currentRawBitmap is null)
            return;
        var nodes = JudgmentBitmapHelper.OverlayNodes(_currentSample);
        int total = nodes.Count + 1;
        _overlayIndex = (_overlayIndex + 1) % Math.Max(1, total);
        RenderOverlay();
    }

    private void RenderOverlay()
    {
        if (_currentRawBitmap is null)
            return;
        if (_currentSample is null)
        {
            PreviewCanvas.ImageSource = _currentRawBitmap;
            OverlayCaptionText.Text = "尚未執行綜合判定";
            return;
        }

        var nodes = JudgmentBitmapHelper.OverlayNodes(_currentSample);
        PreviewCanvas.ImageSource = JudgmentBitmapHelper.ComposeOverlay(_currentRawBitmap, _currentSample, _overlayIndex, _instances);
        if (_overlayIndex <= 0)
            OverlayCaptionText.Text = nodes.Count == 0 ? "全部疊圖（目前沒有可疊合的模組結果）" : "全部疊圖（空白鍵切換單模組）";
        else
        {
            var node = nodes[Math.Clamp(_overlayIndex - 1, 0, nodes.Count - 1)];
            OverlayCaptionText.Text = $"單模組疊圖：{node.DisplayName}（空白鍵切換）";
        }
    }

    private void UpdateBadge(string finalClass, string color, string caption)
    {
        FinalBadgeText.Text = string.IsNullOrWhiteSpace(finalClass) ? "未判定 (--)" : finalClass;
        OverlayCaptionText.Text = caption;
        try
        {
            FinalBadgeBorder.Background = (Brush)new BrushConverter().ConvertFromString(color)!;
        }
        catch
        {
            FinalBadgeBorder.Background = Brushes.SlateGray;
        }
    }

    private void OnImageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressImageSelection || ImageGalleryList.SelectedIndex < 0 || ImageGalleryList.SelectedIndex >= _images.Count)
            return;
        _imageIndex = ImageGalleryList.SelectedIndex;
        EvaluateCurrentImage();
    }

    private void ReloadAll()
    {
        if (_document is null)
            return;
        _suppressMode = true;
        UiModeRadio.IsChecked = _document.Mode == JudgmentMode.UiConditions;
        ScriptModeRadio.IsChecked = _document.Mode == JudgmentMode.CSharpScript;
        AggregationCombo.SelectedIndex = Math.Clamp((int)_document.Aggregation, 0, 3);
        var proj = _session.ActiveProject;
        bool hasCrop = proj is not null && _document.Participants.Any(p => !p.IsInputLocked && VzAiStudio.Core.Viewing.DynamicCropResolver.FindActive(proj, p.NodeId) is not null);
        AggregationPanel.Visibility = hasCrop || _document.Aggregation != JudgmentAggregation.Auto ? Visibility.Visible : Visibility.Collapsed;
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
        if (_document is null)
            return;
        foreach (var cls in _document.Classes.OrderBy(c => c.Priority))
            ClassList.Items.Add(new ClassItem(cls));
        if (ClassList.Items.Count > 0)
            ClassList.SelectedIndex = 0;
        else
            BuildConditionEditor(null);
    }

    private void ReloadParticipants()
    {
        ParticipantList.Items.Clear();
        if (_document is null)
            return;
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
        if (cls is null)
        {
            BuildConditionEditor(null);
            return;
        }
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
        if (condition is null || _document is null)
        {
            ConditionEditor.Children.Add(new TextBlock
            {
                Text = "請選擇或新增篩選條件。條件內屬性預設為且（AND）。",
                Foreground = (Brush)FindResource("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        AddLabel("1. 模組（已連入節點）");
        var moduleBox = new ComboBox { Margin = new Thickness(0, 0, 0, 6) };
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

        AddLabel("2. 缺陷類別（依所選模組帶出）");
        var classBox = new ComboBox { IsEditable = true, Margin = new Thickness(0, 0, 0, 6), Text = condition.ClassName };
        foreach (var name in LoadClassNames(condition.ModuleNodeId))
            classBox.Items.Add(name);
        classBox.LostFocus += (_, _) => condition.ClassName = classBox.Text.Trim();
        ConditionEditor.Children.Add(classBox);

        AddLabel("存在／非");
        var existBox = new ComboBox { Margin = new Thickness(0, 0, 0, 6) };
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
        AddRange("9. 灰階（平均）", condition.Gray);

        AddLabel("10. 位置（多區落入／重疊）");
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
        var drawPos = new Button { Content = $"繪製位置區域（目前 {condition.PositionRegions.Count} 區）", Style = (Style)FindResource("SubtleButtonStyle"), Margin = new Thickness(0, 0, 0, 6) };
        drawPos.Click += (_, _) => DrawRegions(condition, cluster: false);
        ConditionEditor.Children.Add(drawPos);

        AddLabel("11. 聚集度（兩點圓定義半徑）");
        var clusterEnable = new CheckBox { Content = "啟用聚集度", IsChecked = condition.ClusterEnabled, Foreground = (Brush)FindResource("TextPrimaryBrush") };
        clusterEnable.Checked += (_, _) => condition.ClusterEnabled = true;
        clusterEnable.Unchecked += (_, _) => condition.ClusterEnabled = false;
        ConditionEditor.Children.Add(clusterEnable);
        AddRange("聚集數量", condition.ClusterCount);
        var drawCluster = new Button { Content = "繪製兩點圓", Style = (Style)FindResource("SubtleButtonStyle"), Margin = new Thickness(0, 0, 0, 6) };
        drawCluster.Click += (_, _) => DrawRegions(condition, cluster: true);
        ConditionEditor.Children.Add(drawCluster);

        AddRange("12. 對比（區域對比度）", condition.Contrast);
        AddRange("13. 相對灰度", condition.RelativeGray);
        AddRange("14. 圓度（4π×面積/周長²）", condition.Roundness);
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
        if (project is null || _document is null || _images.Count == 0)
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
        var images = _images.Select(i => (i.Name, i.GetBitmap())).ToList();
        var existing = cluster
            ? (condition.ClusterCircle is null ? [] : new List<JudgmentRegionShape> { condition.ClusterCircle })
            : condition.PositionRegions;
        var dlg = new JudgmentDrawDialog(existing, images, _imageIndex, cluster) { Owner = OwnerWindow() };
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
        ConditionEditor.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 3) });

    private void AddRange(string label, JudgmentNumericRange range)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
        var enable = new CheckBox { Content = label, IsChecked = range.Enabled, Width = 148, Foreground = (Brush)FindResource("TextPrimaryBrush") };
        enable.Checked += (_, _) => range.Enabled = true;
        enable.Unchecked += (_, _) => range.Enabled = false;
        var op = new ComboBox { Width = 80, Margin = new Thickness(4, 0, 4, 0) };
        foreach (var name in new[] { "大於", "大於等於", "小於", "小於等於", "等於", "介於", "區間外" })
            op.Items.Add(name);
        op.SelectedIndex = (int)range.Op;
        op.SelectionChanged += (_, _) => range.Op = (JudgmentCompareOp)op.SelectedIndex;
        var min = new TextBox { Width = 58, Text = range.Min.ToString("0.###") };
        min.LostFocus += (_, _) => { if (double.TryParse(min.Text, out var v)) range.Min = v; };
        var max = new TextBox { Width = 58, Text = range.Max.ToString("0.###"), Margin = new Thickness(4, 0, 0, 0) };
        max.LostFocus += (_, _) => { if (double.TryParse(max.Text, out var v)) range.Max = v; };
        row.Children.Add(enable);
        row.Children.Add(op);
        row.Children.Add(min);
        row.Children.Add(max);
        ConditionEditor.Children.Add(row);
    }

    private void OnAddClass(object sender, RoutedEventArgs e)
    {
        if (_document is null) return;
        var input = new TextInputDialog("新增自定義缺陷／最終類別", "請輸入類別名稱：", "新缺陷") { Owner = OwnerWindow() };
        if (input.ShowDialog() != true) return;
        _document.Classes.Add(new JudgmentClassRule { Name = input.Value, Color = "#E67E22", Priority = _document.Classes.Count });
        JudgmentEvaluator.EnsureDefaults(_document);
        ReloadClasses();
        GraphEditor.SyncFromUi(_document);
    }

    private void OnDeleteClass(object sender, RoutedEventArgs e)
    {
        var cls = SelectedClass;
        if (_document is null || cls is null || cls.IsFallback) return;
        _document.Classes.Remove(cls);
        JudgmentEvaluator.EnsureDefaults(_document);
        ReloadClasses();
        GraphEditor.SyncFromUi(_document);
    }

    private void OnRenameClass(object sender, RoutedEventArgs e)
    {
        var cls = SelectedClass;
        if (_document is null || cls is null) return;
        var input = new TextInputDialog("重新命名類別", "請輸入新名稱：", cls.Name) { Owner = OwnerWindow() };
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
        if (_document is null || cls is null) return;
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
        var input = new TextInputDialog("顯示色", "請輸入 #RRGGBB：", cls.Color) { Owner = OwnerWindow() };
        if (input.ShowDialog() != true) return;
        cls.Color = input.Value;
        ReloadClasses();
    }

    private void OnAddCondition(object sender, RoutedEventArgs e)
    {
        var cls = SelectedClass;
        if (_document is null || cls is null || cls.IsFallback) return;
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
        if (_document is null || cls is null || _selectedCondition is null) return;
        cls.Conditions.Remove(_selectedCondition);
        ReloadConditions();
        GraphEditor.SyncFromUi(_document);
    }

    private void OnToggleBetween(object sender, RoutedEventArgs e)
    {
        var cls = SelectedClass;
        if (_document is null || cls is null) return;
        cls.BetweenConditions = cls.BetweenConditions == JudgmentLogic.And ? JudgmentLogic.Or : JudgmentLogic.And;
        StatusText.Text = cls.BetweenConditions == JudgmentLogic.And ? "條件之間改為且（AND）。" : "條件之間改為或（OR）。";
        GraphEditor.SyncFromUi(_document);
    }

    private void OnAggregationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressMode || _document is null || AggregationCombo.SelectedIndex < 0) return;
        _document.Aggregation = (JudgmentAggregation)AggregationCombo.SelectedIndex;
        EvaluateCurrentImage();
    }

    private void ShowInstances(List<JudgmentInstance> list, bool hasFlow)
    {
        _instances = list;
        InstancePanel.Visibility = hasFlow && _document?.Mode != JudgmentMode.CSharpScript ? Visibility.Visible : Visibility.Collapsed;
        InstanceTitleText.Text = $"個體判定（{list.Count} 個，紅框為不合格）";
        InstanceList.ItemsSource = list.Select(i => $"#{i.Index + 1} {i.FinalClass}　缺陷 {i.DefectCount} 個\n位置 ({i.X:0}, {i.Y:0}) {i.Width:0}×{i.Height:0}").ToList();
    }

    private void OnParticipantChanged(object sender, RoutedEventArgs e)
    {
        if (_document is null) return;
        if (sender is CheckBox { Tag: JudgmentParticipant p } box && !p.IsInputLocked)
            p.Participates = box.IsChecked == true;
        JudgmentEvaluator.EnsureInputParticipates(_document);
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressMode || _document is null) return;
        _document.Mode = ScriptModeRadio.IsChecked == true ? JudgmentMode.CSharpScript : JudgmentMode.UiConditions;
        ApplyModeVisibility();
        StatusText.Text = _document.Mode == JudgmentMode.CSharpScript
            ? "已啟用 C# 腳本，條件 UI 不會同時執行。"
            : "已啟用條件 UI，C# 腳本不會同時執行。";
    }

    private void ApplyModeVisibility()
    {
        if (_document is null) return;
        bool script = _document.Mode == JudgmentMode.CSharpScript;
        UiPanel.IsEnabled = !script;
        AggregationCombo.IsEnabled = !script;
        GraphEditor.IsEnabled = !script;
        ScriptBox.IsEnabled = script;
    }

    private void OnShowGraphSubView(object sender, RoutedEventArgs e)
    {
        GraphEditor.Visibility = Visibility.Visible;
        ScriptPanel.Visibility = Visibility.Collapsed;
        if (_document is not null)
            GraphEditor.SyncFromUi(_document);
    }

    private void OnShowScriptSubView(object sender, RoutedEventArgs e)
    {
        GraphEditor.Visibility = Visibility.Collapsed;
        ScriptPanel.Visibility = Visibility.Visible;
        ReloadRegisteredFunctions();
    }

    private void OnGenerateScript(object sender, RoutedEventArgs e)
    {
        if (_document is null) return;
        ScriptBox.Text = _session.Judgments.GenerateScriptFromUi(_document);
        StatusText.Text = "已從 UI 條件自動產生 C# 腳本。若要執行腳本，請切換到 C# 腳本模式。";
        OnShowScriptSubView(sender, e);
    }

    private void OnEvaluate(object sender, RoutedEventArgs e) => EvaluateCurrentImage();

    private void OnCycleOverlay(object sender, RoutedEventArgs e) => CycleOverlay();

    private void OnSaveRules(object sender, RoutedEventArgs e)
    {
        SaveRulesQuietly();
        StatusText.Text = "已儲存綜合判定規則。";
    }

    private void OnOpenLibrary(object sender, RoutedEventArgs e)
    {
        new JudgmentFunctionLibraryWindow(_session) { Owner = OwnerWindow() }.ShowDialog();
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
        if (_document is null || _draft?.UiDocument is null)
        {
            StatusText.Text = "目前沒有可套用的草稿。";
            return;
        }

        _document.Classes = _draft.UiDocument.Classes.Select(c => c.Clone()).ToList();
        _document.Mode = JudgmentMode.UiConditions;
        ReloadAll();
        JudgmentRightTabControl.SelectedItem = CustomDefectTab;
        StatusText.Text = "草稿已套用到自定義缺陷條件 UI，可繼續修改。";
    }

    private void OnApplyDraftScript(object sender, RoutedEventArgs e)
    {
        if (_document is null || _draft is null)
        {
            StatusText.Text = "目前沒有可套用的草稿。";
            return;
        }

        ScriptBox.Text = string.IsNullOrWhiteSpace(AgentDraftBox.Text) ? _draft.ScriptSource : ExtractScript(AgentDraftBox.Text, _draft.ScriptSource);
        _document.ScriptSource = ScriptBox.Text;
        _document.Mode = JudgmentMode.CSharpScript;
        ReloadAll();
        JudgmentRightTabControl.SelectedItem = GraphScriptTab;
        OnShowScriptSubView(sender, e);
        StatusText.Text = "草稿已套用到 C# 編輯器，仍可繼續修改。";
    }

    private void OnEditLlm(object sender, RoutedEventArgs e)
    {
        var settings = _session.JudgmentAgent.LoadSettings();
        var input = new TextInputDialog("本機／自訂 OpenAI-compatible 端點", "Base URL（空白表示只用離線規則產生器）：", settings.BaseUrl, "模型名稱：", settings.ModelName) { Owner = OwnerWindow() };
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

    /// <summary>對圖庫全部影像依序執行綜合判定（背景執行、可停止、回報真實進度）。</summary>
    private async void OnEvaluateAll(object sender, RoutedEventArgs e)
    {
        var hub = LongOperationHub.Shared;
        var project = _session.ActiveProject;
        if (project is null || _document is null || _images.Count == 0)
        {
            StatusText.Text = "沒有可判定的影像。";
            return;
        }
        if (!hub.TryBegin("綜合判定批次", "正在準備綜合判定…", out var token))
        {
            StatusText.Text = "已有長時間作業執行中，請等待完成或先按「停止」。";
            return;
        }

        _document.ScriptSource = ScriptBox.Text;
        var document = _document;
        var images = _images.ToList();
        int total = images.Count;
        int done = 0, failed = 0;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        string outcome = "完成";
        string finalStatus = "";
        EvaluateAllButton.IsEnabled = false;
        EvaluateCurrentButton.IsEnabled = false;
        try
        {
            var library = _session.JudgmentFunctions.LoadShared();
            await Task.Run(() =>
            {
                foreach (var image in images)
                {
                    if (token.IsCancellationRequested)
                        break;
                    done++;
                    hub.Report($"正在綜合判定 影像 {done}/{total}：{image.Name}", done - 1, total, $"影像 {done}/{total}");
                    try
                    {
                        var bmp = new ImageLoaderService().LoadFullImage(image.FilePath);
                        var jImg = JudgmentBitmapHelper.ToJudgmentImage(bmp);
                        var result = _session.Judgments.Evaluate(project, document, image.ImageId, jImg, library);
                        counts[result.FinalClass] = counts.TryGetValue(result.FinalClass, out var c) ? c + 1 : 1;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        _session.Logs.Error("綜合判定批次", $"影像 {image.ImageId} 判定失敗：" + ex.Message, ex);
                    }
                    hub.Report($"正在綜合判定 影像 {done}/{total}：{image.Name}", done, total, $"影像 {done}/{total}");
                }
            });

            _session.Judgments.Save(project.RootPath, document);
            string summary = string.Join("、", counts.Select(kv => $"{kv.Key} {kv.Value} 張"));
            if (token.IsCancellationRequested)
            {
                outcome = "已停止";
                finalStatus = $"綜合判定批次已停止：已處理 {done}/{total} 張" + (summary.Length > 0 ? $"（{summary}）" : "") + "。";
            }
            else
            {
                finalStatus = $"綜合判定批次完成：共 {total} 張" + (summary.Length > 0 ? $"（{summary}）" : "") + (failed > 0 ? $"，失敗 {failed} 張，詳見 studio.log。" : "。");
            }
            StatusText.Text = finalStatus;
            _session.Logs.Info("綜合判定批次：節點 " + _nodeId + "，" + finalStatus);
        }
        catch (Exception ex)
        {
            outcome = "失敗";
            finalStatus = "綜合判定批次失敗：" + ex.Message;
            _session.Logs.Error("綜合判定批次", finalStatus, ex);
            StatusText.Text = finalStatus;
        }
        finally
        {
            EvaluateAllButton.IsEnabled = true;
            EvaluateCurrentButton.IsEnabled = true;
            hub.Finish(outcome, finalStatus ?? "");
        }
    }

}
