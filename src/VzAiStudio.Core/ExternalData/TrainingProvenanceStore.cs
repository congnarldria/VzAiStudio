using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;
using VzAiStudio.Runtime;

namespace VzAiStudio.Core.ExternalData;

/// <summary>模型訓練資料來源的讀寫、繼承與匯出把關。</summary>
public static class TrainingProvenanceStore
{
    public const string OwnSourceId = "own";
    /// <summary>權威紀錄。原生引擎會覆寫 model-meta.json，所以另存一份，並同步寫進 model-meta.json。</summary>
    public const string FileName = "training-provenance.json";
    public const string MarkerFileName = DataLicense.EvaluationOnlyLabel + "標記.txt";
    /// <summary>單獨一個 .pt 檔的來源紀錄放在 檔名.license.json。</summary>
    public const string SidecarSuffix = ".license.json";
    public const string EvaluationWeightsFileName = "model.vzseg.僅評估.pt";
    private const string MetaProperty = "trainingData";

    public static VzTrainingProvenance Build(IEnumerable<VzTrainingDataSource> sources, string? pretrainedFrom = null, string? mixSummary = null)
    {
        var p = new VzTrainingProvenance { Sources = sources.Select(s => s.Clone()).ToList(), PretrainedFrom = pretrainedFrom, MixSummary = mixSummary };
        Seal(p);
        return p;
    }

    /// <summary>依來源重新計算是否僅評估；只會加上限制，不會解除。</summary>
    public static void Seal(VzTrainingProvenance p)
    {
        p.Sources = (p.Sources ?? []).Where(s => s is not null).ToList();
        var bad = p.Sources.Where(DataLicense.IsRestricted).ToList();
        p.EvaluationOnly |= bad.Count > 0;
        p.HasUnrecordedWeights = p.Sources.Any(s =>
            string.Equals(s.LicenseTier, DataLicense.Unrecorded, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(s.Kind, "Weights", StringComparison.OrdinalIgnoreCase));
        if (p.EvaluationOnly && string.IsNullOrWhiteSpace(p.RestrictionNote) || bad.Count > 0)
            p.RestrictionNote = $"【{DataLicense.EvaluationOnlyLabel}】此模型使用了不可商用的資料或權重，只能用於內部評估，不得出貨或商用：" +
                (bad.Count > 0 ? string.Join("；", bad.Select(DataLicense.Describe).Distinct()) : "來源檔標示為僅評估");
    }

    /// <summary>正式匯出是否因未記錄授權的外部權重而被保守阻擋。</summary>
    public static bool BlocksUnrecordedRelease(VzTrainingProvenance? p) =>
        p is not null && (p.HasUnrecordedWeights || (p.Sources ?? []).Any(s =>
            string.Equals(s.LicenseTier, DataLicense.Unrecorded, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(s.Kind, "Weights", StringComparison.OrdinalIgnoreCase))) &&
        !LicenseExportPolicy.AllowUnrecordedWeightsForRelease;

    public static string UnrecordedBlockMessage(VzTrainingProvenance p) =>
        "已阻擋正式匯出：此模型使用了沒有授權紀錄的外部權重（" +
        string.Join("；", (p.Sources ?? []).Where(s => string.Equals(s.LicenseTier, DataLicense.Unrecorded, StringComparison.OrdinalIgnoreCase)).Select(DataLicense.Describe)) +
        "）。預設不允許正式匯出。若確認這些權重可以出貨，請到「偏好設定」明確開啟「允許未記錄授權的外部權重用於正式匯出」，系統會記錄開啟時間。評估用匯出仍可使用。";

    public static VzTrainingProvenance Merge(IEnumerable<VzTrainingProvenance> parts)
    {
        var list = parts.ToList();
        var merged = new List<VzTrainingDataSource>();
        foreach (var s in list.SelectMany(p => p.Sources ?? []).Where(s => s is not null))
        {
            var same = merged.FirstOrDefault(m => string.Equals(m.SourceId, s.SourceId, StringComparison.OrdinalIgnoreCase) && m.Name == s.Name &&
                m.Usage == s.Usage && m.StageId == s.StageId && m.LicenseTier == s.LicenseTier);
            if (same is null) merged.Add(s.Clone());
            else same.SampleCount = Math.Max(same.SampleCount, s.SampleCount);
        }
        var r = new VzTrainingProvenance
        {
            Sources = merged,
            EvaluationOnly = list.Any(p => p.EvaluationOnly),
            PretrainedFrom = list.Select(p => p.PretrainedFrom).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)),
            MixSummary = list.Select(p => p.MixSummary).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)),
            PartialLoadNote = list.Select(p => p.PartialLoadNote).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
        };
        Seal(r);
        return r;
    }

    public static IEnumerable<VzTrainingDataSource> Inherit(VzTrainingProvenance p) => (p.Sources ?? []).Select(s =>
    {
        var c = s.Clone();
        c.Usage = "Inherited";
        c.StageId = null;
        return c;
    });

    private static void AddInherited(List<VzTrainingDataSource> into, VzTrainingProvenance from, string label)
    {
        into.AddRange(Inherit(from));
        if (from.EvaluationOnly && !(from.Sources ?? []).Any(DataLicense.IsRestricted)) into.Add(Marked(label));
    }

    private static VzTrainingDataSource Marked(string label) => new()
    {
        SourceId = "weights:" + label, Name = label, Kind = "Weights", LicenseTier = DataLicense.Unclear, Usage = "Inherited",
        Note = "來源標示為僅評估，但找不到明細"
    };

    // ---------- 讀寫 ----------

    public static VzTrainingProvenance? TryLoad(string modelDir)
    {
        VzTrainingProvenance? side = null;
        var path = Path.Combine(modelDir, FileName);
        if (File.Exists(path)) side = JsonFileStore.Read<VzTrainingProvenance>(path, "訓練資料來源紀錄");
        var meta = ReadFromJsonFile(Path.Combine(modelDir, StudioFormat.ModelMetaFileName));
        VzTrainingProvenance? r = side ?? meta;
        if (side is not null && meta is not null && (meta.EvaluationOnly || meta.Sources.Any(DataLicense.IsRestricted)) && !side.EvaluationOnly)
        {
            r = Merge([side, meta]);
            r.MixSummary = side.MixSummary; r.PretrainedFrom = side.PretrainedFrom;
        }
        if (r is not null) Seal(r);
        if ((r is null || !r.EvaluationOnly) && (File.Exists(Path.Combine(modelDir, MarkerFileName)) || File.Exists(Path.Combine(modelDir, EvaluationWeightsFileName))))
        {
            r = Merge([r ?? new(), Build([Marked(Path.GetFileName(modelDir))])]);
        }
        return r;
    }

    private static VzTrainingProvenance? ReadFromJsonFile(string path)
    {
        if (!File.Exists(path)) return null;
        try { return ReadFromManifest(File.ReadAllText(path)); }
        catch (IOException) { return null; }
    }

    public static VzTrainingProvenance? ReadFromManifest(string json)
    {
        try
        {
            if (JsonNode.Parse(json, null, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is not JsonObject o) return null;
            var node = o.FirstOrDefault(kv => string.Equals(kv.Key, MetaProperty, StringComparison.OrdinalIgnoreCase)).Value;
            if (node is null) return null;
            var p = node.Deserialize<VzTrainingProvenance>(JsonFileStore.Options);
            if (p is not null) Seal(p);
            return p;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { return null; }
    }

    public static void Save(string modelDir, VzTrainingProvenance p)
    {
        Seal(p);
        Directory.CreateDirectory(modelDir);
        JsonFileStore.Write(Path.Combine(modelDir, FileName), p);
        SyncMarker(modelDir, p);
    }

    public static void SyncMarker(string modelDir, VzTrainingProvenance? p)
    {
        var marker = Path.Combine(modelDir, MarkerFileName);
        if (p is { EvaluationOnly: true }) AtomicFileWriter.WriteAllText(marker, (p.RestrictionNote ?? DataLicense.EvaluationOnlyLabel) + Environment.NewLine);
        else if (File.Exists(marker)) File.Delete(marker);
    }

    /// <summary>把來源紀錄補寫進其他模組的 model-meta.json。</summary>
    public static void StampMeta(string modelDir, VzTrainingProvenance p)
    {
        var path = Path.Combine(modelDir, StudioFormat.ModelMetaFileName);
        if (!File.Exists(path)) return;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject o) return;
            foreach (var k in o.Select(kv => kv.Key).Where(k => string.Equals(k, MetaProperty, StringComparison.OrdinalIgnoreCase)).ToList()) o.Remove(k);
            o[MetaProperty] = JsonSerializer.SerializeToNode(p, JsonFileStore.Options);
            AtomicFileWriter.WriteAllText(path, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // model-meta.json 無法解析時保留原檔；training-provenance.json 仍在。
        }
    }

    /// <summary>讀取預訓練權重（.pt 或 .vzmodel）的來源紀錄。</summary>
    public static VzTrainingProvenance LoadForWeights(string weightsPath)
    {
        var full = Path.GetFullPath(weightsPath.Trim());
        var name = Path.GetFileName(full);
        VzTrainingProvenance? p = null;
        if (File.Exists(full + SidecarSuffix))
        {
            p = JsonFileStore.Read<VzTrainingProvenance>(full + SidecarSuffix, "權重授權紀錄");
            foreach (var s in p.Sources ?? [])
                if (!string.Equals(s.LicenseTier, DataLicense.Unrecorded, StringComparison.Ordinal) && s.Kind != "Own")
                    s.LicenseTier = DataLicense.Resolve(s.LicenseTier, s.License);
        }
        else if (full.EndsWith(".vzmodel", StringComparison.OrdinalIgnoreCase) && File.Exists(full))
        {
            try
            {
                using var zip = ZipFile.OpenRead(full);
                if (zip.GetEntry("manifest.json") is { } e)
                {
                    using var sr = new StreamReader(e.Open(), Encoding.UTF8);
                    p = ReadFromManifest(sr.ReadToEnd());
                }
            }
            catch (InvalidDataException) { }
        }
        else
        {
            var dir = Path.GetDirectoryName(full) ?? "";
            p = TryLoad(dir) ?? ReadFromJsonFile(Path.Combine(dir, "manifest.json"));
        }

        if (p is not null) p.Sources ??= [];
        if (DataLicense.HasEvaluationMark(full) || DataLicense.HasEvaluationMark(Path.GetDirectoryName(full) ?? ""))
        {
            if (p is null || !(p.Sources ?? []).Any(DataLicense.IsRestricted)) p = Merge([p ?? new(), Build([Marked(name)])]);
        }
        p ??= Build([new VzTrainingDataSource { SourceId = "weights:" + name, Name = name, Kind = "Weights", LicenseTier = DataLicense.Unrecorded, Usage = "Inherited" }]);
        Seal(p);
        return p;
    }

    // ---------- 訓練 ----------

    /// <summary>計算這次訓練會留下的來源紀錄。</summary>
    public static VzTrainingProvenance Collect(OpenProjectState project, ExternalSourceLookup lookup, string modelDir, TrainMode mode,
        string? pretrainedPath, IEnumerable<string> sampleIds, string? mixSummary = null, string? moduleName = null)
    {
        var counts = new Dictionary<string, (VzTrainingDataSource Src, HashSet<string> Ids)>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in sampleIds)
        {
            var src = lookup.Find(id) ?? Own(project);
            var key = src.SourceId;
            if (!counts.TryGetValue(key, out var g)) counts[key] = g = (src, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            g.Ids.Add(lookup.ImageIdOf(id ?? ""));
        }
        var list = counts.Values.OrderBy(g => g.Src.SourceId == OwnSourceId ? 0 : 1).ThenBy(g => g.Src.SourceId, StringComparer.Ordinal).Select(g =>
        {
            var c = g.Src.Clone(); c.SampleCount = g.Ids.Count; c.Usage = "Train"; c.StageId = null; return c;
        }).ToList();

        string? from = null;
        var inherited = new List<VzTrainingDataSource>();
        if (mode != TrainMode.Resume && !string.IsNullOrWhiteSpace(pretrainedPath))
        {
            from = Path.GetFileName(pretrainedPath.Trim());
            bool exists;
            try { exists = File.Exists(pretrainedPath.Trim()); } catch (ArgumentException) { exists = false; }
            if (exists) AddInherited(inherited, LoadForWeights(pretrainedPath), from);
        }
        else if (mode is TrainMode.Resume or TrainMode.Incremental)
        {
            var prev = TryLoad(modelDir);
            // 舊模型沒有紀錄，但工程裡有受限資料時保守繼承。
            if (prev is null && lookup.Any)
            {
                var guess = ForExport(project, modelDir);
                if (guess.EvaluationOnly) prev = guess;
            }
            if (prev is not null) { AddInherited(inherited, prev, moduleName ?? Path.GetFileName(modelDir)); from = prev.PretrainedFrom; }
        }
        // 同一份自家資料續訓時不重複列出。
        list.AddRange(inherited.Where(i => !list.Any(c => c.SourceId == i.SourceId && c.Name == i.Name && c.LicenseTier == i.LicenseTier && c.Sha256 == i.Sha256)));
        var p = Merge([new VzTrainingProvenance { Sources = list }]);
        p.PretrainedFrom = from;
        p.MixSummary = mixSummary;
        return p;
    }

    public static VzTrainingDataSource Own(OpenProjectState project) => new()
    {
        SourceId = OwnSourceId, Name = project.Document?.Name ?? "自家資料", Kind = "Own", License = "自有資料", LicenseTier = DataLicense.Commercial
    };

    private static Dictionary<string, (long Len, DateTime Time)> Fingerprint(string dir) =>
        !Directory.Exists(dir) ? [] : Directory.GetFiles(dir)
            .Where(f => f.EndsWith(".pt", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(f) == StudioFormat.ModelMetaFileName)
            .ToDictionary(f => f, f => (new FileInfo(f).Length, File.GetLastWriteTimeUtc(f)));

    /// <summary>進行中的紀錄寫法：訓練前先寫入新舊聯集，當機也不會遺失限制；失敗且沒動到權重才還原。</summary>
    public sealed class Scope
    {
        private readonly string _dir;
        private readonly VzTrainingProvenance? _prev;
        private readonly bool _hadSide;
        private readonly bool _wasRestricted;
        private readonly Dictionary<string, (long, DateTime)> _before;
        public VzTrainingProvenance Value { get; }

        public Scope(string modelDir, VzTrainingProvenance value, bool assumePreviousRestricted = false)
        {
            _dir = modelDir; Value = value;
            _prev = TryLoad(modelDir);
            _wasRestricted = _prev?.EvaluationOnly ?? assumePreviousRestricted;
            _hadSide = File.Exists(Path.Combine(modelDir, FileName));
            _before = Fingerprint(modelDir);
            var pending = _prev is null ? value : Merge([value, _prev]);
            pending.PretrainedFrom = value.PretrainedFrom; pending.MixSummary = value.MixSummary;
            if (pending.EvaluationOnly) Save(modelDir, pending);
        }

        public void Complete(bool saved)
        {
            if (saved)
            {
                // 限制狀態改變時，上一個模型殘留的附屬檢查點不能沿用。
                if (_wasRestricted != Value.EvaluationOnly)
                    foreach (var (f, b) in _before)
                    {
                        if (!f.EndsWith(".pt", StringComparison.OrdinalIgnoreCase) || !File.Exists(f)) continue;
                        if (b.Item1 != new FileInfo(f).Length || b.Item2 != File.GetLastWriteTimeUtc(f)) continue;
                        var n = Path.GetFileName(f);
                        bool best = n.EndsWith(".best.pt", StringComparison.OrdinalIgnoreCase);
                        if (!best && n != StudioFormat.LegacyModelWeightsFileName && n != StudioFormat.ModelEmaWeightsFileName && n != StudioFormat.ModelLastWeightsFileName) continue;
                        File.Delete(f);
                        if (best && n != StudioFormat.ModelBestWeightsFileName) BestCheckpointStore.RetainAfterTrain(_dir, n[..^8] + ".pt");
                    }
                Save(_dir, Value);
                return;
            }
            var after = Fingerprint(_dir);
            bool changed = after.Count != _before.Count || after.Any(kv => !_before.TryGetValue(kv.Key, out var b) || b != kv.Value);
            if (changed) return;
            if (_hadSide && _prev is not null) Save(_dir, _prev);
            else
            {
                var f = Path.Combine(_dir, FileName);
                if (File.Exists(f)) File.Delete(f);
                SyncMarker(_dir, _prev);
            }
        }
    }

    /// <summary>分割以外的訓練模組共用：檢查授權並記錄來源。</summary>
    public static NativeCallResult Guard(OpenProjectState project, Func<string> modelDir, TrainMode mode, string? pretrainedPath, IEnumerable<string> sampleIds, Func<NativeCallResult> train)
    {
        if (project is null) return train();
        string dir;
        VzTrainingProvenance p;
        try
        {
            dir = modelDir();
            var lookup = new ExternalSourceLookup(project);
            p = Collect(project, lookup, dir, mode, pretrainedPath, sampleIds);
            DataLicense.RequireEvaluationMode(p.Sources, lookup.Registry.EvaluationMode, "訓練");
        }
        catch (StudioException ex) when (File.Exists(ExternalDataRegistry.PathOf(project.RootPath)) || IsProvenanceError(ex))
        {
            return new NativeCallResult { Success = false, Message = ex.Message };
        }
        catch (StudioException) { return train(); }

        bool was;
        try { was = PreviousRestricted(project, dir); } catch (StudioException) { was = true; }
        var scope = new Scope(dir, p, was);
        NativeCallResult result;
        bool saved = false;
        try
        {
            result = train();
            saved = result.Success && NativeSegmentationBridge.DidSaveCheckpoint(result.Json);
            if (saved)
            {
                // 訓練核心可能已寫入部分載入說明；Complete 會用 p 覆寫，所以先合併回來。
                var after = TryLoad(dir);
                if (!string.IsNullOrWhiteSpace(after?.PartialLoadNote)) p.PartialLoadNote = after!.PartialLoadNote;
                if (!string.IsNullOrWhiteSpace(after?.PretrainedFrom) && string.IsNullOrWhiteSpace(p.PretrainedFrom))
                    p.PretrainedFrom = after!.PretrainedFrom;
            }
        }
        finally { scope.Complete(saved); }
        if (saved)
        {
            Save(dir, p);
            StampMeta(dir, p);
            return Annotate(result, p);
        }
        return result;
    }
    private static bool IsProvenanceError(StudioException ex) => ex.Message.StartsWith("已阻擋", StringComparison.Ordinal) || ex.Message.Contains("授權紀錄") || ex.Message.Contains("來源紀錄");

    /// <summary>資料夾裡現有的模型是否受限；舊模型保守推估。</summary>
    public static bool PreviousRestricted(OpenProjectState project, string dir) => TryLoad(dir)?.EvaluationOnly ?? ForExport(project, dir).EvaluationOnly;

    public static NativeCallResult Annotate(NativeCallResult r, VzTrainingProvenance p) => !p.EvaluationOnly ? r :
        new NativeCallResult { Success = r.Success, Json = r.Json, Message = (r.Message + " " + p.RestrictionNote).Trim() };

    // ---------- 匯出 ----------

    /// <summary>匯出用紀錄。舊模型沒有紀錄時：圖庫若有外部資料，保守地全部列入。</summary>
    public static VzTrainingProvenance ForExport(OpenProjectState project, string modelDir, string? stageId = null)
    {
        var p = TryLoad(modelDir);
        if (p is null)
        {
            var reg = ExternalDataRegistry.Load(project.RootPath);
            var ext = project.Catalog.Images.Select(reg.SourceOf).Where(s => s is not null).Select(s => s!.Clone()).DistinctBy(s => s.SourceId).ToList();
            if (ext.Count == 0)
            {
                var own = Own(project);
                own.Note = "舊模型，訓練時未記錄來源";
                p = Build([own]);
            }
            else
            {
                foreach (var s in ext) s.Note = "舊模型未記錄來源，保守列入工程內全部公開資料";
                p = Build(ext.Prepend(Own(project)));
            }
        }
        p = p.Clone();
        foreach (var s in p.Sources) s.StageId = stageId;
        return p;
    }

    public static string BlockMessage(VzTrainingProvenance p)
    {
        if (p.EvaluationOnly)
            return "已阻擋正式匯出。" + p.RestrictionNote + "\n如只要內部評估，請改用評估用匯出，檔名與 manifest 都會標示「僅評估」。若要出貨，請移除受限資料後從頭訓練。詳見 docs/授權受限資源移除指南.md。";
        if (BlocksUnrecordedRelease(p))
            return UnrecordedBlockMessage(p);
        return "已阻擋正式匯出。";
    }

    public static string EvaluationWarning(VzTrainingProvenance p) =>
        "【嚴重警告】" + p.RestrictionNote + "\n\n評估用匯出的檔名會加上「_僅評估」，manifest 也會註記。請勿交給客戶或放上產線。";

    /// <summary>檢查並填入匯出用途。回傳 false 表示必須阻擋。</summary>
    public static bool AuthorizeExport(VzTrainingProvenance? p, bool allowEvaluation)
    {
        if (p is null) return true;
        Seal(p);
        if (p.EvaluationOnly && !allowEvaluation) return false;
        if (!p.EvaluationOnly && BlocksUnrecordedRelease(p) && !allowEvaluation) return false;
        p.UnrecordedReleaseAllowed = p.HasUnrecordedWeights && LicenseExportPolicy.AllowUnrecordedWeightsForRelease;
        p.ExportPurpose = p.EvaluationOnly || (allowEvaluation && BlocksUnrecordedRelease(p)) ? "Evaluation" : "Release";
        if (p.HasUnrecordedWeights && LicenseExportPolicy.AllowUnrecordedWeightsForRelease && !string.IsNullOrWhiteSpace(LicenseExportPolicy.EnabledNote))
            p.RestrictionNote = string.IsNullOrWhiteSpace(p.RestrictionNote)
                ? LicenseExportPolicy.EnabledNote
                : p.RestrictionNote + " " + LicenseExportPolicy.EnabledNote;
        return true;
    }

    public static string Describe(VzTrainingProvenance? p)
    {
        if (p is null) return "此模型沒有訓練資料來源紀錄（舊模型）。";
        var lines = new List<string> { p.EvaluationOnly ? "【僅評估】" + p.RestrictionNote : "授權狀態：可商用" };
        if (!p.EvaluationOnly && (p.HasUnrecordedWeights || p.Sources.Any(s => s.LicenseTier == DataLicense.Unrecorded)))
            lines[0] = LicenseExportPolicy.AllowUnrecordedWeightsForRelease
                ? "授權狀態：部分來源沒有紀錄；偏好設定已允許正式匯出，出貨前請自行確認。"
                : "授權狀態：部分來源沒有紀錄，預設不可正式匯出。";
        if (!string.IsNullOrEmpty(p.PretrainedFrom)) lines.Add("母模型／預訓練起點：" + p.PretrainedFrom);
        if (!string.IsNullOrEmpty(p.PartialLoadNote)) lines.Add(p.PartialLoadNote);
        if (!string.IsNullOrEmpty(p.MixSummary)) lines.Add("混入：" + p.MixSummary);
        lines.AddRange(p.Sources.Select(s => $"・{(s.Usage == "Inherited" ? "〔繼承〕" : "")}{DataLicense.Describe(s)}" + (s.SampleCount > 0 ? $" {s.SampleCount} 張" : "")));
        return string.Join(Environment.NewLine, lines);
    }

    // ---------- 分割權重檔名 ----------

    public static string SegmentWeightsIn(string dir)
    {
        var marked = Path.Combine(dir, EvaluationWeightsFileName);
        return File.Exists(marked) ? marked : Path.Combine(dir, StudioFormat.ModelWeightsFileName);
    }

    /// <summary>依是否僅評估，切換分割主權重的檔名。</summary>
    public static void RenameSegmentWeights(string dir, bool evaluationOnly)
    {
        var plain = Path.Combine(dir, StudioFormat.ModelWeightsFileName);
        var marked = Path.Combine(dir, EvaluationWeightsFileName);
        var (src, dst) = evaluationOnly ? (plain, marked) : (marked, plain);
        if (!File.Exists(src)) return;
        var time = File.GetLastWriteTimeUtc(src);
        File.Move(src, dst, overwrite: true);
        File.SetLastWriteTimeUtc(dst, time);
    }
}
