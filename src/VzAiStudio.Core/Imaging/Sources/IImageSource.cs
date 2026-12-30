namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>
/// 來源位址層。訓練端只依賴此介面取得像素租約，不直接讀圖庫快取實作。
/// 本分支提供從檔案／https 讀取的簡單實作；之後整合時改接記憶體影像快取。
/// </summary>
public interface IImageSource
{
    /// <summary>專案保存的原始位址（本機、UNC、https 或掛載磁碟）。</summary>
    string Address { get; }

    ImageAddressKind Kind { get; }

    /// <summary>開啟像素租約。呼叫端必須 Dispose。失敗時丟出含繁中說明的例外，不崩潰。</summary>
    IImagePixelLease OpenPixels(CancellationToken cancellationToken = default);
}
