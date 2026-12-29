using System.Security.Cryptography;
using System.Text;

namespace VzAiStudio.Core.Detection;

/// <summary>官方 RT-DETR／D-FINE 權重目錄、授權與本機探測。</summary>
public sealed class DetrWeightSpec
{
    public string Architecture { get; init; } = "";
    public string Family { get; init; } = "";
    public string Variant { get; init; } = "";
    public string FileName { get; init; } = "";
    public string Url { get; init; } = "";
    public string License { get; init; } = "Apache-2.0";
    public string Sha256 { get; init; } = "";
    public string Repo { get; init; } = "";
}

/// <summary>探測結果。缺檔或雜湊不符時 Ready=false，介面必須停用並顯示原因。</summary>
public sealed class DetrWeightStatus
{
    public bool Ready { get; init; }
    public string Message { get; init; } = "";
    public string Directory { get; init; } = "";
    public string? OfficialWeightsPath { get; init; }
    public string? TorchScriptPath { get; init; }
    public DetrWeightSpec? Spec { get; init; }
}

/// <summary>
/// DETR 權重只接受官方 Apache-2.0 發布。使用者自行下載到
/// %LOCALAPPDATA%\VzAiStudio\models\detr\，產品不散布權重、不呼叫 Python。
/// </summary>
public static class DetrWeightCatalog
{
    public const string EnvVarName = "VZ_DETR_MODELS_DIR";

    public static readonly DetrWeightSpec RtDetrR18 = new()
    {
        Architecture = "RtDetrR18",
        Family = "rtdetr",
        Variant = "r18vd",
        FileName = "rtdetr_r18vd_dec3_6x_coco_from_paddle.pth",
        Url = "https://github.com/lyuwenyu/storage/releases/download/v0.1/rtdetr_r18vd_dec3_6x_coco_from_paddle.pth",
        License = "Apache-2.0",
        Sha256 = "3ba8b5c909c9a1c4f21e96d0a7251ab1a485093955ca327d0061fef8d33c66f0",
        Repo = "https://github.com/lyuwenyu/RT-DETR"
    };

    public static readonly DetrWeightSpec DFineN = new()
    {
        Architecture = "DFineN",
        Family = "dfine",
        Variant = "n",
        FileName = "dfine_n_coco.pth",
        Url = "https://github.com/Peterande/storage/releases/download/dfinev1.0/dfine_n_coco.pth",
        License = "Apache-2.0",
        Sha256 = "41973938d2784d38a9836990d805b8392855ebf611aba55f0f7add90e110744c",
        Repo = "https://github.com/Peterande/D-FINE"
    };

    public static DetrWeightSpec? SpecFor(DetectionArchitecture architecture) => architecture switch
    {
        DetectionArchitecture.RtDetrR18 => RtDetrR18,
        DetectionArchitecture.DFineN => DFineN,
        _ => null
    };

    public static DetrWeightSpec? SpecFor(string? architecture)
    {
        if (string.Equals(architecture, "RtDetrR18", StringComparison.OrdinalIgnoreCase))
            return RtDetrR18;
        if (string.Equals(architecture, "DFineN", StringComparison.OrdinalIgnoreCase))
            return DFineN;
        return null;
    }

    /// <summary>預設資料夾：%LOCALAPPDATA%\VzAiStudio\models\detr\。可用環境變數覆寫。</summary>
    public static string DefaultDirectory()
    {
        var env = Environment.GetEnvironmentVariable(EnvVarName);
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env.Trim());
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VzAiStudio", "models", "detr");
    }

    public static string TorchScriptFileName(string architecture, int numClasses, int channels) =>
        $"{architecture}_c{Math.Max(1, numClasses)}_ch{(channels <= 1 ? 1 : 3)}.torchscript.pt";

    public static DetrWeightStatus Probe(
        DetectionArchitecture architecture,
        int numClasses,
        int channels,
        string? directory = null)
    {
        var spec = SpecFor(architecture);
        string dir = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory() : Path.GetFullPath(directory);
        if (spec is null)
        {
            return new DetrWeightStatus
            {
                Ready = true,
                Directory = dir,
                Message = "目前架構不是 DETR 系，不需要官方 DETR 權重。"
            };
        }

        Directory.CreateDirectory(dir);
        string official = Path.Combine(dir, spec.FileName);
        string ts = Path.Combine(dir, TorchScriptFileName(spec.Architecture, numClasses, channels));
        string convertHint =
            $"請自行下載官方權重到：{dir}\n" +
            $"  {spec.FileName}\n  來源：{spec.Url}\n  授權：{spec.License}\n  SHA256：{spec.Sha256}\n" +
            $"再用一次性腳本轉換（產品執行時不呼叫 Python）：\n" +
            $"  python tools/convert_detr_torchscript.py --family {spec.Family} --variant {spec.Variant} --channels {(channels <= 1 ? 1 : 3)} --num-classes {Math.Max(1, numClasses)}\n" +
            $"轉換後應出現：{Path.GetFileName(ts)}";

        if (!File.Exists(official) && !File.Exists(ts))
        {
            return Fail(dir, spec, official, ts,
                $"尚未找到 {spec.Architecture} 權重，已停用訓練／推理。\n{convertHint}");
        }

        if (File.Exists(official))
        {
            var hash = Sha256File(official);
            if (!string.Equals(hash, spec.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(dir, spec, official, ts,
                    $"{spec.FileName} 的 SHA256 不符（實際 {hash}）。已拒絕載入，避免誤用非官方或遭竄改的權重。");
            }
        }

        if (!File.Exists(ts))
        {
            return Fail(dir, spec, official, ts,
                $"已找到官方權重，但尚未轉成 TorchScript，已停用訓練／推理。\n{convertHint}");
        }

        return new DetrWeightStatus
        {
            Ready = true,
            Directory = dir,
            OfficialWeightsPath = File.Exists(official) ? official : null,
            TorchScriptPath = ts,
            Spec = spec,
            Message = $"{spec.Architecture} TorchScript 已就緒：{ts}"
        };
    }

    public static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        var hash = SHA256.HashData(stream);
        var sb = new StringBuilder(hash.Length * 2);
        foreach (var b in hash)
            sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    private static DetrWeightStatus Fail(string dir, DetrWeightSpec spec, string official, string ts, string message) =>
        new()
        {
            Ready = false,
            Directory = dir,
            OfficialWeightsPath = File.Exists(official) ? official : null,
            TorchScriptPath = File.Exists(ts) ? ts : null,
            Spec = spec,
            Message = message
        };
}
