using System.Security.Cryptography;
using System.Text;

namespace VzAiStudio.Core.Detection;

/// <summary>官方 DETR 系列（RT-DETR／RT-DETRv2／D-FINE／DEIM／RT-DETRv4／RF-DETR／LW-DETR）權重目錄、授權與本機探測。</summary>
public sealed class DetrWeightSpec
{
    public string Architecture { get; init; } = "";
    public string Family { get; init; } = "";
    public string Variant { get; init; } = "";
    public string FileName { get; init; } = "";
    public string Url { get; init; } = "";
    public string License { get; init; } = "Apache-2.0";
    /// <summary>補充授權與預訓練資料集說明（例如 PML-1.0、Objects365 預訓練、DINOv3 教師模型條款）。</summary>
    public string LicenseNotes { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public string Repo { get; init; } = "";
    /// <summary>此模型描跡 TorchScript 的建議正方形輸入邊長（RF-DETR 須為 patch_size × num_windows 倍數）。</summary>
    public int DefaultInputSize { get; init; } = 640;
    /// <summary>本機外部模型根目錄（預設 D:\Models\DETR）下的家族資料夾名稱。</summary>
    public string ExternalFamilyFolder { get; init; } = "";
    /// <summary>本機外部模型根目錄下的 Python venv 相對路徑（僅供一次性轉檔使用，產品執行時不呼叫 Python）。</summary>
    public string ExternalVenvRelativePath { get; init; } = "_shared_rtdetr_venv";
    /// <summary>是否為實例分割（Seg）變體；目前 VzAiStudio 僅支援檢測路徑，Seg 需另接實例遮罩流程。</summary>
    public bool IsSegmentation { get; init; }
}

/// <summary>探測結果。缺檔或雜湊不符時 Ready=false，介面必須停用並顯示原因。</summary>
public sealed class DetrWeightStatus
{
    public bool Ready { get; init; }
    public string Message { get; init; } = "";
    public string Directory { get; init; } = "";
    public string? OfficialWeightsPath { get; init; }
    public string? TorchScriptPath { get; init; }
    public string? InferTorchScriptPath { get; init; }
    public DetrWeightSpec? Spec { get; init; }
}

/// <summary>
/// 六大即時 DETR 系列權重目錄與本機探測。
/// 產品不散布權重、執行時不呼叫 Python；使用者以一次性腳本轉成 TorchScript 後放到
/// %LOCALAPPDATA%\VzAiStudio\models\detr\（或由 VZ_DETR_MODELS_DIR 指定），
/// 原始權重與虛擬環境預設放在 repo 以外的 D:\Models\DETR（可用 VZ_DETR_EXTERNAL_ROOT 覆寫）。
/// </summary>
public static class DetrWeightCatalog
{
    public const string EnvVarName = "VZ_DETR_MODELS_DIR";
    public const string ExternalRootEnvVarName = "VZ_DETR_EXTERNAL_ROOT";
    public const string DefaultWindowsExternalRoot = @"D:ModelsDETR";

    // === RT-DETR v1（既有最小模型）===
    public static readonly DetrWeightSpec RtDetrR18 = new()
    {
        Architecture = "RtDetrR18",
        Family = "rtdetr",
        Variant = "r18vd",
        FileName = "rtdetr_r18vd_dec3_6x_coco_from_paddle.pth",
        Url = "https://github.com/lyuwenyu/storage/releases/download/v0.1/rtdetr_r18vd_dec3_6x_coco_from_paddle.pth",
        License = "Apache-2.0",
        Sha256 = "3ba8b5c909c9a1c4f21e96d0a7251ab1a485093955ca327d0061fef8d33c66f0",
        Repo = "https://github.com/lyuwenyu/RT-DETR",
        DefaultInputSize = 640,
        ExternalFamilyFolder = "RT-DETRv2",
        ExternalVenvRelativePath = "_shared_rtdetr_venv"
    };

    // === D-FINE（COCO-only 官方權重，Apache-2.0）===
    public static readonly DetrWeightSpec DFineN = new()
    {
        Architecture = "DFineN",
        Family = "dfine",
        Variant = "n",
        FileName = "dfine_n_coco.pth",
        Url = "https://github.com/Peterande/storage/releases/download/dfinev1.0/dfine_n_coco.pth",
        License = "Apache-2.0",
        Sha256 = "41973938d2784d38a9836990d805b8392855ebf611aba55f0f7add90e110744c",
        Repo = "https://github.com/Peterande/D-FINE",
        DefaultInputSize = 640,
        ExternalFamilyFolder = "D-FINE",
        ExternalVenvRelativePath = "_shared_rtdetr_venv"
    };

    public static readonly DetrWeightSpec DFineS = MakeDFine("DFineS", "s");
    public static readonly DetrWeightSpec DFineM = MakeDFine("DFineM", "m");
    public static readonly DetrWeightSpec DFineL = MakeDFine("DFineL", "l");
    public static readonly DetrWeightSpec DFineX = MakeDFine("DFineX", "x");

    // === DEIM v1（D-FINE 骨幹 COCO 權重，Apache-2.0；不含非商用的 DEIMv2）===
    public static readonly DetrWeightSpec DeimN = MakeDeim("DeimN", "n", "https://drive.google.com/file/d/1ZPEhiU9nhW4M5jLnYOFwTSLQC1Ugf62e/view?usp=sharing");
    public static readonly DetrWeightSpec DeimS = MakeDeim("DeimS", "s", "https://drive.google.com/file/d/1tB8gVJNrfb6dhFvoHJECKOF5VpkthhfC/view?usp=drive_link");
    public static readonly DetrWeightSpec DeimM = MakeDeim("DeimM", "m", "https://drive.google.com/file/d/18Lj2a6UN6k_n_UzqnJyiaiLGpDzQQit8/view?usp=drive_link");
    public static readonly DetrWeightSpec DeimL = MakeDeim("DeimL", "l", "https://drive.google.com/file/d/1PIRf02XkrA2xAD3wEiKE2FaamZgSGTAr/view?usp=drive_link");
    public static readonly DetrWeightSpec DeimX = MakeDeim("DeimX", "x", "https://drive.google.com/file/d/1dPtbgtGgq1Oa7k_LgH1GXPelg1IVeu0j/view?usp=drive_link");

    // === RT-DETRv2（COCO 權重，Apache-2.0）===
    public static readonly DetrWeightSpec RtDetrV2R18 = MakeRtDetrV2("RtDetrV2R18", "r18vd", "rtdetrv2_r18vd_120e_coco_rerun_48.1.pth", "https://github.com/lyuwenyu/storage/releases/download/v0.2/rtdetrv2_r18vd_120e_coco_rerun_48.1.pth");
    public static readonly DetrWeightSpec RtDetrV2R34 = MakeRtDetrV2("RtDetrV2R34", "r34vd", "rtdetrv2_r34vd_120e_coco_ema.pth", "https://github.com/lyuwenyu/storage/releases/download/v0.1/rtdetrv2_r34vd_120e_coco_ema.pth");
    public static readonly DetrWeightSpec RtDetrV2R50 = MakeRtDetrV2("RtDetrV2R50", "r50vd", "rtdetrv2_r50vd_6x_coco_ema.pth", "https://github.com/lyuwenyu/storage/releases/download/v0.1/rtdetrv2_r50vd_6x_coco_ema.pth");
    public static readonly DetrWeightSpec RtDetrV2R101 = MakeRtDetrV2("RtDetrV2R101", "r101vd", "rtdetrv2_r101vd_6x_coco_from_paddle.pth", "https://github.com/lyuwenyu/storage/releases/download/v0.1/rtdetrv2_r101vd_6x_coco_from_paddle.pth");

    // === RT-DETRv4（程式碼 Apache-2.0；權重授權未明示，訓練使用自訂授權 DINOv3 教師模型）===
    public static readonly DetrWeightSpec RtDetrV4S = MakeRtDetrV4("RtDetrV4S", "s", "https://drive.google.com/file/d/1jDAVxblqRPEWed7Hxm6GwcEl7zn72U6z");
    public static readonly DetrWeightSpec RtDetrV4M = MakeRtDetrV4("RtDetrV4M", "m", "https://drive.google.com/file/d/1O-YpP4X-quuOXbi96y2TKkztbjroP5mX");
    public static readonly DetrWeightSpec RtDetrV4L = MakeRtDetrV4("RtDetrV4L", "l", "https://drive.google.com/file/d/1shO9EzZvXZyKedE2urLsN4dwEv8Jqa_8");
    public static readonly DetrWeightSpec RtDetrV4X = MakeRtDetrV4("RtDetrV4X", "x", "https://drive.google.com/file/d/19gnkMTgFveJsrOvSmEPQXCTG6v9oQHN3");

    // === RF-DETR 檢測（Nano～Large 為 Apache-2.0；Atto/Femto/Pico/XL/2XL 為 PML-1.0，僅限廠內自用）===
    public static readonly DetrWeightSpec RfDetrNano = MakeRfDetr("RfDetrNano", "nano", "rf-detr-nano.pth", "https://repo.roboflow.com/rfdetr/nano_coco/checkpoint_best_regular.pth", "Apache-2.0", "", 384);
    public static readonly DetrWeightSpec RfDetrSmall = MakeRfDetr("RfDetrSmall", "small", "rf-detr-small.pth", "https://repo.roboflow.com/rfdetr/small_coco/checkpoint_best_regular.pth", "Apache-2.0", "", 512);
    public static readonly DetrWeightSpec RfDetrMedium = MakeRfDetr("RfDetrMedium", "medium", "rf-detr-medium.pth", "https://repo.roboflow.com/rfdetr/medium_coco/checkpoint_best_regular.pth", "Apache-2.0", "", 576);
    public static readonly DetrWeightSpec RfDetrLarge = MakeRfDetr("RfDetrLarge", "large", "rf-detr-large-2026.pth", "https://repo.roboflow.com/rfdetr/rf-detr-large-2026.pth", "Apache-2.0", "", 704);
    public static readonly DetrWeightSpec RfDetrAtto = MakeRfDetr("RfDetrAtto", "atto", "rf-detr-atto.pth", "https://github.com/roboflow/rf-detr", "PML-1.0", "需 rfdetr[plus]；PML 1.0 授權，僅限廠內自用，對外散布前須移除或改授權。", 380);
    public static readonly DetrWeightSpec RfDetrFemto = MakeRfDetr("RfDetrFemto", "femto", "rf-detr-femto.pth", "https://github.com/roboflow/rf-detr", "PML-1.0", "需 rfdetr[plus]；PML 1.0 授權，僅限廠內自用，對外散布前須移除或改授權。", 384);
    public static readonly DetrWeightSpec RfDetrPico = MakeRfDetr("RfDetrPico", "pico", "rf-detr-pico.pth", "https://github.com/roboflow/rf-detr", "PML-1.0", "需 rfdetr[plus]；PML 1.0 授權，僅限廠內自用，對外散布前須移除或改授權。", 560);
    public static readonly DetrWeightSpec RfDetrXLarge = MakeRfDetr("RfDetrXLarge", "xlarge", "rf-detr-xlarge.pth", "https://github.com/roboflow/rf-detr", "PML-1.0", "需 rfdetr[plus]；PML 1.0 授權，僅限廠內自用，對外散布前須移除或改授權。", 700);
    public static readonly DetrWeightSpec RfDetr2XLarge = MakeRfDetr("RfDetr2XLarge", "2xlarge", "rf-detr-xxlarge.pth", "https://github.com/roboflow/rf-detr", "PML-1.0", "需 rfdetr[plus]；PML 1.0 授權，僅限廠內自用，對外散布前須移除或改授權。", 880);

    // === LW-DETR（程式碼 Apache-2.0；公開權重經 Objects365 預訓練；使用純 PyTorch deformable attention fallback）===
    public static readonly DetrWeightSpec LwDetrTiny = MakeLwDetr("LwDetrTiny", "tiny", "LWDETR_tiny_60e_coco.pth");
    public static readonly DetrWeightSpec LwDetrSmall = MakeLwDetr("LwDetrSmall", "small", "LWDETR_small_60e_coco.pth");
    public static readonly DetrWeightSpec LwDetrMedium = MakeLwDetr("LwDetrMedium", "medium", "LWDETR_medium_60e_coco.pth");
    public static readonly DetrWeightSpec LwDetrLarge = MakeLwDetr("LwDetrLarge", "large", "LWDETR_large_60e_coco.pth");
    public static readonly DetrWeightSpec LwDetrXLarge = MakeLwDetr("LwDetrXLarge", "xlarge", "LWDETR_xlarge_60e_coco.pth");

    // === RF-DETR-Seg（全部尺寸皆為 Apache-2.0；供轉檔與後續實例分割路徑使用）===
    public static readonly DetrWeightSpec RfDetrSegNano = MakeRfDetrSeg("RfDetrSegNano", "nano", "rf-detr-seg-nano.pt", "https://repo.roboflow.com/rfdetr/rf-detr-seg-n-ft.pth", 312);
    public static readonly DetrWeightSpec RfDetrSegSmall = MakeRfDetrSeg("RfDetrSegSmall", "small", "rf-detr-seg-small.pt", "https://repo.roboflow.com/rfdetr/rf-detr-seg-s-ft.pth", 384);
    public static readonly DetrWeightSpec RfDetrSegMedium = MakeRfDetrSeg("RfDetrSegMedium", "medium", "rf-detr-seg-medium.pt", "https://repo.roboflow.com/rfdetr/rf-detr-seg-m-ft.pth", 432);
    public static readonly DetrWeightSpec RfDetrSegLarge = MakeRfDetrSeg("RfDetrSegLarge", "large", "rf-detr-seg-large.pt", "https://repo.roboflow.com/rfdetr/rf-detr-seg-l-ft.pth", 504);
    public static readonly DetrWeightSpec RfDetrSegXLarge = MakeRfDetrSeg("RfDetrSegXLarge", "xlarge", "rf-detr-seg-xlarge.pt", "https://repo.roboflow.com/rfdetr/rf-detr-seg-xl-ft.pth", 624);
    public static readonly DetrWeightSpec RfDetrSeg2XLarge = MakeRfDetrSeg("RfDetrSeg2XLarge", "2xlarge", "rf-detr-seg-xxlarge.pt", "https://repo.roboflow.com/rfdetr/rf-detr-seg-2xl-ft.pth", 768);

    /// <summary>所有支援的 DETR 檢測模型規格。</summary>
    public static IReadOnlyList<DetrWeightSpec> AllDetectionSpecs { get; } =
    [
        RtDetrR18,
        DFineN, DFineS, DFineM, DFineL, DFineX,
        DeimN, DeimS, DeimM, DeimL, DeimX,
        RtDetrV2R18, RtDetrV2R34, RtDetrV2R50, RtDetrV2R101,
        RtDetrV4S, RtDetrV4M, RtDetrV4L, RtDetrV4X,
        RfDetrNano, RfDetrSmall, RfDetrMedium, RfDetrLarge,
        RfDetrAtto, RfDetrFemto, RfDetrPico, RfDetrXLarge, RfDetr2XLarge,
        LwDetrTiny, LwDetrSmall, LwDetrMedium, LwDetrLarge, LwDetrXLarge
    ];

    /// <summary>所有支援的 RF-DETR-Seg 實例分割模型規格（供轉檔與後續分割模組整合）。</summary>
    public static IReadOnlyList<DetrWeightSpec> AllSegSpecs { get; } =
    [
        RfDetrSegNano, RfDetrSegSmall, RfDetrSegMedium, RfDetrSegLarge, RfDetrSegXLarge, RfDetrSeg2XLarge
    ];

    public static DetrWeightSpec? SpecFor(DetectionArchitecture architecture) => architecture switch
    {
        DetectionArchitecture.RtDetrR18 => RtDetrR18,
        DetectionArchitecture.DFineN => DFineN,
        DetectionArchitecture.DFineS => DFineS,
        DetectionArchitecture.DFineM => DFineM,
        DetectionArchitecture.DFineL => DFineL,
        DetectionArchitecture.DFineX => DFineX,
        DetectionArchitecture.DeimN => DeimN,
        DetectionArchitecture.DeimS => DeimS,
        DetectionArchitecture.DeimM => DeimM,
        DetectionArchitecture.DeimL => DeimL,
        DetectionArchitecture.DeimX => DeimX,
        DetectionArchitecture.RtDetrV2R18 => RtDetrV2R18,
        DetectionArchitecture.RtDetrV2R34 => RtDetrV2R34,
        DetectionArchitecture.RtDetrV2R50 => RtDetrV2R50,
        DetectionArchitecture.RtDetrV2R101 => RtDetrV2R101,
        DetectionArchitecture.RtDetrV4S => RtDetrV4S,
        DetectionArchitecture.RtDetrV4M => RtDetrV4M,
        DetectionArchitecture.RtDetrV4L => RtDetrV4L,
        DetectionArchitecture.RtDetrV4X => RtDetrV4X,
        DetectionArchitecture.RfDetrNano => RfDetrNano,
        DetectionArchitecture.RfDetrSmall => RfDetrSmall,
        DetectionArchitecture.RfDetrMedium => RfDetrMedium,
        DetectionArchitecture.RfDetrLarge => RfDetrLarge,
        DetectionArchitecture.RfDetrAtto => RfDetrAtto,
        DetectionArchitecture.RfDetrFemto => RfDetrFemto,
        DetectionArchitecture.RfDetrPico => RfDetrPico,
        DetectionArchitecture.RfDetrXLarge => RfDetrXLarge,
        DetectionArchitecture.RfDetr2XLarge => RfDetr2XLarge,
        DetectionArchitecture.LwDetrTiny => LwDetrTiny,
        DetectionArchitecture.LwDetrSmall => LwDetrSmall,
        DetectionArchitecture.LwDetrMedium => LwDetrMedium,
        DetectionArchitecture.LwDetrLarge => LwDetrLarge,
        DetectionArchitecture.LwDetrXLarge => LwDetrXLarge,
        _ => null
    };

    /// <summary>探測 RF-DETR-Seg 推論 TorchScript。分割變體目前只需 infer 檔即可推論。</summary>
    public static DetrWeightStatus ProbeSeg(string architecture, string? directory = null)
    {
        var spec = SpecFor(architecture);
        if (spec is null || !spec.IsSegmentation)
        {
            return new DetrWeightStatus
            {
                Ready = false,
                Directory = directory ?? DefaultDirectory(),
                Message = "目前架構不是 RF-DETR-Seg。"
            };
        }

        string dir = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory() : Path.GetFullPath(directory);
        Directory.CreateDirectory(dir);
        string official = Path.Combine(dir, spec.FileName);
        string trainTs = Path.Combine(dir, TrainTorchScriptFileName(spec.Architecture));
        string inferTs = Path.Combine(dir, InferTorchScriptFileName(spec.Architecture));
        string convertHint =
            $"請自行下載官方權重到：{dir}\n  {spec.FileName}\n  來源：{spec.Url}\n  授權：{spec.License}\n" +
            $"再用一次性腳本轉換：\n  python tools/convert_detr_torchscript.py --family {spec.Family} --variant {spec.Variant}\n" +
            $"轉換後應出現：{Path.GetFileName(inferTs)}";
        if (!File.Exists(inferTs))
        {
            return Fail(dir, spec, official, trainTs, inferTs,
                $"尚未找到 {spec.Architecture} 推論 TorchScript，已停用。\n{convertHint}");
        }
        return new DetrWeightStatus
        {
            Ready = true,
            Directory = dir,
            OfficialWeightsPath = File.Exists(official) ? official : null,
            TorchScriptPath = File.Exists(trainTs) ? trainTs : inferTs,
            InferTorchScriptPath = inferTs,
            Spec = spec,
            Message = $"{spec.Architecture}（授權：{spec.License}，輸入 {spec.DefaultInputSize}×{spec.DefaultInputSize}）推論 TorchScript 已就緒。目前可安裝預訓練權重做分割推論；以分割標註微調仍待補齊訓練圖與遮罩損失。"
        };
    }

    public static DetrWeightSpec? SpecFor(string? architecture)
    {
        if (string.IsNullOrWhiteSpace(architecture))
            return null;
        foreach (var s in AllDetectionSpecs)
        {
            if (string.Equals(s.Architecture, architecture, StringComparison.OrdinalIgnoreCase))
                return s;
        }
        foreach (var s in AllSegSpecs)
        {
            if (string.Equals(s.Architecture, architecture, StringComparison.OrdinalIgnoreCase))
                return s;
        }
        return null;
    }

    /// <summary>回傳此 DETR 模型的預設正方形輸入邊長（非 DETR 回傳 640）。</summary>
    public static int DefaultInputSizeFor(DetectionArchitecture architecture) =>
        SpecFor(architecture)?.DefaultInputSize ?? 640;

    /// <summary>外部 DETR 模型／venv 根目錄（預設 D:\Models\DETR，可用環境變數 VZ_DETR_EXTERNAL_ROOT 覆寫）。</summary>
    public static string ExternalModelsRoot()
    {
        var env = Environment.GetEnvironmentVariable(ExternalRootEnvVarName);
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env.Trim());
        return DefaultWindowsExternalRoot;
    }

    /// <summary>預設資料夾：%LOCALAPPDATA%\VzAiStudio\models\detr\。可用環境變數覆寫。</summary>
    public static string DefaultDirectory()
    {
        var env = Environment.GetEnvironmentVariable(EnvVarName);
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env.Trim());
        return Path.Combine(VzAiStudio.Runtime.StudioAppPaths.ModelsRoot(), "detr");
    }

    public static string TrainTorchScriptFileName(string architecture) =>
        $"{architecture}.train.torchscript.pt";

    public static string InferTorchScriptFileName(string architecture) =>
        $"{architecture}.infer.torchscript.pt";

    /// <summary>舊版依類別數與通道命名的產物已不再使用；保留此方法只為測試與提示舊檔。</summary>
    public static string TorchScriptFileName(string architecture, int numClasses, int channels) =>
        TrainTorchScriptFileName(architecture);

    public static DetrWeightStatus Probe(
        DetectionArchitecture architecture,
        int numClasses,
        int channels,
        string? directory = null)
    {
        var spec = SpecFor(architecture);
        bool explicitDir = !string.IsNullOrWhiteSpace(directory);
        string dir = explicitDir ? Path.GetFullPath(directory!) : DefaultDirectory();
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
        if (!File.Exists(official) && !explicitDir && !string.IsNullOrWhiteSpace(spec.ExternalFamilyFolder))
        {
            var extCandidate = Path.Combine(ExternalModelsRoot(), spec.ExternalFamilyFolder, "weights", spec.FileName);
            if (File.Exists(extCandidate))
                official = extCandidate;
        }

        string trainTs = Path.Combine(dir, TrainTorchScriptFileName(spec.Architecture));
        string inferTs = Path.Combine(dir, InferTorchScriptFileName(spec.Architecture));
        string licenseLine = string.IsNullOrWhiteSpace(spec.LicenseNotes)
            ? $"  授權：{spec.License}"
            : $"  授權：{spec.License}（{spec.LicenseNotes}）";
        string shaLine = string.IsNullOrWhiteSpace(spec.Sha256)
            ? "  SHA256：（未預先固定，請核對官方來源）"
            : $"  SHA256：{spec.Sha256}";
        string extWeightsHint = string.IsNullOrWhiteSpace(spec.ExternalFamilyFolder)
            ? dir
            : $"{dir} 或 {Path.Combine(ExternalModelsRoot(), spec.ExternalFamilyFolder, "weights")}";
        string convertHint =
            $"請自行下載官方權重到：{extWeightsHint}\n" +
            $"  {spec.FileName}\n  來源：{spec.Url}\n{licenseLine}\n{shaLine}\n" +
            $"再用一次性腳本轉換（產品執行時不呼叫 Python；不必依類別數或灰階重複轉檔）：\n" +
            $"  python tools/convert_detr_torchscript.py --family {spec.Family} --variant {spec.Variant}\n" +
            (spec.IsSegmentation
                ? $"轉換後應出現：{Path.GetFileName(inferTs)}"
                : $"轉換後應出現：{Path.GetFileName(trainTs)} 與 {Path.GetFileName(inferTs)}");

        if (!File.Exists(official) && !File.Exists(trainTs) && !File.Exists(inferTs))
        {
            return Fail(dir, spec, official, trainTs, inferTs,
                $"尚未找到 {spec.Architecture} 權重，已停用訓練／推理。\n{convertHint}");
        }

        if (File.Exists(official) && !string.IsNullOrWhiteSpace(spec.Sha256))
        {
            var hash = Sha256File(official);
            if (!string.Equals(hash, spec.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(dir, spec, official, trainTs, inferTs,
                    $"{spec.FileName} 的 SHA256 不符（實際 {hash}）。已拒絕載入，避免誤用非官方或遭竄改的權重。");
            }
        }

        if (spec.IsSegmentation)
        {
            if (!File.Exists(inferTs))
            {
                return Fail(dir, spec, official, trainTs, inferTs,
                    $"已找到官方權重，但尚未轉成 RF-DETR-Seg 推論用 TorchScript，已停用推論。\n{convertHint}");
            }
        }
        else if (!File.Exists(trainTs) || !File.Exists(inferTs))
        {
            return Fail(dir, spec, official, trainTs, inferTs,
                $"已找到官方權重，但尚未轉成訓練用與推論用 TorchScript，已停用訓練／推理。\n{convertHint}");
        }

        return new DetrWeightStatus
        {
            Ready = true,
            Directory = dir,
            OfficialWeightsPath = File.Exists(official) ? official : null,
            TorchScriptPath = trainTs,
            InferTorchScriptPath = inferTs,
            Spec = spec,
            Message = $"{spec.Architecture}（授權：{spec.License}，輸入 {spec.DefaultInputSize}×{spec.DefaultInputSize}）TorchScript 已就緒。訓練：{trainTs}；推論：{inferTs}。類別數與灰階在載入時處理。"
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

    private static DetrWeightSpec MakeDFine(string arch, string variant) => new()
    {
        Architecture = arch,
        Family = "dfine",
        Variant = variant,
        FileName = $"dfine_{variant}_coco.pth",
        Url = $"https://github.com/Peterande/storage/releases/download/dfinev1.0/dfine_{variant}_coco.pth",
        License = "Apache-2.0",
        Repo = "https://github.com/Peterande/D-FINE",
        DefaultInputSize = 640,
        ExternalFamilyFolder = "D-FINE",
        ExternalVenvRelativePath = "_shared_rtdetr_venv"
    };

    private static DetrWeightSpec MakeDeim(string arch, string variant, string url) => new()
    {
        Architecture = arch,
        Family = "deim",
        Variant = variant,
        FileName = $"deim_dfine_hgnetv2_{variant}_coco.pth",
        Url = url,
        License = "Apache-2.0",
        LicenseNotes = "DEIM v1 官方 COCO 權重（Google Drive，需 gdown 下載）；非 DEIMv2。",
        Repo = "https://github.com/ShihuaHuang95/DEIM",
        DefaultInputSize = 640,
        ExternalFamilyFolder = "DEIM",
        ExternalVenvRelativePath = "_shared_rtdetr_venv"
    };

    private static DetrWeightSpec MakeRtDetrV2(string arch, string variant, string fileName, string url) => new()
    {
        Architecture = arch,
        Family = "rtdetrv2",
        Variant = variant,
        FileName = fileName,
        Url = url,
        License = "Apache-2.0",
        Repo = "https://github.com/lyuwenyu/RT-DETR",
        DefaultInputSize = 640,
        ExternalFamilyFolder = "RT-DETRv2",
        ExternalVenvRelativePath = "_shared_rtdetr_venv"
    };

    private static DetrWeightSpec MakeRtDetrV4(string arch, string variant, string url) => new()
    {
        Architecture = arch,
        Family = "rtdetrv4",
        Variant = variant,
        FileName = $"rtv4_hgnetv2_{variant}_coco.pth",
        Url = url,
        License = "Apache-2.0（程式碼）／權重授權未明示",
        LicenseNotes = "程式碼 Apache-2.0；權重授權未明示且蒸餾訓練依賴自訂授權 DINOv3 教師模型，轉檔時會自動將 encoder pos_embed 註冊為 buffer 以避開 GPU 裝置錯配。",
        Repo = "https://github.com/RT-DETRs/RT-DETRv4",
        DefaultInputSize = 640,
        ExternalFamilyFolder = "RT-DETRv4",
        ExternalVenvRelativePath = "_shared_rtdetr_venv"
    };

    private static DetrWeightSpec MakeRfDetr(string arch, string variant, string fileName, string url, string license, string notes, int inputSize) => new()
    {
        Architecture = arch,
        Family = "rfdetr",
        Variant = variant,
        FileName = fileName,
        Url = url,
        License = license,
        LicenseNotes = notes,
        Repo = "https://github.com/roboflow/rf-detr",
        DefaultInputSize = inputSize,
        ExternalFamilyFolder = "RF-DETR",
        ExternalVenvRelativePath = @"RF-DETRenv"
    };

    private static DetrWeightSpec MakeRfDetrSeg(string arch, string variant, string fileName, string url, int inputSize) => new()
    {
        Architecture = arch,
        Family = "rfdetr-seg",
        Variant = variant,
        FileName = fileName,
        Url = url,
        License = "Apache-2.0",
        LicenseNotes = "實例分割模型（輸出 logits、boxes、masks）；推論走分割模組的實例遮罩路徑。",
        Repo = "https://github.com/roboflow/rf-detr",
        DefaultInputSize = inputSize,
        ExternalFamilyFolder = "RF-DETR",
        ExternalVenvRelativePath = @"RF-DETRenv",
        IsSegmentation = true
    };

    private static DetrWeightSpec MakeLwDetr(string arch, string variant, string fileName) => new()
    {
        Architecture = arch,
        Family = "lwdetr",
        Variant = variant,
        FileName = fileName,
        Url = $"https://huggingface.co/xbsu/LW-DETR/resolve/main/pretrain_weights/{fileName}",
        License = "Apache-2.0（程式碼）／Objects365 預訓練權重",
        LicenseNotes = "程式碼 Apache-2.0；公開權重經 Objects365 預訓練，對外散布前須確認資料集條款；轉檔走純 PyTorch deformable attention fallback，無須編譯 CUDA 擴充。",
        Repo = "https://github.com/Atten4Vis/LW-DETR",
        DefaultInputSize = 640,
        ExternalFamilyFolder = "LW-DETR",
        ExternalVenvRelativePath = @"LW-DETRenv"
    };

    private static DetrWeightStatus Fail(string dir, DetrWeightSpec spec, string official, string trainTs, string inferTs, string message) =>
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
