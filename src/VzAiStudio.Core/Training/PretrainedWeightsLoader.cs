using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace VzAiStudio.Core.Training;

/// <summary>預訓練起跑權重解析結果。</summary>
public sealed class PretrainedWeightsResolution
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public string SourcePath { get; init; } = "";
    public string ExtractedWeightsPath { get; init; } = "";
    public bool IsTemporaryFile { get; init; }
    public string SourceKind { get; init; } = "";
    public string StageId { get; init; } = "";

    public static PretrainedWeightsResolution Fail(string message, string sourcePath = "") => new()
    {
        Success = false,
        Message = message,
        SourcePath = sourcePath
    };
}

/// <summary>
/// 預訓練微調權重載入器：
/// 1. 支援直接選擇 LibTorch .pt 權重檔，驗證存在且非空白。
/// 2. 支援選擇封裝產線模型 .vzmodel（ZIP 格式），安全解出對應分割階段的 .pt 權重到暫存路徑並驗證完整性。
/// 3. 提供微調有效學習率計算（依 FineTuneLrScale 縮放基礎學習率）。
/// </summary>
public static class PretrainedWeightsLoader
{
    public const double DefaultFineTuneLrScale = 0.25;
    public const double MinFineTuneLrScale = 0.01;
    public const double MaxFineTuneLrScale = 2.0;

    /// <summary>把微調學習率倍率夾限在安全範圍（0.01～2.0），異常數值回到預設 0.25。</summary>
    public static double ClampFineTuneLrScale(double scale)
    {
        if (double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0)
            return DefaultFineTuneLrScale;
        return Math.Clamp(scale, MinFineTuneLrScale, MaxFineTuneLrScale);
    }

    /// <summary>計算微調時的實際學習率；未指定預訓練權重時維持基礎學習率。</summary>
    public static double ComputeEffectiveLearningRate(double baseLearningRate, string? pretrainedModelPath, double fineTuneLrScale)
    {
        double baseLr = (double.IsFinite(baseLearningRate) && baseLearningRate > 0)
            ? Math.Clamp(baseLearningRate, 1e-6, 1.0)
            : 0.001;

        if (string.IsNullOrWhiteSpace(pretrainedModelPath))
            return baseLr;

        double scale = ClampFineTuneLrScale(fineTuneLrScale);
        return Math.Clamp(baseLr * scale, 1e-6, 1.0);
    }

    /// <summary>
    /// 解析預訓練模型路徑（.vzmodel 或 .pt）並回傳可供原生 LibTorch 載入的 .pt 權重路徑。
    /// 若輸入為 .vzmodel，會將內部權重解壓至 tempDirectory（未指定時使用系統暫存目錄）。
    /// </summary>
    public static PretrainedWeightsResolution Resolve(
        string? modelPath,
        string? tempDirectory = null,
        string? preferredStageId = null)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
            return PretrainedWeightsResolution.Fail("尚未指定預訓練模型路徑。");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(modelPath.Trim());
        }
        catch (Exception ex)
        {
            return PretrainedWeightsResolution.Fail($"預訓練模型路徑格式無效：{ex.Message}", modelPath);
        }

        if (!File.Exists(fullPath))
            return PretrainedWeightsResolution.Fail($"找不到預訓練模型檔案：{fullPath}", fullPath);

        string ext = Path.GetExtension(fullPath).ToLowerInvariant();
        if (ext == ".pt")
            return ResolvePtFile(fullPath);
        if (ext == ".vzmodel")
            return ResolveVzModelArchive(fullPath, tempDirectory, preferredStageId);

        return PretrainedWeightsResolution.Fail(
            $"不支援的預訓練模型副檔名「{ext}」，請選擇 .vzmodel 或 .pt 檔案。",
            fullPath);
    }

    /// <summary>若解析結果產生了暫存權重檔，安全予以清理。</summary>
    public static void CleanupIfTemporary(PretrainedWeightsResolution? resolution)
    {
        if (resolution is null || !resolution.IsTemporaryFile || string.IsNullOrWhiteSpace(resolution.ExtractedWeightsPath))
            return;
        try
        {
            if (File.Exists(resolution.ExtractedWeightsPath))
                File.Delete(resolution.ExtractedWeightsPath);
        }
        catch
        {
            // 暫存檔清理失敗不影響訓練主流程
        }
    }

    private static PretrainedWeightsResolution ResolvePtFile(string fullPath)
    {
        var info = new FileInfo(fullPath);
        if (info.Length <= 0)
            return PretrainedWeightsResolution.Fail($"預訓練權重檔為空白檔案（0 位元組）：{fullPath}", fullPath);

        return new PretrainedWeightsResolution
        {
            Success = true,
            Message = $"已載入預訓練權重檔：{Path.GetFileName(fullPath)}（{info.Length:N0} 位元組）。",
            SourcePath = fullPath,
            ExtractedWeightsPath = fullPath,
            IsTemporaryFile = false,
            SourceKind = ".pt",
            StageId = ""
        };
    }

    private static PretrainedWeightsResolution ResolveVzModelArchive(
        string fullPath,
        string? tempDirectory,
        string? preferredStageId)
    {
        try
        {
            using var zip = ZipFile.Open(fullPath, ZipArchiveMode.Read, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var (entry, stageId) = SelectWeightEntry(zip, preferredStageId);
            if (entry is null)
            {
                return PretrainedWeightsResolution.Fail(
                    $"封裝模型 {Path.GetFileName(fullPath)} 中找不到任何 .pt 權重檔案。",
                    fullPath);
            }

            if (entry.Length <= 0)
            {
                return PretrainedWeightsResolution.Fail(
                    $"封裝模型內的權重項目「{entry.FullName}」為空白檔案（0 位元組），無法作為預訓練起跑權重。",
                    fullPath);
            }

            // 暫存目錄與檔名一律純 ASCII，避免英文版 Windows（CP1252）原生 LibTorch torch::load 無法開啟含中文路徑。
            string outDir = (string.IsNullOrWhiteSpace(tempDirectory) || tempDirectory.Any(ch => ch > 127))
                ? Path.Combine(Path.GetTempPath(), "VzAiStudioPretrained")
                : tempDirectory;
            Directory.CreateDirectory(outDir);

            string outPath = Path.Combine(outDir, $"vz_{Guid.NewGuid():N}.pt");
            using (var src = entry.Open())
            using (var dst = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                src.CopyTo(dst);
            }

            var extractedInfo = new FileInfo(outPath);
            if (!extractedInfo.Exists || extractedInfo.Length <= 0)
            {
                try { File.Delete(outPath); } catch { }
                return PretrainedWeightsResolution.Fail("從 .vzmodel 解出預訓練權重後驗證失敗（檔案為空）。", fullPath);
            }

            string stageNote = string.IsNullOrWhiteSpace(stageId) ? entry.FullName : $"{stageId}（{entry.FullName}）";
            return new PretrainedWeightsResolution
            {
                Success = true,
                Message = $"已從 .vzmodel 解出預訓練權重：{stageNote}（{extractedInfo.Length:N0} 位元組）。",
                SourcePath = fullPath,
                ExtractedWeightsPath = outPath,
                IsTemporaryFile = true,
                SourceKind = ".vzmodel",
                StageId = stageId
            };
        }
        catch (InvalidDataException)
        {
            return PretrainedWeightsResolution.Fail(
                $"無法開啟 .vzmodel 檔案（檔案損毀或非有效 ZIP 封裝）：{Path.GetFileName(fullPath)}",
                fullPath);
        }
        catch (Exception ex)
        {
            return PretrainedWeightsResolution.Fail(
                $"讀取 .vzmodel 預訓練權重失敗：{ex.Message}",
                fullPath);
        }
    }

    private static (ZipArchiveEntry? Entry, string StageId) SelectWeightEntry(ZipArchive zip, string? preferredStageId)
    {
        var manifestEntry = zip.GetEntry("manifest.json");
        if (manifestEntry is not null)
        {
            try
            {
                using var s = manifestEntry.Open();
                using var doc = JsonDocument.Parse(s);
                if (doc.RootElement.TryGetProperty("stages", out var stages) && stages.ValueKind == JsonValueKind.Array)
                {
                    var parsed = new List<(string StageId, string ModuleType, string WeightsEntry)>();
                    foreach (var st in stages.EnumerateArray())
                    {
                        string sid = st.TryGetProperty("stageId", out var p1) ? p1.GetString() ?? "" : "";
                        string mtype = st.TryGetProperty("moduleType", out var p2) ? p2.GetString() ?? "" : "";
                        string wpath = st.TryGetProperty("weightsEntry", out var p3) ? p3.GetString() ?? "" : "";
                        if (!string.IsNullOrWhiteSpace(wpath))
                            parsed.Add((sid, mtype, wpath.Replace('\\', '/').TrimStart('/')));
                    }

                    // 1. 優先比對指定 StageId
                    if (!string.IsNullOrWhiteSpace(preferredStageId))
                    {
                        var hit = parsed.FirstOrDefault(x => string.Equals(x.StageId, preferredStageId, StringComparison.OrdinalIgnoreCase));
                        if (!string.IsNullOrWhiteSpace(hit.WeightsEntry))
                        {
                            var e = FindEntrySafe(zip, hit.WeightsEntry);
                            if (e is not null)
                                return (e, hit.StageId);
                        }
                    }

                    // 2. 優先挑選分割階段（ModuleType 含 Segmentation 或 Seg）
                    var segStage = parsed.FirstOrDefault(x =>
                        x.ModuleType.Contains("Segmentation", StringComparison.OrdinalIgnoreCase) ||
                        x.ModuleType.Contains("Seg", StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrWhiteSpace(segStage.WeightsEntry))
                    {
                        var e = FindEntrySafe(zip, segStage.WeightsEntry);
                        if (e is not null)
                            return (e, segStage.StageId);
                    }

                    // 3. 退而取第一個有效階段權重
                    foreach (var item in parsed)
                    {
                        var e = FindEntrySafe(zip, item.WeightsEntry);
                        if (e is not null)
                            return (e, item.StageId);
                    }
                }
            }
            catch
            {
                // manifest.json 解析失敗時退回直接掃描 weights/*.pt
            }
        }

        // 備援：找 weights/*.pt，再找任何 *.pt
        var ptEntry = zip.Entries.FirstOrDefault(e =>
            !e.FullName.Contains("..", StringComparison.Ordinal) &&
            e.FullName.StartsWith("weights/", StringComparison.OrdinalIgnoreCase) &&
            e.FullName.EndsWith(".pt", StringComparison.OrdinalIgnoreCase))
            ?? zip.Entries.FirstOrDefault(e =>
                !e.FullName.Contains("..", StringComparison.Ordinal) &&
                e.FullName.EndsWith(".pt", StringComparison.OrdinalIgnoreCase));

        return (ptEntry, "");
    }

    private static ZipArchiveEntry? FindEntrySafe(ZipArchive zip, string normalizedPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath) || normalizedPath.Contains("..", StringComparison.Ordinal))
            return null;
        return zip.GetEntry(normalizedPath)
            ?? zip.Entries.FirstOrDefault(e => string.Equals(e.FullName.Replace('\\', '/'), normalizedPath, StringComparison.OrdinalIgnoreCase));
    }
}
