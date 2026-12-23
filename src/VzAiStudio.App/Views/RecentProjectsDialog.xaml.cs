using System.Windows;
using VzAiStudio.Core.Models;

namespace VzAiStudio.App.Views;

/// <summary>
/// 最近開啟專案清單。
/// </summary>
public partial class RecentProjectsDialog : Window
{
    public sealed class RecentRow
    {
        public required RecentProjectEntry Entry { get; init; }
        public string DisplayText =>
            $"{Entry.Name}    {Entry.LastOpenedUtc.ToLocalTime():yyyy-MM-dd HH:mm}    {Entry.Path}";
    }

    public RecentProjectEntry? SelectedEntry { get; private set; }

    public RecentProjectsDialog(IEnumerable<RecentProjectEntry> items)
    {
        InitializeComponent();
        RecentList.ItemsSource = items.Select(i => new RecentRow { Entry = i }).ToList();
    }

    private void OnOpenClick(object sender, RoutedEventArgs e)
    {
        if (RecentList.SelectedItem is not RecentRow row)
        {
            MessageBox.Show(this, "請先選取要打開的專案。", "最近開啟專案", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SelectedEntry = row.Entry;
        DialogResult = true;
        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
