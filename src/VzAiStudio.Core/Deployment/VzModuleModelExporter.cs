using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Deployment;

/// <summary>
/// 把專案內已訓練的八大原生模組權重封裝成產線 .vzmodel。
/// 無權重時誠實失敗，不產生假模型。
/// </summary>
public static class VzModuleModelExporter
{
    /// <summary>八大原生模組 TypeId。</summary>
    public static readonly string[] NativeModuleTypeIds =
    [
        "segment", "classify", "detection", "location",
        "unsuper-classify", "ocr", "assembly-check", "unsuper-segment"
    ];

    /// <summary>依節點類型匯出單一階段 .vzmodel。</summary>
    public static void ExportNode(OpenProjectState project, string nodeId, string destinationPath) =>
        ExportNode(project, nodeId, destinationPath, CancellationToken.None);

    /// <summary>匯出節點產線模型；<paramref name="cancellationToken"/> 會傳到封裝寫入的各段之間。</summary>
    /// <summary>回傳實際寫入的路徑；評估用匯出的檔名會加上「_僅評估」。</summary>
    public static string ExportNode(OpenProjectState project, string nodeId, string destinationPath, CancellationToken cancellationToken, bool allowEvaluationOnly = false)
    {
        ArgumentNullException.ThrowIfNull(project);
        var node = project.Flow.Nodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.OrdinalIgnoreCase))
            ?? throw new VzModelException($"找不到節點：{nodeId}");
        if (!NativeModuleTypeIds.Contains(node.TypeId, StringComparer.OrdinalIgnoreCase))
            throw new VzModelException($"節點「{node.DisplayName}」不是八大原生 AI 模組，無法匯出產線 .vzmodel。");

        var (kind, weightsName, backbone) = ResolveModule(node.TypeId);
        // backbone 稍後若 model-meta 有 architecture 會覆寫，讓 RT-DETR／D-FINE 匯出後仍走 TorchScript。
        string nodeDir = Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, node.Id);
        string weightsPath = BestCheckpointStore.ResolveInferWeights(nodeDir, weightsName);
        if (!File.Exists(weightsPath) || new FileInfo(weightsPath).Length <= 0)
            throw new VzModelException($"節點「{node.DisplayName}」尚未訓練或找不到權重檔 {weightsName}，已拒絕匯出假模型。");

        int channels = 3;
        int inputW = 256, inputH = 256;
        var provenance = ExternalData.TrainingProvenanceStore.ForExport(project, nodeDir, node.Id);
        if (!ExternalData.TrainingProvenanceStore.AuthorizeExport(provenance, allowEvaluationOnly)) throw new VzModelException(ExternalData.TrainingProvenanceStore.BlockMessage(provenance));
        var metaPath = Path.Combine(nodeDir, StudioFormat.ModelMetaFileName);
        if (File.Exists(metaPath))
        {
            try
            {
                using var meta = System.Text.Json.JsonDocument.Parse(File.ReadAllText(metaPath));
                var root = meta.RootElement;
                if (root.TryGetProperty("channelMode", out var cm) && DetectionTrainingService.IsGrayChannel(cm.GetString()))
                    channels = 1;
                if (root.TryGetProperty("inputWidth", out var iw) && iw.TryGetInt32(out var iwVal) && iwVal > 0)
                    inputW = iwVal;
                if (root.TryGetProperty("inputHeight", out var ih) && ih.TryGetInt32(out var ihVal) && ihVal > 0)
                    inputH = ihVal;
                if (root.TryGetProperty("architecture", out var archEl) && archEl.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    var archName = archEl.GetString();
                    if (!string.IsNullOrWhiteSpace(archName))
                        backbone = archName;
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // meta 損壞時沿用預設，不偽造訓練結果。
            }
        }

        string weightsFile = Path.GetFileName(weightsPath).Replace(ExternalData.DataLicense.EvaluationOnlyLabel, ExternalData.DataLicense.EvaluationOnlyAscii);
        var request = new VzModelExportRequest
        {
            AllowEvaluationOnly = allowEvaluationOnly,
            Manifest = new VzModelManifest
            {
                TrainingData = provenance,
                Backbone = backbone,
                InputChannels = channels,
                TrainInputWidth = inputW,
                TrainInputHeight = inputH,
                ClassCount = 2,
                Classes = [new VzModelClassSpec { Id = 1, Name = "NG" }],
                Stages =
                [
                    new VzPipelineStageSpec
                    {
                        Id = node.Id,
                        Kind = kind,
                        Name = node.DisplayName,
                        WeightsFile = weightsFile,
                        Backbone = backbone,
                        InputChannels = channels
                    }
                ]
            },
            RuntimeConfig = new VzModelRuntimeConfig
            {
                DeviceMode = VzDeviceMode.Auto,
                InputWidth = inputW,
                InputHeight = inputH,
                EnableRotationDeskew = false,
                // 版本 1 預設維持類別機率門檻；若流程節點或推理參數指定了判定方式則寫入。
                LabelDecisionMode = ResolveV1LabelMode(project, node),
                KeepRawNativeJson = true
            },
            Weights = BuildWeights(weightsFile, weightsPath)
        };

        if (provenance.EvaluationOnly) destinationPath = ExternalData.DataLicense.MarkFileName(destinationPath);
        VzModelPackager.Export(request, destinationPath, cancellationToken);
        return destinationPath;
    }

    private static Dictionary<string, byte[]> BuildWeights(string weightsFile, string weightsPath)
    {
        var weights = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            [weightsFile] = File.ReadAllBytes(weightsPath)
        };
        var dir = Path.GetDirectoryName(weightsPath);
        if (string.IsNullOrWhiteSpace(dir))
            return weights;
        foreach (var name in new[] { "model.vzseg.cpu.pt", "model.vzseg.cpu.json" })
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path))
                weights[name] = File.ReadAllBytes(path);
        }
        return weights;
    }

    /// <summary>對應模組種類、權重檔名與骨幹名稱。</summary>
    public static (VzPipelineStageKind Kind, string WeightsFile, string Backbone) ResolveModule(string typeId) => typeId switch
    {
        "segment" => (VzPipelineStageKind.Segmentation, StudioFormat.ModelWeightsFileName, "StandardUNet"),
        "classify" => (VzPipelineStageKind.Classification, StudioFormat.ClassificationWeightsFileName, "Fast"),
        "detection" => (VzPipelineStageKind.Detection, StudioFormat.DetectionWeightsFileName, "Simple"),
        "location" => (VzPipelineStageKind.Location, StudioFormat.LocationWeightsFileName, "Fast"),
        "unsuper-classify" => (VzPipelineStageKind.UnsupervisedAnomaly, StudioFormat.UnsuperClsWeightsFileName, "Autoencoder"),
        "ocr" => (VzPipelineStageKind.Ocr, StudioFormat.OcrWeightsFileName, "OcrNet"),
        "assembly-check" => (VzPipelineStageKind.AssemblyCheck, StudioFormat.LocationWeightsFileName, "Fast"),
        "unsuper-segment" => (VzPipelineStageKind.UnsupervisedSegmentation, StudioFormat.UnsuperSegWeightsFileName, "Simple"),
        _ => throw new VzModelException($"不支援的模組類型：{typeId}")
    };

    /// <summary>版本 1 匯出時決定分割判定方式。未指定時維持類別機率門檻。</summary>
    private static VzAiStudio.Runtime.VzLabelDecisionMode ResolveV1LabelMode(OpenProjectState project, FlowNodeRecord node)
    {
        if (node.LabelDecisionMode == SegmentationLabelDecisionMode.ArgMax)
            return VzAiStudio.Runtime.VzLabelDecisionMode.ArgMax;
        if (node.LabelDecisionMode == SegmentationLabelDecisionMode.ClassProbabilityThreshold)
            return VzAiStudio.Runtime.VzLabelDecisionMode.ClassProbabilityThreshold;
        if (string.Equals(node.TypeId, "segment", StringComparison.OrdinalIgnoreCase))
        {
            var infer = new SegmentationTrainingService().LoadThresholdsOrDefault(project.RootPath, node.Id);
            if (infer.LabelDecisionMode == SegmentationLabelDecisionMode.ArgMax)
                return VzAiStudio.Runtime.VzLabelDecisionMode.ArgMax;
        }
        return VzAiStudio.Runtime.VzLabelDecisionMode.ClassProbabilityThreshold;
    }
}
