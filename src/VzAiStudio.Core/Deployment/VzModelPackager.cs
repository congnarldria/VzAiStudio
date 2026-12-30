using System.IO.Compression;
using System.Text;

namespace VzAiStudio.Core.Deployment;

/// <summary>
/// 將流程設定與權重封裝成單一 .vzmodel（ZIP 容器）。
/// 內容固定包含 manifest.json、runtime_config.json 與 weights/。
/// </summary>
public static class VzModelPackager
{
    /// <summary>格式識別。</summary>
    public const string FormatId = "vzmodel-pack";

    /// <summary>格式版本。</summary>
    public const int FormatVersion = 1;

    /// <summary>清單檔名。</summary>
    public const string ManifestFileName = "manifest.json";

    /// <summary>產線參數檔名。</summary>
    public const string RuntimeConfigFileName = "runtime_config.json";

    /// <summary>權重資料夾。</summary>
    public const string WeightsFolderName = "weights";

    /// <summary>誠實聲明。</summary>
    public const string CompatibilityNote =
        "VzAiStudio 自有 .vzmodel 封裝，與阿丘 .vfmodel 不相容。本檔只供 VzAiStudio 產線 SDK 使用。";

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>匯出單一 .vzmodel 檔。</summary>
    public static void Export(VzModelExportRequest request, string destinationPath) =>
        Export(request, destinationPath, CancellationToken.None);

    /// <summary>匯出單一 .vzmodel 檔；可在寫入各段資料之間檢查取消，取消時刪除暫存檔且不覆蓋既有檔案。</summary>
    public static void Export(VzModelExportRequest request, string destinationPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Manifest);
        ArgumentNullException.ThrowIfNull(request.RuntimeConfig);
        if (string.IsNullOrWhiteSpace(destinationPath))
            throw new VzModelException("匯出路徑不可空白。");

        var manifest = request.Manifest.Clone();
        if (!ExternalData.TrainingProvenanceStore.AuthorizeExport(manifest.TrainingData, request.AllowEvaluationOnly))
            throw new VzModelException(ExternalData.TrainingProvenanceStore.BlockMessage(manifest.TrainingData!));
        if (manifest.TrainingData is { EvaluationOnly: true } || ExternalData.TrainingProvenanceStore.BlocksUnrecordedRelease(manifest.TrainingData))
            destinationPath = ExternalData.DataLicense.MarkFileName(destinationPath);
        NormalizeManifest(manifest);
        var runtime = request.RuntimeConfig.Clone();
        runtime.Clamp();
        EnsureRuntimeDoesNotMutateStructure(runtime, manifest);

        if (request.Weights.Count == 0)
            throw new VzModelException("匯出 .vzmodel 時至少需要一份權重檔。");

        foreach (var stage in manifest.Stages.Where(RequiresWeights))
        {
            if (string.IsNullOrWhiteSpace(stage.WeightsFile))
                throw new VzModelException($"階段「{stage.Id}」缺少權重檔名。");
            if (!request.Weights.ContainsKey(stage.WeightsFile))
                throw new VzModelException($"找不到階段「{stage.Id}」宣告的權重檔：{stage.WeightsFile}");
        }

        string fullPath = Path.GetFullPath(destinationPath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        string tempPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WriteArchive(tempPath, manifest, runtime, request.Weights, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(fullPath))
                File.Replace(tempPath, fullPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else
                File.Move(tempPath, fullPath);
        }
        catch (OperationCanceledException)
        {
            TryDelete(tempPath);
            throw;
        }
        catch (Exception ex) when (ex is not VzModelException)
        {
            TryDelete(tempPath);
            throw new VzModelException($"匯出 .vzmodel 失敗：{ex.Message}", ex);
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    /// <summary>讀取 manifest.json。</summary>
    public static VzModelManifest ReadManifest(string vzModelPath)
    {
        using var zip = OpenRead(vzModelPath);
        return ReadManifest(zip);
    }

    /// <summary>讀取 runtime_config.json。</summary>
    public static VzModelRuntimeConfig ReadRuntimeConfig(string vzModelPath)
    {
        using var zip = OpenRead(vzModelPath);
        return ReadRuntimeConfig(zip);
    }

    /// <summary>把 weights/ 解到指定目錄，回傳檔名對完整路徑。</summary>
    public static Dictionary<string, string> ExtractWeights(string vzModelPath, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        using var zip = OpenRead(vzModelPath);
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int index = 0;
        foreach (var entry in zip.Entries)
        {
            string name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith(WeightsFolderName + "/", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.IsNullOrEmpty(entry.Name))
                continue;
            // 暫存檔名一律使用純 ASCII，避免英文版 Windows（CP1252）原生 fopen／torch::load 遇到中文檔名失敗。
            string ext = Path.GetExtension(entry.Name);
            if (string.IsNullOrWhiteSpace(ext) || ext.Any(ch => ch > 127))
                ext = ".pt";
            string asciiFileName = $"vz_{index++}_{Guid.NewGuid():N}{ext}";
            string dest = Path.Combine(destinationDir, asciiFileName);
            entry.ExtractToFile(dest, overwrite: true);
            map[entry.Name] = dest;
        }

        return map;
    }

    /// <summary>
    /// 只更新 runtime_config.json，不改寫 manifest 與權重。
    /// 先寫暫存 ZIP 再原子替換，避免寫到一半損毀。
    /// </summary>
    public static void SaveRuntimeConfig(string vzModelPath, VzModelRuntimeConfig config, string? targetPath = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        string source = Path.GetFullPath(vzModelPath);
        string dest = Path.GetFullPath(string.IsNullOrWhiteSpace(targetPath) ? vzModelPath : targetPath);
        if (!File.Exists(source))
            throw new VzModelException($"找不到 .vzmodel 檔：{source}");

        VzModelManifest manifest;
        Dictionary<string, byte[]> weights;
        using (var zip = OpenRead(source))
        {
            manifest = ReadManifest(zip);
            weights = ReadWeightBytes(zip);
        }

        var runtime = config.Clone();
        runtime.Clamp();
        EnsureRuntimeDoesNotMutateStructure(runtime, manifest);

        string tempPath = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WriteArchive(tempPath, manifest, runtime, weights);
            string? dir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            if (File.Exists(dest))
                File.Replace(tempPath, dest, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else
                File.Move(tempPath, dest);
        }
        catch (Exception ex) when (ex is not VzModelException and not VzModelReadOnlyParameterException)
        {
            TryDelete(tempPath);
            throw new VzModelException($"回存 runtime_config.json 失敗：{ex.Message}", ex);
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    /// <summary>若 runtime 夾帶與 manifest 不同的唯讀結構欄位，立即拒絕。</summary>
    public static void EnsureRuntimeDoesNotMutateStructure(VzModelRuntimeConfig runtime, VzModelManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(manifest);

        if (!string.IsNullOrWhiteSpace(runtime.Backbone) &&
            !string.Equals(runtime.Backbone, manifest.Backbone, StringComparison.Ordinal))
        {
            throw new VzModelReadOnlyParameterException(
                "Backbone",
                $"骨幹架構屬於 manifest 唯讀結構參數，禁止從 runtime_config 修改。目前值為「{manifest.Backbone}」，拒絕改成「{runtime.Backbone}」。");
        }

        if (runtime.InputChannels is int channels && channels != manifest.InputChannels)
        {
            throw new VzModelReadOnlyParameterException(
                "InputChannels",
                $"輸入通道數屬於 manifest 唯讀結構參數，禁止修改。目前值為 {manifest.InputChannels}，拒絕改成 {channels}。");
        }

        if (runtime.ClassCount is int classCount && classCount != manifest.ClassCount)
        {
            throw new VzModelReadOnlyParameterException(
                "ClassCount",
                $"類別數量屬於 manifest 唯讀結構參數，禁止修改。目前值為 {manifest.ClassCount}，拒絕改成 {classCount}。");
        }

        if (runtime.Normalization is not null && !runtime.Normalization.EqualsConstants(manifest.Normalization))
        {
            throw new VzModelReadOnlyParameterException(
                "Normalization",
                "訓練正規化常數屬於 manifest 唯讀結構參數，禁止從 runtime_config 修改。");
        }
    }

    internal static ZipArchive OpenRead(string vzModelPath)
    {
        if (string.IsNullOrWhiteSpace(vzModelPath))
            throw new VzModelException(".vzmodel 路徑不可空白。");
        if (!File.Exists(vzModelPath))
            throw new VzModelException($"找不到 .vzmodel 檔：{vzModelPath}");
        try
        {
            return ZipFile.Open(vzModelPath, ZipArchiveMode.Read, Utf8NoBom);
        }
        catch (Exception ex)
        {
            throw new VzModelException($"無法開啟 .vzmodel（不是有效的 ZIP 容器）：{vzModelPath}。{ex.Message}", ex);
        }
    }

    internal static VzModelManifest ReadManifest(ZipArchive zip)
    {
    string manifestText = ReadEntryText(zip, ManifestFileName);
        // 整條流程封裝的階段結構不同，舊版單模組載入器明確拒絕，避免誤跑或回存時遺失欄位。
        int version = VzFlowModelExporter.PeekFormatVersion(manifestText);
        if (version > FormatVersion)
            throw new VzModelException($"此 .vzmodel 為整條流程格式（版本 {version}），請改用 VzAiStudio.Runtime 的 VzModelSession.Open 載入並以 Run 執行。");
        var manifest = VzModelJson.Deserialize<VzModelManifest>(manifestText, "manifest.json");
        if (!string.Equals(manifest.Format, FormatId, StringComparison.OrdinalIgnoreCase))
            throw new VzModelException($"manifest.json 格式識別不正確，預期 {FormatId}。");
        if (manifest.FormatVersion <= 0)
            throw new VzModelException("manifest.json 缺少有效的格式版本。");
        NormalizeManifest(manifest);
        return manifest;
    }

    internal static VzModelRuntimeConfig ReadRuntimeConfig(ZipArchive zip)
    {
        var config = VzModelJson.Deserialize<VzModelRuntimeConfig>(ReadEntryText(zip, RuntimeConfigFileName), "runtime_config.json");
        config.Clamp();
        return config;
    }

    private static Dictionary<string, byte[]> ReadWeightBytes(ZipArchive zip)
    {
        var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            string name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith(WeightsFolderName + "/", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(entry.Name))
                continue;
            using var stream = entry.Open();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            map[entry.Name] = ms.ToArray();
        }

        return map;
    }

    private static void WriteArchive(
        string path,
        VzModelManifest manifest,
        VzModelRuntimeConfig runtime,
        IReadOnlyDictionary<string, byte[]> weights,
        CancellationToken cancellationToken = default)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Utf8NoBom);
        cancellationToken.ThrowIfCancellationRequested();
        WriteText(zip, ManifestFileName, VzModelJson.Serialize(manifest));
        cancellationToken.ThrowIfCancellationRequested();
        WriteText(zip, RuntimeConfigFileName, VzModelJson.Serialize(runtime));
        foreach (var pair in weights.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(pair.Key) || pair.Key.IndexOfAny(['/', '\\']) >= 0)
                throw new VzModelException($"權重檔名無效：{pair.Key}");
            var entry = zip.CreateEntry(WeightsFolderName + "/" + pair.Key, CompressionLevel.NoCompression);
            using var entryStream = entry.Open();
            entryStream.Write(pair.Value, 0, pair.Value.Length);
        }
    }

    private static void WriteText(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), Utf8NoBom);
        writer.Write(text);
    }

    private static string ReadEntryText(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name) ?? zip.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName.Replace('\\', '/'), name, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
            throw new VzModelException($".vzmodel 缺少 {name}。");
        using var reader = new StreamReader(entry.Open(), Utf8NoBom);
        return reader.ReadToEnd();
    }

    private static void NormalizeManifest(VzModelManifest manifest)
    {
        manifest.Format = FormatId;
        manifest.FormatVersion = FormatVersion;
        manifest.Product = "VzAiStudio";
        if (string.IsNullOrWhiteSpace(manifest.CompatibilityNote) ||
            !manifest.CompatibilityNote.Contains(".vfmodel", StringComparison.OrdinalIgnoreCase))
        {
            manifest.CompatibilityNote = CompatibilityNote;
        }

        manifest.Classes ??= new List<VzModelClassSpec>();
        manifest.Stages ??= new List<VzPipelineStageSpec>();
        manifest.Normalization ??= new VzNormalizationConstants();
        if (manifest.ClassCount <= 0)
            manifest.ClassCount = Math.Max(manifest.Classes.Count, 1);
        if (manifest.CreatedUtc == default)
            manifest.CreatedUtc = DateTimeOffset.UtcNow;
        if (manifest.Stages.Count == 0)
        {
            manifest.Stages.Add(new VzPipelineStageSpec
            {
                Id = "segment",
                Kind = VzPipelineStageKind.Segmentation,
                Name = "分割",
                WeightsFile = "model.vzseg.pt"
            });
        }
    }

    /// <summary>裁切階段不需要權重；其餘原生模組階段都必須附上權重。</summary>
    public static bool RequiresWeights(VzPipelineStageSpec stage) =>
        stage.Kind != VzPipelineStageKind.CropView;

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 清理暫存失敗不應掩蓋原始錯誤。
        }
    }
}
