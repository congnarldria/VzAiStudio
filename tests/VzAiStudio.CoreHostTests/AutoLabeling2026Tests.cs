using System.Net;
using System.Text;
using System.Text.Json;
using VzAiStudio.Core.AutoLabeling;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Segmentation.Sam;
using VzAiStudio.Core.VlmDetection;

namespace VzAiStudio.Tests;

/// <summary>
/// 2026 自動標註整合單元測試（純 Core，可在 Linux 無 WPF 環境直接執行）：
/// 1) SAM 2.1 / HQ-SAM 2 manifest 解析、樣板往返、廠內授權探索
/// 2) SAM 2 三特徵輸出路由、1024×1024 直接拉伸座標對應與 argmax 候選挑選
/// 3) 微小缺陷框局部裁切放大（SamLocalCropper + SamEngine.PredictBoxMask）
/// 4) Qwen3-VL / Qwen3.5 0～1000 相對座標解析、bbox_2d / box_2d、think: false 與 Qwen2.5-VL 絕對像素相容
/// 5) 本機 Ollama VLM 接進 SegmentationPreLabelService（零雲端流量）
/// 6) 2026-12 OpenRouter 建議清單與開放詞彙檢測目錄（MM-Grounding-DINO / YOLOE-26）
/// </summary>
public sealed class AutoLabeling2026Tests
{
    [Fact]
    public void Sam2ManifestTemplates_RoundTripAndSpecsMatchExportSpec()
    {
        var templates = new[]
        {
            SamManifestTemplates.CreateSam21Large("a".PadLeft(64, 'a'), "b".PadLeft(64, 'b')),
            SamManifestTemplates.CreateSam21BasePlus("c".PadLeft(64, 'c'), "d".PadLeft(64, 'd')),
            SamManifestTemplates.CreateHqSam2Large("e".PadLeft(64, 'e'), "f".PadLeft(64, 'f'))
        };

        foreach (var tpl in templates)
        {
            string json = SamManifestTemplates.SerializeVzSamJson(tpl);
            var parsed = SamManifestReader.Parse(json);
            var spec = parsed.ToSpec();

            Assert.Equal("sam2", parsed.Architecture);
            Assert.True(spec.IsSam2);
            Assert.Equal("Apache-2.0", spec.License);
            Assert.Equal(1024, spec.InputSize);
            Assert.Equal(256, spec.MaskSize);
            Assert.False(spec.KeepAspectRatio);
            Assert.False(spec.HasSingleMaskOutput);
            Assert.True(spec.EncoderExpectsNormalized);
            Assert.Equal(123.675f, spec.PixelMean[0], 3);
            Assert.Equal(58.395f, spec.PixelStd[0], 3);
        }
    }

    [Fact]
    public void SamWeightLocator_PreservesStrictCommercialDefault_AndAllowsInHouseDiscovery()
    {
        string root = Path.Combine(Path.GetTempPath(), "vz-sam2-discover-" + Guid.NewGuid().ToString("N"));
        string sam2Dir = Path.Combine(root, "SAM2.1", "onnx", "large");
        string researchDir = Path.Combine(root, "SAM3-Research");
        Directory.CreateDirectory(sam2Dir);
        Directory.CreateDirectory(researchDir);

        try
        {
            // SAM 2.1 Large (Apache-2.0)
            File.WriteAllBytes(Path.Combine(sam2Dir, "encoder.onnx"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(sam2Dir, "decoder.onnx"), [4, 5, 6]);
            var sam2Manifest = SamManifestTemplates.CreateSam21Large(
                SamWeightLocator.ComputeSha256(Path.Combine(sam2Dir, "encoder.onnx")),
                SamWeightLocator.ComputeSha256(Path.Combine(sam2Dir, "decoder.onnx")));
            File.WriteAllText(Path.Combine(sam2Dir, "sam.json"), SamManifestTemplates.SerializeVzSamJson(sam2Manifest));

            // 假設一個研究／廠內授權模型
            File.WriteAllBytes(Path.Combine(researchDir, "encoder.onnx"), [7, 8, 9]);
            File.WriteAllBytes(Path.Combine(researchDir, "decoder.onnx"), [10, 11, 12]);
            string eh = SamWeightLocator.ComputeSha256(Path.Combine(researchDir, "encoder.onnx"));
            string dh = SamWeightLocator.ComputeSha256(Path.Combine(researchDir, "decoder.onnx"));
            File.WriteAllText(Path.Combine(researchDir, "sam.json"),
                $$"""
                {"name":"SAM3-InHouse","architecture":"sam2","license":"SAM-Custom-InHouse","sourceUrl":"https://example.invalid/sam3","encoderSha256":"{{eh}}","decoderSha256":"{{dh}}"}
                """);

            // 預設嚴格商業檢查：Apache-2.0 通過，研究授權擋下
            var strictSam2 = SamWeightLocator.Probe(sam2Dir);
            Assert.True(strictSam2.Ready, strictSam2.Reason);
            Assert.True(strictSam2.IsCommercialLicense);

            var strictResearch = SamWeightLocator.Probe(researchDir);
            Assert.False(strictResearch.Ready);

            // 廠內自用探索模式：兩個皆通過，且正確標註 IsCommercialLicense
            var discovered = SamWeightLocator.DiscoverModels(allowNonCommercialInHouse: true, extraRoots: [root]);
            var foundSam2 = discovered.Single(d => string.Equals(d.Directory, Path.GetFullPath(sam2Dir), StringComparison.OrdinalIgnoreCase));
            var foundResearch = discovered.Single(d => string.Equals(d.Directory, Path.GetFullPath(researchDir), StringComparison.OrdinalIgnoreCase));

            Assert.True(foundSam2.Ready);
            Assert.True(foundSam2.IsCommercialLicense);
            Assert.Equal("Apache-2.0", foundSam2.Manifest!.License);

            Assert.True(foundResearch.Ready);
            Assert.False(foundResearch.IsCommercialLicense);
            Assert.Equal("SAM-Custom-InHouse", foundResearch.Manifest!.License);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Sam2Engine_RoutesThreeFeatureTensors_StretchCoords_AndPicksArgmaxMask()
    {
        var spec = SamManifestTemplates.CreateSam21Large().ToSpec();
        var backend = new FakeSam2Backend(spec);
        using var engine = new SamEngine(backend);

        // 單通道灰階螺絲圖（658×492 -> 3ch RGB 複製）
        var img = MakeSolidImage(658, 492, isGrayscale: true);
        var embedding = engine.GetEmbedding(img);

        Assert.Equal(3, embedding.Features.Count);
        Assert.Contains(embedding.Features, f => f.Name == "image_embed");
        Assert.Contains(embedding.Features, f => f.Name == "high_res_feats_0");
        Assert.Contains(embedding.Features, f => f.Name == "high_res_feats_1");
        Assert.Equal(1024, embedding.Geometry.ResizedWidth);
        Assert.Equal(1024, embedding.Geometry.ResizedHeight);

        var box = new MaskRect(100, 50, 200, 100);
        var pred = engine.Predict(embedding, new SamPromptSnapshot([], box));

        // 驗證 decoder 收到 3 個特徵張量，且座標為 x*1024/orig_w、y*1024/orig_h
        Assert.Equal(3, backend.LastDecodeFeatureCount);
        Assert.Equal(new[] { 2f, 3f }, backend.LastLabels);
        Assert.InRange(backend.LastCoords[0], (float)(100.0 * 1024 / 658) - 0.01f, (float)(100.0 * 1024 / 658) + 0.01f);
        Assert.InRange(backend.LastCoords[1], (float)(50.0 * 1024 / 492) - 0.01f, (float)(50.0 * 1024 / 492) + 0.01f);
        Assert.InRange(backend.LastCoords[2], (float)(300.0 * 1024 / 658) - 0.01f, (float)(300.0 * 1024 / 658) + 0.01f);
        Assert.InRange(backend.LastCoords[3], (float)(150.0 * 1024 / 492) - 0.01f, (float)(150.0 * 1024 / 492) + 0.01f);

        // argmax 應選中 index 2（score 0.96 > 0.40 與 0.85）
        Assert.Equal(0.96f, pred.Candidates[0].Score, 3);
    }

    [Fact]
    public void SamLocalCropper_ExpandsTinyDefectBox_AndMapsMaskBackToExactFullCoords()
    {
        var spec = SamManifestTemplates.CreateSam21Large().ToSpec();
        var backend = new BoxEchoSamBackend(spec);
        using var engine = new SamEngine(backend);

        // 658×492 紅鏽影像上的 6×6 極小紅鏽點
        var img = MakeSolidImage(658, 492, isGrayscale: false);
        var tinyBox = new MaskRect(300, 200, 6, 6);
        var options = SamCropRefinementOptions.Default;

        Assert.True(SamLocalCropper.ShouldUseLocalCrop(img.Width, img.Height, tinyBox, options));
        var cropRect = SamLocalCropper.ComputeCropRegion(img.Width, img.Height, tinyBox, options);
        Assert.Equal(options.MinCropSide, cropRect.Width);
        Assert.Equal(options.MinCropSide, cropRect.Height);
        Assert.True(cropRect.X <= tinyBox.X && cropRect.Right >= tinyBox.Right);
        Assert.True(cropRect.Y <= tinyBox.Y && cropRect.Bottom >= tinyBox.Bottom);

        // 跑局部裁切放大並貼回原圖
        var fullMask = engine.PredictBoxMask(img, tinyBox, options);
        Assert.Equal(img.Width * img.Height, fullMask.Length);

        // 驗證中心點 (303, 203) 為前景，遠離框外的 (10, 10) 為背景
        Assert.Equal((byte)1, fullMask[203 * img.Width + 303]);
        Assert.Equal((byte)0, fullMask[10 * img.Width + 10]);

        // 大框（佔全圖 > 50%）不應觸發局部裁切
        var largeBox = new MaskRect(50, 50, 560, 400);
        Assert.False(SamLocalCropper.ShouldUseLocalCrop(img.Width, img.Height, largeBox, options));
    }

    [Fact]
    public void VlmOpenAiClient_ParsesQwen3VlRelative1000AndBbox2d_AndKeepsQwen25AbsolutePixels()
    {
        var palette = new VlmPalette
        {
            Classes = [new VlmLabelClass { Id = 1, Name = "牙傷", Prompt = "screw thread damage" }]
        };

        // 1) Qwen3-VL 0-1000 bbox_2d + <think> 標籤剝除
        string qwen3Response = """
            <think>檢查螺紋區域，發現左上角牙傷。</think>
            ```json
            [{"className":"牙傷","bbox_2d":[100,200,300,600],"score":0.91}]
            ```
            """;
        Assert.True(VlmOpenAiClient.TryParseBoxes(
            qwen3Response, palette, width: 800, height: 500,
            out var qwen3Boxes, out var err1, modelName: "qwen3-vl:8b-instruct"));
        Assert.Equal("", err1);
        Assert.Single(qwen3Boxes);
        Assert.Equal(80, qwen3Boxes[0].X, 1);
        Assert.Equal(100, qwen3Boxes[0].Y, 1);
        Assert.Equal(160, qwen3Boxes[0].Width, 1);
        Assert.Equal(200, qwen3Boxes[0].Height, 1);

        // 2) Qwen3.5 0-1000 x,y,w,h + RequestJson 帶入 think: false
        var settings = new VlmEndpointSettings
        {
            BaseUrl = "http://127.0.0.1:11434/v1",
            ModelName = "qwen3.5:9b",
            DisableThinking = true
        };
        var client = new VlmOpenAiClient();
        string reqJson = client.BuildRequestJson(settings, palette, MakeSolidImage(16, 16, false));
        using (var doc = JsonDocument.Parse(reqJson))
        {
            Assert.True(doc.RootElement.TryGetProperty("think", out var thinkEl));
            Assert.False(thinkEl.GetBoolean());
        }

        string qwen35Response = """{"boxes":[{"className":"牙傷","x":250,"y":500,"w":500,"h":250,"score":0.88}]}""";
        Assert.True(VlmOpenAiClient.TryParseBoxes(
            qwen35Response, palette, width: 400, height: 200,
            out var qwen35Boxes, out var err2, modelName: "qwen3.5:9b"));
        Assert.Equal("", err2);
        Assert.Single(qwen35Boxes);
        Assert.Equal(100, qwen35Boxes[0].X, 1);
        Assert.Equal(100, qwen35Boxes[0].Y, 1);
        Assert.Equal(200, qwen35Boxes[0].Width, 1);
        Assert.Equal(50, qwen35Boxes[0].Height, 1);

        // 3) Gemini box_2d ([ymin, xmin, ymax, xmax] in 0-1000)
        string geminiResponse = """[{"label":"牙傷","box_2d":[200,100,600,500],"score":0.8}]""";
        Assert.True(VlmOpenAiClient.TryParseBoxes(
            geminiResponse, palette, width: 1000, height: 500,
            out var geminiBoxes, out var err3, modelName: "google/gemini-helium"));
        Assert.Equal("", err3);
        Assert.Single(geminiBoxes);
        Assert.Equal(100, geminiBoxes[0].X, 1);
        Assert.Equal(100, geminiBoxes[0].Y, 1);
        Assert.Equal(400, geminiBoxes[0].Width, 1);
        Assert.Equal(200, geminiBoxes[0].Height, 1);

        // 4) Qwen2.5-VL 維持絕對像素相容
        string qwen25Response = """[{"className":"牙傷","x":120,"y":40,"w":60,"h":30,"score":0.9}]""";
        Assert.True(VlmOpenAiClient.TryParseBoxes(
            qwen25Response, palette, width: 800, height: 500,
            out var qwen25Boxes, out var err4, modelName: "qwen2.5vl:7b"));
        Assert.Equal("", err4);
        Assert.Single(qwen25Boxes);
        Assert.Equal(120, qwen25Boxes[0].X, 1);
        Assert.Equal(40, qwen25Boxes[0].Y, 1);
        Assert.Equal(60, qwen25Boxes[0].Width, 1);
        Assert.Equal(30, qwen25Boxes[0].Height, 1);
    }

    [Fact]
    public async Task SegmentationPreLabelService_LocalOllamaVlm_ProposesBoxesAndRefinesViaSamWithoutCloudKey()
    {
        string? capturedUrl = null;
        string? capturedBody = null;
        var handler = new StubHttpHandler((req, body) =>
        {
            capturedUrl = req.RequestUri?.ToString();
            capturedBody = body;
            var resp = """
            {
              "choices": [
                {
                  "message": {
                    "content": "<think>找紅鏽</think>{\"boxes\":[{\"className\":\"缺陷\",\"bbox_2d\":[200,250,600,750],\"score\":0.92}]}"
                  }
                }
              ]
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(resp, Encoding.UTF8, "application/json")
            };
        });

        var cloudClient = new CloudVisionPreLabelClient(handler);
        var refiner = new StubBoxMaskRefiner();
        var service = new SegmentationPreLabelService(cloudClient: cloudClient, cloudMaskRefiner: refiner);

        var settings = new AiGatewaySettingsDocument
        {
            OllamaEndpoint = "http://127.0.0.1:11434",
            OllamaModel = "qwen3-vl:8b-instruct",
            OpenRouterApiKey = "" // 刻意不設任何雲端金鑰
        };

        var img = MakeSolidImage(100, 80, isGrayscale: false);
        var result = await service.GenerateDraftAsync(
            project: null,
            nodeId: "",
            imageId: "img-1",
            viewId: "default",
            image: img,
            providerId: AutoLabelProviderCatalog.LocalOllamaVisionId,
            gatewaySettings: settings);

        Assert.True(result.Success, result.Message);
        Assert.NotNull(result.Draft);
        Assert.Equal("http://127.0.0.1:11434/v1/chat/completions", capturedUrl);
        Assert.Contains("\"think\":false", capturedBody);
        Assert.Single(refiner.ReceivedBoxes);
        Assert.Equal(20, refiner.ReceivedBoxes[0].X);
        Assert.Equal(20, refiner.ReceivedBoxes[0].Y);
        Assert.Equal(40, refiner.ReceivedBoxes[0].Width);
        Assert.Equal(40, refiner.ReceivedBoxes[0].Height);
        Assert.True(result.Draft!.ForegroundPixels > 0);
    }

    [Fact]
    public void CloudSuggestionListAndOpenVocabCatalog_Match2026Spec()
    {
        Assert.Contains("google/gemma-4-31b-it:free", AiGatewaySettingsDocument.SuggestedFreeModels);
        Assert.Contains("google/gemma-4-26b-a4b-it:free", AiGatewaySettingsDocument.SuggestedFreeModels);
        Assert.Contains("google/gemini-helium", AiGatewaySettingsDocument.SuggestedPaidModels);
        Assert.Contains("google/gemini-4-carbon", AiGatewaySettingsDocument.SuggestedPaidModels);
        Assert.Contains("anthropic/claude-sonnet-5.6", AiGatewaySettingsDocument.SuggestedPaidModels);
        Assert.Contains("openai/gpt-6.3-astra", AiGatewaySettingsDocument.SuggestedPaidModels);
        Assert.Contains("openai/gpt-6.2-sol", AiGatewaySettingsDocument.SuggestedPaidModels);
        Assert.Contains("x-ai/grok-4.7", AiGatewaySettingsDocument.SuggestedPaidModels);

        var dino = AutoLabelProviderCatalog.FindById(AutoLabelProviderCatalog.LocalMmGroundingDinoId);
        var yoloe = AutoLabelProviderCatalog.FindById(AutoLabelProviderCatalog.LocalYoloe26Id);
        Assert.NotNull(dino);
        Assert.NotNull(yoloe);
        Assert.Equal("Apache-2.0", dino!.License);
        Assert.Equal("AGPL-3.0", yoloe!.License);
        Assert.Contains(@"D:\Models\AutoLabel", dino.ExternalWeightsPath);
        Assert.Contains(@"D:\Models\AutoLabel", yoloe.ExternalWeightsPath);

        var ollama = AutoLabelProviderCatalog.FindById(AutoLabelProviderCatalog.LocalOllamaVisionId);
        Assert.NotNull(ollama);
        Assert.Equal("qwen3-vl:8b-instruct", ollama!.DefaultModelName);
        Assert.True(ollama.SupportsPixelIrregularMask);
    }

    private static RgbImageBuffer MakeSolidImage(int w, int h, bool isGrayscale)
    {
        var rgb = new byte[w * h * 3];
        Array.Fill(rgb, (byte)128);
        return new RgbImageBuffer(w, h, rgb, isGrayscale);
    }

    private sealed class FakeSam2Backend(SamModelSpec spec) : ISamBackend
    {
        public SamModelSpec Spec { get; } = spec;
        public string DeviceStatus => "Fake SAM2";
        public int LastDecodeFeatureCount { get; private set; }
        public float[] LastCoords { get; private set; } = [];
        public float[] LastLabels { get; private set; } = [];

        public IReadOnlyList<SamTensor> Encode(float[] image, CancellationToken ct) =>
        [
            new SamTensor("image_embed", new float[4], [1, 1, 2, 2]),
            new SamTensor("high_res_feats_0", new float[4], [1, 1, 2, 2]),
            new SamTensor("high_res_feats_1", new float[4], [1, 1, 2, 2])
        ];

        public SamDecoderOutput Decode(IReadOnlyList<SamTensor> features, float[] coords, float[] labels, CancellationToken ct)
        {
            LastDecodeFeatureCount = features.Count;
            LastCoords = coords;
            LastLabels = labels;
            int plane = Spec.MaskSize * Spec.MaskSize;
            var masks = new float[3 * plane];
            Array.Fill(masks, -1f, 0, plane);
            Array.Fill(masks, -1f, plane, plane);
            Array.Fill(masks, 2f, 2 * plane, plane);
            return new SamDecoderOutput(masks, [0.40f, 0.85f, 0.96f]);
        }

        public void Dispose() { }
    }

    private sealed class BoxEchoSamBackend(SamModelSpec spec) : ISamBackend
    {
        public SamModelSpec Spec { get; } = spec;
        public string DeviceStatus => "BoxEcho SAM2";

        public IReadOnlyList<SamTensor> Encode(float[] image, CancellationToken ct) =>
        [
            new SamTensor("image_embed", [1f], [1, 1, 1, 1]),
            new SamTensor("high_res_feats_0", [1f], [1, 1, 1, 1]),
            new SamTensor("high_res_feats_1", [1f], [1, 1, 1, 1])
        ];

        public SamDecoderOutput Decode(IReadOnlyList<SamTensor> features, float[] coords, float[] labels, CancellationToken ct)
        {
            int m = Spec.MaskSize;
            int plane = m * m;
            var masks = new float[plane];
            Array.Fill(masks, -2f);
            // 把模型輸入座標 (0..1024) 轉到 256×256 mask 格點並將框內設為正值
            float x0 = coords[0] * m / Spec.InputSize;
            float y0 = coords[1] * m / Spec.InputSize;
            float x1 = coords[2] * m / Spec.InputSize;
            float y1 = coords[3] * m / Spec.InputSize;
            for (int y = 0; y < m; y++)
            {
                for (int x = 0; x < m; x++)
                {
                    if (x >= x0 && x <= x1 && y >= y0 && y <= y1)
                        masks[y * m + x] = 3f;
                }
            }
            return new SamDecoderOutput(masks, [0.95f]);
        }

        public void Dispose() { }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request, body);
        }
    }

    private sealed class StubBoxMaskRefiner : ICloudBoxMaskRefiner
    {
        public List<CloudDefectBox> ReceivedBoxes { get; } = [];

        public bool TryBuildMask(RgbImageBuffer image, IReadOnlyList<CloudDefectBox> boxes, CancellationToken ct, out byte[] mask, out string note)
        {
            ReceivedBoxes.Clear();
            ReceivedBoxes.AddRange(boxes);
            mask = new byte[image.Width * image.Height];
            foreach (var b in boxes)
            {
                for (int y = Math.Max(0, b.Y); y < Math.Min(image.Height, b.Y + b.Height); y++)
                    for (int x = Math.Max(0, b.X); x < Math.Min(image.Width, b.X + b.Width); x++)
                        mask[y * image.Width + x] = 1;
            }
            note = "測試 SAM 精修器";
            return true;
        }
    }
}
