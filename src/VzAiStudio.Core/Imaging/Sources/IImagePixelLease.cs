namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>
/// 像素緩衝租約。訓練端只依賴此描述：指標、寬、高、stride、通道數（1 或 3）、像素格式。
/// 呼叫原生訓練期間不得釋放；Dispose 即歸還租約。之後整合記憶體快取時，改由快取核發同類租約。
/// </summary>
public interface IImagePixelLease : IDisposable
{
    /// <summary>像素起始指標。租約有效期間保證可讀。</summary>
    IntPtr Pointer { get; }

    int Width { get; }
    int Height { get; }

    /// <summary>一列位元組數，可大於 Width × Channels。</summary>
    int Stride { get; }

    /// <summary>1＝灰階，3＝彩色。</summary>
    int Channels { get; }

    ImagePixelFormat Format { get; }

    /// <summary>此租約是否仍有效。</summary>
    bool IsAlive { get; }
}
