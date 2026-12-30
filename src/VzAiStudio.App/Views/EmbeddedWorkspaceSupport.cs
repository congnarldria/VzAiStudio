using System.Windows;

namespace VzAiStudio.App.Views;

// 這些工作區原本是獨立視窗，現在改為 UserControl，內嵌在主視窗流程列下方。
// OwnerWindow() 取得承載它們的主視窗，讓提示對話框仍以主視窗為擁有者。

public partial class DetectionWindow
{
    /// <summary>使用者在標注工作區按「訓練／測試／評估」時觸發，由主視窗在同一位置內嵌顯示訓練畫面。</summary>
    public event Action? RequestOpenTrainingView;

    /// <summary>內嵌工作區要求關閉時觸發（例如訓練畫面的「回到標注」）。</summary>
    public event Action? RequestCloseView;

    private Window? OwnerWindow() => Window.GetWindow(this);
}

public partial class ClassificationWindow
{
    /// <summary>使用者在標注工作區按「訓練／測試／評估」時觸發，由主視窗在同一位置內嵌顯示訓練畫面。</summary>
    public event Action? RequestOpenTrainingView;

    /// <summary>內嵌工作區要求關閉時觸發（例如訓練畫面的「回到標注」）。</summary>
    public event Action? RequestCloseView;

    private Window? OwnerWindow() => Window.GetWindow(this);
}

public partial class LocationWindow
{
    /// <summary>使用者在標注工作區按「訓練／測試／評估」時觸發，由主視窗在同一位置內嵌顯示訓練畫面。</summary>
    public event Action? RequestOpenTrainingView;

    /// <summary>內嵌工作區要求關閉時觸發（例如訓練畫面的「回到標注」）。</summary>
    public event Action? RequestCloseView;

    private Window? OwnerWindow() => Window.GetWindow(this);
}

public partial class OcrWindow
{
    /// <summary>使用者在標注工作區按「訓練／測試／評估」時觸發，由主視窗在同一位置內嵌顯示訓練畫面。</summary>
    public event Action? RequestOpenTrainingView;

    /// <summary>內嵌工作區要求關閉時觸發（例如訓練畫面的「回到標注」）。</summary>
    public event Action? RequestCloseView;

    private Window? OwnerWindow() => Window.GetWindow(this);
}

public partial class VlmDetectionWindow
{
    /// <summary>內嵌工作區要求關閉時觸發（例如訓練畫面的「回到標注」）。</summary>
    public event Action? RequestCloseView;

    private Window? OwnerWindow() => Window.GetWindow(this);
}

public partial class VisionToolWorkbenchWindow
{
    /// <summary>內嵌工作區要求關閉時觸發（例如訓練畫面的「回到標注」）。</summary>
    public event Action? RequestCloseView;

    private Window? OwnerWindow() => Window.GetWindow(this);
}

public partial class AnomalyWorkbenchWindow
{
    /// <summary>內嵌工作區要求關閉時觸發（例如訓練畫面的「回到標注」）。</summary>
    public event Action? RequestCloseView;

    private Window? OwnerWindow() => Window.GetWindow(this);
}

public partial class GeometricMatchWindow
{
    /// <summary>內嵌工作區要求關閉時觸發（例如訓練畫面的「回到標注」）。</summary>
    public event Action? RequestCloseView;

    private Window? OwnerWindow() => Window.GetWindow(this);
}

public partial class ElAssemblyWindow
{
    /// <summary>內嵌工作區要求關閉時觸發（例如訓練畫面的「回到標注」）。</summary>
    public event Action? RequestCloseView;

    private Window? OwnerWindow() => Window.GetWindow(this);
}

public partial class ElOcrWindow
{
    /// <summary>內嵌工作區要求關閉時觸發（例如訓練畫面的「回到標注」）。</summary>
    public event Action? RequestCloseView;

    private Window? OwnerWindow() => Window.GetWindow(this);
}

public partial class DetectionTrainingWindow
{
    /// <summary>內嵌工作區要求關閉時觸發（例如訓練畫面的「回到標注」）。</summary>
    public event Action? RequestCloseView;

    private Window? OwnerWindow() => Window.GetWindow(this);
}

public partial class ClassificationTrainingWindow
{
    /// <summary>內嵌工作區要求關閉時觸發（例如訓練畫面的「回到標注」）。</summary>
    public event Action? RequestCloseView;

    private Window? OwnerWindow() => Window.GetWindow(this);
}

public partial class LocationTrainingWindow
{
    /// <summary>內嵌工作區要求關閉時觸發（例如訓練畫面的「回到標注」）。</summary>
    public event Action? RequestCloseView;

    private Window? OwnerWindow() => Window.GetWindow(this);
}

public partial class OcrTrainingWindow
{
    /// <summary>內嵌工作區要求關閉時觸發（例如訓練畫面的「回到標注」）。</summary>
    public event Action? RequestCloseView;

    private Window? OwnerWindow() => Window.GetWindow(this);
}
