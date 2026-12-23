using System.Windows;
using System.Windows.Controls;
using VzAiStudio.Core.Gallery;
using VzAiStudio.Core.Models;

namespace VzAiStudio.App.Views;

/// <summary>
/// 圖庫篩選對話框。可新增／刪除條件、切換且／或／非，並即時預覽符合張數。
/// </summary>
public partial class GalleryFilterDialog : Window
{
    private readonly IReadOnlyList<GalleryImageSnapshot> _source;
    private readonly IReadOnlyList<TagDefinition> _imageTags;
    private readonly List<ClauseEditor> _clauses = new();
    private readonly List<GroupEditor> _groups = new();

    public GalleryFilterDialog(
        GalleryQueryState current,
        IReadOnlyList<GalleryImageSnapshot> source,
        IReadOnlyList<TagDefinition> imageTags)
    {
        InitializeComponent();
        _source = source;
        _imageTags = imageTags;
        KeywordBox.Text = current.Keyword;
        RootCombineBox.Items.Add("且（AND）");
        RootCombineBox.Items.Add("或（OR）");
        RootCombineBox.SelectedIndex = current.Filter.CombineMode == FilterCombineMode.Any ? 1 : 0;
        RootNegateBox.IsChecked = current.Filter.Negate;

        foreach (var clause in current.Filter.Clauses)
            AddClauseEditor(clause);
        foreach (var group in current.Filter.Groups)
            AddGroupEditor(group);

        if (_clauses.Count == 0 && _groups.Count == 0)
            AddClauseEditor(new GalleryFilterClause());

        RefreshPreview();
    }

    public string Keyword => KeywordBox.Text.Trim();
    public GalleryFilterExpression ResultExpression { get; private set; } = new();

    private void OnAddClauseClick(object sender, RoutedEventArgs e)
    {
        AddClauseEditor(new GalleryFilterClause());
        RefreshPreview();
    }

    private void OnAddGroupClick(object sender, RoutedEventArgs e)
    {
        AddGroupEditor(new GalleryFilterExpression
        {
            CombineMode = FilterCombineMode.Any,
            Clauses = { new GalleryFilterClause() }
        });
        RefreshPreview();
    }

    private void OnDraftChanged(object sender, RoutedEventArgs e) => RefreshPreview();

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        ResultExpression = BuildExpression();
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void AddClauseEditor(GalleryFilterClause clause)
    {
        ClauseEditor? editor = null;
        editor = new ClauseEditor(clause, _imageTags, () =>
        {
            if (editor is null) return;
            ClausePanel.Children.Remove(editor.Root);
            _clauses.Remove(editor);
            RefreshPreview();
        }, RefreshPreview);
        _clauses.Add(editor);
        ClausePanel.Children.Add(editor.Root);
    }

    private void AddGroupEditor(GalleryFilterExpression group)
    {
        GroupEditor? editor = null;
        editor = new GroupEditor(group, _imageTags, () =>
        {
            if (editor is null) return;
            GroupPanel.Children.Remove(editor.Root);
            _groups.Remove(editor);
            RefreshPreview();
        }, RefreshPreview);
        _groups.Add(editor);
        GroupPanel.Children.Add(editor.Root);
    }

    private GalleryFilterExpression BuildExpression()
    {
        var expression = new GalleryFilterExpression
        {
            CombineMode = RootCombineBox.SelectedIndex == 1 ? FilterCombineMode.Any : FilterCombineMode.All,
            Negate = RootNegateBox.IsChecked == true
        };
        foreach (var clause in _clauses)
            expression.Clauses.Add(clause.Build());
        foreach (var group in _groups)
            expression.Groups.Add(group.Build());
        return expression;
    }

    private void RefreshPreview()
    {
        var state = new GalleryQueryState
        {
            Keyword = KeywordBox.Text,
            Filter = BuildExpression()
        };
        var result = state.Query(_source);
        PreviewText.Text = $"即時預覽：{result.CountText}　｜　{result.FilterSummary}";
    }

    private sealed class ClauseEditor
    {
        public Border Root { get; }
        private readonly ComboBox _fieldBox = new() { Width = 130, Margin = new Thickness(0, 0, 6, 0) };
        private readonly CheckBox _negateBox = new() { Content = "非", Margin = new Thickness(0, 0, 6, 0) };
        private readonly TextBox _valueBox = new() { MinWidth = 140, Margin = new Thickness(0, 0, 6, 0) };
        private readonly TextBox _maxBox = new() { MinWidth = 80, Margin = new Thickness(0, 0, 6, 0) };
        private readonly ComboBox _tagModeBox = new() { Width = 120, Margin = new Thickness(0, 0, 6, 0) };
        private readonly ComboBox _tagBox = new() { Width = 140, Margin = new Thickness(0, 0, 6, 0) };
        private readonly IReadOnlyList<TagDefinition> _tags;

        public ClauseEditor(GalleryFilterClause clause, IReadOnlyList<TagDefinition> tags, Action onRemove, Action onChanged)
        {
            _tags = tags;
            foreach (var name in new[] { "關鍵字", "圖像 Tag", "判定狀態", "檔案狀態", "寬度", "高度", "檔案大小", "匯入日期" })
                _fieldBox.Items.Add(name);
            _fieldBox.SelectedIndex = (int)clause.Field;
            _negateBox.IsChecked = clause.Negate;
            foreach (var name in new[] { "包含任一", "包含全部", "不包含", "無任何 Tag" })
                _tagModeBox.Items.Add(name);
            _tagModeBox.SelectedIndex = (int)clause.TagMatchMode;
            _tagBox.Items.Add("（不指定）");
            foreach (var tag in tags)
                _tagBox.Items.Add(tag.Name);
            var selected = tags.ToList().FindIndex(t => clause.TagIds.Contains(t.Id));
            _tagBox.SelectedIndex = selected >= 0 ? selected + 1 : 0;

            FillValueBoxes(clause);

            var delete = new Button { Content = "刪除", Style = (Style)Application.Current.FindResource("SubtleButtonStyle") };
            delete.Click += (_, _) => onRemove();

            var row = new DockPanel();
            var left = new StackPanel { Orientation = Orientation.Horizontal };
            left.Children.Add(_negateBox);
            left.Children.Add(_fieldBox);
            left.Children.Add(_tagModeBox);
            left.Children.Add(_tagBox);
            left.Children.Add(_valueBox);
            left.Children.Add(_maxBox);
            DockPanel.SetDock(delete, Dock.Right);
            row.Children.Add(delete);
            row.Children.Add(left);

            Root = new Border
            {
                Style = (Style)Application.Current.FindResource("FilterClauseRowStyle"),
                Child = row
            };

            _fieldBox.SelectionChanged += (_, _) => { UpdateVisibility(); onChanged(); };
            _negateBox.Checked += (_, _) => onChanged();
            _negateBox.Unchecked += (_, _) => onChanged();
            _valueBox.TextChanged += (_, _) => onChanged();
            _maxBox.TextChanged += (_, _) => onChanged();
            _tagModeBox.SelectionChanged += (_, _) => { UpdateVisibility(); onChanged(); };
            _tagBox.SelectionChanged += (_, _) => onChanged();
            UpdateVisibility();
        }

        public GalleryFilterClause Build()
        {
            var clause = new GalleryFilterClause
            {
                Field = (GalleryFilterField)Math.Max(0, _fieldBox.SelectedIndex),
                Negate = _negateBox.IsChecked == true,
                TagMatchMode = (ImageTagMatchMode)Math.Max(0, _tagModeBox.SelectedIndex)
            };

            switch (clause.Field)
            {
                case GalleryFilterField.Keyword:
                    clause.Keyword = _valueBox.Text;
                    break;
                case GalleryFilterField.ImageTag:
                    if (_tagBox.SelectedIndex > 0 && _tagBox.SelectedIndex - 1 < _tags.Count)
                        clause.TagIds.Add(_tags[_tagBox.SelectedIndex - 1].Id);
                    break;
                case GalleryFilterField.Judgment:
                    clause.Judgment = _valueBox.Text.Trim().ToUpperInvariant() switch
                    {
                        "OK" => JudgmentStatus.Ok,
                        "NG" => JudgmentStatus.Ng,
                        _ => JudgmentStatus.Unknown
                    };
                    break;
                case GalleryFilterField.FileStatus:
                    clause.FileStatus = _valueBox.Text.Contains("缺") ? FileStatusFilter.Missing : FileStatusFilter.Normal;
                    break;
                case GalleryFilterField.Width:
                case GalleryFilterField.Height:
                    clause.MinInt = ParseInt(_valueBox.Text);
                    clause.MaxInt = ParseInt(_maxBox.Text);
                    break;
                case GalleryFilterField.FileSize:
                    clause.MinLong = ParseLong(_valueBox.Text);
                    clause.MaxLong = ParseLong(_maxBox.Text);
                    break;
                case GalleryFilterField.ImportedDate:
                    clause.MinDate = ParseDate(_valueBox.Text);
                    clause.MaxDate = ParseDate(_maxBox.Text);
                    break;
            }

            return clause;
        }

        private void FillValueBoxes(GalleryFilterClause clause)
        {
            switch (clause.Field)
            {
                case GalleryFilterField.Keyword:
                    _valueBox.Text = clause.Keyword ?? "";
                    break;
                case GalleryFilterField.Judgment:
                    _valueBox.Text = clause.Judgment switch
                    {
                        JudgmentStatus.Ok => "OK",
                        JudgmentStatus.Ng => "NG",
                        _ => "未判定"
                    };
                    break;
                case GalleryFilterField.FileStatus:
                    _valueBox.Text = clause.FileStatus == FileStatusFilter.Missing ? "缺檔" : "正常";
                    break;
                case GalleryFilterField.Width:
                case GalleryFilterField.Height:
                    _valueBox.Text = clause.MinInt?.ToString() ?? "";
                    _maxBox.Text = clause.MaxInt?.ToString() ?? "";
                    break;
                case GalleryFilterField.FileSize:
                    _valueBox.Text = clause.MinLong?.ToString() ?? "";
                    _maxBox.Text = clause.MaxLong?.ToString() ?? "";
                    break;
                case GalleryFilterField.ImportedDate:
                    _valueBox.Text = clause.MinDate?.ToLocalTime().ToString("yyyy-MM-dd") ?? "";
                    _maxBox.Text = clause.MaxDate?.ToLocalTime().ToString("yyyy-MM-dd") ?? "";
                    break;
            }
        }

        private void UpdateVisibility()
        {
            var field = (GalleryFilterField)Math.Max(0, _fieldBox.SelectedIndex);
            bool tag = field == GalleryFilterField.ImageTag;
            _tagModeBox.Visibility = tag ? Visibility.Visible : Visibility.Collapsed;
            _tagBox.Visibility = tag && _tagModeBox.SelectedIndex != (int)ImageTagMatchMode.HasNone
                ? Visibility.Visible
                : Visibility.Collapsed;
            bool range = field is GalleryFilterField.Width or GalleryFilterField.Height
                or GalleryFilterField.FileSize or GalleryFilterField.ImportedDate;
            _maxBox.Visibility = range ? Visibility.Visible : Visibility.Collapsed;
            _valueBox.Visibility = tag ? Visibility.Collapsed : Visibility.Visible;
            _valueBox.ToolTip = field switch
            {
                GalleryFilterField.Judgment => "請輸入：未判定、OK 或 NG",
                GalleryFilterField.FileStatus => "請輸入：正常 或 缺檔",
                GalleryFilterField.FileSize => "最小位元組",
                GalleryFilterField.ImportedDate => "起始日期 yyyy-MM-dd",
                _ => "條件值或最小值"
            };
            _maxBox.ToolTip = field == GalleryFilterField.ImportedDate ? "結束日期 yyyy-MM-dd" : "最大值";
        }

        private static int? ParseInt(string text) => int.TryParse(text.Trim(), out int value) ? value : null;
        private static long? ParseLong(string text) => long.TryParse(text.Trim(), out long value) ? value : null;
        private static DateTimeOffset? ParseDate(string text) =>
            DateTimeOffset.TryParse(text.Trim(), out var value) ? value : null;
    }

    private sealed class GroupEditor
    {
        public Border Root { get; }
        private readonly ComboBox _combineBox = new() { Width = 120, Margin = new Thickness(0, 0, 8, 0) };
        private readonly CheckBox _negateBox = new() { Content = "子群組反向（非）", Margin = new Thickness(0, 0, 8, 0) };
        private readonly StackPanel _clausePanel = new();
        private readonly List<ClauseEditor> _clauses = new();
        private readonly IReadOnlyList<TagDefinition> _tags;
        private readonly Action _onChanged;

        public GroupEditor(GalleryFilterExpression group, IReadOnlyList<TagDefinition> tags, Action onRemove, Action onChanged)
        {
            _tags = tags;
            _onChanged = onChanged;
            _combineBox.Items.Add("且（AND）");
            _combineBox.Items.Add("或（OR）");
            _combineBox.SelectedIndex = group.CombineMode == FilterCombineMode.Any ? 1 : 0;
            _negateBox.IsChecked = group.Negate;

            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var delete = new Button { Content = "刪除群組", Style = (Style)Application.Current.FindResource("SubtleButtonStyle") };
            delete.Click += (_, _) => onRemove();
            DockPanel.SetDock(delete, Dock.Right);
            header.Children.Add(delete);
            var left = new StackPanel { Orientation = Orientation.Horizontal };
            left.Children.Add(new TextBlock { Text = "子群組", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            left.Children.Add(_combineBox);
            left.Children.Add(_negateBox);
            var add = new Button { Content = "新增條件", Style = (Style)Application.Current.FindResource("SubtleButtonStyle") };
            add.Click += (_, _) =>
            {
                AddClause(new GalleryFilterClause());
                _onChanged();
            };
            left.Children.Add(add);
            header.Children.Add(left);

            var body = new StackPanel();
            body.Children.Add(header);
            body.Children.Add(_clausePanel);
            Root = new Border
            {
                Style = (Style)Application.Current.FindResource("FilterClauseRowStyle"),
                Child = body
            };

            foreach (var clause in group.Clauses)
                AddClause(clause);
            if (_clauses.Count == 0)
                AddClause(new GalleryFilterClause());

            _combineBox.SelectionChanged += (_, _) => _onChanged();
            _negateBox.Checked += (_, _) => _onChanged();
            _negateBox.Unchecked += (_, _) => _onChanged();
        }

        public GalleryFilterExpression Build()
        {
            var expression = new GalleryFilterExpression
            {
                CombineMode = _combineBox.SelectedIndex == 1 ? FilterCombineMode.Any : FilterCombineMode.All,
                Negate = _negateBox.IsChecked == true
            };
            foreach (var clause in _clauses)
                expression.Clauses.Add(clause.Build());
            return expression;
        }

        private void AddClause(GalleryFilterClause clause)
        {
            ClauseEditor? editor = null;
            editor = new ClauseEditor(clause, _tags, () =>
            {
                if (editor is not null)
                {
                    _clausePanel.Children.Remove(editor.Root);
                    _clauses.Remove(editor);
                }
                _onChanged();
            }, _onChanged);
            _clauses.Add(editor);
            _clausePanel.Children.Add(editor.Root);
        }
    }
}
