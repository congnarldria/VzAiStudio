using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using VzAiStudio.Core.AutoLabeling;
using VzAiStudio.Core.Segmentation;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>雲端預標：本機假 HTTP 伺服器，不使用真實金鑰。</summary>
public sealed class CloudVisionPreLabelTests
{
    private const string FakeKey = "test-key-not-real";

    [Fact]
    public void KeyStore_RoundTrip_DoesNotWritePlaintextIntoSettingsJson()
    {
        var dir = NewTempDir();
        try
        {
            CloudVisionKeyStore.Save(FakeKey, dir);
            Assert.True(CloudVisionKeyStore.HasKey(dir));
            Assert.Equal(FakeKey, CloudVisionKeyStore.TryLoad(dir));
            var blob = File.ReadAllBytes(CloudVisionKeyStore.DefaultPath(dir));
            Assert.DoesNotContain(FakeKey, Encoding.UTF8.GetString(blob));

            var settingsPath = Path.Combine(dir, "ai-gateway-settings.json");
            var doc = new AiGatewaySettingsDocument
            {
                KeyDirectory = dir,
                OpenRouterApiKey = FakeKey,
                CloudFreeModel = "demo-free",
                CloudPaidModel = "demo-paid"
            };
            AiGatewaySettingsStore.Save(doc, settingsPath);
            var json = File.ReadAllText(settingsPath);
            Assert.DoesNotContain(FakeKey, json);
            Assert.DoesNotContain("OpenRouterApiKey", json);

            var loaded = AiGatewaySettingsStore.Load(settingsPath, dir);
            Assert.Equal(FakeKey, loaded.OpenRouterApiKey);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void SettingsLoad_MigratesLegacyPlaintextKey_AndRewritesJsonWithoutKey()
    {
        var dir = NewTempDir();
        try
        {
            var settingsPath = Path.Combine(dir, "ai-gateway-settings.json");
            File.WriteAllText(settingsPath, "{\"OpenRouterApiKey\":\"" + FakeKey + "\",\"CloudBaseUrl\":\"https://openrouter.ai/api/v1\"}");
            var loaded = AiGatewaySettingsStore.Load(settingsPath, dir);
            var rewritten = File.ReadAllText(settingsPath);
            Assert.DoesNotContain(FakeKey, rewritten);
            Assert.Equal(FakeKey, loaded.OpenRouterApiKey);
            Assert.Equal(FakeKey, CloudVisionKeyStore.TryLoad(dir));
            Assert.Equal("https://openrouter.ai/api/v1", loaded.CloudBaseUrl);
        }
        finally
        {
            CloudVisionKeyStore.Clear(dir);
            TryDelete(dir);
        }
    }

    [Theory]
    [InlineData(781, true)]
    [InlineData(782, true)]
    [InlineData(781, false)]
    [InlineData(782, false)]
    public void EncodeAndMap_Width781Or782_GrayAndRgb_KeepPixelAndBox(int width, bool grayscale)
    {
        const int height = 24;
        const int boxX = 100, boxY = 6, boxW = 18, boxH = 8;
        var image = MakeMarkedImage(width, height, grayscale, boxX, boxY, boxW, boxH);
        var prepared = CloudVisionImageEncoder.Prepare(image, maxSide: 4096);
        Assert.Equal(width, prepared.SentWidth);
        Assert.Equal(height, prepared.SentHeight);
        Assert.True(CloudVisionImageEncoder.TryReadPng(prepared.Png, out var pw, out var ph, out var channels, out var pixels));
        Assert.Equal(width, pw);
        Assert.Equal(height, ph);
        Assert.Equal(grayscale ? 1 : 3, channels);

        int sample = (boxY * width + boxX) * channels;
        if (grayscale)
            Assert.Equal(220, pixels[sample]);
        else
        {
            Assert.Equal(220, pixels[sample]);
            Assert.Equal(40, pixels[sample + 1]);
            Assert.Equal(10, pixels[sample + 2]);
        }

        // 非 4 倍數寬若誤用 stride，最後一欄會錯位。核對右下角像素。
        int last = ((height - 1) * width + (width - 1)) * channels;
        if (grayscale)
            Assert.Equal(30, pixels[last]);
        else
            Assert.Equal(30, pixels[last]);

        Assert.True(CloudVisionImageEncoder.TryMapBox(boxX, boxY, boxW, boxH, prepared, out var x, out var y, out var w, out var h));
        Assert.Equal(boxX, x);
        Assert.Equal(boxY, y);
        Assert.Equal(boxW, w);
        Assert.Equal(boxH, h);
    }

    [Fact]
    public void MapBox_FromThumbnail_ScalesBackToOriginal()
    {
        var image = MakeMarkedImage(781, 40, grayscale: true, 200, 10, 40, 12);
        var prepared = CloudVisionImageEncoder.Prepare(image, maxSide: 400);
        Assert.True(prepared.SentWidth < 781);
        double sx = 200.0 * prepared.SentWidth / 781.0;
        double sy = 10.0 * prepared.SentHeight / 40.0;
        double sw = 40.0 * prepared.SentWidth / 781.0;
        double sh = 12.0 * prepared.SentHeight / 40.0;
        Assert.True(CloudVisionImageEncoder.TryMapBox(sx, sy, sw, sh, prepared, out var x, out var y, out var w, out var h));
        Assert.InRange(x, 198, 202);
        Assert.InRange(y, 9, 11);
        Assert.InRange(w, 38, 42);
        Assert.InRange(h, 11, 13);
    }

    [Fact]
    public async Task DetectBoxes_NormalResponse_MapsBoxAndReadsTokens()
    {
        await using var server = FakeCloudServer.Start(req =>
        {
            Assert.Contains("chat/completions", req.Path);
            Assert.Equal("Bearer " + FakeKey, req.Authorization);
            return FakeCloudServer.Json(200, ChatBody(
                "{\"boxes\":[{\"className\":\"缺陷\",\"x\":12,\"y\":8,\"w\":20,\"h\":10,\"score\":0.91}]}",
                prompt: 11, completion: 7, total: 18));
        });

        var image = MakeMarkedImage(64, 48, grayscale: false, 12, 8, 20, 10);
        var result = await Client().DetectBoxesAsync(Settings(server.BaseUrl), AutoLabelProviderCatalog.OpenRouterFreeId, image, ["缺陷"]);
        Assert.True(result.Success, result.Message);
        Assert.Single(result.Boxes);
        Assert.Equal(12, result.Boxes[0].X);
        Assert.Equal(8, result.Boxes[0].Y);
        Assert.Equal(18, result.TotalTokens);
        Assert.Contains("token", result.Message);
    }

    [Fact]
    public async Task DetectBoxes_InvalidJson_FailsInTraditionalChinese()
    {
        await using var server = FakeCloudServer.Start(_ => FakeCloudServer.Json(200, ChatBody("這不是 JSON", 1, 1, 2)));
        var image = RgbImageBuffer.CreateSolid(32, 24, 10, 10, 10);
        var result = await Client().DetectBoxesAsync(Settings(server.BaseUrl), AutoLabelProviderCatalog.OpenRouterPaidId, image, ["缺陷"]);
        Assert.False(result.Success);
        Assert.Contains("JSON", result.Message);
    }

    [Fact]
    public async Task DetectBoxes_OutOfBoundsBox_IsIgnored()
    {
        await using var server = FakeCloudServer.Start(_ => FakeCloudServer.Json(200, ChatBody(
            "{\"boxes\":[{\"className\":\"缺陷\",\"x\":900,\"y\":900,\"w\":10,\"h\":10,\"score\":0.8},{\"className\":\"缺陷\",\"x\":4,\"y\":4,\"w\":8,\"h\":6,\"score\":0.7}]}",
            1, 1, 2)));
        var image = RgbImageBuffer.CreateSolid(40, 30, 8, 8, 8);
        var result = await Client().DetectBoxesAsync(Settings(server.BaseUrl), AutoLabelProviderCatalog.OpenRouterFreeId, image, ["缺陷"]);
        Assert.True(result.Success, result.Message);
        Assert.Single(result.Boxes);
        Assert.Equal(1, result.IgnoredBoxCount);
        Assert.Equal(4, result.Boxes[0].X);
    }

    [Fact]
    public async Task DetectBoxes_Http401_DoesNotRetry_AndUsesTraditionalChinese()
    {
        int hits = 0;
        await using var server = FakeCloudServer.Start(_ =>
        {
            hits++;
            return FakeCloudServer.Json(401, "{\"error\":\"no\"}");
        });
        var image = RgbImageBuffer.CreateSolid(16, 16, 1, 2, 3);
        var settings = Settings(server.BaseUrl);
        settings.CloudRetryCount = 3;
        settings.CloudRetryDelayMs = 10;
        var result = await Client().DetectBoxesAsync(settings, AutoLabelProviderCatalog.OpenRouterPaidId, image, ["缺陷"]);
        Assert.False(result.Success);
        Assert.Contains("401", result.Message);
        Assert.Contains("金鑰", result.Message);
        Assert.Equal(1, hits);
    }

    [Fact]
    public async Task DetectBoxes_Http429_RetriesThenFailsInTraditionalChinese()
    {
        int hits = 0;
        await using var server = FakeCloudServer.Start(_ =>
        {
            hits++;
            return FakeCloudServer.Json(429, "{\"error\":\"slow down\"}");
        });
        var settings = Settings(server.BaseUrl);
        settings.CloudRetryCount = 2;
        settings.CloudRetryDelayMs = 10;
        var image = RgbImageBuffer.CreateSolid(16, 16, 1, 2, 3);
        var result = await Client().DetectBoxesAsync(settings, AutoLabelProviderCatalog.OpenRouterFreeId, image, ["缺陷"]);
        Assert.False(result.Success);
        Assert.Contains("429", result.Message);
        Assert.Equal(3, hits);
    }

    [Fact]
    public async Task DetectBoxes_Timeout_FailsInTraditionalChinese()
    {
        await using var server = FakeCloudServer.Start(_ =>
        {
            Thread.Sleep(8000);
            return FakeCloudServer.Json(200, ChatBody("{\"boxes\":[]}", 1, 1, 2));
        });
        var settings = Settings(server.BaseUrl);
        settings.CloudTimeoutSeconds = 5;
        settings.CloudRetryCount = 0;
        var image = RgbImageBuffer.CreateSolid(16, 16, 1, 2, 3);
        var result = await Client().DetectBoxesAsync(settings, AutoLabelProviderCatalog.OpenRouterFreeId, image, ["缺陷"]);
        Assert.False(result.Success);
        Assert.Contains("逾時", result.Message);
    }

    [Fact]
    public async Task DetectBoxes_MissingKey_DoesNotCallServer()
    {
        int hits = 0;
        await using var server = FakeCloudServer.Start(_ =>
        {
            hits++;
            return FakeCloudServer.Json(200, ChatBody("{\"boxes\":[]}", 1, 1, 2));
        });
        var settings = Settings(server.BaseUrl);
        settings.OpenRouterApiKey = "";
        var client = new CloudVisionPreLabelClient(keyLoader: _ => null);
        var result = await client.DetectBoxesAsync(settings, AutoLabelProviderCatalog.OpenRouterFreeId, RgbImageBuffer.CreateSolid(8, 8, 1, 1, 1), ["缺陷"]);
        Assert.False(result.Success);
        Assert.Contains("尚未設定 API 金鑰", result.Message);
        Assert.Equal(0, hits);
    }

    [Fact]
    public async Task GenerateDraft_CloudProvider_ProducesUnappliedMaskDraft()
    {
        await using var server = FakeCloudServer.Start(_ => FakeCloudServer.Json(200, ChatBody(
            "{\"boxes\":[{\"className\":\"缺陷\",\"x\":6,\"y\":6,\"w\":16,\"h\":12,\"score\":0.88}]}",
            3, 2, 5)));
        var image = MakeMarkedImage(40, 32, grayscale: true, 6, 6, 16, 12);
        var settings = Settings(server.BaseUrl);
        var service = new SegmentationPreLabelService(cloudClient: Client());
        var result = await service.GenerateDraftAsync(null, "seg", "img-1", "default", image, AutoLabelProviderCatalog.OpenRouterFreeId, settings);
        Assert.True(result.Success, result.Message);
        Assert.NotNull(result.Draft);
        Assert.False(result.Draft!.IsApplied);
        Assert.Equal(image.Width * image.Height, result.Draft.Mask.Length);
        Assert.Contains("雲端", result.Draft.Summary);
    }

    [Fact]
    public void Consent_IsRequiredUntilGrantedForSameEndpoint()
    {
        var doc = new VzAiStudio.Core.Models.ProjectDocument();
        Assert.True(CloudPrelabelConsentStore.NeedsConsent(doc, "https://openrouter.ai/api/v1"));
        doc.CloudPrelabelConsent = new CloudPrelabelConsent
        {
            Granted = true,
            Endpoint = "https://openrouter.ai/api/v1",
            GrantedUtc = DateTimeOffset.UtcNow
        };
        Assert.False(CloudPrelabelConsentStore.NeedsConsent(doc, "https://openrouter.ai/api/v1"));
        Assert.True(CloudPrelabelConsentStore.NeedsConsent(doc, "https://api.x.ai/v1"));
        Assert.Contains("送出這台電腦", CloudPrelabelConsentStore.BuildConsentMessage("https://openrouter.ai/api/v1", paid: true));
        Assert.Contains("費用", CloudPrelabelConsentStore.BuildConsentMessage("https://openrouter.ai/api/v1", paid: true));
    }

    private static CloudVisionPreLabelClient Client() =>
        new(keyLoader: _ => FakeKey);

    private static AiGatewaySettingsDocument Settings(string baseUrl) => new()
    {
        CloudBaseUrl = baseUrl,
        CloudFreeModel = "demo-free",
        CloudPaidModel = "demo-paid",
        CloudTimeoutSeconds = 15,
        CloudRetryCount = 1,
        CloudRetryDelayMs = 10,
        CloudMaxSide = 4096,
        OpenRouterApiKey = FakeKey
    };

    private static string ChatBody(string content, int prompt, int completion, int total)
    {
        var payload = new
        {
            choices = new[] { new { message = new { content } } },
            usage = new { prompt_tokens = prompt, completion_tokens = completion, total_tokens = total }
        };
        return JsonSerializer.Serialize(payload);
    }

    private static RgbImageBuffer MakeMarkedImage(int width, int height, bool grayscale, int x, int y, int w, int h)
    {
        if (grayscale)
        {
            var gray = new byte[width * height];
            Array.Fill(gray, (byte)30);
            for (int yy = y; yy < y + h; yy++)
            for (int xx = x; xx < x + w; xx++)
                gray[yy * width + xx] = 220;
            return RgbImageBuffer.FromGray(width, height, gray);
        }

        var image = RgbImageBuffer.CreateSolid(width, height, 30, 30, 30);
        image.FillRect(x, y, w, h, 220, 40, 10);
        return image;
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vz-cloud-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private sealed class FakeCloudServer : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public string BaseUrl { get; }

        private FakeCloudServer(HttpListener listener, string baseUrl, Func<FakeRequest, FakeResponse> handler)
        {
            _listener = listener;
            BaseUrl = baseUrl;
            _loop = Task.Run(() => Loop(handler));
        }

        public static FakeCloudServer Start(Func<FakeRequest, FakeResponse> handler)
        {
            var port = FreePort();
            var prefix = $"http://127.0.0.1:{port}/";
            var listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            listener.Start();
            return new FakeCloudServer(listener, prefix.TrimEnd('/') + "/v1", handler);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { await _loop.ConfigureAwait(false); } catch { }
            _listener.Close();
            _cts.Dispose();
        }

        private void Loop(Func<FakeRequest, FakeResponse> handler)
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = _listener.GetContext(); }
                catch { break; }

                try
                {
                    using var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
                    var body = reader.ReadToEnd();
                    var response = handler(new FakeRequest(ctx.Request.Url?.AbsolutePath ?? "", ctx.Request.Headers["Authorization"] ?? "", body));
                    var bytes = Encoding.UTF8.GetBytes(response.Body);
                    ctx.Response.StatusCode = response.Status;
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                    ctx.Response.Close();
                }
                catch
                {
                    try { ctx.Response.Abort(); } catch { }
                }
            }
        }

        public static FakeResponse Json(int status, string body) => new(status, body);

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }

    private sealed record FakeRequest(string Path, string Authorization, string Body);
    private sealed record FakeResponse(int Status, string Body);
}
