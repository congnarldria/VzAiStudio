using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.AssemblyCheck;

/// <summary>
/// 裝配檢查推論後的布局判定。
/// 點位來自真實定位／裝配模型輸出，再以布局模板做多區多類計數；全部符合才 OK。
/// </summary>
public static class AssemblyInferenceJudge
{
    /// <summary>以節點布局模板判定推論點位。</summary>
    public static LayoutCheckResult Judge(StudioSession session, OpenProjectState project, string nodeId, IReadOnlyList<LocationPoint> points)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        var doc = session.Assemblies.LoadOrCreate(project, nodeId);
        return Judge(doc, points);
    }

    /// <summary>以已載入的裝配文件判定推論點位。</summary>
    public static LayoutCheckResult Judge(AssemblyAnnotationDocument document, IReadOnlyList<LocationPoint> points)
    {
        ArgumentNullException.ThrowIfNull(document);
        points ??= [];
        if (document.Layouts is null || document.Layouts.Count == 0)
        {
            return new LayoutCheckResult
            {
                Ok = points.Count > 0,
                Summary = points.Count > 0
                    ? "尚未設定布局模板，僅依是否偵測到點位判定。"
                    : "尚未設定布局模板，且沒有偵測到點位。"
            };
        }

        LayoutCheckResult? last = null;
        foreach (var layout in document.Layouts)
        {
            last = LayoutTemplateEngine.Check(layout, points);
            if (!last.Ok)
                return last;
        }

        return last ?? new LayoutCheckResult { Ok = true, Summary = "True（OK）：全部布局區數量符合。" };
    }
}
