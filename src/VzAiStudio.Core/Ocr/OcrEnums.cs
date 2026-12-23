namespace VzAiStudio.Core.Ocr;

public enum OcrTool
{
    FreeBox = 0,
    StandardBox = 1,
    QuickLabel = 2,
    Edit = 3,
    IgnoreBrush = 4,
    Select = 5,
    Pan = 6
}

public enum OcrPolarity
{
    WhiteBackgroundBlackText = 0,
    BlackBackgroundWhiteText = 1,
    None = 2
}

public enum OcrImageStatus
{
    Unlabeled = 0,
    Ok = 1,
    Ng = 2
}
