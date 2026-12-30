using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Models;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Gallery;
using VzAiStudio.Core.Imaging;

namespace VzAiStudio.App.ViewModels;

/// <summary>
/// 開專案與匯入後，在背景把影像與縮圖載入記憶體。可停止，並受可用記憶體上限約束。
/// </summary>
public sealed partial class MainViewModel
{
    private CancellationTokenSource? _residentLoadCts;
    private FileSystemWatcher? _imageWatcher;
    private int _residentLoadedCount;
    private int _residentTotalCount;
    private int _residentGeneration;
    private bool _residentLoadRunning;
    private string _imageMemoryLoadText = "";
    private double _imageMemoryLoadPercent;
    private string _mixedFormatWarningText = "";
    private string _lastMixedFormatLog = "";
    private bool _mixedFormatWarningCompact;

    public ICommand StopImageMemoryLoadCommand { get; private set; } = null!;

    /// <summary>分割工作區與主圖庫共用同一份大圖記憶體，換圖時不必再讀硬碟。</summary>
    internal FullImageCache SharedFullImages => _fullImageCache;

    public bool IsImageMemoryLoadVisible => _residentLoadRunning;

    public string ImageMemoryLoadText
    {
        get => _imageMemoryLoadText;
        private set => SetProperty(ref _imageMemoryLoadText, value);
    }

    public double ImageMemoryLoadPercent
    {
        get => _imageMemoryLoadPercent;
        private set => SetProperty(ref _imageMemoryLoadPercent, value);
    }

    public bool IsMixedFormatWarningVisible => !string.IsNullOrEmpty(_mixedFormatWarningText);

    public string MixedFormatWarningText => _mixedFormatWarningText;

    public string MixedFormatWarningTooltip => ImageMemoryEstimator.MixedFormatTooltip;

    public bool IsMixedFormatWarningCompact
    {
        get => _mixedFormatWarningCompact;
        set
        {
            if (SetProperty(ref _mixedFormatWarningCompact, value))
                OnPropertyChanged(nameof(IsMixedFormatWarningTextVisible));
        }
    }

    public bool IsMixedFormatWarningTextVisible => IsMixedFormatWarningVisible && !_mixedFormatWarningCompact;

    private void InitializeResidentMemory()
    {
        StopImageMemoryLoadCommand = new RelayCommand(StopImageMemoryLoad, () => _residentLoadRunning);
    }

    /// <summary>匯入前估算這批圖解碼後的記憶體。不夠時提示並回傳可預載張數，但仍允許匯入。</summary>
    private void WarnIfImportExceedsMemory(IReadOnlyList<string> sourcePaths)
    {
        var pref = _session.Preferences.LoadPreferences();
        if (sourcePaths.Count == 0)
            return;

        RefreshMixedFormatWarning(sourcePaths, appendToCurrent: true);
        if (!pref.ImageMemoryCacheEnabled)
            return;

        var estimate = ImageMemoryEstimator.EstimateFiles(sourcePaths);
        long available = PhysicalMemoryInfo.GetAvailableBytes();
        long budget = ResidentImageMemoryPolicy.ResolveBudgetBytes(available, LimitBytes(pref.ImageMemoryCacheLimitMb));
        long remaining = Math.Max(0, budget - _fullImageCache.UsedBytes);
        if (estimate.DecodedBytes <= remaining && estimate.UnknownCount == 0)
            return;

        var sizes = new List<long>(sourcePaths.Count);
        foreach (var path in sourcePaths)
        {
            if (ImageHeaderReader.TryRead(path, out var header) && header.Width > 0 && header.Height > 0)
            {
                sizes.Add(header.FormatKnown
                    ? header.DecodedBytes
                    : ImageMemoryEstimator.EstimateUnknownBytes(header.Width, header.Height));
            }
            else
            {
                sizes.Add(long.MaxValue / 4);
            }
        }

        int fit = ImageMemoryEstimator.CountThatFit(sizes, remaining);
        string message = ImageMemoryEstimator.BuildInsufficientMessage(estimate.DecodedBytes, available, fit);
        _session.Logs.Warn(message);
        RequestShowNotice?.Invoke("⚠ 記憶體不足", message);
    }

    private void StartResidentImageLoad()
    {
        StopResidentImageLoad(clearStatus: false);
        var pref = _session.Preferences.LoadPreferences();
        RefreshMixedFormatWarning(CurrentImagePaths(), appendToCurrent: false);
        if (!pref.ImageMemoryCacheEnabled)
        {
            _fullImageCache.SetBudgetBytes(FullImageCache.DefaultBudgetBytes);
            StatusMessage = HasOpenProject
                ? "影像記憶體預載已關閉，換圖時改為預讀附近影像。"
                : StatusMessage;
            return;
        }

        var paths = CurrentImagePaths();
        if (paths.Count == 0)
            return;

        long available = PhysicalMemoryInfo.GetAvailableBytes();
        long budget = ResidentImageMemoryPolicy.ResolveBudgetBytes(available, LimitBytes(pref.ImageMemoryCacheLimitMb));
        if (budget <= 0)
        {
            _session.Logs.Warn("⚠ 可用記憶體不足，未開始把影像載入記憶體");
            StatusMessage = "⚠ 可用記憶體不足，換圖時從硬碟讀取。";
            return;
        }

        _fullImageCache.SetBudgetBytes(budget);
        RefreshMixedFormatWarning(paths, appendToCurrent: false);

        _residentLoadCts = new CancellationTokenSource();
        var token = _residentLoadCts.Token;
        int generation = ++_residentGeneration;
        _residentLoadedCount = 0;
        _residentTotalCount = paths.Count;
        SetResidentRunning(true);
        ImageMemoryLoadPercent = 0;
        ImageMemoryLoadText = $"載入影像到記憶體 0/{paths.Count}";
        WatchProjectImages();

        int current = SelectedImage is null ? 0 : Math.Max(0, paths.FindIndex(p =>
            string.Equals(p, SelectedImage.FilePath, StringComparison.OrdinalIgnoreCase)));

        var items = paths.Select(path =>
        {
            long estimate = 0;
            if (ImageHeaderReader.TryRead(path, out var header) && header.Width > 0 && header.Height > 0)
            {
                estimate = header.FormatKnown
                    ? header.DecodedBytes
                    : ImageMemoryEstimator.EstimateUnknownBytes(header.Width, header.Height);
            }
            return new ResidentPreloadItem(path, estimate);
        }).ToList();

        _ = Task.Run(() => RunResidentLoad(items, current, pref.ImageMemoryCacheLimitMb, token, generation), token);
        _ = Task.Run(() => LoadAllThumbnails(token), token);
    }

    private void RunResidentLoad(
        IReadOnlyList<ResidentPreloadItem> items,
        int currentIndex,
        int limitMb,
        CancellationToken token,
        int generation)
    {
        var result = ResidentPreloadRunner.Run(
            items,
            currentIndex,
            item =>
            {
                token.ThrowIfCancellationRequested();
                if (_fullImageCache.Contains(item.Path))
                    return _fullImageCache.UsedBytes;
                var loaded = _imageLoader.LoadForCache(item.Path);
                _fullImageCache.Adopt(item.Path, loaded);
                return _fullImageCache.UsedBytes;
            },
            () => _fullImageCache.UsedBytes,
            PhysicalMemoryInfo.GetAvailableBytes,
            LimitBytes(limitMb),
            token,
            new Progress<ResidentPreloadProgress>(progress =>
            {
                void Apply()
                {
                    _residentLoadedCount = progress.Loaded;
                    ImageMemoryLoadPercent = progress.Total == 0 ? 0 : progress.Loaded * 100d / progress.Total;
                    ImageMemoryLoadText = FormatProgress(progress);
                }

                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is null || dispatcher.CheckAccess())
                    Apply();
                else
                    dispatcher.BeginInvoke(Apply);
            }));

        void Finish()
        {
            // 關閉專案或重新開始時，舊工作的結束訊息不要蓋掉新狀態。
            if (generation != _residentGeneration)
                return;

            SetResidentRunning(false);
            _residentLoadedCount = result.LoadedCount;
            if (result.CompletedAll)
            {
                ImageMemoryLoadText = $"影像已全部載入記憶體 {result.LoadedCount}/{result.TotalCount}";
                StatusMessage = ImageMemoryLoadText;
                return;
            }

            string reason = string.IsNullOrWhiteSpace(result.Reason) ? "預載未完成" : result.Reason;
            string log = result.StoppedByLimit
                ? $"⚠ 影像記憶體預載停止：{reason}，已載入 {result.LoadedCount}/{result.TotalCount}"
                : $"影像記憶體預載停止：{reason}，已載入 {result.LoadedCount}/{result.TotalCount}";
            if (result.StoppedByLimit)
                _session.Logs.Warn(log);
            else
                _session.Logs.Info(log);
            ImageMemoryLoadText = $"已載入影像到記憶體 {result.LoadedCount}/{result.TotalCount}，其餘換圖時從硬碟讀取";
            StatusMessage = result.StoppedByLimit ? "⚠ " + ImageMemoryLoadText : ImageMemoryLoadText;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            Finish();
        else
            dispatcher.BeginInvoke(Finish);
    }

    private void LoadAllThumbnails(CancellationToken token)
    {
        List<ImageItem> items;
        try
        {
            items = Application.Current?.Dispatcher.Invoke(() => _sourceImages.ToList()) ?? _sourceImages.ToList();
        }
        catch
        {
            return;
        }

        foreach (var item in items)
        {
            if (token.IsCancellationRequested)
                return;
            if (item.IsMissing || item.Thumbnail is not null || string.IsNullOrWhiteSpace(item.FilePath))
                continue;
            try
            {
                int width = IsCompactGallery ? GalleryThumbnailDecodeWidth : ThumbnailService.DefaultDecodeWidth;
                var loaded = _thumbnailService.GenerateAsync(item.FilePath, width, token).GetAwaiter().GetResult();
                void Apply()
                {
                    if (token.IsCancellationRequested)
                        return;
                    item.Thumbnail = loaded.Thumbnail;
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
                return;
            }
            catch
            {
                // 單張縮圖失敗不影響其餘縮圖常駐。
            }
        }
    }

    private void StopImageMemoryLoad()
    {
        if (!_residentLoadRunning)
            return;
        try { _residentLoadCts?.Cancel(); } catch { }
        _session.Logs.Info($"影像記憶體預載停止：使用者停止載入影像到記憶體，已載入 {_residentLoadedCount}/{_residentTotalCount}");
        SetResidentRunning(false);
        ImageMemoryLoadText = $"已停止載入影像到記憶體，已載入 {_residentLoadedCount}/{_residentTotalCount}，其餘換圖時從硬碟讀取";
        StatusMessage = ImageMemoryLoadText;
    }

    private void StopResidentImageLoad(bool clearStatus)
    {
        try { _residentLoadCts?.Cancel(); } catch { }
        _residentLoadCts?.Dispose();
        _residentLoadCts = null;
        SetResidentRunning(false);
        if (clearStatus)
        {
            ImageMemoryLoadText = "";
            ImageMemoryLoadPercent = 0;
        }
    }

    private void ReleaseResidentImageMemory()
    {
        StopResidentImageLoad(clearStatus: true);
        StopWatchingProjectImages();
        _fullImageCache.Clear();
        _fullImageCache.SetBudgetBytes(FullImageCache.DefaultBudgetBytes);
        _residentLoadedCount = 0;
        _residentTotalCount = 0;
        _residentGeneration++;
        ClearMixedFormatWarning();
    }

    private void WatchProjectImages()
    {
        StopWatchingProjectImages();
        if (_session.ActiveProject is null)
            return;

        string dir = Path.Combine(_session.ActiveProject.RootPath, "images");
        if (!Directory.Exists(dir))
            return;

        var watcher = new FileSystemWatcher(dir)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        watcher.Changed += OnProjectImageFileChanged;
        watcher.Created += OnProjectImageFileChanged;
        watcher.Deleted += OnProjectImageFileChanged;
        watcher.Renamed += OnProjectImageFileChanged;
        watcher.EnableRaisingEvents = true;
        _imageWatcher = watcher;
    }

    private void StopWatchingProjectImages()
    {
        if (_imageWatcher is null)
            return;
        _imageWatcher.EnableRaisingEvents = false;
        _imageWatcher.Dispose();
        _imageWatcher = null;
    }

    private void OnProjectImageFileChanged(object sender, FileSystemEventArgs e)
    {
        if (!ImageLoaderService.IsSupportedFile(e.FullPath))
            return;

        void Apply()
        {
            _fullImageCache.Remove(e.FullPath);
            var item = _sourceImages.FirstOrDefault(i =>
                string.Equals(i.FilePath, e.FullPath, StringComparison.OrdinalIgnoreCase));
            if (item is not null)
            {
                item.Thumbnail = null;
                item.IsThumbnailLoading = false;
            }

            if (e.ChangeType is WatcherChangeTypes.Created or WatcherChangeTypes.Deleted or WatcherChangeTypes.Renamed)
            {
                bool known = _sourceImages.Any(i =>
                    string.Equals(i.FilePath, e.FullPath, StringComparison.OrdinalIgnoreCase));
                // 匯入流程自己會重載圖庫。檔案已在清單中時，不要再被監看事件重跑一次預載。
                if (e.ChangeType == WatcherChangeTypes.Created && known)
                    return;
                if (e.ChangeType == WatcherChangeTypes.Deleted && !known)
                    return;
                if (HasOpenProject)
                    RefreshProject();
                return;
            }

            if (item is not null && ReferenceEquals(item, SelectedImage))
                BeginLoadSelectedImageToCanvas(item);
            else if (item is not null)
                _ = LoadThumbnailForItemAsync(item, CancellationToken.None);

            // 外部改檔後，若預載已結束，再補載這張與尚未進記憶體的影像。
            if (!_residentLoadRunning && HasOpenProject)
                StartResidentImageLoad();
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            Apply();
        else
            dispatcher.BeginInvoke(Apply);
    }

    private static List<string> ExpandImportPaths(IEnumerable<string> paths)
    {
        var expanded = new List<string>();
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                try
                {
                    expanded.AddRange(Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                        .Where(ImageLoaderService.IsSupportedFile));
                }
                catch
                {
                    // 資料夾讀不到時略過，匯入流程會再回報缺來源。
                }
            }
            else if (File.Exists(path))
            {
                expanded.Add(path);
            }
        }

        return expanded;
    }

    private List<string> CurrentImagePaths()
    {
        return _sourceImages
            .Where(i => !i.IsMissing && !string.IsNullOrWhiteSpace(i.FilePath) && File.Exists(i.FilePath))
            .Select(i => i.FilePath)
            .ToList();
    }

    private static long LimitBytes(int limitMb) => limitMb <= 0 ? 0 : limitMb * 1024L * 1024L;

    private static string FormatProgress(ResidentPreloadProgress progress)
    {
        string eta = "預估剩餘時間計算中";
        if (progress.Loaded > 0 && progress.Loaded < progress.Total)
        {
            double seconds = progress.Elapsed.TotalSeconds / progress.Loaded * (progress.Total - progress.Loaded);
            eta = "預估剩餘 " + FormatEta(seconds);
        }
        else if (progress.Loaded >= progress.Total)
        {
            eta = "即將完成";
        }

        return $"載入影像到記憶體 {progress.Loaded}/{progress.Total}　{eta}";
    }

    private static string FormatEta(double seconds)
    {
        if (seconds < 60)
            return $"{Math.Max(1, (int)Math.Ceiling(seconds))} 秒";
        int minutes = (int)Math.Ceiling(seconds / 60d);
        return $"{minutes} 分";
    }

    private void RefreshMixedFormatWarning(IReadOnlyList<string> paths, bool appendToCurrent)
    {
        var scan = appendToCurrent
            ? CurrentImagePaths().Concat(paths).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : paths.ToList();
        var estimate = ImageMemoryEstimator.EstimateFiles(scan);
        if (!estimate.IsMixed)
        {
            if (!appendToCurrent)
                ClearMixedFormatWarning();
            return;
        }

        string text = ImageMemoryEstimator.BuildMixedFormatMessage(estimate.ColorCount, estimate.GrayCount);
        _mixedFormatWarningText = text;
        OnPropertyChanged(nameof(MixedFormatWarningText));
        OnPropertyChanged(nameof(IsMixedFormatWarningVisible));
        OnPropertyChanged(nameof(IsMixedFormatWarningTextVisible));
        OnPropertyChanged(nameof(MixedFormatWarningTooltip));
        if (!string.Equals(_lastMixedFormatLog, text, StringComparison.Ordinal))
        {
            _lastMixedFormatLog = text;
            _session.Logs.Warn(text);
        }
    }

    private void ClearMixedFormatWarning()
    {
        if (string.IsNullOrEmpty(_mixedFormatWarningText) && string.IsNullOrEmpty(_lastMixedFormatLog))
            return;
        _mixedFormatWarningText = "";
        _lastMixedFormatLog = "";
        OnPropertyChanged(nameof(MixedFormatWarningText));
        OnPropertyChanged(nameof(IsMixedFormatWarningVisible));
        OnPropertyChanged(nameof(IsMixedFormatWarningTextVisible));
    }

    private void SetResidentRunning(bool running)
    {
        _residentLoadRunning = running;
        OnPropertyChanged(nameof(IsImageMemoryLoadVisible));
        RelayCommand.RaiseCanExecuteChanged();
    }
}
