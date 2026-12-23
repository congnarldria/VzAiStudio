using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Viewing;

/// <summary>
/// 視圖過濾：勾選＝保留視圖。尚未推理的 Unknown 影像視為可保留的來源圖。
/// </summary>
public static class ViewFilterEngine
{
    public static bool ShouldKeep(ViewFilterSource source, ViewFilterSettings settings)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(settings);

        if (source.Judgment == JudgmentStatus.Unknown)
            return true;

        if (source.Judgment == JudgmentStatus.Ok)
            return settings.KeepOk;

        if (source.Judgment == JudgmentStatus.Ng)
        {
            if (settings.KeepAllNg)
                return true;
            var keep = new HashSet<string>(settings.KeepNgClassIds ?? [], StringComparer.OrdinalIgnoreCase);
            return (source.NgClassIds ?? []).Any(id => keep.Contains(id));
        }

        return true;
    }

    public static IReadOnlyList<string> FilterImageIds(
        IEnumerable<ViewFilterSource> sources,
        ViewFilterSettings settings)
    {
        return sources.Where(s => ShouldKeep(s, settings)).Select(s => s.ImageId).ToList();
    }
}
