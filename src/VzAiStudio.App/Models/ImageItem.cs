using System.IO;
using System.Windows.Media.Imaging;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Imaging;

namespace VzAiStudio.App.Models;

/// <summary>
/// 圖庫中的單張影像項目。
/// </summary>
public sealed class ImageItem : ViewModelBase
{
    private int _id;
    private BitmapSource? _thumbnail;
    private bool _isThumbnailLoading = true;
    private string? _loadError;
    private int _pixelWidth;
    private int _pixelHeight;
    private string _pixelFormatName = "--";
    private int _bitsPerPixel;
    private double _dpiX;
    private double _dpiY;
    private bool _isMissing;

    public ImageItem(int id, string filePath, long fileSizeBytes, string? projectImageId = null, bool isMissing = false)
    {
        _id = id;
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
        FileSizeBytes = fileSizeBytes;
        ProjectImageId = projectImageId;
        _isMissing = isMissing;
        if (isMissing)
        {
            _isThumbnailLoading = false;
            _loadError = "缺檔";
        }
    }

    public int Id
    {
        get => _id;
        set
        {
            if (SetProperty(ref _id, value))
                OnPropertyChanged(nameof(DisplayId));
        }
    }

    public string DisplayId => $"#{Id}";

    public string FilePath { get; }

    public string FileName { get; }

    public long FileSizeBytes { get; }

    /// <summary>
    /// 若此項目來自已開啟專案，對應 Core 影像清單中的識別碼。
    /// </summary>
    public string? ProjectImageId { get; }

    public bool IsMissing
    {
        get => _isMissing;
        set
        {
            if (SetProperty(ref _isMissing, value))
                OnPropertyChanged(nameof(StatusText));
        }
    }

    /// <summary>
    /// 第 2 階段尚未接入推論引擎。缺檔時顯示「缺檔」，否則顯示「未判定」。
    /// </summary>
    public string StatusText => IsMissing ? "缺檔" : "未判定";

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set => SetProperty(ref _thumbnail, value);
    }

    public bool IsThumbnailLoading
    {
        get => _isThumbnailLoading;
        set => SetProperty(ref _isThumbnailLoading, value);
    }

    public string? LoadError
    {
        get => _loadError;
        set => SetProperty(ref _loadError, value);
    }

    public int PixelWidth
    {
        get => _pixelWidth;
        set
        {
            if (SetProperty(ref _pixelWidth, value))
                OnPropertyChanged(nameof(DimensionsText));
        }
    }

    public int PixelHeight
    {
        get => _pixelHeight;
        set
        {
            if (SetProperty(ref _pixelHeight, value))
                OnPropertyChanged(nameof(DimensionsText));
        }
    }

    public string PixelFormatName
    {
        get => _pixelFormatName;
        set => SetProperty(ref _pixelFormatName, value);
    }

    public int BitsPerPixel
    {
        get => _bitsPerPixel;
        set => SetProperty(ref _bitsPerPixel, value);
    }

    public double DpiX
    {
        get => _dpiX;
        set => SetProperty(ref _dpiX, value);
    }

    public double DpiY
    {
        get => _dpiY;
        set => SetProperty(ref _dpiY, value);
    }

    public string DimensionsText => PixelWidth > 0 && PixelHeight > 0
        ? $"{PixelWidth} × {PixelHeight}"
        : "--";

    public string FileSizeText => FileSizeFormatter.Format(FileSizeBytes);
}
