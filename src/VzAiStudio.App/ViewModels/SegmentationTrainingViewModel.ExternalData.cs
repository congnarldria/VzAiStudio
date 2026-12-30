using System.Windows.Input;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.ExternalData;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.ViewModels;

/// <summary>分割訓練畫面中與公開資料、預訓練和授權有關的部分。</summary>
public sealed partial class SegmentationTrainingViewModel
{
    private string _provenanceText = "";
    private bool _isEvaluationOnly;
    private ICommand? _openExternalData;

    public event Action? RequestOpenExternalData;
    public ICommand OpenExternalDataCommand => _openExternalData ??= new RelayCommand(() => RequestOpenExternalData?.Invoke(), () => !_busy);
    public string ProvenanceText { get => _provenanceText; private set => SetProperty(ref _provenanceText, value); }
    public bool IsEvaluationOnly { get => _isEvaluationOnly; private set => SetProperty(ref _isEvaluationOnly, value); }
    public bool HasProvenanceText => _provenanceText.Length > 0;

    private void RefreshProvenance()
    {
        var project = _session.ActiveProject;
        if (project is null) return;
        var wasDirty = ParametersDirty;
        try
        {
            var dir = SegmentationTrainingService.NodeDir(project.RootPath, _nodeId);
            var look = new ExternalSourceLookup(project);
            int ext = _split.TrainImageIds.Count(i => look.Find(i) is not null);
            var text = ext > 0 && ext < _split.TrainImageIds.Count ? $"訓練集含 {ext} 張公開資料：{look.Registry.MixFor(_nodeId).Describe()}。\n" : "";
            var prov = TrainingProvenanceStore.TryLoad(dir);
            IsEvaluationOnly = prov?.EvaluationOnly == true;
            if (prov is not null) text += TrainingProvenanceStore.Describe(prov);
            ProvenanceText = text.Trim();
        }
        catch (Exception ex) { ProvenanceText = "無法讀取訓練資料來源：" + ex.Message; }
        OnPropertyChanged(nameof(HasProvenanceText));
        ParametersDirty = wasDirty;
    }

    private string ProvenanceSuffix(OpenProjectState project)
    {
        try
        {
            var p = TrainingProvenanceStore.TryLoad(SegmentationTrainingService.NodeDir(project.RootPath, _nodeId));
            if (p is null) return "";
            return (p.EvaluationOnly ? "【僅評估】含受限資料，不得商用。" : "") + (string.IsNullOrEmpty(p.MixSummary) ? "" : $"（{p.MixSummary}）");
        }
        catch (StudioException) { return ""; }
    }

    private string SplitProvenanceHint(OpenProjectState project)
    {
        try
        {
            var look = new ExternalSourceLookup(project);
            int ext = _split.TestImageIds.Count(i => look.Find(i) is not null);
            return ext > 0 && _split.TrainImageIds.Concat(_split.TestImageIds).Any(i => look.Find(i) is null)
                ? $"注意：測試集含 {ext} 張公開資料。只評估自家影像時，可到「公開資料」頁把公開影像移回訓練集。" : "";
        }
        catch (StudioException) { return ""; }
    }

    /// <summary>本程式存出的預訓練模型，自動對齊網路結構。</summary>
    private string AdoptPretrained(string path)
    {
        try
        {
            var msg = "";
            if (PretrainedModelPublisher.TryReadMeta(path) is { } meta)
            {
                PretrainedModelPublisher.ApplyStructure(meta, _train);
                OnPropertyChanged(string.Empty);
                NotifyModelUiChanged();
                var target = new ModelMetaDocument
                {
                    Architecture = _train.Architecture.ToString(),
                    Backbone = SegmentationBackboneHelper.ToWireName(_train.Backbone),
                    WidthMultiplier = _train.WidthMultiplier,
                    ChannelMode = _train.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color",
                    NumClasses = Math.Max(2, meta.NumClasses)
                };
                var block = PretrainedModelPublisher.CheckCompatibility(path, target);
                var partial = PretrainedModelPublisher.DescribePartialLoad(path, new ModelMetaDocument
                {
                    Architecture = _train.Architecture.ToString(),
                    ChannelMode = _train.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color",
                    NumClasses = Math.Max(2, _labels.Palette.Classes.Count + 1)
                });
                msg = block.Count > 0
                    ? "母模型架構與目前設定不同，訓練前會再檢查：\n" + string.Join("\n", block)
                    : $"已套用母模型骨幹（{meta.Architecture}／{meta.Backbone}）。";
                if (!string.IsNullOrWhiteSpace(partial))
                {
                    msg += "\n" + partial;
                    _session.Logs.Info("分割微調：" + partial);
                    RequestNotice?.Invoke("母模型結構不完全相同", partial);
                }
            }
            if (TrainingProvenanceStore.LoadForWeights(path) is { EvaluationOnly: true } p)
            {
                msg = "【僅評估】" + msg;
                RequestNotice?.Invoke("僅評估權重", p.RestrictionNote + "\n\n用它微調出來的模型同樣只能評估，本工程須先在「公開資料」頁開啟評估／實驗模式。");
            }
            return msg;
        }
        catch (Exception ex) { return "無法讀取權重來源：" + ex.Message; }
    }
}
