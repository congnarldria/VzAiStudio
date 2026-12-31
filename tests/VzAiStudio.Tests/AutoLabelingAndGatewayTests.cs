using System.Net;
using System.Net.Sockets;
using VzAiStudio.Core.AutoLabeling;
using VzAiStudio.Core.Segmentation;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>
/// AI 像素級不規則預標、三種批量選圖、四大類來源用途說明、硬體防呆與內網 Server／Client 端對端測試。
/// </summary>
public sealed class AutoLabelingAndGatewayTests
{
    [Fact]
    public void ParseOneBasedRanges_ValidExpression_DeduplicatesAndSorts()
    {
        var res = AutoLabelBatchSelection.ParseOneBasedRanges("1-5, 3, 15，22, 10-12", totalCount: 30);

        Assert.True(res.Success);
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 10, 11, 12, 15, 22 }, res.Indices);
    }

    [Theory]
    [InlineData("", 10)]
    [InlineData("   ", 10)]
    [InlineData("10-5", 20)]
    [InlineData("0, 2", 10)]
    [InlineData("1-11", 10)]
    [InlineData("1, abc, 3", 10)]
    [InlineData("1-2-3", 10)]
    public void ParseOneBasedRanges_InvalidExpression_ReturnsTraditionalChineseError(string expr, int total)
    {
        var res = AutoLabelBatchSelection.ParseOneBasedRanges(expr, total);

        Assert.False(res.Success);
        Assert.False(string.IsNullOrWhiteSpace(res.Message));
        Assert.Empty(res.Indices);
    }

    [Fact]
    public void Select_RandomCount_FiltersUnlabeledAndPrioritizesSuspectedDefectiveWithSeed()
    {
        var candidates = new List<AutoLabelImageCandidate>
        {
            new() { ImageId = "img-1", FileName = "01.png", OneBasedIndex = 1, IsLabeled = true,  SuspectedDefectScore = 0.99 },
            new() { ImageId = "img-2", FileName = "02.png", OneBasedIndex = 2, IsLabeled = false, SuspectedDefectScore = 0.10 },
            new() { ImageId = "img-3", FileName = "03.png", OneBasedIndex = 3, IsLabeled = false, SuspectedDefectScore = 0.95 },
            new() { ImageId = "img-4", FileName = "04.png", OneBasedIndex = 4, IsLabeled = false, SuspectedDefectScore = 0.80 },
            new() { ImageId = "img-5", FileName = "05.png", OneBasedIndex = 5, IsLabeled = false, SuspectedDefectScore = 0.05 },
            new() { ImageId = "img-6", FileName = "06.png", OneBasedIndex = 6, IsLabeled = false, SuspectedDefectScore = 0.88 }
        };

        var req = new AutoLabelBatchSelectionRequest
        {
            Mode = AutoLabelBatchMode.RandomCount,
            RandomCount = 3,
            UnlabeledOnly = true,
            PrioritizeDefective = true,
            RandomSeed = 42
        };

        var res1 = AutoLabelBatchSelection.Select(candidates, req);
        var res2 = AutoLabelBatchSelection.Select(candidates, req);

        Assert.True(res1.Success);
        Assert.Equal(3, res1.Selected.Count);
        // img-1 雖然分數最高但已標註，必須被 UnlabeledOnly 過濾掉；前三名應為 img-3 (0.95), img-6 (0.88), img-4 (0.80)。
        Assert.Equal(new[] { "img-3", "img-6", "img-4" }, res1.Selected.Select(x => x.ImageId));
        Assert.Equal(res1.Selected.Select(x => x.ImageId), res2.Selected.Select(x => x.ImageId));
    }

    [Fact]
    public void Select_CurrentImageAndSpecificIndices_WorkAsExpected()
    {
        var candidates = Enumerable.Range(1, 10)
            .Select(i => new AutoLabelImageCandidate { ImageId = $"id-{i}", FileName = $"f{i}.png", OneBasedIndex = i })
            .ToList();

        var cur = AutoLabelBatchSelection.Select(candidates, new AutoLabelBatchSelectionRequest
        {
            Mode = AutoLabelBatchMode.CurrentImage,
            CurrentImageId = "id-4"
        });
        Assert.True(cur.Success);
        Assert.Single(cur.Selected);
        Assert.Equal("id-4", cur.Selected[0].ImageId);

        var spec = AutoLabelBatchSelection.Select(candidates, new AutoLabelBatchSelectionRequest
        {
            Mode = AutoLabelBatchMode.SpecificIndices,
            RangeExpression = "2-4, 9"
        });
        Assert.True(spec.Success);
        Assert.Equal(new[] { 2, 3, 4, 9 }, spec.SelectedOneBasedIndices);

        var list = AutoLabelBatchSelection.Select(candidates, new AutoLabelBatchSelectionRequest
        {
            Mode = AutoLabelBatchMode.SelectedImages,
            SelectedImageIds = ["id-8", "id-1"]
        });
        Assert.True(list.Success);
        Assert.Equal(new[] { "id-1", "id-8" }, list.Selected.Select(x => x.ImageId));
    }

    [Fact]
    public void ProviderCatalog_CoversFourCategories_OpenRouterFirstInCloud_AllHavePurposeDescriptions()
    {
        var all = AutoLabelProviderCatalog.GetDefaultProviders();

        Assert.Contains(all, p => p.Category == AutoLabelSourceCategory.LocalAvailable);
        Assert.Contains(all, p => p.Category == AutoLabelSourceCategory.RemoteMyServer);
        Assert.Contains(all, p => p.Category == AutoLabelSourceCategory.CloudFree);
        Assert.Contains(all, p => p.Category == AutoLabelSourceCategory.CloudPaid);

        foreach (var p in all)
        {
            Assert.False(string.IsNullOrWhiteSpace(p.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(p.CategoryDisplayName));
            Assert.False(string.IsNullOrWhiteSpace(p.PurposeDescription));
        }

        var cloud = AutoLabelProviderCatalog.GetCloudProviders();
        Assert.NotEmpty(cloud);
        Assert.Contains("OpenRouter", cloud[0].DisplayName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(AutoLabelProviderCatalog.OpenRouterFreeId, cloud[0].Id);
    }

    [Fact]
    public void HardwareGuard_InsufficientHardware_BlocksStartAndWritesTraditionalChineseLog()
    {
        var tempLog = Path.Combine(Path.GetTempPath(), $"vz-hw-guard-{Guid.NewGuid():N}.log");
        try
        {
            var guard = new AiGatewayHardwareGuard();
            var settings = new AiGatewaySettingsDocument
            {
                RequireGpuForServer = true,
                MinSystemAvailableRamMb = 2048,
                MinGpuFreeVramMb = 4096
            };

            // 情況 1：無 GPU
            var noGpu = new HardwareSnapshot
            {
                CudaAvailable = false,
                GpuCount = 0,
                SystemAvailableRamMb = 8192,
                SystemTotalRamMb = 16384
            };
            var r1 = guard.EvaluateAndLog(noGpu, settings, tempLog);
            Assert.False(r1.CanStart);
            Assert.Contains("硬體防呆", r1.Reason);
            Assert.Contains("GPU", r1.Reason);

            // 情況 2：RAM 不足
            var lowRam = new HardwareSnapshot
            {
                CudaAvailable = true,
                GpuCount = 1,
                GpuVramFreeMb = 8192,
                GpuVramTotalMb = 11264,
                SystemAvailableRamMb = 512,
                SystemTotalRamMb = 4096
            };
            var r2 = guard.EvaluateAndLog(lowRam, settings, tempLog);
            Assert.False(r2.CanStart);
            Assert.Contains("記憶體不足", r2.Reason);

            // 情況 3：Server 啟動時被防呆攔下，絕不崩潰且不啟動
            using var server = new AiLabelGatewayServer(guard);
            bool started = server.Start(settings, overrideSnapshot: noGpu, hardwareLogPath: tempLog);
            Assert.False(started);
            Assert.False(server.IsRunning);
            Assert.Equal(AiGatewayRuntimeRole.LocalOnlyBlockedByHardware, server.Role);

            Assert.True(File.Exists(tempLog));
            var logText = File.ReadAllText(tempLog);
            Assert.Contains("硬體防呆已略過啟動", logText);
        }
        finally
        {
            if (File.Exists(tempLog))
                File.Delete(tempLog);
        }
    }

    [Fact]
    public void FeatureIrregularPreLabel_SyntheticRustSpot_ProducesIrregularMaskAndSupportsUndo()
    {
        int w = 48, h = 48;
        var rgb = new byte[w * h * 3];
        // 均勻灰銀色金屬背景 (150, 150, 150)，中央放一塊不規則橘紅鏽斑 (210, 90, 40)
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 3;
                bool inRust = (x >= 18 && x <= 28 && y >= 18 && y <= 26) || (x >= 22 && x <= 31 && y >= 24 && y <= 30);
                if (inRust)
                {
                    rgb[o] = 210;
                    rgb[o + 1] = 90;
                    rgb[o + 2] = 40;
                }
                else
                {
                    rgb[o] = 150;
                    rgb[o + 1] = 150;
                    rgb[o + 2] = 150;
                }
            }
        }

        var buffer = new RgbImageBuffer(w, h, rgb);
        var draft = SegmentationPreLabelService.GenerateFeatureIrregularDraft("rust-test", "default", buffer);

        Assert.True(draft.ForegroundPixels > 20);
        Assert.True(draft.ConfidenceScore > 0.3);
        Assert.Equal(w * h, draft.Mask.Length);

        var doc = new SegmentationAnnotationDocument { NodeId = "seg-1" };
        var editor = new SegmentationEditorState(doc, new MaskCanvas(w, h));
        editor.SetExternalPreviewMask(draft.Mask);
        Assert.NotNull(editor.SmartPreviewMask);

        var applied = editor.ApplyExternalPreviewMask(draft.Mask, targetClassId: 1);
        Assert.True(applied.Success);
        Assert.Null(editor.SmartPreviewMask);
        Assert.True(editor.Canvas.Defect.Count(v => v == 1) >= draft.ForegroundPixels);

        // 確認支援 Undo 復原
        Assert.True(editor.Undo());
        Assert.Equal(0, editor.Canvas.Defect.Count(v => v == 1));
    }

    [Fact]
    public async Task LoopbackGatewayServerAndClient_EndToEnd_HealthProvidersAndPreLabel()
    {
        int port = ReserveFreeTcpPort();
        var tempLog = Path.Combine(Path.GetTempPath(), $"vz-gw-e2e-{Guid.NewGuid():N}.log");
        try
        {
            var settings = new AiGatewaySettingsDocument
            {
                ServerBindHost = "127.0.0.1",
                ServerPort = port,
                RequireGpuForServer = false,
                MinSystemAvailableRamMb = 256
            };
            var okSnapshot = new HardwareSnapshot
            {
                CudaAvailable = false,
                GpuCount = 0,
                SystemAvailableRamMb = 4096,
                SystemTotalRamMb = 8192
            };

            using var server = new AiLabelGatewayServer();
            Assert.True(server.Start(settings, overrideSnapshot: okSnapshot, hardwareLogPath: tempLog));
            Assert.True(server.IsRunning);
            Assert.Equal(port, server.ListeningPort);

            using var client = new AiLabelGatewayClient();
            string baseUrl = $"http://127.0.0.1:{port}";

            // 1. /api/health
            var (healthOk, health, healthMsg) = await client.CheckHealthAsync(baseUrl);
            Assert.True(healthOk, healthMsg);
            Assert.NotNull(health);
            Assert.True(health!.Ok);
            Assert.Equal(port, health.Port);

            // 2. /api/providers
            var (provOk, providers, provMsg) = await client.GetProvidersAsync(baseUrl);
            Assert.True(provOk, provMsg);
            Assert.NotEmpty(providers);
            Assert.Contains(providers, p => p.Id == AutoLabelProviderCatalog.OpenRouterFreeId);
            Assert.All(providers, p => Assert.False(string.IsNullOrWhiteSpace(p.PurposeDescription)));

            // 3. /api/prelabel（圖片在記憶體運算並回傳不規則遮罩）
            int w = 32, h = 32;
            var rgb = new byte[w * h * 3];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int o = (y * w + x) * 3;
                    bool defect = x >= 10 && x <= 18 && y >= 10 && y <= 18;
                    rgb[o] = defect ? (byte)220 : (byte)140;
                    rgb[o + 1] = defect ? (byte)80 : (byte)140;
                    rgb[o + 2] = defect ? (byte)30 : (byte)140;
                }
            }

            var preResp = await client.PreLabelAsync(baseUrl, new AiGatewayPreLabelRequest
            {
                ProviderId = AutoLabelProviderCatalog.LocalEdgeFeatureMaskId,
                Width = w,
                Height = h,
                Channels = 3,
                RgbBase64 = Convert.ToBase64String(rgb)
            });

            Assert.True(preResp.Success, preResp.Message);
            Assert.NotNull(preResp.Mask);
            Assert.Equal(w * h, preResp.Mask!.Length);
            Assert.True(preResp.ForegroundPixels > 10);

            server.Stop();
            Assert.False(server.IsRunning);
        }
        finally
        {
            if (File.Exists(tempLog))
                File.Delete(tempLog);
        }
    }

    private static int ReserveFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
