namespace VzAiStudio.Core.Models;

/// <summary>
/// 專案影像清單 images/catalog.json。
/// </summary>
public sealed class ImageCatalogDocument
{
    public string Format { get; set; } = "vzimg";
    public int FormatVersion { get; set; } = 1;
    public List<ProjectImageRecord> Images { get; set; } = new();
}

/// <summary>
/// 專案中的單張影像中繼資料。第 2 階段欄位全部保留；第 3 階段新增欄位皆有安全預設值。
/// </summary>
public sealed class ProjectImageRecord
{
    public string Id { get; set; } = "";
    public string FileName { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public string? OriginalSourcePath { get; set; }

    /// <summary>專案保存的影像位址：本機路徑、UNC、https 或掛載磁碟。不另存複本。</summary>
    public string? SourceAddress { get; set; }

    /// <summary>位址種類：LocalPath／Unc／Https／MountedDrive。</summary>
    public string? SourceKind { get; set; }

    public long FileSizeBytes { get; set; }
    public DateTimeOffset ImportedUtc { get; set; }
    public bool IsMissing { get; set; }

    /// <summary>
    /// 穩定顯示序號。0 表示舊清單尚未編號，載入時會依清單順序補上。
    /// </summary>
    public int DisplayIndex { get; set; }

    /// <summary>影像寬度（像素）。無法讀取檔頭時為 0。</summary>
    public int Width { get; set; }

    /// <summary>影像高度（像素）。無法讀取檔頭時為 0。</summary>
    public int Height { get; set; }

    /// <summary>此影像目前套用的圖像 TagId 清單。</summary>
    public List<string> TagIds { get; set; } = new();

    /// <summary>判定狀態。第 3 階段維持 Unknown（未判定），不假造 OK／NG。</summary>
    public JudgmentStatus JudgmentStatus { get; set; } = JudgmentStatus.Unknown;

    /// <summary>選填備註，可供關鍵字篩選。</summary>
    public string Notes { get; set; } = "";
    /// <summary>公開資料來源標記；自家影像為 null。</summary>
    public VzAiStudio.Core.ExternalData.ExternalImageTag? ExternalSource { get; set; }
}
