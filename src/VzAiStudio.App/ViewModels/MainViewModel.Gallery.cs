using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using VzAiStudio.App.Models;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Gallery;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.ViewModels;

/// <summary>
/// 第 3 階段圖庫篩選、排序、Tag 與右鍵操作。耗時 IO 走非同步，避免凍結畫面。
/// </summary>
public sealed partial class MainViewModel
{
    public event Action? RequestOpenGalleryFilterDialog;
    public event Action? RequestOpenTagManagerDialog;
    public event Action? RequestExportFolderDialog;
    public event Action<string>? RequestCopyText;
    public event Action<string>? RequestRevealPath;

    private void InitializeGalleryCommands()
    {
        OpenGalleryFilterCommand = new RelayCommand(() => RequestOpenGalleryFilterDialog?.Invoke(), () => _sourceImages.Count > 0);
        ResetGalleryCommand = new RelayCommand(ResetGalleryQuery);
        OpenTagManagerCommand = new RelayCommand(OpenTagManager);
        ToggleSortDirectionCommand = new RelayCommand(() => SortDescending = !SortDescending);
        ToggleHotkeyTagCommand = new RelayCommand(ToggleHotkeyTag);
        SetProjectThumbnailFromSelectionCommand = new RelayCommand(() => _ = UpdateProjectThumbnailAsync(), () => HasOpenProject && SelectedImage is not null);
        RevealInExplorerCommand = new RelayCommand(RevealSelectedInExplorer, () => SelectedImage is not null);
        CopyFileNameCommand = new RelayCommand(CopySelectedFileNames, () => GetTargetImages().Count > 0);
        CopyFullPathCommand = new RelayCommand(CopySelectedFullPaths, () => GetTargetImages().Count > 0);
        ExportSelectedImagesCommand = new RelayCommand(() => RequestExportFolderDialog?.Invoke(), () => HasOpenProject && GetTargetImages().Count > 0);
        RemoveSelectedImagesCommand = new RelayCommand(RemoveSelectedImages, () => HasOpenProject && GetTargetImages().Count > 0);
        ShowSelectedImageDetailsCommand = new RelayCommand(ShowSelectedImageDetails, () => GetTargetImages().Count > 0);
        ApplyImageTagCommand = new RelayCommand(ApplyImageTagFromMenu);
        RemoveImageTagCommand = new RelayCommand(RemoveImageTagFromMenu);
    }

    public IReadOnlyList<TagDefinition> CurrentImageTags =>
        _session.ActiveProject?.Tags.Tags.Where(t => t.Kind == TagKind.Image).ToList()
        ?? [];

    public void SetSelectedGalleryImages(IEnumerable<ImageItem> items)
    {
        _selectedGalleryImages.Clear();
        _selectedGalleryImages.AddRange(items);
        RelayCommand.RaiseCanExecuteChanged();
    }

    public GalleryQueryState GalleryQuery => _galleryQuery;

    public IReadOnlyList<GalleryImageSnapshot> GetSourceSnapshots() =>
        _sourceImages.Select(i => i.ToSnapshot()).ToList();

    public void ApplyFilterFromDialog(string keyword, GalleryFilterExpression expression)
    {
        _galleryQuery.Keyword = keyword;
        _galleryQuery.Filter = expression;
        ApplyGalleryQuery(keepSelection: true);
        StatusMessage = $"已套用篩選：{GalleryFilterSummary}（{GalleryCountText}）";
    }

    public void ResetGalleryQuery()
    {
        var snapshots = GetSourceSnapshots();
        var result = _galleryQuery.Reset(snapshots, BuildTagNameMap());
        SelectedSortField = GallerySortField.DisplayIndex;
        SortDescending = false;
        ApplyQueryResult(result, keepSelection: false);
        StatusMessage = $"已重置圖庫篩選與排序（{GalleryCountText}）。";
    }

    public void ApplyGalleryQuery(bool keepSelection)
    {
        var selectedIds = keepSelection
            ? GetTargetImages().Select(i => i.QueryId).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var currentId = SelectedImage?.QueryId;
        var result = _galleryQuery.Query(GetSourceSnapshots(), BuildTagNameMap());
        ApplyQueryResult(result, keepSelection);

        if (keepSelection && selectedIds.Count > 0)
        {
            var restored = GalleryImages.Where(i => selectedIds.Contains(i.QueryId)).ToList();
            SetSelectedGalleryImages(restored);
            SelectedImage = restored.FirstOrDefault(i => i.QueryId == currentId) ?? restored.FirstOrDefault();
        }
        else if (GalleryImages.Count > 0 && SelectedImage is null)
        {
            SelectedImage = GalleryImages[0];
        }
        else if (SelectedImage is not null && GalleryImages.All(i => i.QueryId != SelectedImage.QueryId))
        {
            SelectedImage = GalleryImages.FirstOrDefault();
        }
    }

    public void RefreshGalleryTags()
    {
        foreach (var item in _sourceImages)
            RefreshItemTags(item);
        ApplyGalleryQuery(keepSelection: true);
        OnPropertyChanged(nameof(CurrentImageTags));
    }

    public async Task ExportSelectedImagesAsync(string destinationFolder)
    {
        if (!HasOpenProject)
        {
            RequestShowNotice?.Invoke("匯出選取影像", "請先開啟或建立專案，才能匯出專案內影像。");
            return;
        }

        var ids = GetTargetImages().Select(i => i.ProjectImageId).Where(id => !string.IsNullOrWhiteSpace(id)).Cast<string>().ToList();
        if (ids.Count == 0)
        {
            RequestShowNotice?.Invoke("匯出選取影像", "請先選取至少一張專案影像。");
            return;
        }

        try
        {
            StatusMessage = "正在匯出選取影像…";
            var result = await Task.Run(() => _session.Gallery.ExportImages(_session.ActiveProject!, ids, destinationFolder));
            var body =
                $"成功 {result.SucceededCount}、略過 {result.SkippedCount}、失敗 {result.FailedCount}。\n" +
                $"目標資料夾：{result.DestinationFolder}\n\n" +
                string.Join("\n", result.Messages.Take(20));
            RequestShowInfo?.Invoke("匯出選取影像", body);
            StatusMessage = $"匯出完成：成功 {result.SucceededCount}、略過 {result.SkippedCount}、失敗 {result.FailedCount}。";
        }
        catch (Exception ex)
        {
            RequestShowError?.Invoke("匯出失敗", ex.Message);
        }
    }

    public void ToggleHotkeySlot(int slot)
    {
        if (!HasOpenProject)
        {
            RequestShowNotice?.Invoke("圖像 Tag 快捷鍵", "請先開啟或建立專案以永久儲存 Tag。");
            return;
        }

        var ids = GetTargetImages().Select(i => i.ProjectImageId).Where(id => !string.IsNullOrWhiteSpace(id)).Cast<string>().ToList();
        if (ids.Count == 0)
        {
            RequestShowNotice?.Invoke("圖像 Tag 快捷鍵", "請先選取至少一張影像。");
            return;
        }

        RunStudio(() =>
        {
            var result = _session.Tags.ToggleHotkeySlot(_session.ActiveProject!, ids, slot);
            RefreshGalleryTags();
            StatusMessage = $"已切換 Ctrl+{slot} 圖像 Tag：變更 {result.ChangedImageCount} 張。";
        });
    }

    private void ApplyQueryResult(GalleryQueryResult result, bool keepSelection)
    {
        var map = _sourceImages.ToDictionary(i => i.QueryId, StringComparer.OrdinalIgnoreCase);
        GalleryImages.Clear();
        foreach (var snapshot in result.Visible)
        {
            if (map.TryGetValue(snapshot.Id, out var item))
                GalleryImages.Add(item);
        }

        GalleryCountText = result.CountText;
        GalleryFilterSummary = result.FilterSummary;
        OnPropertyChanged(nameof(GalleryCount));
        OnPropertyChanged(nameof(GalleryTotalCount));
        OnPropertyChanged(nameof(GalleryIndexText));
        ReloadVisibleThumbnails();
        if (!keepSelection)
            SetSelectedGalleryImages(SelectedImage is null ? [] : [SelectedImage]);
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void RefreshItemTags(ImageItem item)
    {
        if (_session.ActiveProject is null || string.IsNullOrWhiteSpace(item.ProjectImageId))
        {
            item.ReplaceTags([], StudioFormat.GalleryTagCapsuleLimit);
            return;
        }

        var record = _session.ActiveProject.Catalog.Images.FirstOrDefault(i =>
            string.Equals(i.Id, item.ProjectImageId, StringComparison.OrdinalIgnoreCase));
        if (record is null)
        {
            item.ReplaceTags([], StudioFormat.GalleryTagCapsuleLimit);
            return;
        }

        var tags = record.TagIds
            .Select(id => _session.ActiveProject.Tags.Tags.FirstOrDefault(t =>
                string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)))
            .Where(t => t is not null)
            .Cast<TagDefinition>();
        item.ReplaceTags(tags, StudioFormat.GalleryTagCapsuleLimit);
        item.Notes = record.Notes ?? "";
        item.JudgmentStatus = record.JudgmentStatus;
    }

    private Dictionary<string, string> BuildTagNameMap()
    {
        return (_session.ActiveProject?.Tags.Tags ?? [])
            .ToDictionary(t => t.Id, t => t.Name, StringComparer.OrdinalIgnoreCase);
    }

    private List<ImageItem> GetTargetImages()
    {
        if (_selectedGalleryImages.Count > 0)
            return _selectedGalleryImages.ToList();
        return SelectedImage is null ? [] : [SelectedImage];
    }

    private void OpenTagManager()
    {
        if (!HasOpenProject)
        {
            RequestShowNotice?.Invoke("Tag 管理", "請先開啟或建立專案以永久儲存 Tag。純開圖未開專案模式仍可瀏覽並做篩選排序。");
            return;
        }

        RequestOpenTagManagerDialog?.Invoke();
    }

    private void ToggleHotkeyTag(object? parameter)
    {
        if (parameter is int slot)
            ToggleHotkeySlot(slot);
        else if (int.TryParse(parameter?.ToString(), out int parsed))
            ToggleHotkeySlot(parsed);
    }

    private void ApplyImageTagFromMenu(object? parameter)
    {
        if (parameter is not string tagId)
            return;
        MutateSelectedTags(ids => _session.Tags.ApplyImageTags(_session.ActiveProject!, ids, [tagId]), "已套用圖像 Tag。");
    }

    private void RemoveImageTagFromMenu(object? parameter)
    {
        if (parameter is not string tagId)
            return;
        MutateSelectedTags(ids => _session.Tags.RemoveImageTags(_session.ActiveProject!, ids, [tagId]), "已移除圖像 Tag。");
    }

    private void MutateSelectedTags(Func<IReadOnlyList<string>, TagBatchResult> action, string success)
    {
        if (!HasOpenProject)
        {
            RequestShowNotice?.Invoke("圖像 Tag", "請先開啟或建立專案以永久儲存 Tag。");
            return;
        }

        var ids = GetTargetImages().Select(i => i.ProjectImageId).Where(id => !string.IsNullOrWhiteSpace(id)).Cast<string>().ToList();
        if (ids.Count == 0)
        {
            RequestShowNotice?.Invoke("圖像 Tag", "請先選取至少一張影像。");
            return;
        }

        RunStudio(() =>
        {
            action(ids);
            RefreshGalleryTags();
            StatusMessage = success;
        });
    }

    private void RevealSelectedInExplorer()
    {
        var item = SelectedImage ?? GetTargetImages().FirstOrDefault();
        if (item is null)
            return;
        RequestRevealPath?.Invoke(item.FilePath);
    }

    private void CopySelectedFileNames()
    {
        var text = string.Join(Environment.NewLine, GetTargetImages().Select(i => i.FileName));
        RequestCopyText?.Invoke(text);
        StatusMessage = "已複製檔名。";
    }

    private void CopySelectedFullPaths()
    {
        var text = string.Join(Environment.NewLine, GetTargetImages().Select(i => i.FilePath));
        RequestCopyText?.Invoke(text);
        StatusMessage = "已複製完整路徑。";
    }

    public IReadOnlyList<string> GetSelectedProjectImageIds() =>
        GetTargetImages().Select(i => i.ProjectImageId).Where(id => !string.IsNullOrWhiteSpace(id)).Cast<string>().ToList();

    public void RemoveSelectedImages()
    {
        if (!HasOpenProject)
        {
            RequestShowNotice?.Invoke("從專案移除", "純開圖瀏覽模式請改用清空圖庫。");
            return;
        }

        RequestRemoveSelectedImages?.Invoke();
    }

    public event Action? RequestRemoveSelectedImages;

    public async Task RemoveSelectedImagesAsync(bool deleteProjectCopies)
    {
        var ids = GetSelectedProjectImageIds();
        if (ids.Count == 0)
            return;

        try
        {
            StatusMessage = "正在從專案移除影像…";
            var result = await Task.Run(() =>
                _session.Gallery.RemoveImages(_session.ActiveProject!, ids, deleteProjectCopies));
            ReloadGalleryFromProject();
            RefreshProjectUi();
            var extra = result.Messages.Count == 0 ? "" : "\n" + string.Join("\n", result.Messages);
            RequestShowInfo?.Invoke(
                "從專案移除影像",
                $"已移除 {result.RemovedCount} 張。刪除複製檔 {result.DeletedCopyCount} 個。{extra}");
            StatusMessage = $"已從專案移除 {result.RemovedCount} 張影像。";
        }
        catch (Exception ex)
        {
            RequestShowError?.Invoke("移除失敗", ex.Message);
        }
    }

    private void ShowSelectedImageDetails()
    {
        var items = GetTargetImages();
        if (items.Count == 0)
            return;

        if (HasOpenProject && _session.ActiveProject is not null)
        {
            var sources = items
                .Select(item => _session.ActiveProject.Catalog.Images.FirstOrDefault(r => r.Id == item.ProjectImageId))
                .Where(r => r is not null)
                .Select(r => GalleryOperationService.FromRecord(_session.ActiveProject.RootPath, r!));
            var text = _session.Gallery.FormatImageDetails(_session.ActiveProject, sources, _session.ActiveProject.Tags);
            RequestShowInfo?.Invoke("影像詳細資訊", text);
            return;
        }

        var browse = string.Join("\n\n----------\n\n", items.Select(item =>
            $"檔名：{item.FileName}\n完整路徑：{item.FilePath}\n缺檔：{(item.IsMissing ? "是" : "否")}\n解析度：{item.DimensionsText}\n檔案大小：{item.FileSizeText}\n判定狀態：{item.StatusText}\n圖像 Tag：（純開圖模式無專案 Tag）"));
        RequestShowInfo?.Invoke("影像詳細資訊", browse);
    }

    private void PersistImageDimensions(ImageItem item)
    {
        if (!HasOpenProject || _session.ActiveProject is null || string.IsNullOrWhiteSpace(item.ProjectImageId))
            return;
        if (item.PixelWidth <= 0 || item.PixelHeight <= 0)
            return;

        var record = _session.ActiveProject.Catalog.Images.FirstOrDefault(i => i.Id == item.ProjectImageId);
        if (record is null)
            return;
        if (record.Width == item.PixelWidth && record.Height == item.PixelHeight)
            return;

        record.Width = item.PixelWidth;
        record.Height = item.PixelHeight;
        ScheduleCatalogSave();
    }

    private void ScheduleCatalogSave()
    {
        _catalogSaveCts?.Cancel();
        _catalogSaveCts = new CancellationTokenSource();
        var token = _catalogSaveCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(400, token).ConfigureAwait(false);
                Application.Current?.Dispatcher.Invoke(() =>
                {
                    if (HasOpenProject)
                        _session.SaveActiveProjectCatalog();
                });
            }
            catch (OperationCanceledException)
            {
                // 後續縮圖又更新了解析度，改由下一次延遲寫入。
            }
        }, token);
    }
}

public sealed record GallerySortOption(GallerySortField Field, string DisplayName);
