using System.Net;

namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>
/// 以 HttpClient 下載雲端影像。具逾時、重試與取消。原生 DLL 不碰網路。
/// 預先簽名網址過期（403）時回傳繁中警告，不崩潰。
/// </summary>
public sealed class HttpImageDownloader
{
    public const string ExpiredMessage = "⚠ 雲端影像網址已過期或無權限（HTTP 403）。請重新產生預先簽名網址後再試。";

    private readonly HttpClient _http;
    private readonly int _retryCount;

    public HttpImageDownloader(HttpClient? http = null, TimeSpan? timeout = null, int retryCount = 3)
    {
        _http = http ?? new HttpClient();
        _http.Timeout = timeout ?? TimeSpan.FromSeconds(30);
        _retryCount = Math.Clamp(retryCount, 1, 8);
    }

    public async Task<byte[]> DownloadAsync(string url, CancellationToken cancellationToken = default)
    {
        Exception? last = null;
        for (int attempt = 1; attempt <= _retryCount; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Forbidden)
                    throw new ImageSourceException(ExpiredMessage, isExpiredUrl: true);
                if (!response.IsSuccessStatusCode)
                    throw new ImageSourceException($"⚠ 下載雲端影像失敗（HTTP {(int)response.StatusCode}）：{url}");

                return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ImageSourceException)
            {
                throw;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                last = new ImageSourceException("⚠ 下載雲端影像逾時：" + url);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = new ImageSourceException("⚠ 下載雲端影像失敗：" + ex.Message, ex);
            }

            if (attempt < _retryCount)
                await Task.Delay(200 * attempt, cancellationToken).ConfigureAwait(false);
        }

        throw last ?? new ImageSourceException("⚠ 下載雲端影像失敗：" + url);
    }

    public byte[] Download(string url, CancellationToken cancellationToken = default) =>
        DownloadAsync(url, cancellationToken).GetAwaiter().GetResult();
}

/// <summary>影像來源讀取失敗。訊息以 ⚠ 開頭時表示警告。</summary>
public sealed class ImageSourceException : Exception
{
    public ImageSourceException(string message, Exception? inner = null, bool isExpiredUrl = false)
        : base(message, inner)
    {
        IsExpiredUrl = isExpiredUrl;
    }

    public bool IsExpiredUrl { get; }
}
