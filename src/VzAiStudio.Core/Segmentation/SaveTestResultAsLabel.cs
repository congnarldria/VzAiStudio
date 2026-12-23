using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 保存測試結果為標注。無推理結果時誠實提示；有結果時真實寫回缺陷遮罩並支援 Undo。
/// </summary>
public static class SaveTestResultAsLabel
{
    public const string UnavailableMessage = "目前尚無測試結果可保存為標注。請先完成第 7 階段推理。";

    /// <summary>無參數入口：維持第 6 階段誠實狀態，供既有測試與無結果呼叫。</summary>
    public static SaveTestResultAsLabelResult Execute()
    {
        return new SaveTestResultAsLabelResult
        {
            Status = SaveTestResultStatus.NotAvailableUntilInference,
            Applied = false,
            Message = UnavailableMessage
        };
    }

    public static SaveTestResultAsLabelResult Execute(
        SegmentationTrainingService training,
        SegmentationService labels,
        OpenProjectState project,
        SegmentationAnnotationDocument document,
        string imageId,
        string viewId,
        MaskCanvas canvas,
        SegmentationEditorState? editor,
        SegmentationInferConfig infer)
    {
        ArgumentNullException.ThrowIfNull(training);
        ArgumentNullException.ThrowIfNull(labels);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(infer);

        if (!training.HasPrediction(project.RootPath, document.NodeId, imageId))
        {
            return new SaveTestResultAsLabelResult
            {
                Status = SaveTestResultStatus.NoInferenceResult,
                Applied = false,
                Message = "目前尚無測試結果可保存為標注。請先執行推理。"
            };
        }

        var applied = training.RecalcFromCache(project.RootPath, document.NodeId, imageId, infer);
        if (applied.Mask.Length != canvas.Defect.Length)
        {
            return new SaveTestResultAsLabelResult
            {
                Status = SaveTestResultStatus.NoInferenceResult,
                Applied = false,
                Message = "推理結果尺寸與目前標注畫布不符，已拒絕寫入。"
            };
        }

        if (editor is not null)
            editor.ApplyPredictionMask(applied.Mask);
        else
            Array.Copy(applied.Mask, canvas.Defect, canvas.Defect.Length);
        labels.SaveCanvas(project.RootPath, document, imageId, viewId, canvas);

        return new SaveTestResultAsLabelResult
        {
            Status = SaveTestResultStatus.Applied,
            Applied = true,
            Message = "已將測試結果寫回缺陷標注圖層。"
        };
    }
}
