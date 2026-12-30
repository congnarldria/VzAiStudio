using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Runtime;

namespace VzAiStudio.Core.ExternalData;

/// <summary>圖庫影像上的「公開資料」來源標記。</summary>
public sealed class ExternalImageTag
{
    public const string Label = "公開資料";
    public string Tag { get; set; } = Label;
    public string SourceId { get; set; } = "";
    public string SourceName { get; set; } = "";
    public string LicenseTier { get; set; } = DataLicense.Unclear;
    /// <summary>資料集原本的劃分（train／val／test），沒有則為空。</summary>
    public string SourceSplit { get; set; } = "";
}

/// <summary>補充樣本混入設定。</summary>
public sealed class ExternalMixSettings
{
    /// <summary>
    /// 公開樣本數上限 ÷ 自家樣本數。null 表示不設上限；0 表示不混入。
    /// 例如 0.5：自家 100 張時最多混入 50 張公開樣本。
    /// </summary>
    public double? MaxRatio { get; set; }
    /// <summary>公開樣本的抽樣權重：1 為原樣，小於 1 依比例抽樣，大於 1 重複抽樣（上限 5）。</summary>
    public double Weight { get; set; } = 1.0;
    public int Seed { get; set; } = 42;
    /// <summary>只用自家影像做驗證（挑選最佳輪次）。</summary>
    public bool ValidateOnOwnOnly { get; set; }

    public void Clamp()
    {
        if (MaxRatio is double r) MaxRatio = double.IsFinite(r) ? Math.Clamp(r, 0, 100) : null;
        Weight = double.IsFinite(Weight) ? Math.Clamp(Weight, 0, 5) : 1.0;
    }

    public bool IsDefault => MaxRatio is null && Math.Abs(Weight - 1.0) < 1e-9 && !ValidateOnOwnOnly;

    public string Describe() =>
        (MaxRatio is double r ? $"公開/自家上限 {r:0.##}" : "不設比例上限") + $"，權重 {Weight:0.##}，種子 {Seed}" + (ValidateOnOwnOnly ? "，驗證只用自家影像" : "");
}

/// <summary>
/// 工程根目錄的 external-data.json。放在根目錄且只增不減，版本回退或刪除 Tag 都不會讓受限資料的紀錄消失。
/// </summary>
public sealed class ExternalDataRegistry
{
    public const string FileName = "external-data.json";
    public string Format { get; set; } = "vzextdata";
    public int FormatVersion { get; set; } = 1;
    /// <summary>評估／實驗模式：允許匯入與訓練受限資料。</summary>
    public bool EvaluationMode { get; set; }
    public Dictionary<string, VzTrainingDataSource> Sources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>影像內容 SHA-256 → 來源識別碼。</summary>
    public Dictionary<string, string> ImageHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>節點識別碼 → 混入設定。</summary>
    public Dictionary<string, ExternalMixSettings> Mix { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static string PathOf(string projectRoot) => Path.Combine(projectRoot, FileName);

    /// <summary>沒有檔案回傳空表；檔案損毀時丟出例外，避免把受限資料當成自家資料。</summary>
    public static ExternalDataRegistry Load(string projectRoot)
    {
        var path = PathOf(projectRoot);
        if (!File.Exists(path)) return new ExternalDataRegistry();
        var r = JsonFileStore.Read<ExternalDataRegistry>(path, "公開資料登記表");
        r.Sources = new Dictionary<string, VzTrainingDataSource>(r.Sources ?? [], StringComparer.OrdinalIgnoreCase);
        r.ImageHashes = new Dictionary<string, string>(r.ImageHashes ?? [], StringComparer.OrdinalIgnoreCase);
        r.Mix = new Dictionary<string, ExternalMixSettings>(r.Mix ?? [], StringComparer.OrdinalIgnoreCase);
        return r;
    }

    public void Save(string projectRoot) => JsonFileStore.Write(PathOf(projectRoot), this);

    public static void SetEvaluationMode(string projectRoot, bool on)
    {
        var r = Load(projectRoot);
        r.EvaluationMode = on;
        r.Save(projectRoot);
    }

    public static void SetMix(string projectRoot, string nodeId, ExternalMixSettings mix)
    {
        mix.Clamp();
        var r = Load(projectRoot);
        r.Mix[nodeId] = mix;
        r.Save(projectRoot);
    }

    public ExternalMixSettings MixFor(string nodeId)
    {
        var m = Mix.TryGetValue(nodeId, out var v) && v is not null ? v : new ExternalMixSettings();
        m.Clamp();
        return m;
    }

    /// <summary>登記來源。同一來源再次登記時保留較嚴格的等級。</summary>
    public VzTrainingDataSource Register(VzTrainingDataSource source)
    {
        var s = Normalize(source);
        if (Sources.TryGetValue(s.SourceId, out var old) && DataLicense.Severity(old.LicenseTier) > DataLicense.Severity(s.LicenseTier))
            return old;
        Sources[s.SourceId] = s;
        return s;
    }

    public static VzTrainingDataSource Normalize(VzTrainingDataSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var s = source.Clone();
        s.Name = (s.Name ?? "").Trim();
        if (s.Name.Length == 0) throw new StudioException("請填寫資料集名稱。");
        s.SourceId = string.IsNullOrWhiteSpace(s.SourceId) ? s.Name : s.SourceId.Trim();
        if (string.Equals(s.SourceId, TrainingProvenanceStore.OwnSourceId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException("資料來源識別碼不可使用保留字 own。");
        s.Kind = s.Kind == "Weights" ? "Weights" : "Public";
        s.License = (s.License ?? "").Trim();
        s.LicenseTier = DataLicense.Resolve(s.LicenseTier, s.License);
        s.Usage = "Train";
        s.StageId = null;
        s.SampleCount = 0;
        return s;
    }

    /// <summary>查影像的外部來源；自家影像回傳 null。標記存在但登記表遺失時視為授權不明。</summary>
    public VzTrainingDataSource? SourceOf(ProjectImageRecord image)
    {
        string? id = image.ExternalSource?.SourceId;
        // 雜湊登記的來源較嚴格時以它為準。
        if (!string.IsNullOrEmpty(image.ContentHash) && ImageHashes.TryGetValue(image.ContentHash, out var hid) && Sources.TryGetValue(hid, out var hs))
        {
            if (string.IsNullOrEmpty(id) || !Sources.TryGetValue(id, out var cur) || DataLicense.Severity(hs.LicenseTier) > DataLicense.Severity(cur.LicenseTier))
                return hs;
        }
        if (string.IsNullOrEmpty(id)) return null;
        if (Sources.TryGetValue(id, out var found)) return found;
        var tag = image.ExternalSource!;
        return new VzTrainingDataSource
        {
            SourceId = id,
            Name = string.IsNullOrWhiteSpace(tag.SourceName) ? id : tag.SourceName,
            Kind = "Public",
            LicenseTier = DataLicense.Severity(tag.LicenseTier) > DataLicense.Severity(DataLicense.Unclear) ? tag.LicenseTier : DataLicense.Unclear,
            Note = "工程缺少此來源的登記資料"
        };
    }
}

/// <summary>依樣本識別碼（含「影像id__視圖id」）查來源。</summary>
public sealed class ExternalSourceLookup
{
    private readonly Dictionary<string, VzTrainingDataSource?> _map = new(StringComparer.OrdinalIgnoreCase);
    public ExternalDataRegistry Registry { get; }
    public bool Any { get; }

    public ExternalSourceLookup(OpenProjectState project, ExternalDataRegistry? registry = null)
    {
        Registry = registry ?? ExternalDataRegistry.Load(project.RootPath);
        foreach (var img in project.Catalog.Images)
        {
            var s = Registry.SourceOf(img);
            _map[img.Id] = s;
            Any |= s is not null;
        }
    }

    public VzTrainingDataSource? Find(string? sampleId)
    {
        if (!Any || string.IsNullOrEmpty(sampleId)) return null;
        if (_map.TryGetValue(sampleId, out var s)) return s;
        int i = sampleId.IndexOf("__", StringComparison.Ordinal);
        while (i > 0)
        {
            if (_map.TryGetValue(sampleId[..i], out s)) return s;
            i = sampleId.IndexOf("__", i + 1, StringComparison.Ordinal);
        }
        return null;
    }

    public string ImageIdOf(string sampleId)
    {
        if (_map.ContainsKey(sampleId)) return sampleId;
        for (int i = sampleId.IndexOf("__", StringComparison.Ordinal); i > 0; i = sampleId.IndexOf("__", i + 1, StringComparison.Ordinal))
            if (_map.ContainsKey(sampleId[..i])) return sampleId[..i];
        return sampleId;
    }
}
