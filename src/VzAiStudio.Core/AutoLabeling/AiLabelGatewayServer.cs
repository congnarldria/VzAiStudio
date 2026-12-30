using VzAiStudio.Core.IO;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.AutoLabeling;

/// <summary>
/// /api/health 回應資料。
/// </summary>
public sealed class AiGatewayHealthResponse
{
    public bool Ok { get; set; }
    public string Role { get; set; } = "server";
    public string MachineName { get; set; } = "";
    public string DisplayAddress { get; set; } = "";
    public int Port { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public string HardwareSummary { get; set; } = "";
    public int QueuedOrActiveRequests { get; set; }
}

/// <summary>
/// /api/prelabel 請求資料（圖片僅在記憶體解碼與推論，算完立即釋放，絕不寫入主機硬碟）。
/// </summary>
public sealed class AiGatewayPreLabelRequest
{
    public string ProviderId { get; set; } = AutoLabelProviderCatalog.LocalEdgeFeatureMaskId;
    public int Width { get; set; }
    public int Height { get; set; }
    public int Channels { get; set; } = 3;
    public string RgbBase64 { get; set; } = "";
}

/// <summary>
/// /api/prelabel 回應資料。
/// </summary>
public sealed class AiGatewayPreLabelResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int ForegroundPixels { get; set; }
    public double ConfidenceScore { get; set; }
    public string MaskGzipBase64 { get; set; } = "";

    [System.Text.Json.Serialization.JsonIgnore]
    public byte[]? Mask { get; set; }
}

/// <summary>
/// 輕量內網 AI 標註統一閘道 Server（純 .NET HttpListener，零外部相依）。
/// - 啟動前強制經過 AiGatewayHardwareGuard 檢查；硬體不足絕不啟動、不崩潰，並寫入繁體中文 Log。
/// - 提供 /api/health、/api/providers、/api/prelabel 三個端點。
/// - 內建 SemaphoreSlim 請求排隊鎖，避免多台產線機台併發推論爆顯存／爆記憶體。
/// - 圖片全程僅於記憶體運算，算完即釋放，不留存於 Server 硬碟。
/// </summary>
public sealed class AiLabelGatewayServer : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    }.WithFiniteNumbers();

    private readonly AiGatewayHardwareGuard _hardwareGuard;
    private readonly SemaphoreSlim _inferenceQueueLock = new(1, 1);
    private readonly object _stateGate = new();
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _activeRequests;
    private DateTimeOffset _startedAt;
    private bool _disposed;

    public AiLabelGatewayServer(AiGatewayHardwareGuard? hardwareGuard = null)
    {
        _hardwareGuard = hardwareGuard ?? new AiGatewayHardwareGuard();
    }

    public AiGatewayHardwareGuard HardwareGuard => _hardwareGuard;
    public AiGatewayRuntimeRole Role { get; private set; } = AiGatewayRuntimeRole.LocalOnly;
    public bool IsRunning => Role == AiGatewayRuntimeRole.ServerRunning;
    public int ListeningPort { get; private set; }
    public string DisplayAddress { get; private set; } = "";
    public string StatusDetail { get; private set; } = "尚未啟動內網 AI 標註主機。";

    /// <summary>
    /// 嘗試啟動內網 Server。硬體不足或佔埠時安全回傳 false，絕不拋出未處理例外。
    /// </summary>
    public bool Start(
        AiGatewaySettingsDocument settings,
        HardwareSnapshot? overrideSnapshot = null,
        string? hardwareLogPath = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Clamp();

        lock (_stateGate)
        {
            if (IsRunning)
                return true;

            var snapshot = overrideSnapshot ?? AiGatewayHardwareGuard.CollectSystemSnapshot();
            var check = _hardwareGuard.EvaluateAndLog(snapshot, settings, hardwareLogPath);
            if (!check.CanStart)
            {
                Role = AiGatewayRuntimeRole.LocalOnlyBlockedByHardware;
                StatusDetail = check.Reason;
                DisplayAddress = "";
                ListeningPort = 0;
                return false;
            }

            var prefixes = BuildPrefixes(settings.ServerBindHost, settings.ServerPort);
            HttpListener? started = null;
            string boundPrefix = "";
            string? lastErr = null;

            foreach (var prefix in prefixes)
            {
                var candidate = new HttpListener();
                try
                {
                    candidate.Prefixes.Add(prefix);
                    candidate.Start();
                    started = candidate;
                    boundPrefix = prefix;
                    break;
                }
                catch (Exception ex)
                {
                    lastErr = ex.Message;
                    try { candidate.Close(); } catch { }
                }
            }

            if (started is null)
            {
                Role = AiGatewayRuntimeRole.LocalOnly;
                StatusDetail = $"無法在埠號 {settings.ServerPort} 啟動內網 AI 標註主機：{lastErr ?? "權限不足或埠號已被佔用"}";
                _hardwareGuard.AppendLog(StatusDetail, hardwareLogPath);
                return false;
            }

            _listener = started;
            _cts = new CancellationTokenSource();
            _startedAt = DateTimeOffset.Now;
            ListeningPort = settings.ServerPort;
            string lanIp = string.Equals(settings.ServerBindHost, "127.0.0.1", StringComparison.Ordinal) ||
                           boundPrefix.Contains("127.0.0.1", StringComparison.Ordinal)
                ? "127.0.0.1"
                : ResolveLocalLanIpv4();
            DisplayAddress = $"{lanIp}:{ListeningPort}";
            Role = AiGatewayRuntimeRole.ServerRunning;
            StatusDetail = boundPrefix.Contains("127.0.0.1", StringComparison.Ordinal) && settings.ServerBindHost == "0.0.0.0"
                ? $"內網主機已啟動（本機回環 {DisplayAddress}；若需跨機連線請以系統管理員註冊 HTTP URLACL）。{check.Reason}"
                : $"內網 AI 標註主機執行中（{DisplayAddress}）。{check.Reason}";
            _hardwareGuard.AppendLog(StatusDetail, hardwareLogPath);

            var token = _cts.Token;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(started, token), token);
            return true;
        }
    }

    public void Stop()
    {
        HttpListener? listener;
        CancellationTokenSource? cts;
        lock (_stateGate)
        {
            listener = _listener;
            cts = _cts;
            _listener = null;
            _cts = null;
            if (Role == AiGatewayRuntimeRole.ServerRunning)
            {
                Role = AiGatewayRuntimeRole.LocalOnly;
                StatusDetail = "內網 AI 標註主機已停止。";
                DisplayAddress = "";
                ListeningPort = 0;
            }
        }

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        try { listener?.Close(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleContextAsync(ctx, ct), ct);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            var path = ctx.Request.Url?.AbsolutePath?.TrimEnd('/') ?? "";
            var method = ctx.Request.HttpMethod?.ToUpperInvariant() ?? "GET";

            if (method == "GET" && string.Equals(path, "/api/health", StringComparison.OrdinalIgnoreCase))
            {
                var health = new AiGatewayHealthResponse
                {
                    Ok = true,
                    Role = "server",
                    MachineName = Environment.MachineName,
                    DisplayAddress = DisplayAddress,
                    Port = ListeningPort,
                    StartedAt = _startedAt,
                    HardwareSummary = _hardwareGuard.LastResult?.Snapshot.FormatSummary() ?? "",
                    QueuedOrActiveRequests = Volatile.Read(ref _activeRequests)
                };
                await WriteJsonAsync(ctx.Response, 200, health).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && string.Equals(path, "/api/providers", StringComparison.OrdinalIgnoreCase))
            {
                // Server 提供「本地可用 / 上網免付費 / 上網付費」來源清單給產線端查詢。
                var providers = AutoLabelProviderCatalog.GetDefaultProviders()
                    .Where(p => p.Category != AutoLabelSourceCategory.RemoteMyServer)
                    .ToList();
                await WriteJsonAsync(ctx.Response, 200, providers).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && string.Equals(path, "/api/prelabel", StringComparison.OrdinalIgnoreCase))
            {
                await HandlePreLabelAsync(ctx, ct).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(ctx.Response, 404, new { ok = false, message = $"找不到端點：{path}" }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                await WriteJsonAsync(ctx.Response, 500, new { ok = false, message = $"內網閘道處理失敗：{ex.Message}" }).ConfigureAwait(false);
            }
            catch
            {
                // 連線已中斷，忽略。
            }
        }
    }

    private async Task HandlePreLabelAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeRequests);
        try
        {
            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            var req = JsonSerializer.Deserialize<AiGatewayPreLabelRequest>(body, JsonOptions);
            if (req is null || req.Width <= 0 || req.Height <= 0 || string.IsNullOrWhiteSpace(req.RgbBase64))
            {
                await WriteJsonAsync(ctx.Response, 400, new AiGatewayPreLabelResponse
                {
                    Success = false,
                    Message = "預標請求缺少有效的影像尺寸或像素資料。"
                }).ConfigureAwait(false);
                return;
            }

            byte[] rgb;
            try
            {
                rgb = Convert.FromBase64String(req.RgbBase64);
            }
            catch
            {
                await WriteJsonAsync(ctx.Response, 400, new AiGatewayPreLabelResponse
                {
                    Success = false,
                    Message = "影像 Base64 格式不正確。"
                }).ConfigureAwait(false);
                return;
            }

            int reqChannels = req.Channels == 1 ? 1 : 3;
            if (rgb.Length < checked(req.Width * req.Height * reqChannels))
            {
                await WriteJsonAsync(ctx.Response, 400, new AiGatewayPreLabelResponse
                {
                    Success = false,
                    Message = "影像像素長度與宣告尺寸／通道數不符。"
                }).ConfigureAwait(false);
                return;
            }

            // 透過排隊鎖序列執行，防止併發請求撐爆顯存／記憶體；影像全程僅存在於記憶體中，算完立即釋放。
            await _inferenceQueueLock.WaitAsync(ct).ConfigureAwait(false);
            SegmentationPreLabelDraft draft;
            try
            {
                var buffer = reqChannels == 1
                    ? RgbImageBuffer.FromGray(req.Width, req.Height, rgb)
                    : new RgbImageBuffer(req.Width, req.Height, rgb);
                draft = SegmentationPreLabelService.GenerateFeatureIrregularDraft(
                    imageId: "lan-request",
                    viewId: "default",
                    image: buffer,
                    providerId: req.ProviderId);
            }
            finally
            {
                _inferenceQueueLock.Release();
            }

            var resp = new AiGatewayPreLabelResponse
            {
                Success = true,
                Message = draft.Summary,
                Width = draft.Width,
                Height = draft.Height,
                ForegroundPixels = draft.ForegroundPixels,
                ConfidenceScore = draft.ConfidenceScore,
                MaskGzipBase64 = CompressMask(draft.Mask)
            };
            await WriteJsonAsync(ctx.Response, 200, resp).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _activeRequests);
        }
    }

    public static string CompressMask(byte[] mask)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(mask, 0, mask.Length);
        return Convert.ToBase64String(ms.ToArray());
    }

    public static byte[] DecompressMask(string gzipBase64, int expectedLength)
    {
        var compressed = Convert.FromBase64String(gzipBase64);
        using var input = new MemoryStream(compressed);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream(Math.Max(0, expectedLength));
        gz.CopyTo(output);
        return output.ToArray();
    }

    private static IReadOnlyList<string> BuildPrefixes(string bindHost, int port)
    {
        if (string.Equals(bindHost, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(bindHost, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return new[] { $"http://127.0.0.1:{port}/" };
        }

        return new[]
        {
            $"http://+:{port}/",
            $"http://127.0.0.1:{port}/"
        };
    }

    public static string ResolveLocalLanIpv4()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                        return ua.Address.ToString();
                }
            }
        }
        catch
        {
            // 回退 127.0.0.1。
        }
        return "127.0.0.1";
    }

    private static async Task WriteJsonAsync<T>(HttpListenerResponse response, int statusCode, T payload)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOptions));
        response.StatusCode = statusCode;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.OutputStream.Close();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _inferenceQueueLock.Dispose();
    }
}
