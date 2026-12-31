using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.DefectSynth;

/// <summary>缺陷圖生成主流程：看圖建議 → 不規則遮罩 → inpainting → 寫出合成圖與標註。</summary>
public sealed class DefectSynthPipeline
{
    private readonly DefectSynthOllamaClient _ollama;
    private readonly IDefectSynthInpainter _inpainter;

    public DefectSynthPipeline(DefectSynthOllamaClient? ollama = null, IDefectSynthInpainter? inpainter = null)
    {
        _ollama = ollama ?? new DefectSynthOllamaClient();
        _inpainter = inpainter ?? new DefectSynthMockInpainter();
    }

    public async Task<DefectSynthGenerateResult> GenerateAsync(
        IReadOnlyList<string> okImagePaths,
        string outputDirectory,
        DefectSynthKind requestedKind,
        string? locateMaskDirectory = null,
        string? ollamaEndpoint = null,
        string? ollamaModel = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        string? donorMaskDirectory = null,
        string? subtypeCsvPath = null,
        DefectSynthThreadSubtype subtype = DefectSynthThreadSubtype.Generic,
        string? prompt = null)
    {
        if (okImagePaths is null || okImagePaths.Count == 0)
            return new DefectSynthGenerateResult { Success = false, Message = "請先選擇至少一張 OK 圖。" };

        Directory.CreateDirectory(outputDirectory);
        var session = new DefectSynthSessionDocument
        {
            OutputDirectory = outputDirectory,
            CreatedUtc = DateTimeOffset.UtcNow
        };

        int index = 0;
        foreach (var okPath in okImagePaths)
        {
            ct.ThrowIfCancellationRequested();
            index++;
            progress?.Report($"生成 {index}／{okImagePaths.Count}：{Path.GetFileName(okPath)}");
            try
            {
                var sample = await GenerateOneAsync(
                    okPath, outputDirectory, requestedKind, locateMaskDirectory,
                    ollamaEndpoint, ollamaModel, index, ct,
                    donorMaskDirectory, subtypeCsvPath, subtype, prompt).ConfigureAwait(false);
                session.Samples.Add(sample);
            }
            catch (Exception ex)
            {
                return new DefectSynthGenerateResult
                {
                    Success = false,
                    Message = $"處理 {Path.GetFileName(okPath)} 失敗：{ex.Message}",
                    Session = session
                };
            }
        }

        JsonFileStore.Write(Path.Combine(outputDirectory, "synth-session.json"), session);
        return new DefectSynthGenerateResult
        {
            Success = true,
            Message = $"已生成 {session.Samples.Count} 張合成圖，請到挑圖介面逐張檢視。",
            Session = session
        };
    }

    public static DefectSynthSessionDocument LoadSession(string outputDirectory)
    {
        var path = Path.Combine(outputDirectory, "synth-session.json");
        return JsonFileStore.Read<DefectSynthSessionDocument>(path, "缺陷圖生成工作階段");
    }

    public static void SaveSession(DefectSynthSessionDocument session)
    {
        JsonFileStore.Write(Path.Combine(session.OutputDirectory, "synth-session.json"), session);
    }

    /// <summary>掃描資料夾內的真實缺陷樣本。遮罩可為同名 PNG、_mask.png 或 .defect.vzrle。</summary>
    public static List<DefectSynthLabeledSample> ScanLabeledDefects(string directory, DefectSynthKind kind)
    {
        var list = new List<DefectSynthLabeledSample>();
        if (!Directory.Exists(directory))
            return list;

        foreach (var image in Directory.GetFiles(directory).Where(IsImageFile).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var mask = FindMaskFor(image);
            if (mask is null)
                continue;
            list.Add(new DefectSynthLabeledSample { ImagePath = image, MaskPath = mask, Kind = kind });
        }

        return list;
    }

    public static List<string> ScanOkImages(string directory)
    {
        if (!Directory.Exists(directory))
            return [];
        return Directory.GetFiles(directory).Where(IsImageFile)
            .Where(f => !DefectSynthPaths.IsSyntheticFileName(f))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<DefectSynthSample> GenerateOneAsync(
        string okPath,
        string outputDirectory,
        DefectSynthKind requestedKind,
        string? locateMaskDirectory,
        string? ollamaEndpoint,
        string? ollamaModel,
        int index,
        CancellationToken ct,
        string? donorMaskDirectory,
        string? subtypeCsvPath,
        DefectSynthThreadSubtype subtype,
        string? prompt)
    {
        var decoded = StudioImageCodec.DecodeFile(okPath);
        var image = decoded.Buffer;
        var advice = await _ollama.AdviseAsync(image, requestedKind, ollamaEndpoint, ollamaModel, ct).ConfigureAwait(false);
        var kind = requestedKind == DefectSynthKind.Auto ? advice.SuggestedKind : requestedKind;
        if (kind == DefectSynthKind.Auto)
            kind = image.IsGrayscale ? DefectSynthKind.ThreadDamage : DefectSynthKind.Rust;
        if (kind == DefectSynthKind.Rust)
            subtype = DefectSynthThreadSubtype.Generic;

        byte[]? locate = null;
        if (!string.IsNullOrWhiteSpace(locateMaskDirectory))
        {
            var stem = Path.GetFileNameWithoutExtension(okPath);
            foreach (var candidate in new[]
                     {
                         Path.Combine(locateMaskDirectory, stem + ".png"),
                         Path.Combine(locateMaskDirectory, stem + ".bmp"),
                         Path.Combine(locateMaskDirectory, stem + ".vzrle"),
                         Path.Combine(locateMaskDirectory, stem + ".defect.vzrle")
                     })
            {
                locate = DefectSynthMaskPlanner.TryLoadLocateMask(candidate, image.Width, image.Height);
                if (locate is not null)
                    break;
            }
        }

        byte[] planned;
        var ollamaUnavailable = advice.Message.Contains("啟發式", StringComparison.Ordinal) ||
                                advice.Message.Contains("無法", StringComparison.Ordinal) ||
                                advice.Message.Contains("Ollama", StringComparison.Ordinal);
        var donorDir = !string.IsNullOrWhiteSpace(donorMaskDirectory) ? donorMaskDirectory : null;
        if (!string.IsNullOrWhiteSpace(donorDir) && (ollamaUnavailable || Directory.Exists(donorDir)))
        {
            var csv = subtypeCsvPath;
            if (string.IsNullOrWhiteSpace(csv))
            {
                var beside = Path.Combine(donorDir!, "subtypes.csv");
                if (File.Exists(beside))
                    csv = beside;
            }

            var donors = DefectSynthMaskBorrower.LoadDonors(donorDir!, DefectSynthPrompts.LoadSubtypeCsv(csv));
            planned = donors.Count > 0
                ? DefectSynthMaskBorrower.Place(image, donors, kind, subtype, seed: index * 17 + 3)
                : DefectSynthMaskPlanner.Plan(image, advice, kind, locate, seed: index * 17 + 3);
        }
        else
        {
            planned = DefectSynthMaskPlanner.Plan(image, advice, kind, locate, seed: index * 17 + 3);
        }

        if (locate is not null && locate.Length >= planned.Length)
        {
            for (int i = 0; i < planned.Length; i++)
            {
                if (locate[i] == 0)
                    planned[i] = 0;
            }
        }

        var usedPrompt = DefectSynthPrompts.EnsureTrigger(prompt, kind, subtype);
        var generated = _inpainter.Inpaint(image, planned, kind, seed: index * 31 + 7, usedPrompt);
        if (image.IsGrayscale)
            generated = ToGray(generated);

        // 輸出遮罩就是實際貼上去的規劃區域，不再依像素差縮小。
        var refined = planned;
        var className = kind == DefectSynthKind.Rust ? "紅鏽" : "牙傷";
        var id = $"s{index:0000}";
        var fileStem = DefectSynthPaths.SyntheticFilePrefix + Path.GetFileNameWithoutExtension(okPath) + "_" + id;
        var ext = image.IsGrayscale ? ".bmp" : ".bmp";
        var genPath = Path.Combine(outputDirectory, fileStem + ext);
        var maskPng = Path.Combine(outputDirectory, fileStem + ".mask.png");
        var maskRle = Path.Combine(outputDirectory, fileStem + ".defect.vzrle");
        var overlayPath = Path.Combine(outputDirectory, fileStem + ".overlay.bmp");
        var metaPath = Path.Combine(outputDirectory, fileStem + ".synth.json");

        DefectSynthPythonInpainter.WriteImage(genPath, generated);
        DefectSynthPythonInpainter.WriteMask(maskPng, image.Width, image.Height, refined);
        WriteVzrle(maskRle, image.Width, image.Height, refined, classId: 1);
        DefectSynthPythonInpainter.WriteImage(overlayPath, Overlay(generated, refined));

        var meta = new DefectSynthMetadata
        {
            Kind = kind.ToString(),
            ClassName = className,
            SourceOkFileName = Path.GetFileName(okPath),
            AdviceRegion = advice.RegionName,
            Subtype = kind == DefectSynthKind.Rust ? "rust" : subtype.ToString(),
            Prompt = usedPrompt,
            CreatedUtc = DateTimeOffset.UtcNow
        };
        JsonFileStore.Write(metaPath, meta);

        return new DefectSynthSample
        {
            Id = id,
            SourceOkPath = okPath,
            GeneratedImagePath = genPath,
            MaskPngPath = maskPng,
            MaskVzrlePath = maskRle,
            OverlayPath = overlayPath,
            MetadataPath = metaPath,
            Kind = kind,
            ClassName = className,
            Decision = DefectSynthReviewDecision.Pending,
            IsSynthetic = true
        };
    }

    internal static void WriteVzrle(string path, int width, int height, byte[] mask, ushort classId)
    {
        var data = new ushort[width * height];
        for (int i = 0; i < data.Length; i++)
            data[i] = mask[i] == 0 ? (ushort)0 : classId;
        File.WriteAllBytes(path, MaskRleCodec.EncodeUInt16(width, height, data));
    }

    internal static byte[] ReadMaskBytes(string path, int width, int height)
    {
        if (path.EndsWith(".vzrle", StringComparison.OrdinalIgnoreCase))
        {
            var decoded = MaskRleCodec.DecodeUInt16(File.ReadAllBytes(path), out int w, out int h);
            if (w != width || h != height)
                throw new InvalidOperationException("遮罩尺寸與影像不符。");
            var mask = new byte[width * height];
            for (int i = 0; i < mask.Length; i++)
                mask[i] = decoded[i] > 0 ? (byte)1 : (byte)0;
            return mask;
        }

        var img = StudioImageCodec.DecodeFile(path);
        var gray = img.Buffer.ToGrayscaleBytes();
        var result = new byte[width * height];
        int n = Math.Min(result.Length, gray.Length);
        for (int i = 0; i < n; i++)
            result[i] = gray[i] > 0 ? (byte)1 : (byte)0;
        return result;
    }

    private static RgbImageBuffer Overlay(RgbImageBuffer image, byte[] mask)
    {
        var rgb = (byte[])image.Rgb.Clone();
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] == 0)
                continue;
            int p = i * 3;
            rgb[p] = (byte)Math.Min(255, rgb[p] / 2 + 20);
            rgb[p + 1] = (byte)Math.Min(255, rgb[p + 1] / 2 + 180);
            rgb[p + 2] = (byte)(rgb[p + 2] / 2);
        }

        return new RgbImageBuffer(image.Width, image.Height, rgb, image.IsGrayscale);
    }

    private static RgbImageBuffer ToGray(RgbImageBuffer image)
    {
        return RgbImageBuffer.FromGray(image.Width, image.Height, image.ToGrayscaleBytes());
    }

    private static bool IsImageFile(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindMaskFor(string imagePath)
    {
        var dir = Path.GetDirectoryName(imagePath)!;
        var stem = Path.GetFileNameWithoutExtension(imagePath);
        foreach (var name in new[]
                 {
                     stem + ".mask.png",
                     stem + "_mask.png",
                     stem + ".png",
                     stem + ".defect.vzrle",
                     stem + ".vzrle"
                 })
        {
            var p = Path.Combine(dir, name);
            if (File.Exists(p) && !string.Equals(p, imagePath, StringComparison.OrdinalIgnoreCase))
                return p;
        }

        var masksDir = Path.Combine(dir, "masks");
        if (Directory.Exists(masksDir))
        {
            foreach (var name in new[] { stem + ".png", stem + ".defect.vzrle" })
            {
                var p = Path.Combine(masksDir, name);
                if (File.Exists(p))
                    return p;
            }
        }

        return null;
    }
}
