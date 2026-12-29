using System.Security.Cryptography;
using System.Text;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Detection;

/// <summary>官方 Ultralytics YOLO11 權重規格。</summary>
public sealed class YoloWeightSpec
{
    public string Architecture { get; init; } = "";
    public string Variant { get; init; } = "";
    public string Task { get; init; } = "detect";
    public string FileName { get; init; } = "";
    public string Url { get; init; } = "";
    public string License { get; init; } = "AGPL-3.0";
    public string Sha256 { get; init; } = "";
    public string Repo { get; init; } = "https://github.com/ultralytics/ultralytics";
}

/// <summary>探測結果。缺檔或雜湊不符時 Ready=false，介面必須停用並顯示原因。</summary>
public sealed class YoloWeightStatus
{
    public bool Ready { get; init; }
    public string Message { get; init; } = "";
    public string Directory { get; init; } = "";
    public string? OfficialWeightsPath { get; init; }
    public string? TorchScriptPath { get; init; }
    public string? InferTorchScriptPath { get; init; }
    public YoloWeightSpec? Spec { get; init; }
}

/// <summary>
/// YOLO11 權重只接受官方 AGPL-3.0 發布。使用者自行下載到
/// %LOCALAPPDATA%\VzAiStudio\models\yolo\，產品不散布權重、不呼叫 Python／ultralytics。
/// </summary>
public static class YoloWeightCatalog
{
    public const string EnvVarName = "VZ_YOLO_MODELS_DIR";

    public static readonly YoloWeightSpec Yolo11n = new()
    {
        Architecture = "Yolo11n",
        Variant = "n",
        Task = "detect",
        FileName = "yolo11n.pt",
        Url = "https://github.com/ultralytics/assets/releases/download/v8.3.0/yolo11n.pt",
        Sha256 = "0ebbc80d4a7680d14987a577cd21342b65ecfd94632bd9a8da63ae6417644ee1"
    };

    public static readonly YoloWeightSpec Yolo11s = new()
    {
        Architecture = "Yolo11s",
        Variant = "s",
        Task = "detect",
        FileName = "yolo11s.pt",
        Url = "https://github.com/ultralytics/assets/releases/download/v8.3.0/yolo11s.pt",
        Sha256 = "85a76fe86dd8afe384648546b56a7a78580c7cb7b404fc595f97969322d502d5"
    };

    public static readonly YoloWeightSpec Yolo11nSeg = new()
    {
        Architecture = "Yolo11nSeg",
        Variant = "n-seg",
        Task = "segment",
        FileName = "yolo11n-seg.pt",
        Url = "https://github.com/ultralytics/assets/releases/download/v8.3.0/yolo11n-seg.pt",
        Sha256 = "55ed65c56c91713d23e8402371c6c49a6fd84f257f7dce452e8d70e41dcbe152"
    };

    public static readonly YoloWeightSpec Yolo11sSeg = new()
    {
        Architecture = "Yolo11sSeg",
        Variant = "s-seg",
        Task = "segment",
        FileName = "yolo11s-seg.pt",
        Url = "https://github.com/ultralytics/assets/releases/download/v8.3.0/yolo11s-seg.pt",
        Sha256 = "1caa81c0195412efa411b632bcfb8c184939dddb6ae41f6a80c41b211ff257c3"
    };

    public static YoloWeightSpec? SpecFor(DetectionArchitecture architecture) => architecture switch
    {
        DetectionArchitecture.Yolo11n => Yolo11n,
        DetectionArchitecture.Yolo11s => Yolo11s,
        _ => null
    };

    public static YoloWeightSpec? SpecFor(SegmentationArchitecture architecture) => architecture switch
    {
        SegmentationArchitecture.Yolo11nSeg => Yolo11nSeg,
        SegmentationArchitecture.Yolo11sSeg => Yolo11sSeg,
        _ => null
    };

    public static YoloWeightSpec? SpecFor(string? architecture)
    {
        if (string.Equals(architecture, "Yolo11n", StringComparison.OrdinalIgnoreCase)) return Yolo11n;
        if (string.Equals(architecture, "Yolo11s", StringComparison.OrdinalIgnoreCase)) return Yolo11s;
        if (string.Equals(architecture, "Yolo11nSeg", StringComparison.OrdinalIgnoreCase)) return Yolo11nSeg;
        if (string.Equals(architecture, "Yolo11sSeg", StringComparison.OrdinalIgnoreCase)) return Yolo11sSeg;
        return null;
    }

    /// <summary>預設資料夾：%LOCALAPPDATA%\VzAiStudio\models\yolo\。可用環境變數覆寫。</summary>
    public static string DefaultDirectory()
    {
        var env = Environment.GetEnvironmentVariable(EnvVarName);
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env.Trim());
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VzAiStudio", "models", "yolo");
    }

    public static string TrainTorchScriptFileName(string architecture) =>
        $"{architecture}.train.torchscript.pt";

    public static string InferTorchScriptFileName(string architecture) =>
        $"{architecture}.infer.torchscript.pt";

    public static YoloWeightStatus Probe(DetectionArchitecture architecture, string? directory = null) =>
        Probe(SpecFor(architecture), directory, architecture.ToString());

    public static YoloWeightStatus Probe(SegmentationArchitecture architecture, string? directory = null) =>
        Probe(SpecFor(architecture), directory, architecture.ToString());

    public static YoloWeightStatus Probe(string? architecture, string? directory = null) =>
        Probe(SpecFor(architecture), directory, architecture ?? "");

    public static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        var hash = SHA256.HashData(stream);
        var sb = new StringBuilder(hash.Length * 2);
        foreach (var b in hash)
            sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    private static YoloWeightStatus Probe(YoloWeightSpec? spec, string? directory, string architecture)
    {
        string dir = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory() : Path.GetFullPath(directory);
        if (spec is null)
        {
            return new YoloWeightStatus
            {
                Ready = true,
                Directory = dir,
                Message = "目前架構不是 YOLO11，不需要官方 YOLO 權重。"
            };
        }

        Directory.CreateDirectory(dir);
        string official = Path.Combine(dir, spec.FileName);
        string trainTs = Path.Combine(dir, TrainTorchScriptFileName(spec.Architecture));
        string inferTs = Path.Combine(dir, InferTorchScriptFileName(spec.Architecture));
        string convertHint =
            $"請自行下載官方權重到：{dir}\n" +
            $"  {spec.FileName}\n  來源：{spec.Url}\n  授權：{spec.License}（Ultralytics 程式碼與權重為 AGPL-3.0，本程式也是 AGPL-3.0）\n  SHA256：{spec.Sha256}\n" +
            $"再用一次性腳本轉換（產品執行時不呼叫 Python；不必依類別數或灰階重複轉檔）：\n" +
            $"  python tools/convert_yolo_torchscript.py --variant {spec.Variant}\n" +
            $"轉換後應出現：{Path.GetFileName(trainTs)} 與 {Path.GetFileName(inferTs)}";

        if (!File.Exists(official) && !File.Exists(trainTs) && !File.Exists(inferTs))
        {
            return Fail(dir, spec, official, trainTs, inferTs,
                $"尚未找到 {spec.Architecture} 權重，已停用訓練／推理。\n{convertHint}");
        }

        if (File.Exists(official))
        {
            var hash = Sha256File(official);
            if (!string.Equals(hash, spec.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(dir, spec, official, trainTs, inferTs,
                    $"{spec.FileName} 的 SHA256 不符（實際 {hash}）。已拒絕載入，避免誤用非官方或遭竄改的權重。");
            }
        }

        if (!File.Exists(trainTs) || !File.Exists(inferTs))
        {
            return Fail(dir, spec, official, trainTs, inferTs,
                $"已找到官方權重，但尚未轉成訓練用與推論用 TorchScript，已停用訓練／推理。\n{convertHint}");
        }

        return new YoloWeightStatus
        {
            Ready = true,
            Directory = dir,
            OfficialWeightsPath = File.Exists(official) ? official : null,
            TorchScriptPath = trainTs,
            InferTorchScriptPath = inferTs,
            Spec = spec,
            Message = $"{spec.Architecture} TorchScript 已就緒。訓練：{trainTs}；推論：{inferTs}。類別數與灰階在載入時處理。"
        };
    }

    private static YoloWeightStatus Fail(string dir, YoloWeightSpec spec, string official, string trainTs, string inferTs, string message) =>
        new()
        {
            Ready = false,
            Directory = dir,
            OfficialWeightsPath = File.Exists(official) ? official : null,
            TorchScriptPath = File.Exists(trainTs) ? trainTs : null,
            InferTorchScriptPath = File.Exists(inferTs) ? inferTs : null,
            Spec = spec,
            Message = message
        };
}

/// <summary>檢測／分割架構輔助：辨識 YOLO11。</summary>
public static class YoloArchitectureHelper
{
    public static bool IsYoloDetect(DetectionArchitecture architecture) =>
        architecture is DetectionArchitecture.Yolo11n or DetectionArchitecture.Yolo11s;

    public static bool IsYoloSeg(SegmentationArchitecture architecture) =>
        architecture is SegmentationArchitecture.Yolo11nSeg or SegmentationArchitecture.Yolo11sSeg;

    public static bool IsYoloFamily(string? architecture) => YoloWeightCatalog.SpecFor(architecture) is not null;
}
