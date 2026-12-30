namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>
/// 訓練端像素格式。只描述緩衝區本身，不改來源檔。
/// Gray8 為單通道；Bgr24／Rgb24 為三通道。通道數只能是 1 或 3。
/// </summary>
public enum ImagePixelFormat
{
    Gray8 = 1,
    Bgr24 = 3,
    Rgb24 = 4
}

/// <summary>影像位址種類。雲端掛成磁碟代號時視為本機路徑。</summary>
public enum ImageAddressKind
{
    LocalPath = 0,
    Unc = 1,
    Https = 2,
    MountedDrive = 3
}
