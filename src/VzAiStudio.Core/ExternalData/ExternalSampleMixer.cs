using System.Security.Cryptography;
using System.Text;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.ExternalData;

public sealed record ExternalMixResult(IReadOnlyList<SegmentationTrainSample> Train, IReadOnlyList<SegmentationTrainSample>? Validation, string? Summary);

/// <summary>把公開樣本依比例與權重混進自家訓練樣本。</summary>
public static class ExternalSampleMixer
{
    public static ExternalMixResult Apply(ExternalSourceLookup lookup, ExternalMixSettings mix,
        IReadOnlyList<SegmentationTrainSample> train, IReadOnlyList<SegmentationTrainSample>? validation)
    {
        if (!lookup.Any) return new(train, validation, null);
        mix.Clamp();
        var own = train.Where(s => lookup.Find(s.ImageId) is null).ToList();
        var ext = train.Where(s => lookup.Find(s.ImageId) is not null).ToList();

        IReadOnlyList<SegmentationTrainSample>? val = validation;
        if (mix.ValidateOnOwnOnly && validation is not null)
            val = validation.Where(s => lookup.Find(s.ImageId) is null).ToList();

        // 全部都是公開資料時是預訓練工程，混入設定沒有意義。
        if (own.Count == 0 || ext.Count == 0)
            return new(train, val, mix.ValidateOnOwnOnly && val?.Count != validation?.Count ? $"驗證排除公開樣本 {validation!.Count - val!.Count} 個" : null);
        if (mix.IsDefault) return new(train, val, $"全部混入：自家 {own.Count}、公開 {ext.Count} 個樣本");

        double target = ext.Count * mix.Weight;
        if (mix.MaxRatio is double r) target = Math.Min(target, own.Count * r);
        int n = (int)Math.Round(target, MidpointRounding.AwayFromZero);

        // 固定順序的分層排列：有缺陷與無缺陷交錯，少量抽取也保有原本比例。
        var order = Stratify(ext, mix.Seed);
        var picked = new List<SegmentationTrainSample>(n);
        for (int i = 0; i < n; i++) picked.Add(order[i % order.Count]);
        return new(own.Concat(picked).ToList(), val, $"{mix.Describe()}；實際自家 {own.Count}、公開 {n} 個樣本（可用 {ext.Count}）");
    }

    private static List<SegmentationTrainSample> Stratify(List<SegmentationTrainSample> ext, int seed)
    {
        string Key(SegmentationTrainSample s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed + "|" + s.ImageId)));
        var groups = ext.GroupBy(s => s.Label.Any(v => v != 0)).Select(g => g.OrderBy(Key, StringComparer.Ordinal).ToList()).ToList();
        return groups.SelectMany(g => g.Select((s, i) => (s, pos: (i + 0.5) / g.Count)))
            .OrderBy(x => x.pos).Select(x => x.s).ToList();
    }
}

/// <summary>單一資料來源的評估結果。</summary>
public sealed class SourceEvaluationGroup
{
    public string SourceId { get; set; } = "";
    public string SourceName { get; set; } = "";
    public bool IsExternal { get; set; }
    public int TrainCount { get; set; }
    public int TestCount { get; set; }
    public AggregateMetrics Aggregate { get; set; } = new();
    public int TestFgImages { get; set; }
    public int TestDetected { get; set; }
    public int TestOkImages { get; set; }
    public int TestFalseAlarm { get; set; }

    public string Describe() =>
        $"{SourceName}：訓練 {TrainCount} 張／測試 {TestCount} 張" +
        (TestCount > 0 ? $"，測試像素召回 {Aggregate.TestRecall:P1}、精確率 {Aggregate.TestPrecision:P1}，檢出 {TestDetected}/{TestFgImages}，過殺 {TestFalseAlarm}/{TestOkImages}" : $"，訓練像素召回 {Aggregate.TrainRecall:P1}、精確率 {Aggregate.TrainPrecision:P1}");
}

public static class SourceEvaluation
{
    /// <summary>依資料來源分開評估。沒有公開資料時回傳 null。</summary>
    public static List<SourceEvaluationGroup>? Evaluate(OpenProjectState project, string nodeId,
        IReadOnlyList<EvaluationImageSample> samples, IReadOnlyDictionary<byte, string> classNames)
    {
        var lookup = new ExternalSourceLookup(project);
        if (!lookup.Any) return null;
        var groups = samples.GroupBy(s => lookup.Find(s.ImageId)?.SourceId ?? TrainingProvenanceStore.OwnSourceId, StringComparer.OrdinalIgnoreCase).ToList();
        if (groups.All(g => g.Key == TrainingProvenanceStore.OwnSourceId)) return null;
        return groups.OrderBy(g => g.Key == TrainingProvenanceStore.OwnSourceId ? 0 : 1).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g =>
        {
            var list = g.ToList();
            var src = lookup.Find(list[0].ImageId);
            var res = new SourceEvaluationGroup
            {
                SourceId = g.Key,
                SourceName = src is null ? "自家資料" : $"{ExternalImageTag.Label}：{src.Name}",
                IsExternal = src is not null,
                TrainCount = list.Count(s => s.InTrainSet),
                TestCount = list.Count(s => s.InTestSet),
                Aggregate = SegmentationEvaluationEngine.Evaluate(nodeId, list, classNames).Aggregate
            };
            foreach (var s in list.Where(s => s.InTestSet))
            {
                bool gt = Has(s.GroundTruth, s.Ignore), pr = Has(s.Prediction, s.Ignore);
                if (gt) { res.TestFgImages++; if (pr) res.TestDetected++; }
                else { res.TestOkImages++; if (pr) res.TestFalseAlarm++; }
            }
            return res;
        }).ToList();
    }

    private static bool Has(ushort[] a, byte[]? ignore)
    {
        for (int i = 0; i < a.Length; i++) if (a[i] != 0 && (ignore is null || i >= ignore.Length || ignore[i] == 0)) return true;
        return false;
    }

    public static string Describe(IReadOnlyList<SourceEvaluationGroup>? groups) =>
        groups is null || groups.Count == 0 ? "尚無依來源分開的評估結果。評估樣本中含公開資料時才會產生。" : string.Join(Environment.NewLine, groups.Select(g => g.Describe()));
}

/// <summary>把訓練好的分割模型存成可攜的預訓練檔。</summary>
public static class PretrainedModelPublisher
{
    public sealed record Published(string WeightsPath, bool EvaluationOnly, string Message);

    /// <summary>輸出 名稱.pt、名稱.pt.license.json 與 model-meta.json 到獨立子資料夾，讓另一個工程以 PretrainedModelPath 載入。</summary>
    public static Published Publish(OpenProjectState project, string nodeId, string parentDir, string name)
    {
        var svc = new SegmentationTrainingService();
        var dir = SegmentationTrainingService.NodeDir(project.RootPath, nodeId);
        var weights = SegmentationTrainingService.WeightsPath(project.RootPath, nodeId);
        var meta = svc.TryLoadMeta(project.RootPath, nodeId);
        if (meta is null || !File.Exists(weights)) throw new StudioException("此分割節點尚未訓練出模型，無法存成預訓練模型。");

        var prov = TrainingProvenanceStore.ForExport(project, dir);
        prov.ExportPurpose = "Pretraining";
        var safe = VzAiStudio.Core.IO.NameRules.SanitizeFileName(string.IsNullOrWhiteSpace(name) ? "pretrained" : name.Trim());
        if (prov.EvaluationOnly && !safe.Contains(DataLicense.EvaluationOnlyLabel)) safe += "_" + DataLicense.EvaluationOnlyLabel;
        var outDir = Path.Combine(parentDir, safe);
        if (Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any())
            throw new StudioException($"資料夾已存在且不是空的：{outDir}。請換個名稱。");
        Directory.CreateDirectory(outDir);
        var dst = Path.Combine(outDir, safe + ".pt");
        VzAiStudio.Core.IO.JsonFileStore.Write(dst + TrainingProvenanceStore.SidecarSuffix, prov);
        TrainingProvenanceStore.Save(outDir, prov);
        meta.TrainingData = prov;
        meta.WeightsFile = Path.GetFileName(dst);
        VzAiStudio.Core.IO.JsonFileStore.Write(Path.Combine(outDir, VzAiStudio.Core.Format.StudioFormat.ModelMetaFileName), meta);
        VzAiStudio.Core.IO.AtomicFileWriter.CopyFileAtomic(weights, dst);
        var msg = $"已存成預訓練模型：{dst}\n微調時請使用相同設定：架構 {meta.Architecture}、骨幹 {meta.Backbone}、通道 {meta.ChannelMode}、最大類別編號 {meta.NumClasses - 1}。";
        if (prov.EvaluationOnly) msg += "\n" + prov.RestrictionNote;
        return new Published(dst, prov.EvaluationOnly, msg);
    }

    /// <summary>讀取預訓練來源的分割結構；讀不到回傳 null。</summary>
    public static ModelMetaDocument? TryReadMeta(string weightsPath)
    {
        try
        {
            if (!weightsPath.Trim().EndsWith(".pt", StringComparison.OrdinalIgnoreCase)) return null;
            var dir = Path.GetDirectoryName(Path.GetFullPath(weightsPath.Trim())) ?? "";
            return VzAiStudio.Core.IO.JsonFileStore.TryRead<ModelMetaDocument>(Path.Combine(dir, VzAiStudio.Core.Format.StudioFormat.ModelMetaFileName), "預訓練模型資料", out _);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    /// <summary>架構、骨幹、寬度倍率不同時無法微調。通道與類別數不同改走部分載入，不在這裡阻擋。</summary>
    public static List<string> CheckCompatibility(string weightsPath, ModelMetaDocument target)
    {
        var diff = new List<string>();
        var m = TryReadMeta(weightsPath);
        if (m is null) return diff;
        void Cmp(string what, string a, string b) { if (!string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) diff.Add($"{what}：預訓練模型為 {a}，目前為 {b}"); }
        Cmp("架構", m.Architecture, target.Architecture);
        Cmp("骨幹", SegmentationBackboneHelper.NormalizeWireName(m.Backbone), SegmentationBackboneHelper.NormalizeWireName(target.Backbone));
        Cmp("寬度倍率", m.WidthMultiplier.ToString("0.###"), target.WidthMultiplier.ToString("0.###"));
        return diff;
    }

    /// <summary>通道或類別數不一致時的繁中說明；完全相符則回傳空。</summary>
    public static string DescribePartialLoad(string weightsPath, ModelMetaDocument target)
    {
        var src = PartialWeightLoad.TryRead(weightsPath);
        if (src is null)
        {
            var m = TryReadMeta(weightsPath);
            if (m is null) return "";
            src = new PartialWeightLoad.SourceStructure
            {
                Architecture = m.Architecture,
                Backbone = m.Backbone,
                WidthMultiplier = m.WidthMultiplier,
                ChannelMode = m.ChannelMode,
                NumClasses = m.NumClasses
            };
        }
        var text = PartialWeightLoad.DescribeMismatch(src, target.ChannelMode, target.NumClasses, target.Architecture);
        return text.Contains("不同", StringComparison.Ordinal) ? text : "";
    }

    /// <summary>把預訓練模型的結構套到訓練設定。通道模式維持目前工程設定，以便 1／3 通道母模型仍可微調。</summary>
    public static void ApplyStructure(ModelMetaDocument m, SegmentationTrainConfig c)
    {
        if (Enum.TryParse<SegmentationArchitecture>(m.Architecture, true, out var a)) c.Architecture = a;
        c.Backbone = SegmentationBackboneHelper.FromWireName(m.Backbone);
        c.WidthMultiplier = m.WidthMultiplier;
        c.ColorPreprocessMode = m.ColorPreprocessMode;
        if (c.CustomInputWidth is not > 0 || c.CustomInputHeight is not > 0)
        {
            c.PrecisionMode = PrecisionLevelMode.Manual;
            c.CustomInputWidth = m.InputWidth;
            c.CustomInputHeight = m.InputHeight;
        }
    }
}
