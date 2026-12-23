using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VzAiStudio.Core.Judgment;

namespace VzAiStudio.App.Controls;

/// <summary>
/// 圖形化規則編輯控制項。與條件 UI 模型即時雙向同步，不依賴 AI Agent。
/// </summary>
public partial class GraphicalRuleEditorControl : UserControl
{
    private readonly GraphicalRuleEditor _editor = new();
    private string? _selectedClassId;
    private string? _selectedConditionId;
    private string _defaultModuleId = "";
    private string _defaultModuleName = "分割-1";

    public GraphicalRuleEditorControl()
    {
        InitializeComponent();
    }

    public event Action? DocumentChanged;
    public event Action<string>? RequestApplyCSharp;

    public JudgmentDocument Document => _editor.Document;

    public void Bind(JudgmentDocument document, string? defaultModuleId = null, string? defaultModuleName = null)
    {
        _editor.Bind(document);
        _defaultModuleId = defaultModuleId ?? document.Participants.FirstOrDefault(p => !p.IsInputLocked)?.NodeId ?? "";
        _defaultModuleName = defaultModuleName ?? document.Participants.FirstOrDefault(p => !p.IsInputLocked)?.DisplayName ?? "分割-1";
        Rebuild();
    }

    public void SyncFromUi(JudgmentDocument document) => Bind(document, _defaultModuleId, _defaultModuleName);

    public JudgmentDocument SyncToUi() => _editor.SyncToUi();

    private void Rebuild()
    {
        CardHost.Children.Clear();
        foreach (var card in _editor.BuildCards())
            CardHost.Children.Add(BuildClassCard(card));
    }

    private Border BuildClassCard(GraphicalRuleCard card)
    {
        var border = new Border
        {
            Background = (Brush)FindResource("BgElevatedBrush"),
            BorderBrush = ParseColor(card.Color),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 0, 10),
            Padding = new Thickness(10),
            Tag = card
        };
        border.MouseLeftButtonDown += (_, _) =>
        {
            _selectedClassId = card.ClassId;
            _selectedConditionId = null;
        };

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = $"最終類別：{card.Title}",
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimaryBrush")
        });
        stack.Children.Add(new TextBlock
        {
            Text = card.Subtitle,
            Foreground = (Brush)FindResource("TextMutedBrush"),
            Margin = new Thickness(0, 0, 0, 6)
        });

        foreach (var group in card.Children)
        {
            stack.Children.Add(new TextBlock
            {
                Text = group.Title,
                Foreground = (Brush)FindResource("AccentBlueBrush"),
                Margin = new Thickness(0, 4, 0, 4)
            });
            foreach (var module in group.Children)
                stack.Children.Add(BuildModuleCard(module));
        }

        border.Child = stack;
        return border;
    }

    private Border BuildModuleCard(GraphicalRuleCard card)
    {
        var border = new Border
        {
            Background = (Brush)FindResource("BgPanelBrush"),
            BorderBrush = (Brush)FindResource("BorderStrongBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(8, 0, 0, 6),
            Padding = new Thickness(8),
            Tag = card
        };
        border.MouseLeftButtonDown += (_, e) =>
        {
            _selectedClassId = card.ClassId;
            _selectedConditionId = card.ConditionId;
            e.Handled = true;
        };

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = (card.Negate ? "【非】" : "【存在】") + card.Title,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            FontWeight = FontWeights.SemiBold
        });
        stack.Children.Add(new TextBlock
        {
            Text = card.Subtitle,
            Foreground = (Brush)FindResource("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap
        });

        var row = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        AddThresholdBox(row, card, "面積", JudgmentFieldKind.Area);
        AddThresholdBox(row, card, "灰階", JudgmentFieldKind.Gray);
        AddThresholdBox(row, card, "數量", JudgmentFieldKind.Count);
        AddThresholdBox(row, card, "分數", JudgmentFieldKind.Score);
        AddThresholdBox(row, card, "圓度", JudgmentFieldKind.Roundness);
        stack.Children.Add(row);
        border.Child = stack;
        return border;
    }

    private void AddThresholdBox(WrapPanel row, GraphicalRuleCard card, string label, JudgmentFieldKind field)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 8, 4) };
        panel.Children.Add(new TextBlock
        {
            Text = label + " >",
            Foreground = (Brush)FindResource("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        });
        var box = new TextBox { Width = 56, Tag = (card.ClassId, card.ConditionId, field) };
        var condition = _editor.Document.Classes.FirstOrDefault(c => c.Id == card.ClassId)
            ?.Conditions.FirstOrDefault(c => c.Id == card.ConditionId);
        if (condition is not null)
        {
            var range = field switch
            {
                JudgmentFieldKind.Area => condition.Area,
                JudgmentFieldKind.Gray => condition.Gray,
                JudgmentFieldKind.Count => condition.Count,
                JudgmentFieldKind.Score => condition.Score,
                JudgmentFieldKind.Roundness => condition.Roundness,
                _ => null
            };
            if (range is { Enabled: true })
                box.Text = range.Min.ToString("0.###");
        }

        box.LostFocus += OnThresholdLostFocus;
        panel.Children.Add(box);
        row.Children.Add(panel);
    }

    private void OnThresholdLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box || box.Tag is not ValueTuple<string, string, JudgmentFieldKind> tag)
            return;
        if (!double.TryParse(box.Text, out var value))
            return;
        _editor.SetThreshold(tag.Item1, tag.Item2, tag.Item3, value);
        DocumentChanged?.Invoke();
        Rebuild();
    }

    private void OnAddClass(object sender, RoutedEventArgs e)
    {
        _editor.AddClass("新類別", "#E67E22");
        DocumentChanged?.Invoke();
        Rebuild();
    }

    private void OnAddCondition(object sender, RoutedEventArgs e)
    {
        var classId = _selectedClassId ?? _editor.Document.Classes.FirstOrDefault(c => !c.IsFallback)?.Id;
        if (string.IsNullOrWhiteSpace(classId))
            return;
        _editor.AddCondition(classId, _defaultModuleId, _defaultModuleName);
        DocumentChanged?.Invoke();
        Rebuild();
    }

    private void OnDeleteSelected(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_selectedClassId) && !string.IsNullOrWhiteSpace(_selectedConditionId))
            _editor.RemoveCondition(_selectedClassId, _selectedConditionId);
        else if (!string.IsNullOrWhiteSpace(_selectedClassId))
            _editor.RemoveClass(_selectedClassId);
        DocumentChanged?.Invoke();
        Rebuild();
    }

    private void OnMoveUp(object sender, RoutedEventArgs e) => Move(-1);
    private void OnMoveDown(object sender, RoutedEventArgs e) => Move(1);

    private void Move(int delta)
    {
        if (string.IsNullOrWhiteSpace(_selectedClassId))
            return;
        _editor.MoveClass(_selectedClassId, delta);
        DocumentChanged?.Invoke();
        Rebuild();
    }

    private void OnToggleLogic(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_selectedClassId))
            return;
        _editor.ToggleBetweenLogic(_selectedClassId);
        DocumentChanged?.Invoke();
        Rebuild();
    }

    private void OnToggleNegate(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_selectedClassId) || string.IsNullOrWhiteSpace(_selectedConditionId))
            return;
        _editor.ToggleNegate(_selectedClassId, _selectedConditionId);
        DocumentChanged?.Invoke();
        Rebuild();
    }

    private void OnToCSharp(object sender, RoutedEventArgs e) =>
        RequestApplyCSharp?.Invoke(_editor.ToCSharp());

    private static Brush ParseColor(string hex)
    {
        try
        {
            return (Brush)new BrushConverter().ConvertFromString(hex)!;
        }
        catch
        {
            return Brushes.OrangeRed;
        }
    }
}
