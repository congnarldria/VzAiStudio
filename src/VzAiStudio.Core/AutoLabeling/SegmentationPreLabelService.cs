using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.AutoLabeling;

/// <summary>
/// 單張影像的 AI 像素級不規則預標草稿。
/// </summary>
public sealed class SegmentationPreLabelDraft
{
    public string ImageId { get; init; } = "";
    public string ViewId { get; init; } = "default";
    public int Width { get; init; }
    public int Height { get; init; }

    /// <summary>與影像同尺寸的二值不規則遮罩（0=背景，1=前景瑕疵）。</summary>
    public byte[] Mask { get; init; } = Array.Empty<byte>();

    public int ForegroundPixels { get; init; }
    public double ConfidenceScore { get; init; }
    public string ProviderId { get; init; } = "";
    public string ProviderDisplayName { get; init; } = "";
    public string Summary { get; init; } = "";
    public bool IsApplied { get; set; }
}

/// <summary>
/// 單張影像預標執行結果。
/// </summary>
public sealed class SegmentationPreLabelResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public SegmentationPreLabelDraft? Draft { get; init; }

    public static SegmentationPreLabelResult Ok(SegmentationPreLabelDraft draft, string message) => new()
    {
        Success = true,
        Message = message,
        Draft = draft
    };

    public static SegmentationPreLabelResult Fail(string message) => new()
    {
        Success = false,
        Message = message
    };
}

/// <summary>
/// 模型輔助像素級不規則預標引擎：
/// 1. 優先呼叫本專案已訓練的分割模型（透過 SegmentationTrainingService 快取或即時推論），輸出真實像素級不規則遮罩草稿。
/// 2. 未訓練模型時，可選「自動像素標記（免訓練，CPU）」純 CPU 產生色差／灰階異常不規則草稿，並提供疑似缺陷評分供隨機批量優先挑圖使用。
/// 3. 支援透過內網 AI 標註閘道 Client 將影像送到主機代算後回傳不規則遮罩草稿。
/// </summary>
public sealed class SegmentationPreLabelService
{
    private readonly SegmentationTrainingService _training;
    private readonly AiLabelGatewayClient _gatewayClient;
    private readonly CloudVisionPreLabelClient _cloudClient;
    private readonly ICloudBoxMaskRefiner? _cloudMaskRefiner;
    private readonly IOpenVocabDetector? _openVocabDetector;

    public SegmentationPreLabelService(
        SegmentationTrainingService? training = null,
        AiLabelGatewayClient? gatewayClient = null,
        CloudVisionPreLabelClient? cloudClient = null,
        ICloudBoxMaskRefiner? cloudMaskRefiner = null,
        IOpenVocabDetector? openVocabDetector = null)
    {
        _training = training ?? new SegmentationTrainingService();
        _gatewayClient = gatewayClient ?? new AiLabelGatewayClient();
        _cloudClient = cloudClient ?? new CloudVisionPreLabelClient();
        _cloudMaskRefiner = cloudMaskRefiner;
        _openVocabDetector = openVocabDetector;
    }

    /// <summary>
    /// 依據所選 AI 來源產生像素級不規則預標草稿（不會直接覆蓋既有標註，需使用者按「接受草稿」才寫入）。
    /// </summary>
    public async Task<SegmentationPreLabelResult> GenerateDraftAsync(
        OpenProjectState? project,
        string nodeId,
        string imageId,
        string viewId,
        RgbImageBuffer image,
        string providerId,
        AiGatewaySettingsDocument? gatewaySettings = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Width <= 0 || image.Height <= 0 || image.Rgb.Length < image.Width * image.Height * 3)
            return SegmentationPreLabelResult.Fail("影像像素緩衝區無效，無法執行不規則預標。");

        var descriptor = AutoLabelProviderCatalog.FindById(providerId);
        string displayName = descriptor?.DisplayName ?? providerId;

        if (string.Equals(providerId, AutoLabelProviderCatalog.LocalSegmentationModelId, StringComparison.OrdinalIgnoreCase))
        {
            return GenerateFromTrainedSegmentationModel(project, nodeId, imageId, viewId, image, displayName);
        }

        if (string.Equals(providerId, AutoLabelProviderCatalog.LocalEdgeFeatureMaskId, StringComparison.OrdinalIgnoreCase))
        {
            var draft = GenerateFeatureIrregularDraft(imageId, viewId, image, providerId, displayName);
            string msg = draft.ForegroundPixels > 0
                ? $"已自動像素標記疑似異常區（{draft.ForegroundPixels:N0} 像素，疑似度 {draft.ConfidenceScore:P0}）。可接受後用筆刷微調，或放棄草稿。"
                : "自動像素標記未偵測到明顯異常區域（0 像素）。";
            return SegmentationPreLabelResult.Ok(draft, msg);
        }

        if (string.Equals(providerId, AutoLabelProviderCatalog.RemoteLanGatewayId, StringComparison.OrdinalIgnoreCase))
        {
            var serverUrl = gatewaySettings?.RemoteServerUrl?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(serverUrl))
                return SegmentationPreLabelResult.Fail("尚未設定遠端主機位址，請先點選狀態列設定內網 AI 標註主機 IP。");

            var remote = await _gatewayClient.PreLabelAsync(
                serverUrl,
                new AiGatewayPreLabelRequest
                {
                    ProviderId = AutoLabelProviderCatalog.LocalEdgeFeatureMaskId,
                    Width = image.Width,
                    Height = image.Height,
                    Channels = image.ModelChannels,
                    RgbBase64 = Convert.ToBase64String(image.ModelBytes)
                },
                ct).ConfigureAwait(false);

            if (!remote.Success || remote.Mask is null || remote.Mask.Length != image.Width * image.Height)
                return SegmentationPreLabelResult.Fail(string.IsNullOrWhiteSpace(remote.Message)
                    ? "遠端主機未回傳有效的像素遮罩。"
                    : remote.Message);

            var draft = new SegmentationPreLabelDraft
            {
                ImageId = imageId,
                ViewId = viewId,
                Width = image.Width,
                Height = image.Height,
                Mask = remote.Mask,
                ForegroundPixels = remote.ForegroundPixels,
                ConfidenceScore = remote.ConfidenceScore,
                ProviderId = providerId,
                ProviderDisplayName = displayName,
                Summary = $"遠端主機不規則草稿：{remote.ForegroundPixels:N0} 像素（疑似度 {remote.ConfidenceScore:P0}）"
            };
            return SegmentationPreLabelResult.Ok(draft, $"遠端主機已回傳不規則草稿（{remote.ForegroundPixels:N0} 像素）。");
        }

        if (string.Equals(providerId, AutoLabelProviderCatalog.OpenRouterFreeId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(providerId, AutoLabelProviderCatalog.OpenRouterPaidId, StringComparison.OrdinalIgnoreCase))
        {
            return await GenerateFromCloudVisionAsync(
                project, nodeId, imageId, viewId, image, providerId, displayName, gatewaySettings, ct).ConfigureAwait(false);
        }

        if (string.Equals(providerId, AutoLabelProviderCatalog.LocalOllamaVisionId, StringComparison.OrdinalIgnoreCase))
        {
            return await GenerateFromLocalOllamaVisionAsync(
                project, nodeId, imageId, viewId, image, providerId, displayName, gatewaySettings, ct).ConfigureAwait(false);
        }

        if (string.Equals(providerId, AutoLabelProviderCatalog.LocalMmGroundingDinoId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(providerId, AutoLabelProviderCatalog.LocalYoloe26Id, StringComparison.OrdinalIgnoreCase))
        {
            return await GenerateFromOpenVocabAsync(
                project, nodeId, imageId, viewId, image, providerId, displayName, ct).ConfigureAwait(false);
        }

        return SegmentationPreLabelResult.Fail(
            $"「{displayName}」尚未接到分割預標。若要畫出貼合瑕疵邊緣的不規則形草稿，請改選本機分割模型、本機自動像素標記、本機 Ollama 視覺模型、遠端我的主機，或已設定金鑰的雲端預標。");
    }

    private async Task<SegmentationPreLabelResult> GenerateFromCloudVisionAsync(
        OpenProjectState? project,
        string nodeId,
        string imageId,
        string viewId,
        RgbImageBuffer image,
        string providerId,
        string displayName,
        AiGatewaySettingsDocument? gatewaySettings,
        CancellationToken ct)
    {
        var settings = gatewaySettings ?? AiGatewaySettingsStore.Load();
        var classNames = LoadClassNames(project, nodeId);
        var call = await _cloudClient.DetectBoxesAsync(settings, providerId, image, classNames, ct).ConfigureAwait(false);
        if (!call.Success)
            return SegmentationPreLabelResult.Fail(call.Message);

        byte[] mask;
        string maskNote;
        if (_cloudMaskRefiner is not null &&
            _cloudMaskRefiner.TryBuildMask(image, call.Boxes, ct, out var samMask, out var samNote) &&
            samMask.Length == image.Width * image.Height)
        {
            mask = samMask;
            maskNote = string.IsNullOrWhiteSpace(samNote) ? "遮罩來自 SAM 框提示" : samNote;
        }
        else
        {
            mask = CloudBoxMaskBuilder.BuildFeatureMaskInsideBoxes(image, call.Boxes);
            maskNote = "沒有可用的 SAM 權重，已在缺陷框內自動像素標記疑似異常區";
        }

        int fg = CloudBoxMaskBuilder.CountForeground(mask);
        double confidence = call.Boxes.Count == 0 ? 0 : call.Boxes.Max(b => b.Score);
        var draft = new SegmentationPreLabelDraft
        {
            ImageId = imageId,
            ViewId = viewId,
            Width = image.Width,
            Height = image.Height,
            Mask = mask,
            ForegroundPixels = fg,
            ConfidenceScore = confidence,
            ProviderId = providerId,
            ProviderDisplayName = displayName,
            Summary = $"雲端預標草稿：{call.Boxes.Count} 個框、{fg:N0} 像素。{maskNote}"
        };
        string message = fg > 0
            ? $"已產生雲端預標草稿（{call.Boxes.Count} 個框，{fg:N0} 像素）。{call.Message} 請按「接受草稿」才寫入標注。"
            : $"雲端模型已回應，但草稿沒有前景像素。{call.Message}";
        return SegmentationPreLabelResult.Ok(draft, message);
    }

    private async Task<SegmentationPreLabelResult> GenerateFromLocalOllamaVisionAsync(
        OpenProjectState? project,
        string nodeId,
        string imageId,
        string viewId,
        RgbImageBuffer image,
        string providerId,
        string displayName,
        AiGatewaySettingsDocument? gatewaySettings,
        CancellationToken ct)
    {
        var settings = gatewaySettings ?? AiGatewaySettingsStore.Load();
        var classNames = LoadClassNames(project, nodeId);
        var call = await _cloudClient.DetectBoxesFromOllamaAsync(settings, image, classNames, ct).ConfigureAwait(false);
        if (!call.Success)
            return SegmentationPreLabelResult.Fail(call.Message);

        return BuildBoxRefinedDraft(
            imageId, viewId, image, providerId, displayName,
            call.Boxes, "本機 Ollama 預標草稿", call.Message, ct);
    }

    private async Task<SegmentationPreLabelResult> GenerateFromOpenVocabAsync(
        OpenProjectState? project,
        string nodeId,
        string imageId,
        string viewId,
        RgbImageBuffer image,
        string providerId,
        string displayName,
        CancellationToken ct)
    {
        var model = OpenVocabModelCatalog.FindByProviderId(providerId);
        if (_openVocabDetector is null)
        {
            string dirHint = model is null
                ? ""
                : $"（權重目錄：{model.ExternalDirectory}，授權：{model.License}）";
            return SegmentationPreLabelResult.Fail(
                $"「{displayName}」尚未掛載外部開放詞彙檢測橋接器{dirHint}。請確認外部獨立 Python 環境已部署後再使用。");
        }

        var classNames = LoadClassNames(project, nodeId);
        var call = await _openVocabDetector.DetectAsync(providerId, image, classNames, ct).ConfigureAwait(false);
        if (!call.Success)
            return SegmentationPreLabelResult.Fail(call.Message);

        return BuildBoxRefinedDraft(
            imageId, viewId, image, providerId, displayName,
            call.Boxes, $"{displayName} 預標草稿", call.Message, ct);
    }

    private SegmentationPreLabelResult BuildBoxRefinedDraft(
        string imageId,
        string viewId,
        RgbImageBuffer image,
        string providerId,
        string displayName,
        IReadOnlyList<CloudDefectBox> boxes,
        string summaryPrefix,
        string sourceMessage,
        CancellationToken ct)
    {
        byte[] mask;
        string maskNote;
        if (_cloudMaskRefiner is not null &&
            _cloudMaskRefiner.TryBuildMask(image, boxes, ct, out var samMask, out var samNote) &&
            samMask.Length == image.Width * image.Height)
        {
            mask = samMask;
            maskNote = string.IsNullOrWhiteSpace(samNote) ? "遮罩來自 SAM 框提示" : samNote;
        }
        else
        {
            mask = CloudBoxMaskBuilder.BuildFeatureMaskInsideBoxes(image, boxes);
            maskNote = "沒有可用的 SAM 權重，已在缺陷框內自動像素標記疑似異常區";
        }

        int fg = CloudBoxMaskBuilder.CountForeground(mask);
        double confidence = boxes.Count == 0 ? 0 : boxes.Max(b => b.Score);
        var draft = new SegmentationPreLabelDraft
        {
            ImageId = imageId,
            ViewId = viewId,
            Width = image.Width,
            Height = image.Height,
            Mask = mask,
            ForegroundPixels = fg,
            ConfidenceScore = confidence,
            ProviderId = providerId,
            ProviderDisplayName = displayName,
            Summary = $"{summaryPrefix}：{boxes.Count} 個框、{fg:N0} 像素。{maskNote}"
        };
        string message = fg > 0
            ? $"已產生{summaryPrefix}（{boxes.Count} 個框，{fg:N0} 像素）。{sourceMessage} 請按「接受草稿」才寫入標注。"
            : $"模型已回應，但草稿沒有前景像素。{sourceMessage}";
        return SegmentationPreLabelResult.Ok(draft, message);
    }

    private static IReadOnlyList<string> LoadClassNames(OpenProjectState? project, string nodeId)
    {
        if (project is null || string.IsNullOrWhiteSpace(nodeId))
            return ["缺陷"];
        try
        {
            var doc = new SegmentationService().LoadOrCreate(project, nodeId);
            var names = doc.Palette?.Classes
                .Select(c => c.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToList();
            return names is { Count: > 0 } ? names : ["缺陷"];
        }
        catch
        {
            return ["缺陷"];
        }
    }

    private SegmentationPreLabelResult GenerateFromTrainedSegmentationModel(
        OpenProjectState? project,
        string nodeId,
        string imageId,
        string viewId,
        RgbImageBuffer image,
        string displayName)
    {
        if (project is null || string.IsNullOrWhiteSpace(nodeId))
            return SegmentationPreLabelResult.Fail("尚未開啟專案或分割節點，無法呼叫已訓練分割模型。");

        var infer = _training.LoadThresholdsOrDefault(project.RootPath, nodeId);

        if (!_training.HasPrediction(project.RootPath, nodeId, imageId))
        {
            var meta = _training.TryLoadMeta(project.RootPath, nodeId);
            var weights = SegmentationTrainingService.WeightsPath(project.RootPath, nodeId);
            if (meta is null || !File.Exists(weights))
            {
                return SegmentationPreLabelResult.Fail(
                    "此分割節點尚未訓練完成模型，無法執行模型預標。請先訓練初代模型，或改選自動像素標記快速起手。");
            }

            var (modelBytes, modelChannels) = image.GetModelInput((string.Equals(meta.ChannelMode, "Gray", StringComparison.OrdinalIgnoreCase) || string.Equals(meta.ChannelMode, "Grayscale", StringComparison.OrdinalIgnoreCase)) ? 1 : null);
            var inferResult = _training.InferImage(
                project,
                nodeId,
                imageId,
                modelBytes,
                image.Width,
                image.Height,
                channels: modelChannels,
                infer: infer,
                writeProbCache: true);

            if (!inferResult.Success)
                return SegmentationPreLabelResult.Fail($"分割模型推論失敗：{inferResult.Message}");
        }

        var applied = _training.RecalcFromCache(project.RootPath, nodeId, imageId, infer);
        int expected = image.Width * image.Height;
        if (applied.Mask.Length != expected)
        {
            return SegmentationPreLabelResult.Fail(
                $"模型推論遮罩尺寸（{applied.Mask.Length} 像素）與目前影像（{image.Width}×{image.Height}）不符，已拒絕套用。");
        }

        var binary = new byte[expected];
        int fg = 0;
        for (int i = 0; i < expected; i++)
        {
            if (applied.Mask[i] > 0)
            {
                binary[i] = 1;
                fg++;
            }
        }

        double confidence = fg > 0 ? Math.Clamp(applied.Regions.Count > 0 ? applied.Regions.Max(r => r.Score) : 0.0, 0.0, 1.0) : 0.0;
        var draft = new SegmentationPreLabelDraft
        {
            ImageId = imageId,
            ViewId = viewId,
            Width = image.Width,
            Height = image.Height,
            Mask = binary,
            ForegroundPixels = fg,
            ConfidenceScore = confidence,
            ProviderId = AutoLabelProviderCatalog.LocalSegmentationModelId,
            ProviderDisplayName = displayName,
            Summary = $"本機分割模型不規則草稿：{fg:N0} 像素（最高機率 {confidence:P0}）"
        };

        string message = fg > 0
            ? $"已由本機分割模型產生不規則遮罩草稿（{fg:N0} 像素，最高機率 {confidence:P0}）。可一鍵接受後微調，或放棄草稿。"
            : "本機分割模型推論完成，目前門檻下未檢出缺陷像素（0 像素）。";

        return SegmentationPreLabelResult.Ok(draft, message);
    }

    /// <summary>
    /// 純 CPU、免訓練的自動像素標記不規則遮罩產生器：
    /// 同時捕捉灰階局部殘差（牙傷／刮傷）與暖色鏽斑色度異常（生鏽），並做輕量形態學去噪與邊緣保留。
    /// </summary>
    public static SegmentationPreLabelDraft GenerateFeatureIrregularDraft(
        string imageId,
        string viewId,
        RgbImageBuffer image,
        string providerId = AutoLabelProviderCatalog.LocalEdgeFeatureMaskId,
        string providerDisplayName = "自動像素標記（免訓練，CPU）")
    {
        int w = image.Width;
        int h = image.Height;
        int n = w * h;
        var rgb = image.Rgb;

        var scores = new float[n];
        double sumScore = 0;
        double sumLum = 0;

        // 第 1 步：計算每個像素的亮度與暖色（鏽斑）特徵。
        var lum = new float[n];
        var warmth = new float[n];
        for (int i = 0; i < n; i++)
        {
            int o = i * 3;
            float r = rgb[o];
            float g = rgb[o + 1];
            float b = rgb[o + 2];
            float y = 0.299f * r + 0.587f * g + 0.114f * b;
            lum[i] = y;
            sumLum += y;
            // 紅／橘色偏暖度（針對生鏽與色偏瑕疵），灰階圖時此值為 0。
            float wVal = Math.Max(0f, (r - b) * 0.65f + (r - g) * 0.35f);
            warmth[i] = wVal;
        }

        float meanLum = (float)(sumLum / Math.Max(1, n));
        double sumAbsDev = 0;
        for (int i = 0; i < n; i++)
            sumAbsDev += Math.Abs(lum[i] - meanLum);
        float madLum = Math.Max(8f, (float)(sumAbsDev / Math.Max(1, n)));

        float maxScore = 0f;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            int yUp = Math.Max(0, y - 1) * w;
            int yDn = Math.Min(h - 1, y + 1) * w;
            for (int x = 0; x < w; x++)
            {
                int idx = row + x;
                int xL = Math.Max(0, x - 1);
                int xR = Math.Min(w - 1, x + 1);
                float localMean = (lum[yUp + x] + lum[yDn + x] + lum[row + xL] + lum[row + xR]) * 0.25f;
                float localResidual = Math.Abs(lum[idx] - localMean);
                float globalZ = Math.Abs(lum[idx] - meanLum) / madLum;
                float warmZ = warmth[idx] / 18f;

                float s = Math.Max(globalZ * 0.75f + localResidual / 24f, warmZ * 1.15f);
                scores[idx] = s;
                sumScore += s;
                if (s > maxScore) maxScore = s;
            }
        }

        float meanScore = (float)(sumScore / Math.Max(1, n));
        double varSum = 0;
        for (int i = 0; i < n; i++)
        {
            double d = scores[i] - meanScore;
            varSum += d * d;
        }
        float stdScore = (float)Math.Sqrt(varSum / Math.Max(1, n));
        float threshold = Math.Max(2.2f, meanScore + stdScore * 2.1f);

        var raw = new byte[n];
        for (int i = 0; i < n; i++)
        {
            if (scores[i] >= threshold)
                raw[i] = 1;
        }

        // 第 2 步：3x3 孤立噪點移除（至少 2 個鄰居同為前景才保留），避免滿畫面椒鹽雜點。
        var cleaned = new byte[n];
        int fg = 0;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int idx = row + x;
                if (raw[idx] == 0)
                    continue;
                int neighbors = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ny = y + dy;
                    if (ny < 0 || ny >= h) continue;
                    int nrow = ny * w;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        int nx = x + dx;
                        if (nx >= 0 && nx < w && raw[nrow + nx] != 0)
                            neighbors++;
                    }
                }
                if (neighbors >= 2)
                {
                    cleaned[idx] = 1;
                    fg++;
                }
            }
        }

        double confidence = fg > 0
            ? Math.Clamp((maxScore - threshold) / 4.0 + 0.35, 0.05, 0.99)
            : 0.0;

        return new SegmentationPreLabelDraft
        {
            ImageId = imageId,
            ViewId = viewId,
            Width = w,
            Height = h,
            Mask = cleaned,
            ForegroundPixels = fg,
            ConfidenceScore = confidence,
            ProviderId = providerId,
            ProviderDisplayName = providerDisplayName,
            Summary = $"自動像素標記草稿：{fg:N0} 像素（疑似度 {confidence:P0}）"
        };
    }

    /// <summary>
    /// 計算單張影像的疑似缺陷分數（優先讀取已有模型推論快取；無快取時使用輕量特徵估計）。
    /// </summary>
    public double ComputeSuspectedDefectScore(
        OpenProjectState? project,
        string nodeId,
        string imageId,
        RgbImageBuffer? image = null)
    {
        if (project is not null && !string.IsNullOrWhiteSpace(nodeId) &&
            _training.HasPrediction(project.RootPath, nodeId, imageId))
        {
            var infer = _training.LoadThresholdsOrDefault(project.RootPath, nodeId);
            var cached = _training.RecalcFromCache(project.RootPath, nodeId, imageId, infer);
            return Math.Clamp(cached.Regions.Count > 0 ? cached.Regions.Max(r => r.Score) : 0.0, 0.0, 1.0);
        }

        if (image is not null && image.Width > 0 && image.Height > 0)
        {
            var draft = GenerateFeatureIrregularDraft(imageId, "default", image);
            return draft.ConfidenceScore;
        }

        return 0.0;
    }

    /// <summary>
    /// 將不規則預標草稿套用寫入標註畫布（支援 Undo 復原與持久化存檔）。
    /// </summary>
    public static SegmentationOperationResult ApplyDraftToCanvas(
        SegmentationEditorState editor,
        SegmentationService labels,
        OpenProjectState project,
        SegmentationAnnotationDocument document,
        string imageId,
        string viewId,
        byte targetClassId,
        SegmentationPreLabelDraft draft)
    {
        ArgumentNullException.ThrowIfNull(editor);
        ArgumentNullException.ThrowIfNull(labels);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(draft);

        if (draft.Mask.Length != editor.Canvas.Defect.Length)
            return SegmentationOperationResult.Fail("預標草稿尺寸與目前標注畫布不符，已拒絕套用。");

        var applied = editor.ApplyExternalPreviewMask(draft.Mask, targetClassId);
        if (!applied.Success)
            return applied;

        labels.SaveCanvas(project.RootPath, document, imageId, viewId, editor.Canvas);
        draft.IsApplied = true;
        return SegmentationOperationResult.Ok($"已接受 AI 不規則預標草稿並寫入標注（{draft.ForegroundPixels:N0} 像素），可繼續用筆刷微調或 Ctrl+Z 復原。");
    }
}
