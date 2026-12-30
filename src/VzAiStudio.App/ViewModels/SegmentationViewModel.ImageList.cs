using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Gallery;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.ViewModels;

/// <summary>
/// 分割標注工作區影像清單：縮圖／詳細切換、可見範圍載入、大圖預讀與快速換圖。
/// </summary>
public sealed partial class SegmentationViewModel
{
    private readonly AnnotationDirtySaveGate _dirtySave = new();
    private readonly AnnotationSaveQueue _saveQueue = new();
    private readonly object _documentGate = new();
    private readonly Dictionary<string, MaskCanvas> _pendingCanvases = new(StringComparer.OrdinalIgnoreCase);
    private readonly FullImageCache _fullImageCache = new();
    private readonly LatestWinsGate _imageLoadGate = new();
    private readonly LatestWinsGate _prefetchGate = new();
    private ThumbnailService _thumbnailService = new();
    private string _imageListMode = GalleryViewSettings.ThumbnailMode;
    private int _visibleThumbStart;
    private int _visibleThumbEnd = -1;
    private CancellationTokenSource? _visibleThumbCts;

    public ICommand ToggleImageListModeCommand { get; private set; } = null!;

    /// <summary>縮圖載入與預讀統計，供測試與 studio.log 使用。</summary>
    public AnnotationDirtySaveGate DirtySave => _dirtySave;

    public bool IsThumbnailImageList =>
        string.Equals(_imageListMode, GalleryViewSettings.ThumbnailMode, StringComparison.Ordinal);

    public string ImageListModeToggleText => IsThumbnailImageList ? "詳細" : "縮圖";

    public string ImageListMode
    {
        get => _imageListMode;
        set
        {
            var mode = GalleryViewSettings.NormalizeSegmentationListMode(value);
            if (!SetProperty(ref _imageListMode, mode))
                return;
            OnPropertyChanged(nameof(IsThumbnailImageList));
            OnPropertyChanged(nameof(ImageListModeToggleText));
            PersistImageListPreferences();
            ReloadVisibleThumbnails();
        }
    }

    private void InitializeImageList()
    {
        LoadImageListPreferences();
        ToggleImageListModeCommand = new RelayCommand(() =>
            ImageListMode = IsThumbnailImageList ? GalleryViewSettings.DetailMode : GalleryViewSettings.ThumbnailMode);
        var project = _session.ActiveProject;
        if (project is not null)
            _thumbnailService = new ThumbnailService(Path.Combine(project.RootPath, "cache", "thumbs"));
    }

    public void NotifyVisibleImageRange(int firstVisible, int lastVisible)
    {
        var range = PrefetchWindow.VisibleRangeWithBuffer(firstVisible, lastVisible, Images.Count, buffer: 4);
        if (range.Start == _visibleThumbStart && range.EndInclusive == _visibleThumbEnd)
            return;
        _visibleThumbStart = range.Start;
        _visibleThumbEnd = range.EndInclusive;
        ReloadVisibleThumbnails();
    }

    public void ReloadVisibleThumbnails()
    {
        if (!IsThumbnailImageList)
            return;

        try { _visibleThumbCts?.Cancel(); } catch { }
        _visibleThumbCts?.Dispose();
        _visibleThumbCts = new CancellationTokenSource();
        var token = _visibleThumbCts.Token;
        if (Images.Count == 0)
            return;

        int start = _visibleThumbStart;
        int end = _visibleThumbEnd;
        if (end < start)
        {
            start = 0;
            end = Math.Min(Images.Count - 1, 11);
        }

        var keep = new HashSet<SegmentationImageItem>();
        for (int i = start; i <= end && i < Images.Count; i++)
        {
            var item = Images[i];
            keep.Add(item);
            if (item.Thumbnail is null && !string.IsNullOrWhiteSpace(item.FilePath) && File.Exists(item.FilePath))
                _ = LoadThumbnailAsync(item, token);
        }
    }

    /// <summary>上下鍵切換清單中的上一張／下一張。連續按住時只保留最後一次載入。</summary>
    public bool TryNavigateImage(int delta)
    {
        if (Images.Count == 0)
            return false;
        int idx = SelectedImage is null ? 0 : Images.IndexOf(SelectedImage);
        if (idx < 0) idx = 0;
        int next = Math.Clamp(idx + delta, 0, Images.Count - 1);
        if (SelectedImage is not null && next == idx)
            return true;
        SelectedImage = Images[next];
        return true;
    }

    private void BeginLoadImage(SegmentationImageItem item)
    {
        // 換圖前若標註有改，先快照並排入背景存檔，不阻塞切換。
        PersistCurrentCanvas(waitForDisk: false);
        var (generation, token) = _imageLoadGate.Begin();
        _loadTracker.BeginLoad();
        var project = _session.ActiveProject!;
        var record = project.Catalog.Images.First(i => i.Id == item.ImageId);
        var path = ProjectService.ResolveImagePath(project.RootPath, record);
        CurrentImagePath = path;
        CurrentImageFileName = string.IsNullOrWhiteSpace(record.FileName) ? Path.GetFileName(path) : record.FileName;

        if (_fullImageCache.TryGet(path, out var cached))
        {
            ApplyLoadedImage(item, cached, generation);
            _ = PrefetchNeighborImagesAsync(token);
            return;
        }

        // 切換中先顯示已快取縮圖，避免畫面空白。
        if (item.Thumbnail is BitmapSource thumb)
            CurrentBitmap = thumb;

        _ = LoadFullImageAsync(item, path, generation, token, System.Windows.Threading.Dispatcher.CurrentDispatcher);
    }

    private async Task LoadFullImageAsync(
        SegmentationImageItem item,
        string path,
        int generation,
        CancellationToken token,
        System.Windows.Threading.Dispatcher dispatcher)
    {
        try
        {
            var bmp = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return _loader.LoadFullImage(path);
            }, token).ConfigureAwait(false);

            if (!_imageLoadGate.IsCurrent(generation) || token.IsCancellationRequested)
                return;

            _fullImageCache.Set(path, bmp);
            void Apply() => ApplyLoadedImage(item, bmp, generation);
            // 一律回到開始載入時的 UI 執行緒，避免背景執行緒直接改畫面繫結。
            if (dispatcher.CheckAccess())
                Apply();
            else
                dispatcher.Invoke(Apply);

            _ = PrefetchNeighborImagesAsync(token);
        }
        catch (OperationCanceledException)
        {
            // 較新的切換已接手。
        }
        catch (Exception ex)
        {
            if (!_imageLoadGate.IsCurrent(generation))
                return;
            void Fail()
            {
                CurrentBitmap = item.Thumbnail;
                StatusText = "無法載入影像：" + ex.Message;
            }

            if (dispatcher.CheckAccess())
                Fail();
            else
                dispatcher.Invoke(Fail);
        }
    }

    private void ApplyLoadedImage(SegmentationImageItem item, BitmapSource bitmap, int generation)
    {
        if (!_imageLoadGate.IsCurrent(generation))
            return;
        if (!ReferenceEquals(item, SelectedImage))
            return;

        CurrentBitmap = bitmap;
        int width = bitmap.PixelWidth;
        int height = bitmap.PixelHeight;
        var viewId = ReloadViews(item.ImageId, width, height);
        SwitchView(viewId, force: true);
        RequestFit?.Invoke();
        ReloadComponents();
        SyncCurrentImagePreLabelDraftToCanvas();
    }

    private async Task PrefetchNeighborImagesAsync(CancellationToken token)
    {
        var (generation, prefetchToken) = _prefetchGate.Begin();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, prefetchToken);
        var ct = linked.Token;
        if (SelectedImage is null)
            return;

        int idx = Images.IndexOf(SelectedImage);
        foreach (int n in PrefetchWindow.NeighborIndices(idx, Images.Count, PrefetchWindow.DefaultRadius))
        {
            if (ct.IsCancellationRequested || !_prefetchGate.IsCurrent(generation))
                return;
            var item = Images[n];
            if (string.IsNullOrWhiteSpace(item.FilePath) || _fullImageCache.TryGet(item.FilePath, out _))
                continue;
            try
            {
                var bmp = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    return _loader.LoadFullImage(item.FilePath);
                }, ct).ConfigureAwait(false);
                if (!ct.IsCancellationRequested)
                    _fullImageCache.Set(item.FilePath, bmp);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                // 預讀失敗不影響目前畫面。
            }
        }
    }

    private async Task LoadThumbnailAsync(SegmentationImageItem item, CancellationToken token)
    {
        item.IsThumbnailLoading = true;
        try
        {
            var result = await _thumbnailService.GenerateAsync(item.FilePath, 128, token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
                return;
            void Apply()
            {
                if (token.IsCancellationRequested)
                    return;
                item.Thumbnail = result.Thumbnail;
                item.IsThumbnailLoading = false;
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
                Apply();
            else
                dispatcher.Invoke(Apply);
        }
        catch (OperationCanceledException)
        {
            item.IsThumbnailLoading = false;
        }
        catch
        {
            item.IsThumbnailLoading = false;
        }
    }

    private void RememberPendingCanvas(string imageId, string viewId, MaskCanvas canvas)
    {
        lock (_documentGate)
            _pendingCanvases[PendingKey(imageId, viewId)] = canvas.Clone();
    }

    private bool TryGetPendingCanvas(string imageId, string viewId, int width, int height, out MaskCanvas canvas)
    {
        lock (_documentGate)
        {
            if (_pendingCanvases.TryGetValue(PendingKey(imageId, viewId), out var pending) &&
                pending.Width == width && pending.Height == height)
            {
                canvas = pending.Clone();
                return true;
            }
        }

        canvas = null!;
        return false;
    }

    private static string PendingKey(string imageId, string viewId) => imageId + "|" + viewId;

    private void LoadImageListPreferences()
    {
        try
        {
            _imageListMode = GalleryViewSettings.NormalizeSegmentationListMode(
                _session.Preferences.LoadPreferences().SegmentationImageListMode);
        }
        catch
        {
            _imageListMode = GalleryViewSettings.ThumbnailMode;
        }
    }

    private void PersistImageListPreferences()
    {
        try
        {
            var pref = _session.Preferences.LoadPreferences();
            pref.SegmentationImageListMode = _imageListMode;
            _session.Preferences.SavePreferences(pref);
        }
        catch
        {
            // 偏好寫入失敗不阻斷清單切換。
        }
    }
}
