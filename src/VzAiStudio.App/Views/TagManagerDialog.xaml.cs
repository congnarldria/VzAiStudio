using System.Windows;
using System.Windows.Controls;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>
/// Tag 管理對話框：圖像 Tag／視圖 Tag 分頁，並可對目前選取影像批次套用。
/// </summary>
public partial class TagManagerDialog : Window
{
    private readonly StudioSession _session;
    private readonly IReadOnlyList<string> _selectedImageIds;
    private readonly bool _hasProject;

    public TagManagerDialog(StudioSession session, IReadOnlyList<string> selectedImageIds, bool hasProject)
    {
        InitializeComponent();
        _session = session;
        _selectedImageIds = selectedImageIds;
        _hasProject = hasProject;
        Reload();
    }

    public bool Changed { get; private set; }

    private OpenProjectState Project =>
        _session.ActiveProject ?? throw new InvalidOperationException("目前沒有開啟中的專案。");

    private void Reload()
    {
        if (!_hasProject || _session.ActiveProject is null)
        {
            ImageTagList.ItemsSource = null;
            ViewTagList.ItemsSource = null;
            HintText.Text = "請先開啟或建立專案以永久儲存 Tag。純開圖瀏覽模式只能篩選與排序。";
            return;
        }

        ImageTagList.ItemsSource = Project.Tags.Tags
            .Where(t => t.Kind == TagKind.Image)
            .Select(t => new TagListItem(t))
            .ToList();
        ViewTagList.ItemsSource = Project.Tags.Tags
            .Where(t => t.Kind == TagKind.View)
            .Select(t => new TagListItem(t))
            .ToList();
        HintText.Text = $"目前選取 {_selectedImageIds.Count} 張影像。圖像 Tag 快捷鍵為 Ctrl+1～Ctrl+9。";
    }

    private TagDefinition? SelectedImageTag => (ImageTagList.SelectedItem as TagListItem)?.Definition;
    private TagDefinition? SelectedViewTag => (ViewTagList.SelectedItem as TagListItem)?.Definition;

    private void OnImageTagSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedImageTag is TagDefinition tag)
            HintText.Text = $"已選 Tag「{tag.Name}」，顏色 {tag.Color}，快捷鍵 {(tag.HotkeySlot is int slot ? $"Ctrl+{slot}" : "未指定")}。";
    }

    private void OnAddImageTagClick(object sender, RoutedEventArgs e) => AddTag(TagKind.Image);
    private void OnAddViewTagClick(object sender, RoutedEventArgs e) => AddTag(TagKind.View);

    private void AddTag(TagKind kind)
    {
        if (!EnsureProject()) return;
        var input = new TextInputDialog(kind == TagKind.Image ? "新增圖像 Tag" : "新增視圖 Tag", "請輸入 Tag 名稱：", "") { Owner = this };
        if (input.ShowDialog() != true) return;
        Run(() =>
        {
            _session.Tags.Add(Project, kind, input.Value);
            Changed = true;
            Reload();
        });
    }

    private void OnRenameClick(object sender, RoutedEventArgs e) => Rename(SelectedImageTag);
    private void OnRenameViewClick(object sender, RoutedEventArgs e) => Rename(SelectedViewTag);

    private void Rename(TagDefinition? tag)
    {
        if (!EnsureProject() || tag is null) return;
        var input = new TextInputDialog("重新命名 Tag", "請輸入新名稱：", tag.Name) { Owner = this };
        if (input.ShowDialog() != true) return;
        Run(() =>
        {
            _session.Tags.Rename(Project, tag.Id, input.Value);
            Changed = true;
            Reload();
        });
    }

    private void OnRecolorClick(object sender, RoutedEventArgs e) => Recolor(SelectedImageTag);
    private void OnRecolorViewClick(object sender, RoutedEventArgs e) => Recolor(SelectedViewTag);

    private void Recolor(TagDefinition? tag)
    {
        if (!EnsureProject() || tag is null) return;
        var input = new TextInputDialog("修改 Tag 顏色", "請輸入 #RRGGBB 色碼：", tag.Color) { Owner = this };
        if (input.ShowDialog() != true) return;
        Run(() =>
        {
            _session.Tags.Recolor(Project, tag.Id, input.Value);
            Changed = true;
            Reload();
        });
    }

    private void OnHotkeyClick(object sender, RoutedEventArgs e)
    {
        if (!EnsureProject() || SelectedImageTag is not TagDefinition tag) return;
        var input = new TextInputDialog("設定快捷鍵槽位", "請輸入 1～9，空白表示清除：", tag.HotkeySlot?.ToString() ?? "") { Owner = this };
        if (input.ShowDialog() != true) return;
        Run(() =>
        {
            int? slot = string.IsNullOrWhiteSpace(input.Value) ? null : int.Parse(input.Value.Trim());
            _session.Tags.SetHotkeySlot(Project, tag.Id, slot);
            Changed = true;
            Reload();
        });
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e) => Delete(SelectedImageTag);
    private void OnDeleteViewClick(object sender, RoutedEventArgs e) => Delete(SelectedViewTag);

    private void Delete(TagDefinition? tag)
    {
        if (!EnsureProject() || tag is null) return;
        int affected = tag.Kind == TagKind.Image ? _session.Tags.CountImagesUsing(Project, tag.Id) : 0;
        var confirm = new ConfirmDialog(
            "刪除 Tag",
            $"即將刪除 Tag「{tag.Name}」。\n將同步移除 {affected} 張影像上的此 Tag 引用。",
            tag.Name)
        { Owner = this };
        if (confirm.ShowDialog() != true) return;
        Run(() =>
        {
            var result = _session.Tags.Delete(Project, tag.Id);
            Changed = true;
            Reload();
            HintText.Text = $"已刪除 Tag「{result.TagName}」，影響 {result.AffectedImageCount} 張影像。";
        });
    }

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if (!EnsureProject() || SelectedImageTag is not TagDefinition tag) return;
        if (_selectedImageIds.Count == 0)
        {
            ShowError("請先在圖庫選取至少一張影像。");
            return;
        }

        Run(() =>
        {
            _session.Tags.ApplyImageTags(Project, _selectedImageIds, [tag.Id]);
            Changed = true;
            HintText.Text = $"已將「{tag.Name}」套用到選取影像。";
        });
    }

    private void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        if (!EnsureProject() || SelectedImageTag is not TagDefinition tag) return;
        if (_selectedImageIds.Count == 0)
        {
            ShowError("請先在圖庫選取至少一張影像。");
            return;
        }

        Run(() =>
        {
            _session.Tags.RemoveImageTags(Project, _selectedImageIds, [tag.Id]);
            Changed = true;
            HintText.Text = $"已從選取影像移除「{tag.Name}」。";
        });
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        if (!EnsureProject()) return;
        if (_selectedImageIds.Count == 0)
        {
            ShowError("請先在圖庫選取至少一張影像。");
            return;
        }

        var confirm = new ConfirmDialog(
            "清空圖像 Tag",
            $"即將清空 {_selectedImageIds.Count} 張選取影像的全部圖像 Tag。此操作不會刪除 Tag 定義。",
            null)
        { Owner = this };
        if (confirm.ShowDialog() != true) return;
        Run(() =>
        {
            _session.Tags.ClearImageTags(Project, _selectedImageIds, confirmed: true);
            Changed = true;
            HintText.Text = "已清空選取影像的全部圖像 Tag。";
        });
    }

    private bool EnsureProject()
    {
        if (_hasProject && _session.ActiveProject is not null)
            return true;
        ShowError("請先開啟或建立專案以永久儲存 Tag。");
        return false;
    }

    private void Run(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    private void ShowError(string message)
    {
        new NoticeDialog("Tag 管理", message, isError: true) { Owner = this }.ShowDialog();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        DialogResult = Changed;
        Close();
    }

    private sealed class TagListItem
    {
        public TagListItem(TagDefinition definition)
        {
            Definition = definition;
            DisplayText = definition.Kind == TagKind.Image
                ? $"{definition.Name}    {definition.Color}    {(definition.HotkeySlot is int slot ? $"Ctrl+{slot}" : "無快捷鍵")}"
                : $"{definition.Name}    {definition.Color}";
        }

        public TagDefinition Definition { get; }
        public string DisplayText { get; }
    }
}
