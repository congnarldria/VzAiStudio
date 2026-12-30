using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VzAiStudio.Core.Segmentation.Sam;

/// <summary>使用者自行放到本機的 SAM 權重清單（sam.json）。權重本身不進倉庫。</summary>
public sealed class SamManifest
{
    public string Name { get; set; } = "SAM";
    public string License { get; set; } = "";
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
    public SamManifest? Manifest { get; init; }
}

/// <summary>尋找、驗證 SAM 權重。只接受允許商用的授權，並核對 SHA256。</summary>
public static class SamWeightLocator
{
    public const string ManifestFileName = "sam.json";
    public const string EnvVarName = "VZ_SAM_MODELS_DIR";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>預設資料夾：%LOCALAPPDATA%\VzAiStudio\models\sam\。可用環境變數覆寫，方便測試。</summary>
    public static string DefaultDirectory()
    {
        var env = Environment.GetEnvironmentVariable(EnvVarName);
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env.Trim());
        return Path.Combine(VzAiStudio.Runtime.StudioAppPaths.ModelsRoot(), "sam");
    }

    public static SamWeightStatus Probe(string? directory = null)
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

        if (!IsCommerciallyAllowed(manifest.License))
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
            Manifest = manifest
        };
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

    public static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// 同時接受舊的扁平格式（sourceUrl、encoderSha256）與巢狀 vzsam 格式
    /// （source、encoder.file／encoder.sha256）。巢狀欄位優先。
    /// </summary>
    public static SamManifest ParseManifest(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new SamException("sam.json 內容是空的。");

        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new SamException("sam.json 必須是 JSON 物件。");

        SamManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<SamManifest>(json, JsonOptions) ?? new SamManifest();
        }
        catch (JsonException)
        {
            // 巢狀 encoder／decoder 物件無法直接對應舊的字串欄位，改由下面的 JsonDocument 填入。
            manifest = new SamManifest();
            manifest.Name = ReadString(root, "name");
            manifest.License = ReadString(root, "license");
            if (root.TryGetProperty("inputSize", out var inputSize) && inputSize.TryGetInt32(out int ins))
                manifest.InputSize = ins;
            if (root.TryGetProperty("maskSize", out var maskSize) && maskSize.TryGetInt32(out int ms))
                manifest.MaskSize = ms;
            if (root.TryGetProperty("padWithNotAPoint", out var padPt) && padPt.ValueKind is JsonValueKind.True or JsonValueKind.False)
                manifest.PadWithNotAPoint = padPt.GetBoolean();
            if (root.TryGetProperty("hasSingleMaskOutput", out var single) && single.ValueKind is JsonValueKind.True or JsonValueKind.False)
                manifest.HasSingleMaskOutput = single.GetBoolean();
            if (root.TryGetProperty("padColor", out var padColor) && padColor.ValueKind == JsonValueKind.Array)
            {
                var colors = padColor.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number).Select(x => x.GetSingle()).ToArray();
                if (colors.Length == 3)
                    manifest.PadColor = colors;
            }
        }

        if (string.IsNullOrWhiteSpace(manifest.License))
            manifest.License = ReadString(root, "license");
        if (string.IsNullOrWhiteSpace(manifest.Name) || manifest.Name == "SAM")
        {
            string name = ReadString(root, "name");
            if (!string.IsNullOrWhiteSpace(name))
                manifest.Name = name;
        }

        string nestedSource = ReadString(root, "source");
        if (!string.IsNullOrWhiteSpace(nestedSource))
            manifest.SourceUrl = nestedSource;
        else if (string.IsNullOrWhiteSpace(manifest.SourceUrl))
            manifest.SourceUrl = ReadString(root, "sourceUrl");

        if (root.TryGetProperty("encoder", out var encoder) && encoder.ValueKind == JsonValueKind.Object)
        {
            string file = ReadString(encoder, "file");
            string sha = ReadString(encoder, "sha256");
            if (!string.IsNullOrWhiteSpace(file))
                manifest.EncoderFile = file;
            if (!string.IsNullOrWhiteSpace(sha))
                manifest.EncoderSha256 = sha;
        }

        if (root.TryGetProperty("decoder", out var decoder) && decoder.ValueKind == JsonValueKind.Object)
        {
            string file = ReadString(decoder, "file");
            string sha = ReadString(decoder, "sha256");
            if (!string.IsNullOrWhiteSpace(file))
                manifest.DecoderFile = file;
            if (!string.IsNullOrWhiteSpace(sha))
                manifest.DecoderSha256 = sha;
        }

        string resize = ReadString(root, "resizeMode");
        if (!string.IsNullOrWhiteSpace(resize))
            manifest.KeepAspectRatio = !resize.Equals("stretch", StringComparison.OrdinalIgnoreCase);

        return manifest;
    }

    private static string ReadString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el))
        {
            foreach (var p in obj.EnumerateObject())
            {
                if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    el = p.Value;
                    goto Found;
                }
            }
            return "";
        }

        Found:
        return el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : "";
    }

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
