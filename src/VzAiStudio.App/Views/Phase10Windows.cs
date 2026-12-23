using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>非監督分割工作視窗。</summary>
public sealed class UnsupervisedSegWindow : AnomalyWorkbenchWindow
{
    public UnsupervisedSegWindow(StudioSession session, string nodeId)
        : base(session, nodeId, "unsuper-segment") { }
}

/// <summary>非監督分類工作視窗。</summary>
public sealed class UnsupervisedClsWindow : AnomalyWorkbenchWindow
{
    public UnsupervisedClsWindow(StudioSession session, string nodeId)
        : base(session, nodeId, "unsuper-classify") { }
}

/// <summary>EL 非監督分割工作視窗。</summary>
public sealed class ElUnsupervisedSegWindow : AnomalyWorkbenchWindow
{
    public ElUnsupervisedSegWindow(StudioSession session, string nodeId)
        : base(session, nodeId, "el-unsuper-segment") { }
}

/// <summary>EL 分類工作視窗。</summary>
public sealed class ElClassifyWindow : AnomalyWorkbenchWindow
{
    public ElClassifyWindow(StudioSession session, string nodeId)
        : base(session, nodeId, "el-classify") { }
}

/// <summary>EL 非監督分類工作視窗。</summary>
public sealed class ElUnsupervisedClsWindow : AnomalyWorkbenchWindow
{
    public ElUnsupervisedClsWindow(StudioSession session, string nodeId)
        : base(session, nodeId, "el-unsuper-classify") { }
}

/// <summary>EL 異常分類工作視窗。</summary>
public sealed class ElAnomalyClsWindow : AnomalyWorkbenchWindow
{
    public ElAnomalyClsWindow(StudioSession session, string nodeId)
        : base(session, nodeId, "el-anomaly-classify") { }
}
