namespace VzAiStudio.Core.DefectSynth;

/// <summary>挑圖狀態：保留、剔除、上一張、下一張。只有保留的樣本會進入匯入／匯出。</summary>
public sealed class DefectSynthReviewStore
{
    public DefectSynthSessionDocument Session { get; }

    public DefectSynthReviewStore(DefectSynthSessionDocument session)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        Session.Samples ??= [];
    }

    public int Count => Session.Samples.Count;

    public DefectSynthSample? this[int index] =>
        index >= 0 && index < Session.Samples.Count ? Session.Samples[index] : null;

    public IReadOnlyList<DefectSynthSample> Kept =>
        Session.Samples.Where(s => s.Decision == DefectSynthReviewDecision.Kept).ToList();

    public void Keep(int index) => Set(index, DefectSynthReviewDecision.Kept);

    public void Reject(int index) => Set(index, DefectSynthReviewDecision.Rejected);

    public void Reset(int index) => Set(index, DefectSynthReviewDecision.Pending);

    public void Persist() => DefectSynthPipeline.SaveSession(Session);

    private void Set(int index, DefectSynthReviewDecision decision)
    {
        if (index < 0 || index >= Session.Samples.Count)
            throw new ArgumentOutOfRangeException(nameof(index));
        Session.Samples[index].Decision = decision;
    }
}
