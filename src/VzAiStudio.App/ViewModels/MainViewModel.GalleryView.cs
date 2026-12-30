using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Models;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Gallery;
using VzAiStudio.Core.Models;

namespace VzAiStudio.App.ViewModels;

/// <summary>
/// 圖庫小圖／詳細模式、按需縮圖、大圖預讀與快速切換。
/// </summary>
public sealed partial class MainViewModel
{
    private ThumbnailService _thumbnailService = new();
    private readonly FullImageCache _fullImageCache = new();
    private PixelLease? _canvasLease;
    private readonly LatestWinsGate _canvasLoadGate = new();
    private readonly LatestWinsGate _prefetchGate = new();
    private GalleryBadgeIndex _badgeIndex = new();
    private string _galleryViewMode = GalleryViewSettings.CompactMode;
    private int _galleryThumbnailDecodeWidth = 128;
    private string _gallerySearchText = "";
    private bool _gallerySelectAll;
    private int _visibleThumbStart;
    private int _visibleThumbEnd = -1;
    private CancellationTokenSource? _visibleThumbCts;
    private DateTime _lastStatsLogUtc = DateTime.MinValue;

    public event Action? RequestSyncGallerySelection;
    public event Action? GalleryViewModeChanged;
    /// <summary>切換圖庫影像前觸發。主視窗應先自動儲存未寫入的標注。</summary>
    public event Func<bool>? RequestPrepareGalleryNavigation;

    public ICommand ToggleGalleryViewModeCommand { get; private set; } = null!;
    public ICommand SetGalleryThumbnailSizeCommand { get; private set; } = null!;
    public ICommand ClearThumbnailCacheCommand { get; private set; } = null!;
    public ICommand SelectAllGalleryCommand { get; private set; } = null!;
    public ICommand FirstImageCommand { get; private set; } = null!;
    public ICommand LastImageCommand { get; private set; } = null!;

    public IReadOnlyList<GalleryThumbnailSizeOption> ThumbnailSizeOptions { get; } =
    [
        new(96, "小"),
        new(128, "中"),
        new(160, "大"),
        new(192, "特大")
    ];

    private void InitializeGalleryView()
    {
        LoadGalleryViewPreferences();
        ToggleGalleryViewModeCommand = new RelayCommand(ToggleGalleryViewMode);
        SetGalleryThumbnailSizeCommand = new RelayCommand(p =>
        {
            if (p is int width)
                GalleryThumbnailDecodeWidth = width;
            else if (p is string text && int.TryParse(text, out var parsed))
                GalleryThumbnailDecodeWidth = parsed;
        });
        ClearThumbnailCacheCommand = new RelayCommand(ClearThumbnailCache);
        SelectAllGalleryCommand = new RelayCommand(SelectAllVisibleGallery, () => GalleryImages.Count > 0);
        FirstImageCommand = new RelayCommand(SelectFirstImage, () => GalleryImages.Count > 0);
        LastImageCommand = new RelayCommand(SelectLastImage, () => GalleryImages.Count > 0);
    }

    public bool IsCompactGallery =>
        string.Equals(_galleryViewMode, GalleryViewSettings.CompactMode, StringComparison.Ordinal);

    public string GalleryViewMode
    {
        get => _galleryViewMode;
        set
        {
            var mode = GalleryViewSettings.NormalizeMode(value);
            if (SetProperty(ref _galleryViewMode, mode))
            {
                OnPropertyChanged(nameof(IsCompactGallery));
                OnPropertyChanged(nameof(GalleryViewModeToggleText));
                PersistGalleryViewPreferences();
                GalleryViewModeChanged?.Invoke();
            }
        }
    }

    public string GalleryViewModeToggleText => IsCompactGallery ? "詳細" : "小圖";

    public int GalleryThumbnailDecodeWidth
    {
        get => _galleryThumbnailDecodeWidth;
        set
        {
            int width = GalleryViewSettings.NormalizeDecodeWidth(value);
            if (SetProperty(ref _galleryThumbnailDecodeWidth, width))
            {
                OnPropertyChanged(nameof(CompactThumbWidth));
                OnPropertyChanged(nameof(CompactThumbHeight));
                PersistGalleryViewPreferences();
                ReloadVisibleThumbnails();
            }
        }
    }

    public int CompactThumbWidth => Math.Max(72, GalleryThumbnailDecodeWidth);
    public int CompactThumbHeight => Math.Max(54, (int)Math.Round(GalleryThumbnailDecodeWidth * 0.72));

    public string GallerySearchText
    {
        get => _gallerySearchText;
        set
        {
            if (SetProperty(ref _gallerySearchText, value ?? ""))
            {
                _galleryQuery.Keyword = _gallerySearchText;
                ApplyGalleryQuery(keepSelection: true);
            }
        }
    }

    public bool GallerySelectAll
    {
        get => _gallerySelectAll;
        set
        {
            if (SetProperty(ref _gallerySelectAll, value) && value)
                SelectAllVisibleGallery();
        }
    }

    public string GalleryIndexText
    {
        get
        {
            if (GalleryImages.Count == 0 || SelectedImage is null)
                return "0 / " + GalleryImages.Count;
            int idx = GalleryImages.IndexOf(SelectedImage);
            return idx < 0 ? "0 / " + GalleryImages.Count : $"{idx + 1} / {GalleryImages.Count}";
        }
    }

    public void ToggleGalleryViewMode() =>
        GalleryViewMode = IsCompactGallery ? GalleryViewSettings.DetailMode : GalleryViewSettings.CompactMode;

    public void NotifyVisibleGalleryRange(int firstVisible, int lastVisible)
    {
        var range = PrefetchWindow.VisibleRangeWithBuffer(firstVisible, lastVisible, GalleryImages.Count, buffer: 4);
        if (range.Start == _visibleThumbStart && range.EndInclusive == _visibleThumbEnd)
            return;
        _visibleThumbStart = range.Start;
        _visibleThumbEnd = range.EndInclusive;
        ReloadVisibleThumbnails();
    }

    public void ReloadVisibleThumbnails()
    {
        try { _visibleThumbCts?.Cancel(); } catch { }
        _visibleThumbCts?.Dispose();
        _visibleThumbCts = new CancellationTokenSource();
        var token = _visibleThumbCts.Token;

        if (GalleryImages.Count == 0)
            return;

        int start = _visibleThumbStart;
        int end = _visibleThumbEnd;
        if (end < start)
        {
            // 尚未量到可見範圍時，先載入開頭一小段，避免空白。
            start = 0;
            end = Math.Min(GalleryImages.Count - 1, 11);
        }

        var keep = new HashSet<ImageItem>();
        for (int i = start; i <= end && i < GalleryImages.Count; i++)
        {
            var item = GalleryImages[i];
            keep.Add(item);
            if (!item.IsMissing && item.Thumbnail is null)
                _ = LoadThumbnailForItemAsync(item, token);
        }

        // 記憶體預載開啟時，縮圖全部常駐，捲出畫面也不取消。
        bool keepAll = _session.Preferences.LoadPreferences().ImageMemoryCacheEnabled;
        if (!keepAll)
        {
            foreach (var item in GalleryImages)
            {
                if (!keep.Contains(item))
                    item.CancelThumbnailLoad();
            }
        }

        MaybeLogGalleryStats();
    }

    public bool TryNavigateGallery(int delta, bool absolute = false, int absoluteIndex = 0)
    {
        if (GalleryImages.Count == 0)
            return false;

        int idx = SelectedImage is null ? 0 : GalleryImages.IndexOf(SelectedImage);
        if (idx < 0) idx = 0;
        int next = absolute ? absoluteIndex : idx + delta;
        next = Math.Clamp(next, 0, GalleryImages.Count - 1);
        if (SelectedImage is not null && next == idx)
            return true;

        SelectedImage = GalleryImages[next];
        RequestSyncGallerySelection?.Invoke();
        return true;
    }

    public void SelectAllVisibleGallery()
    {
        SetSelectedGalleryImages(GalleryImages.ToList());
        _gallerySelectAll = GalleryImages.Count > 0;
        OnPropertyChanged(nameof(GallerySelectAll));
        RequestSyncGallerySelection?.Invoke();
    }

    private void SelectFirstImage() => TryNavigateGallery(0, absolute: true, absoluteIndex: 0);

    private void SelectLastImage() =>
        TryNavigateGallery(0, absolute: true, absoluteIndex: Math.Max(0, GalleryImages.Count - 1));

    private void LoadGalleryViewPreferences()
    {
        var pref = _session.Preferences.LoadPreferences();
        _galleryViewMode = GalleryViewSettings.NormalizeMode(pref.GalleryViewMode);
        _galleryThumbnailDecodeWidth = GalleryViewSettings.NormalizeDecodeWidth(pref.GalleryThumbnailDecodeWidth);
    }

    private void PersistGalleryViewPreferences()
    {
        var pref = _session.Preferences.LoadPreferences();
        pref.GalleryViewMode = _galleryViewMode;
        pref.GalleryThumbnailDecodeWidth = _galleryThumbnailDecodeWidth;
        _session.Preferences.SavePreferences(pref);
    }

    private void RefreshGalleryBadges()
    {
        _badgeIndex = HasOpenProject && _session.ActiveProject is not null
            ? GalleryBadgeIndex.Build(_session.ActiveProject.RootPath)
            : new GalleryBadgeIndex();

        foreach (var item in _sourceImages)
        {
            item.HasAnnotation = _badgeIndex.IsAnnotated(item.ProjectImageId);
            item.SplitLabel = _badgeIndex.SplitLabel(item.ProjectImageId);
        }
    }

    private void UseProjectThumbnailCache()
    {
        string dir = DiskThumbnailCache.DefaultDirectory();
        if (HasOpenProject && _session.ActiveProject is not null)
            dir = Path.Combine(_session.ActiveProject.RootPath, "cache", "thumbs");
        _thumbnailService = new ThumbnailService(dir);
        _fullImageCache.Clear();
    }

    private void ClearThumbnailCache()
    {
        int deleted = _thumbnailService.ClearDiskCache();
        try
        {
            var local = new DiskThumbnailCache(DiskThumbnailCache.DefaultDirectory());
            deleted += local.Clear();
        }
        catch { }

        foreach (var item in _sourceImages)
        {
            item.Thumbnail = null;
            item.IsThumbnailLoading = false;
        }

        ReloadVisibleThumbnails();
        StatusMessage = $"已清除縮圖快取（{deleted} 個檔案）。原圖與標注未刪除。";
        _session.Logs.Info("已清除圖庫縮圖快取。");
    }

    private async Task LoadThumbnailForItemAsync(ImageItem item, CancellationToken parentToken)
    {
        var cts = item.ReplaceThumbnailLoad();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(parentToken, cts.Token);
        var token = linked.Token;
        item.IsThumbnailLoading = true;
        try
        {
            int width = IsCompactGallery ? GalleryThumbnailDecodeWidth : ThumbnailService.DefaultDecodeWidth;
            var result = await _thumbnailService.GenerateAsync(item.FilePath, width, token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
                return;

            void Apply()
            {
                if (token.IsCancellationRequested)
                    return;
                item.Thumbnail = result.Thumbnail;
                if (item.PixelWidth <= 0)
                {
                    item.PixelWidth = result.PixelWidth;
                    item.PixelHeight = result.PixelHeight;
                }
                item.PixelFormatName = result.PixelFormatName;
                item.BitsPerPixel = result.BitsPerPixel;
                item.DpiX = result.DpiX;
                item.DpiY = result.DpiY;
                item.IsThumbnailLoading = false;
                PersistImageDimensions(item);
                if (ReferenceEquals(item, SelectedImage))
                    OnPropertyChanged(nameof(ImageInfoSummary));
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
        catch (Exception ex)
        {
            void Fail()
            {
                item.LoadError = ex.Message;
                item.IsThumbnailLoading = false;
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
                Fail();
            else
                dispatcher.Invoke(Fail);
        }
    }

    private void BeginLoadSelectedImageToCanvas(ImageItem? item)
    {
        var (generation, token) = _canvasLoadGate.Begin();
        if (item is null)
        {
            CurrentBitmap = null;
            ReleaseCanvasLease();
            RememberRawBitmap(null);
            UpdateCursorPixel(null, null, "--");
            StatusMessage = "已關閉目前影像。";
            ApplyJudgmentBadge("", "#7D8798");
            OnPropertyChanged(nameof(GalleryIndexText));
            return;
        }

        OnPropertyChanged(nameof(GalleryIndexText));

        if (item.IsMissing)
        {
            CurrentBitmap = null;
            ReleaseCanvasLease();
            item.LoadError = "缺檔";
            StatusMessage = $"缺檔：{item.FileName}";
            RequestShowError?.Invoke("影像缺檔", $"找不到專案影像：\n{item.FilePath}\n\n可使用「手動重新整理」重掃專案資料夾。");
            return;
        }

        if (_fullImageCache.TryAcquire(item.FilePath, out var cachedLease))
        {
            ShowCanvasLease(item, cachedLease, generation, fromCache: true);
            _ = PrefetchNeighborImagesAsync(token);
            return;
        }

        // 切換中先顯示已快取縮圖，避免畫面空白。
        if (item.Thumbnail is BitmapSource thumb)
        {
            CurrentBitmap = thumb;
            RememberRawBitmap(thumb);
        }

        _ = LoadFullImageAsync(item, generation, token);
    }

    private async Task LoadFullImageAsync(ImageItem item, int generation, CancellationToken token)
    {
        try
        {
            var loaded = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                if (!File.Exists(item.FilePath))
                    throw new FileNotFoundException("找不到指定的影像檔案。", item.FilePath);
                return _imageLoader.LoadForCache(item.FilePath);
            }, token).ConfigureAwait(false);

            if (!_canvasLoadGate.IsCurrent(generation) || token.IsCancellationRequested)
            {
                loaded.ReleaseCreationRef();
                return;
            }

            _fullImageCache.Adopt(item.FilePath, loaded);
            if (!_fullImageCache.TryAcquire(item.FilePath, out var lease))
                return;

            void Apply() => ShowCanvasLease(item, lease, generation, fromCache: false);
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
                Apply();
            else
                dispatcher.Invoke(Apply);

            _ = PrefetchNeighborImagesAsync(token);
        }
        catch (OperationCanceledException)
        {
            // 較新的切換已接手，丟棄這次結果。
        }
        catch (Exception ex)
        {
            if (!_canvasLoadGate.IsCurrent(generation))
                return;

            void Fail()
            {
                CurrentBitmap = item.Thumbnail;
                item.LoadError = ex.Message;
                StatusMessage = $"載入失敗：{item.FileName}";
                RequestShowError?.Invoke(
                    "無法載入影像",
                    $"開啟「{item.FileName}」時發生錯誤，檔案可能已損毀或格式不受支援。\n\n詳細資訊：{ex.Message}");
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
                Fail();
            else
                dispatcher.Invoke(Fail);
        }
    }

    private void ShowCanvasLease(ImageItem item, PixelLease lease, int generation, bool fromCache)
    {
        if (!_canvasLoadGate.IsCurrent(generation) || !ReferenceEquals(item, SelectedImage))
        {
            lease.Dispose();
            return;
        }

        var previous = _canvasLease;
        _canvasLease = lease;
        ApplyLoadedCanvas(item, lease.Bitmap, generation, fromCache);
        previous?.Dispose();
    }

    private void ReleaseCanvasLease()
    {
        var lease = _canvasLease;
        _canvasLease = null;
        lease?.Dispose();
    }

    private void ApplyLoadedCanvas(ImageItem item, BitmapSource bmp, int generation, bool fromCache)
    {
        if (!_canvasLoadGate.IsCurrent(generation))
            return;
        if (!ReferenceEquals(item, SelectedImage))
            return;

        item.PixelWidth = bmp.PixelWidth > 1 ? bmp.PixelWidth : item.PixelWidth;
        item.PixelHeight = bmp.PixelHeight > 1 ? bmp.PixelHeight : item.PixelHeight;
        item.PixelFormatName = bmp.Format.ToString();
        item.BitsPerPixel = bmp.Format.BitsPerPixel;
        item.DpiX = bmp.DpiX;
        item.DpiY = bmp.DpiY;
        item.LoadError = null;
        CurrentBitmap = bmp;
        RememberRawBitmap(bmp);
        StatusMessage = fromCache
            ? $"已載入（快取）：{item.FileName}（{bmp.PixelWidth} × {bmp.PixelHeight}，{bmp.Format}）"
            : $"已載入：{item.FileName}（{bmp.PixelWidth} × {bmp.PixelHeight}，{bmp.Format}）";
        if (HasOpenProject)
            EvaluateActiveJudgment();
    }

    private async Task PrefetchNeighborImagesAsync(CancellationToken token)
    {
        var (generation, prefetchToken) = _prefetchGate.Begin();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, prefetchToken);
        var ct = linked.Token;
        if (SelectedImage is null)
            return;

        int idx = GalleryImages.IndexOf(SelectedImage);
        var neighbors = PrefetchWindow.NeighborIndices(idx, GalleryImages.Count, PrefetchWindow.DefaultRadius);
        foreach (int n in neighbors)
        {
            if (ct.IsCancellationRequested || !_prefetchGate.IsCurrent(generation))
                return;
            var item = GalleryImages[n];
            if (item.IsMissing || _fullImageCache.Contains(item.FilePath))
                continue;
            try
            {
                var loaded = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    return _imageLoader.LoadForCache(item.FilePath);
                }, ct).ConfigureAwait(false);
                if (!ct.IsCancellationRequested)
                    _fullImageCache.Adopt(item.FilePath, loaded);
                else
                    loaded.ReleaseCreationRef();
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

    private void MaybeLogGalleryStats()
    {
        var line = _thumbnailService.Stats.TryBuildLogLine(TimeSpan.FromSeconds(8), minEvents: 24);
        if (line is null)
            return;
        _session.Logs.Info(line);
        _lastStatsLogUtc = DateTime.UtcNow;
    }

    private bool CanSelectPreviousImage()
    {
        if (GalleryImages.Count <= 1 || SelectedImage is null) return false;
        return GalleryImages.IndexOf(SelectedImage) > 0;
    }

    private void SelectPreviousImage() => TryNavigateGallery(-1);

    private bool CanSelectNextImage()
    {
        if (GalleryImages.Count <= 1 || SelectedImage is null) return false;
        int idx = GalleryImages.IndexOf(SelectedImage);
        return idx >= 0 && idx < GalleryImages.Count - 1;
    }

    private void SelectNextImage() => TryNavigateGallery(1);
}

public sealed record GalleryThumbnailSizeOption(int DecodeWidth, string Label);
