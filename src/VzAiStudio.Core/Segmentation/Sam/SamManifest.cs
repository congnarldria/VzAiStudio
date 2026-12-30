using System.Security.Cryptography;

namespace VzAiStudio.Core.Segmentation.Sam;

/// <summary>使用者自行放到本機的 SAM 權重清單（sam.json）。權重本身不進倉庫。</summary>
public sealed class SamManifest
{
    public string Name { get; set; } = "SAM";
    public string License { get; set; } = "";

    /// <summary>模型架構：sam1（預設，單輸出 encoder）或 sam2（SAM 2.1／HQ-SAM 2，三輸出 encoder）。</summary>
    public string Architecture { get; set; } = "sam1";

    public string SourceUrl { get; set; } = "";
    public string OriginalSourceUrl { get; set; } = "";
    public string EncoderFile { get; set; } = "encoder.onnx";
    public string DecoderFile { get; set; } = "decoder.onnx";
    public string EncoderSha256 { get; set; } = "";
    public string DecoderSha256 { get; set; } = "";
    public int InputSize { get; set; } = 1024;
    public int MaskSize { get; set; } = 256;
    public bool KeepAspectRatio { get; set; } = true;
    public bool PadWithNotAPoint { get; set; } = true;
    public bool HasSingleMaskOutput { get; set; }
    /// <summary>normalized：encoder 吃 (x-mean)/std；raw255：encoder 內部正規化，輸入維持 0～255。</summary>
    public string EncoderInput { get; set; } = "normalized";
    public float[] PixelMean { get; set; } = [123.675f, 116.28f, 103.53f];
    public float[] PixelStd { get; set; } = [58.395f, 57.12f, 57.375f];
    public float[] PadColor { get; set; } = [123.675f, 116.28f, 103.53f];

    public SamModelSpec ToSpec() => new()
    {
        Name = string.IsNullOrWhiteSpace(Name) ? "SAM" : Name.Trim(),
        License = License?.Trim() ?? "",
        Architecture = string.IsNullOrWhiteSpace(Architecture) ? "sam1" : Architecture.Trim().ToLowerInvariant(),
        InputSize = InputSize > 0 ? InputSize : 1024,
        MaskSize = MaskSize > 0 ? MaskSize : 256,
        KeepAspectRatio = KeepAspectRatio,
        PadWithNotAPoint = PadWithNotAPoint,
        HasSingleMaskOutput = HasSingleMaskOutput,
        PadColor = PadColor is { Length: 3 } ? PadColor : [123.675f, 116.28f, 103.53f],
        EncoderExpectsNormalized = !string.Equals(EncoderInput, "raw255", StringComparison.OrdinalIgnoreCase),
        PixelMean = PixelMean is { Length: 3 } ? PixelMean : [123.675f, 116.28f, 103.53f],
        PixelStd = PixelStd is { Length: 3 } ? PixelStd : [58.395f, 57.12f, 57.375f]
    };
}

/// <summary>權重探測結果。找不到或授權不合格時 Ready 為 false，UI 必須停用按鈕並顯示 Reason。</summary>
public sealed class SamWeightStatus
{
    public bool Ready { get; init; }
    public string Reason { get; init; } = "";
    public string Directory { get; init; } = "";
    public string ManifestPath { get; init; } = "";
    public string EncoderPath { get; init; } = "";
    public string DecoderPath { get; init; } = "";
    public bool IsCommercialLicense { get; init; }
    public SamManifest? Manifest { get; init; }
}

/// <summary>尋找、驗證 SAM 權重。預設僅接受允許商用的授權，另提供廠內自用探索模式（須標註授權）並核對 SHA256。</summary>
public static class SamWeightLocator
{
    public const string ManifestFileName = "sam.json";
    public const string EnvVarName = "VZ_SAM_MODELS_DIR";
    public const string DefaultExternalAutoLabelRoot = @"D:\Models\AutoLabel";

    /// <summary>預設資料夾：%LOCALAPPDATA%VzAiStudiomodelssam。可用環境變數覆寫，方便測試。</summary>
    public static string DefaultDirectory()
    {
        var env = Environment.GetEnvironmentVariable(EnvVarName);
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env.Trim());
        return Path.Combine(VzAiStudio.Runtime.StudioAppPaths.ModelsRoot(), "sam");
    }

    /// <summary>探測單一資料夾的 SAM 權重（預設嚴格檢查商業友善授權，維持既有相容性）。</summary>
    public static SamWeightStatus Probe(string? directory = null) =>
        Probe(directory, allowNonCommercialInHouse: false);

    /// <summary>
    /// 探測單一資料夾的 SAM 權重。
    /// allowNonCommercialInHouse 為 true 時（廠內自用模式），只要 sam.json 有明確記錄授權即可載入（含 AGPL、研究用途等）。
    /// </summary>
    public static SamWeightStatus Probe(string? directory, bool allowNonCommercialInHouse)
    {
        string dir = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory() : Path.GetFullPath(directory);
        string manifestPath = Path.Combine(dir, ManifestFileName);
        if (!Directory.Exists(dir) || !File.Exists(manifestPath))
        {
            return Fail(dir, manifestPath,
                $"找不到 SAM 權重。請自行下載授權允許商用的 encoder／decoder ONNX，連同 sam.json 放到：{dir}。權重不會隨程式散布，也不會假裝已載入。");
        }

        SamManifest manifest;
        try
        {
            manifest = ParseManifest(File.ReadAllText(manifestPath));
        }
        catch (Exception ex) when (ex is not SamException)
        {
            return Fail(dir, manifestPath, "無法讀取 sam.json：" + ex.Message);
        }
        catch (SamException ex)
        {
            return Fail(dir, manifestPath, "無法讀取 sam.json：" + ex.Message);
        }

        bool commercial = IsCommerciallyAllowed(manifest.License);
        if (allowNonCommercialInHouse)
        {
            if (!IsLicenseRecorded(manifest.License))
            {
                return Fail(dir, manifestPath,
                    "sam.json 缺少授權欄位（license）。廠內自用模式仍須明確記錄每個模型的授權名稱。");
            }
        }
        else if (!commercial)
        {
            return Fail(dir, manifestPath,
                $"sam.json 的授權「{manifest.License}」不在允許清單內。只接受 Apache-2.0、MIT、BSD-2-Clause、BSD-3-Clause 等允許商用的權重。");
        }

        if (string.IsNullOrWhiteSpace(manifest.SourceUrl))
            return Fail(dir, manifestPath, "sam.json 必須記錄權重來源（source 或 sourceUrl）。");

        string encoder = Path.Combine(dir, string.IsNullOrWhiteSpace(manifest.EncoderFile) ? "encoder.onnx" : manifest.EncoderFile);
        string decoder = Path.Combine(dir, string.IsNullOrWhiteSpace(manifest.DecoderFile) ? "decoder.onnx" : manifest.DecoderFile);
        if (!File.Exists(encoder) || !File.Exists(decoder))
        {
            return Fail(dir, manifestPath,
                $"找不到 SAM ONNX 檔。需要 {Path.GetFileName(encoder)} 與 {Path.GetFileName(decoder)}，請放到：{dir}");
        }

        if (!TryMatchHash(encoder, manifest.EncoderSha256, out var encoderError))
            return Fail(dir, manifestPath, encoderError);
        if (!TryMatchHash(decoder, manifest.DecoderSha256, out var decoderError))
            return Fail(dir, manifestPath, decoderError);

        return new SamWeightStatus
        {
            Ready = true,
            Reason = "",
            Directory = dir,
            ManifestPath = manifestPath,
            EncoderPath = encoder,
            DecoderPath = decoder,
            IsCommercialLicense = commercial,
            Manifest = manifest
        };
    }

    /// <summary>
    /// 掃描預設目錄（%LOCALAPPDATA%VzAiStudiomodelssam 或 VZ_SAM_MODELS_DIR）與選用外部根目錄（如 D:ModelsAutoLabel）下所有含 sam.json 的模型。
    /// </summary>
    public static IReadOnlyList<SamWeightStatus> DiscoverModels(
        bool allowNonCommercialInHouse = true,
        IEnumerable<string>? extraRoots = null)
    {
        var candidateDirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddDir(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            try
            {
                string full = Path.GetFullPath(path.Trim());
                if (Directory.Exists(full) && File.Exists(Path.Combine(full, ManifestFileName)) && seen.Add(full))
                    candidateDirs.Add(full);
            }
            catch
            {
                // 略過無效路徑
            }
        }

        void ScanRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                return;
            TryAddDir(root);
            // 掃描已知的 SAM 2.1 / HQ-SAM 2 ONNX 子目錄結構
            TryAddDir(Path.Combine(root, "SAM2.1", "onnx", "large"));
            TryAddDir(Path.Combine(root, "SAM2.1", "onnx", "base_plus"));
            TryAddDir(Path.Combine(root, "HQ-SAM2", "onnx", "large"));
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(root))
                {
                    TryAddDir(sub);
                }
            }
            catch
            {
                // 權限不足或磁碟離線時略過
            }
        }

        ScanRoot(DefaultDirectory());
        if (extraRoots is not null)
        {
            foreach (var r in extraRoots)
                ScanRoot(r);
        }
        else if (OperatingSystem.IsWindows() && Directory.Exists(DefaultExternalAutoLabelRoot))
        {
            ScanRoot(DefaultExternalAutoLabelRoot);
        }

        return candidateDirs.Select(d => Probe(d, allowNonCommercialInHouse)).ToList();
    }

    /// <summary>允許商用、可與本專案一併使用的授權。含 NC／非商業字樣一律拒絕。</summary>
    public static bool IsCommerciallyAllowed(string? license)
    {
        if (string.IsNullOrWhiteSpace(license))
            return false;
        string n = NormalizeLicense(license);
        if (n.Contains("nc", StringComparison.Ordinal) && (n.Contains("noncommercial") || n.Contains("by-nc") || n.Contains("-nc")))
            return false;
        if (n.Contains("noncommercial") || n.Contains("non-commercial"))
            return false;
        return n is "apache-2.0" or "apache2.0" or "apachelicense2.0" or "mit" or "bsd-2-clause" or "bsd-3-clause" or "bsd2clause" or "bsd3clause";
    }

    /// <summary>確認授權欄位已有明確填寫（供廠內自用模式與文件記錄使用）。</summary>
    public static bool IsLicenseRecorded(string? license) => !string.IsNullOrWhiteSpace(license);

    public static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// 同時接受舊的扁平格式（sourceUrl、encoderSha256）與巢狀 vzsam 格式
    /// （source、encoder.file／encoder.sha256）。實作集中在 <see cref="SamManifestReader"/>，巢狀欄位優先。
    /// </summary>
    public static SamManifest ParseManifest(string json) => SamManifestReader.Parse(json);

    private static bool TryMatchHash(string path, string expected, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(expected))
        {
            error = $"sam.json 缺少 {Path.GetFileName(path)} 的 SHA256，已拒絕載入以免用到不明權重。";
            return false;
        }

        string actual = ComputeSha256(path);
        string want = expected.Trim().Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
        if (!string.Equals(actual, want, StringComparison.Ordinal))
        {
            error = $"{Path.GetFileName(path)} 的 SHA256 與 sam.json 不符。預期 {want}，實際 {actual}。";
            return false;
        }

        return true;
    }

    private static string NormalizeLicense(string license)
    {
        var chars = license.Trim().ToLowerInvariant().Where(c => !char.IsWhiteSpace(c) && c != '_').ToArray();
        return new string(chars).Replace("license", "", StringComparison.Ordinal);
    }

    private static SamWeightStatus Fail(string dir, string manifest, string reason) => new()
    {
        Ready = false,
        Reason = reason,
        Directory = dir,
        ManifestPath = manifest
    };
}
