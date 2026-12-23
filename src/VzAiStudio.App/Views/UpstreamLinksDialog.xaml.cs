using System.Windows;
using VzAiStudio.Core.Flow;

namespace VzAiStudio.App.Views;

/// <summary>
/// 管理單一節點的上游連線與斷線。
/// </summary>
public partial class UpstreamLinksDialog : Window
{
    private readonly FlowEditorState _editor;
    private readonly string _nodeId;

    public UpstreamLinksDialog(FlowEditorState editor, string nodeId)
    {
        InitializeComponent();
        _editor = editor;
        _nodeId = nodeId;
        Refresh();
    }

    public bool Changed { get; private set; }

    private void Refresh()
    {
        var node = FlowGraph.FindNode(_editor.Document, _nodeId);
        HintText.Text = node is null
            ? "找不到節點。"
            : $"節點「{node.DisplayName}」的上游連線。上方是目前入邊，下方是可連入的其他節點。";

        IncomingList.Items.Clear();
        foreach (var edge in FlowGraph.Incoming(_editor.Document, _nodeId))
        {
            var from = FlowGraph.FindNode(_editor.Document, edge.FromNodeId);
            IncomingList.Items.Add(new LinkItem(edge.FromNodeId, from?.DisplayName ?? edge.FromNodeId));
        }

        CandidateList.Items.Clear();
        foreach (var other in _editor.Document.Nodes)
        {
            if (string.Equals(other.Id, _nodeId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (FlowGraph.HasEdge(_editor.Document, other.Id, _nodeId))
                continue;
            CandidateList.Items.Add(new LinkItem(other.Id, other.DisplayName));
        }
    }

    private void OnDisconnectClick(object sender, RoutedEventArgs e)
    {
        if (IncomingList.SelectedItem is not LinkItem item)
            return;
        var result = _editor.Disconnect(item.Id, _nodeId);
        if (!result.Success)
        {
            MessageBox.Show(this, result.Message, "無法斷線", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Changed = true;
        Refresh();
    }

    private void OnConnectClick(object sender, RoutedEventArgs e)
    {
        if (CandidateList.SelectedItem is not LinkItem item)
            return;
        var result = _editor.Connect(item.Id, _nodeId);
        if (!result.Success)
        {
            MessageBox.Show(this, result.Message, "無法連線", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Changed = true;
        Refresh();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private sealed class LinkItem
    {
        public LinkItem(string id, string name)
        {
            Id = id;
            Name = name;
        }

        public string Id { get; }
        public string Name { get; }
        public override string ToString() => Name;
    }
}
