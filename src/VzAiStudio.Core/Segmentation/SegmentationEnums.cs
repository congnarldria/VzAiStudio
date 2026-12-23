namespace VzAiStudio.Core.Segmentation;

/// <summary>分割模組的獨立遮罩圖層。</summary>
public enum AnnotationLayerType
{
    /// <summary>缺陷類別遮罩，像素值為類別 ID。</summary>
    Defect = 0,

    /// <summary>重點學習區（Hard Example / Focus）。</summary>
    FocusLearning = 1,

    /// <summary>不學習區（Ignore / Do-Not-Learn）。</summary>
    Ignore = 2
}

/// <summary>畫筆形狀。</summary>
public enum BrushShape
{
    Circle = 0,
    Square = 1
}

/// <summary>橡皮擦形狀。</summary>
public enum EraserShape
{
    Circle = 0,
    Square = 1,
    Line = 2
}

/// <summary>形態學結構元素。</summary>
public enum StructuringElementShape
{
    Circle = 0,
    Square = 1
}

/// <summary>智能標注筆劃種類。</summary>
public enum SmartStrokeKind
{
    /// <summary>增加工具筆：前景。</summary>
    Foreground = 0,

    /// <summary>刪除工具筆：背景。</summary>
    Background = 1
}

/// <summary>標注管理列表的顯示範圍。</summary>
public enum AnnotationListScope
{
    CurrentImage = 0,
    CurrentFilteredList = 1,
    AllImages = 2
}

/// <summary>分割模組內單張影像的標注狀態。</summary>
public enum SegmentationImageStatus
{
    Unlabeled = 0,
    Ok = 1,
    Ng = 2
}

/// <summary>標注篩選用的集合條件。</summary>
public enum AnnotationCollectionKind
{
    Any = 0,
    Ok = 1,
    Ng = 2,
    Unlabeled = 3,
    FocusLearning = 4,
    Ignore = 5
}

/// <summary>保存測試結果為標注的狀態。</summary>
public enum SaveTestResultStatus
{
    NotAvailableUntilInference = 0,
    NoInferenceResult = 1,
    Applied = 2
}
