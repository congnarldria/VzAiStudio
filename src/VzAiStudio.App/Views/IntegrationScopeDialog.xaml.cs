using System.Windows;
using System.Windows.Controls;
using VzAiStudio.Core.Flow;

namespace VzAiStudio.App.Views;

/// <summary>
/// 綜合判定連接範圍。輸入節點固定勾選、不可取消。
/// </summary>
public partial class IntegrationScopeDialog : Window
{
    private readonly List<(string Id, CheckBox Box)> _boxes = new();

    public IntegrationScopeDialog(FlowDocument document, string? integrationNodeId, IEnumerable<string>? preselected)
    {
        InitializeComponent();
        var selected = new HashSet<string>(preselected ?? [], StringComparer.OrdinalIgnoreCase);
        var input = FlowGraph.FindInputNode(document);

        foreach (var node in document.Nodes)
        {
            if (integrationNodeId is not null &&
                string.Equals(node.Id, integrationNodeId, StringComparison.OrdinalIgnoreCase))
                continue;

            bool isInput = input is not null && string.Equals(node.Id, input.Id, StringComparison.OrdinalIgnoreCase);
            var box = new CheckBox
            {
                Content = isInput ? $"{node.DisplayName}（輸入節點，固定參與）" : node.DisplayName,
                IsChecked = isInput || selected.Contains(node.Id),
                IsEnabled = !isInput,
                Margin = new Thickness(0, 3, 0, 3),
                Tag = node.Id
            };
            CheckPanel.Children.Add(box);
            _boxes.Add((node.Id, box));
        }
    }

    public IReadOnlyList<string> SelectedUpstreamIds { get; private set; } = Array.Empty<string>();

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        SelectedUpstreamIds = _boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Id).ToList();
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
