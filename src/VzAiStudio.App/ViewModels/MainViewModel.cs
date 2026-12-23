using System.IO;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Models;
using VzAiStudio.App.Services;

namespace VzAiStudio.App.ViewModels;

/// <summary>
/// 主視窗 ViewModel：管理圖庫、目前畫布影像、縮放與檢視選項、以及第 1 階段選單動作。
/// </summary>
public sealed class MainViewModel : ViewModelBase
{
    private readonly ImageLoaderService _imageLoader = new();
    private readonly ThumbnailService _thumbnailService = new();
    private readonly HashSet<string> _loadedPaths = new(StringComparer.OrdinalIgnoreCase);

    private ImageItem? _selectedImage;
    private BitmapSource? _currentBitmap;
    private double _zoom = 1.0;
    private string _cursorCoordsText = "X: --  Y: --";
    private string _cursorPixelValueText = "像素值: --";
    private string _statusMessage = "就緒（第 1 階段主殼）— 可開啟或拖曳影像到畫布檢視";

    // 視窗檢視切換項目
    private bool _showCrosshair = true;
    private bool _showCoordinates = true;
    private bool _showRulers = true;
    private bool _showGuideLines;
    private bool _showImageInfoBar = true;
    private bool _showOkNgBadge = true;

    public ObservableCollection<ImageItem> GalleryImages { get; } = new();

    public event Action? RequestFitToWindow;
    public event Action? RequestZoom100;
    public event Action? RequestZoomIn;
    public event Action? RequestZoomOut;
    public event Action<string, string>? RequestShowNotice;
    public event Action<string, string>? RequestShowError;
    public event Action? RequestOpenSingleImageDialog;
    public event Action? RequestImportMultipleImagesDialog;
    public event Action? RequestImportFolderDialog;
    public event Action? RequestOpenAboutDialog;
    public event Action? RequestOpenReferenceLinksDialog;
    public event Action? RequestExitApp;

    public ICommand OpenSingleImageCommand { get; }
    public ICommand ImportMultipleImagesCommand { get; }
    public ICommand ImportFolderCommand { get; }
    public ICommand CloseCurrentImageCommand { get; }
    public ICommand ClearGalleryCommand { get; }
    public ICommand PreviousImageCommand { get; }
    public ICommand NextImageCommand { get; }
    public ICommand FitToWindowCommand { get; }
    public ICommand Zoom100Command { get; }
    public ICommand ZoomInCommand { get; }
    public ICommand ZoomOutCommand { get; }
    public ICommand NotImplementedCommand { get; }
    public ICommand ShowAboutCommand { get; }
    public ICommand ShowReferenceLinksCommand { get; }
    public ICommand ExitCommand { get; }

    public MainViewModel()
    {
        OpenSingleImageCommand = new RelayCommand(() => RequestOpenSingleImageDialog?.Invoke());
        ImportMultipleImagesCommand = new RelayCommand(() => RequestImportMultipleImagesDialog?.Invoke());
        ImportFolderCommand = new RelayCommand(() => RequestImportFolderDialog?.Invoke());
        CloseCurrentImageCommand = new RelayCommand(CloseCurrentImage, () => SelectedImage is not null);
        ClearGalleryCommand = new RelayCommand(ClearGallery, () => GalleryImages.Count > 0);
        PreviousImageCommand = new RelayCommand(SelectPreviousImage, CanSelectPreviousImage);
        NextImageCommand = new RelayCommand(SelectNextImage, CanSelectNextImage);
        FitToWindowCommand = new RelayCommand(() => RequestFitToWindow?.Invoke(), () => CurrentBitmap is not null);
        Zoom100Command = new RelayCommand(() => RequestZoom100?.Invoke(), () => CurrentBitmap is not null);
        ZoomInCommand = new RelayCommand(() => RequestZoomIn?.Invoke(), () => CurrentBitmap is not null);
        ZoomOutCommand = new RelayCommand(() => RequestZoomOut?.Invoke(), () => CurrentBitmap is not null);
        NotImplementedCommand = new RelayCommand(OnNotImplemented);
        ShowAboutCommand = new RelayCommand(() => RequestOpenAboutDialog?.Invoke());
        ShowReferenceLinksCommand = new RelayCommand(() => RequestOpenReferenceLinksDialog?.Invoke());
        ExitCommand = new RelayCommand(() => RequestExitApp?.Invoke());
    }

    public ImageItem? SelectedImage
    {
        get => _selectedImage;
        set
        {
            if (SetProperty(ref _selectedImage, value))
            {
                LoadSelectedImageToCanvas(value);
                OnPropertyChanged(nameof(HasSelectedImage));
                OnPropertyChanged(nameof(ImageInfoSummary));
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public BitmapSource? CurrentBitmap
    {
        get => _currentBitmap;
        private set
        {
            if (SetProperty(ref _currentBitmap, value))
            {
                OnPropertyChanged(nameof(HasSelectedImage));
                OnPropertyChanged(nameof(ImageInfoSummary));
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasSelectedImage => CurrentBitmap is not null;

    public double Zoom
    {
        get => _zoom;
        set
        {
            if (SetProperty(ref _zoom, value))
            {
                OnPropertyChanged(nameof(ZoomPercentText));
                OnPropertyChanged(nameof(ImageInfoSummary));
            }
        }
    }

    public string ZoomPercentText => $"{Zoom * 100.0:F0}%";

    public string CursorCoordsText
    {
        get => _cursorCoordsText;
        private set => SetProperty(ref _cursorCoordsText, value);
    }

    public string CursorPixelValueText
    {
        get => _cursorPixelValueText;
        private set => SetProperty(ref _cursorPixelValueText, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public int GalleryCount => GalleryImages.Count;

    public string ImageInfoSummary
    {
        get
        {
            if (SelectedImage is null || CurrentBitmap is null)
                return "未載入影像";

            return $"{SelectedImage.FileName}   |   {CurrentBitmap.PixelWidth} × {CurrentBitmap.PixelHeight} px   |   {CurrentBitmap.Format} ({CurrentBitmap.Format.BitsPerPixel} bpp)   |   DPI {CurrentBitmap.DpiX:F0}×{CurrentBitmap.DpiY:F0}   |   {SelectedImage.FileSizeText}   |   縮放 {ZoomPercentText}";
        }
    }

    public bool ShowCrosshair
    {
        get => _showCrosshair;
        set => SetProperty(ref _showCrosshair, value);
    }

    public bool ShowCoordinates
    {
        get => _showCoordinates;
        set => SetProperty(ref _showCoordinates, value);
    }

    public bool ShowRulers
    {
        get => _showRulers;
        set => SetProperty(ref _showRulers, value);
    }

    public bool ShowGuideLines
    {
        get => _showGuideLines;
        set => SetProperty(ref _showGuideLines, value);
    }

    public bool ShowImageInfoBar
    {
        get => _showImageInfoBar;
        set => SetProperty(ref _showImageInfoBar, value);
    }

    public bool ShowOkNgBadge
    {
        get => _showOkNgBadge;
        set => SetProperty(ref _showOkNgBadge, value);
    }

    public void UpdateCursorPixel(int? x, int? y, string pixelValue)
    {
        if (x is int px && y is int py)
        {
            CursorCoordsText = $"X: {px}  Y: {py}";
            CursorPixelValueText = pixelValue;
        }
        else
        {
            CursorCoordsText = "X: --  Y: --";
            CursorPixelValueText = "--";
        }
    }

    /// <summary>
    /// 匯入一張或多張影像到圖庫並自動選取新匯入的第一張。
    /// </summary>
    public void AddImages(IEnumerable<string> paths, bool selectFirstNew = true)
    {
        var expanded = new List<string>();
        foreach (var p in paths)
        {
            if (Directory.Exists(p))
            {
                try
                {
                    expanded.AddRange(Directory.EnumerateFiles(p)
                        .Where(ImageLoaderService.IsSupportedFile)
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
                }
                catch
                {
                    // 忽略無權限讀取的資料夾
                }
            }
            else if (File.Exists(p))
            {
                expanded.Add(p);
            }
        }

        if (expanded.Count == 0)
            return;

        int unsupportedCount = 0;
        ImageItem? firstTarget = null;
        int addedCount = 0;

        foreach (var path in expanded)
        {
            if (!ImageLoaderService.IsSupportedFile(path))
            {
                unsupportedCount++;
                continue;
            }

            var existing = GalleryImages.FirstOrDefault(i => i.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                firstTarget ??= existing;
                continue;
            }

            long size = 0;
            try { size = new FileInfo(path).Length; } catch { }

            var item = new ImageItem(GalleryImages.Count + 1, path, size);
            GalleryImages.Add(item);
            _loadedPaths.Add(path);
            firstTarget ??= item;
            addedCount++;

            _ = LoadThumbnailForItemAsync(item);
        }

        OnPropertyChanged(nameof(GalleryCount));
        RelayCommand.RaiseCanExecuteChanged();

        if (selectFirstNew && firstTarget is not null)
            SelectedImage = firstTarget;

        if (addedCount > 0)
            StatusMessage = $"已匯入 {addedCount} 張影像，圖庫共 {GalleryImages.Count} 張。";
        else if (firstTarget is not null)
            StatusMessage = $"已切換至圖庫中現有影像：{firstTarget.FileName}";

        if (unsupportedCount > 0)
        {
            RequestShowError?.Invoke(
                "部分檔案格式不支援",
                $"已略過 {unsupportedCount} 個不支援的檔案。\n\n目前支援格式：PNG、JPG、JPEG、BMP、TIF、TIFF、GIF。");
        }
    }

    private async Task LoadThumbnailForItemAsync(ImageItem item)
    {
        try
        {
            var result = await _thumbnailService.GenerateAsync(item.FilePath);
            Application.Current?.Dispatcher.Invoke(() =>
            {
                item.Thumbnail = result.Thumbnail;
                item.PixelWidth = result.PixelWidth;
                item.PixelHeight = result.PixelHeight;
                item.PixelFormatName = result.PixelFormatName;
                item.BitsPerPixel = result.BitsPerPixel;
                item.DpiX = result.DpiX;
                item.DpiY = result.DpiY;
                item.IsThumbnailLoading = false;
                if (ReferenceEquals(item, SelectedImage))
                    OnPropertyChanged(nameof(ImageInfoSummary));
            });
        }
        catch (Exception ex)
        {
            Application.Current?.Dispatcher.Invoke(() =>
            {
                item.LoadError = ex.Message;
                item.IsThumbnailLoading = false;
            });
        }
    }

    private void LoadSelectedImageToCanvas(ImageItem? item)
    {
        if (item is null)
        {
            CurrentBitmap = null;
            UpdateCursorPixel(null, null, "--");
            StatusMessage = "已關閉目前影像。";
            return;
        }

        try
        {
            var bmp = _imageLoader.LoadFullImage(item.FilePath);
            item.PixelWidth = bmp.PixelWidth;
            item.PixelHeight = bmp.PixelHeight;
            item.PixelFormatName = bmp.Format.ToString();
            item.BitsPerPixel = bmp.Format.BitsPerPixel;
            item.DpiX = bmp.DpiX;
            item.DpiY = bmp.DpiY;
            item.LoadError = null;
            CurrentBitmap = bmp;
            StatusMessage = $"已載入：{item.FileName}（{bmp.PixelWidth} × {bmp.PixelHeight}，{bmp.Format}）";
        }
        catch (Exception ex)
        {
            CurrentBitmap = null;
            item.LoadError = ex.Message;
            StatusMessage = $"載入失敗：{item.FileName}";
            RequestShowError?.Invoke(
                "無法載入影像",
                $"開啟「{item.FileName}」時發生錯誤，檔案可能已損毀或格式不受支援。\n\n詳細資訊：{ex.Message}");
        }
    }

    private void CloseCurrentImage()
    {
        SelectedImage = null;
    }

    private void ClearGallery()
    {
        SelectedImage = null;
        GalleryImages.Clear();
        _loadedPaths.Clear();
        OnPropertyChanged(nameof(GalleryCount));
        RelayCommand.RaiseCanExecuteChanged();
        StatusMessage = "已清空圖庫。";
    }

    private bool CanSelectPreviousImage()
    {
        if (GalleryImages.Count <= 1 || SelectedImage is null) return false;
        return GalleryImages.IndexOf(SelectedImage) > 0;
    }

    private void SelectPreviousImage()
    {
        if (SelectedImage is null) return;
        int idx = GalleryImages.IndexOf(SelectedImage);
        if (idx > 0) SelectedImage = GalleryImages[idx - 1];
    }

    private bool CanSelectNextImage()
    {
        if (GalleryImages.Count <= 1 || SelectedImage is null) return false;
        int idx = GalleryImages.IndexOf(SelectedImage);
        return idx >= 0 && idx < GalleryImages.Count - 1;
    }

    private void SelectNextImage()
    {
        if (SelectedImage is null) return;
        int idx = GalleryImages.IndexOf(SelectedImage);
        if (idx >= 0 && idx < GalleryImages.Count - 1)
            SelectedImage = GalleryImages[idx + 1];
    }

    private void OnNotImplemented(object? parameter)
    {
        string raw = parameter?.ToString() ?? "此功能";
        var parts = raw.Split('|', 2, StringSplitOptions.TrimEntries);
        string featureName = parts[0];
        string stageInfo = parts.Length > 1 ? parts[1] : "後續階段";

        RequestShowNotice?.Invoke(
            featureName,
            $"「{featureName}」：這一階段還沒做。\n\n規劃實作階段：{stageInfo}（詳見 BOT交接計劃.md）。");
    }
}
