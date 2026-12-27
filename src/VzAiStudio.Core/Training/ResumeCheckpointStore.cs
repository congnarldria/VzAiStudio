using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.Training;

/// <summary>中斷續訓檢查點：權重、優化器與 resume-meta.json 往返。</summary>
public static class ResumeCheckpointStore
{
    public static bool CanResume(string nodeDir, string weightsFile, string optimizerFile)
    {
        return File.Exists(Path.Combine(nodeDir, weightsFile)) &&
               File.Exists(Path.Combine(nodeDir, optimizerFile)) &&
               File.Exists(Path.Combine(nodeDir, StudioFormat.ResumeMetaFileName));
    }

    public static ResumeMetaDocument Load(string nodeDir)
    {
        var path = Path.Combine(nodeDir, StudioFormat.ResumeMetaFileName);
        var doc = JsonFileStore.Read<ResumeMetaDocument>(path, "續訓中繼資料");
        doc.Curves ??= [];
        return doc;
    }

    public static void Save(string nodeDir, ResumeMetaDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Directory.CreateDirectory(nodeDir);
        document.Format = StudioFormat.ResumeFormatId;
        document.FormatVersion = StudioFormat.CurrentFormatVersion;
        document.Curves ??= [];
        JsonFileStore.Write(Path.Combine(nodeDir, StudioFormat.ResumeMetaFileName), document);
    }

    public static ResumeMetaDocument MergeCurves(ResumeMetaDocument previous, IReadOnlyList<TrainingCurvePoint> appended, int completed, int target)
    {
        var merged = new ResumeMetaDocument
        {
            NodeId = previous.NodeId,
            Module = previous.Module,
            CompletedEpochs = completed,
            TargetEpochs = target,
            Seed = previous.Seed,
            Device = previous.Device,
            DeviceMode = previous.DeviceMode,
            Architecture = previous.Architecture,
            WeightsFile = previous.WeightsFile,
            OptimizerFile = previous.OptimizerFile,
            EmaWeightsFile = previous.EmaWeightsFile,
            BestWeightsFile = previous.BestWeightsFile,
            EmaSteps = previous.EmaSteps,
            BestEpoch = previous.BestEpoch,
            BestValLoss = previous.BestValLoss,
            BestValDice = previous.BestValDice,
            BestWeightSource = previous.BestWeightSource,
            LossMode = previous.LossMode,
            TverskyAlpha = previous.TverskyAlpha,
            TverskyBeta = previous.TverskyBeta,
            UsePixelOhem = previous.UsePixelOhem,
            OhemTopKRatio = previous.OhemTopKRatio,
            Curves = previous.Curves.Concat(appended).ToList()
        };
        return merged;
    }
}
