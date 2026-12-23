using System.Windows;
using VzAiStudio.Core.Models;

namespace VzAiStudio.App.Views;

/// <summary>
/// 管理已有版本：回退、編輯、刪除。
/// </summary>
public partial class VersionManagerDialog : Window
{
    public sealed class VersionRow
    {
        public required VersionListItem Item { get; init; }
        public string DisplayText =>
            $"{Item.Name}    {Item.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}    影像 {Item.ImageCount} 張    {Item.Notes}";
    }

    public event Action<VersionListItem>? RequestRollback;
    public event Action<VersionListItem>? RequestEdit;
    public event Action<VersionListItem>? RequestDelete;

    public VersionManagerDialog(IEnumerable<VersionListItem> versions)
    {
        InitializeComponent();
        Bind(versions);
    }

    public void Bind(IEnumerable<VersionListItem> versions)
    {
        VersionList.ItemsSource = versions.Select(v => new VersionRow { Item = v }).ToList();
    }

    private VersionListItem? Selected => (VersionList.SelectedItem as VersionRow)?.Item;

    private void OnRollbackClick(object sender, RoutedEventArgs e)
    {
        if (Selected is null)
        {
            MessageBox.Show(this, "請先選取版本。", "管理已有版本", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        RequestRollback?.Invoke(Selected);
    }

    private void OnEditClick(object sender, RoutedEventArgs e)
    {
        if (Selected is null)
        {
            MessageBox.Show(this, "請先選取版本。", "管理已有版本", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        RequestEdit?.Invoke(Selected);
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (Selected is null)
        {
            MessageBox.Show(this, "請先選取版本。", "管理已有版本", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        RequestDelete?.Invoke(Selected);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
