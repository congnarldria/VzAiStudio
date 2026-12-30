using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Models;

namespace VzAiStudio.App.Models;

/// <summary>
/// 圖庫中的單張影像項目。顯示資料來自 Core 清單，畫面層不自行讀寫專案檔。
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
    private string _notes = "";
    private JudgmentStatus _judgmentStatus = JudgmentStatus.Unknown;
    private bool _hasAnnotation;
    private string _splitLabel = "";
    private CancellationTokenSource? _thumbnailCts;

    public ImageItem(
        int id,
        string filePath,
        long fileSizeBytes,
        string? projectImageId = null,
        bool isMissing = false,
        string? relativePath = null,
        DateTimeOffset? importedUtc = null,
        string? contentHash = null,
        string? originalSourcePath = null)
    {
        _id = id;
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
        FileSizeBytes = fileSizeBytes;
        ProjectImageId = projectImageId;
        RelativePath = relativePath ?? FileName;
        ImportedUtc = importedUtc ?? DateTimeOffset.Now;
        ContentHash = contentHash ?? "";
        OriginalSourcePath = originalSourcePath;
        _isMissing = isMissing;
        if (isMissing)
        {
            _isThumbnailLoading = false;
            _loadError = "缺檔";
        }
        else
        {
            // 縮圖改由可見範圍按需載入，尚未進入畫面時不顯示「載入中」。
            _isThumbnailLoading = false;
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

    public string RelativePath { get; }

    public DateTimeOffset ImportedUtc { get; }

    public string ContentHash { get; }

    public string? OriginalSourcePath { get; }

    /// <summary>
    /// 若此項目來自已開啟專案，對應 Core 影像清單中的識別碼。
    /// </summary>
    public string? ProjectImageId { get; }

    public string QueryId => ProjectImageId ?? FilePath;

    public bool IsMissing
    {
        get => _isMissing;
        set
        {
            if (SetProperty(ref _isMissing, value))
                OnPropertyChanged(nameof(StatusText));
        }
    }

    public string Notes
    {
        get => _notes;
        set => SetProperty(ref _notes, value ?? "");
    }

    public JudgmentStatus JudgmentStatus
    {
        get => _judgmentStatus;
        set
        {
            if (SetProperty(ref _judgmentStatus, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(IdBadgeIsAlert));
            }
        }
    }

    /// <summary>
    /// 第 3 階段尚未接入推論引擎。缺檔時顯示「缺檔」，否則誠實顯示「未判定」。
    /// </summary>
    public string StatusText => IsMissing ? "缺檔" : JudgmentStatus switch
    {
        JudgmentStatus.Ok => "OK",
        JudgmentStatus.Ng => "NG",
        _ => "未判定"
    };

    public bool HasAnnotation
    {
        get => _hasAnnotation;
        set
        {
            if (SetProperty(ref _hasAnnotation, value))
            {
                OnPropertyChanged(nameof(IdBadgeIsAlert));
                OnPropertyChanged(nameof(AnnotationBadgeText));
            }
        }
    }

    public string AnnotationBadgeText => HasAnnotation ? "已標註" : "";

    public string SplitLabel
    {
        get => _splitLabel;
        set
        {
            if (SetProperty(ref _splitLabel, value ?? ""))
                OnPropertyChanged(nameof(HasSplitLabel));
        }
    }

    public bool HasSplitLabel => !string.IsNullOrWhiteSpace(SplitLabel);

    /// <summary>有標註或判定為 NG 時，ID 角標改為紅色，對齊快速檢查時的視覺提示。</summary>
    public bool IdBadgeIsAlert => HasAnnotation || JudgmentStatus == JudgmentStatus.Ng;

    public CancellationTokenSource ReplaceThumbnailLoad()
    {
        try { _thumbnailCts?.Cancel(); } catch { }
        _thumbnailCts?.Dispose();
        _thumbnailCts = new CancellationTokenSource();
        return _thumbnailCts;
    }

    public void CancelThumbnailLoad()
    {
        try { _thumbnailCts?.Cancel(); } catch { }
    }

    public ObservableCollection<TagCapsuleItem> VisibleTagCapsules { get; } = new();

    private string _extraTagCountText = "";
    public string ExtraTagCountText
    {
        get => _extraTagCountText;
        private set => SetProperty(ref _extraTagCountText, value);
    }

    private bool _hasExtraTags;
    public bool HasExtraTags
    {
        get => _hasExtraTags;
        private set => SetProperty(ref _hasExtraTags, value);
    }

    public List<string> TagIds { get; } = new();

    public void ReplaceTags(IEnumerable<TagDefinition> tags, int capsuleLimit)
    {
        TagIds.Clear();
        VisibleTagCapsules.Clear();
        var list = tags.ToList();
        foreach (var tag in list)
            TagIds.Add(tag.Id);

        foreach (var tag in list.Take(capsuleLimit))
            VisibleTagCapsules.Add(TagCapsuleItem.FromDefinition(tag));

        int extra = Math.Max(0, list.Count - capsuleLimit);
        HasExtraTags = extra > 0;
        ExtraTagCountText = extra > 0 ? $"+{extra}" : "";
        OnPropertyChanged(nameof(TagCount));
    }

    public int TagCount => TagIds.Count;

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

    public VzAiStudio.Core.Gallery.GalleryImageSnapshot ToSnapshot() => new()
    {
        Id = QueryId,
        DisplayIndex = Id,
        FileName = FileName,
        RelativePath = RelativePath,
        Notes = Notes,
        TagIds = TagIds.ToList(),
        JudgmentStatus = JudgmentStatus,
        IsMissing = IsMissing,
        Width = PixelWidth,
        Height = PixelHeight,
        FileSizeBytes = FileSizeBytes,
        ImportedUtc = ImportedUtc
    };
}

/// <summary>
/// 圖庫列上的 Tag 小膠囊。
/// </summary>
public sealed class TagCapsuleItem
{
    public required string Name { get; init; }
    public required Brush Background { get; init; }
    public required Brush Foreground { get; init; }

    public static TagCapsuleItem FromDefinition(TagDefinition tag)
    {
        var brush = ParseBrush(tag.Color);
        return new TagCapsuleItem
        {
            Name = tag.Name,
            Background = brush,
            Foreground = Brushes.White
        };
    }

    public static Brush ParseBrush(string? color)
    {
        try
        {
            var converted = ColorConverter.ConvertFromString(color ?? "#3B9EFF");
            if (converted is Color c)
            {
                var brush = new SolidColorBrush(c);
                brush.Freeze();
                return brush;
            }
        }
        catch
        {
            // 色碼無效時退回主題強調色。
        }

        return Brushes.SteelBlue;
    }
}
