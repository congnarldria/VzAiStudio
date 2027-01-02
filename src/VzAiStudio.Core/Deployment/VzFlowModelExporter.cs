using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Runtime.Pipeline;
using Rt = VzAiStudio.Runtime;

namespace VzAiStudio.Core.Deployment;

/// <summary>匯出前的流程檢查結果。</summary>
public sealed class VzFlowExportPlan
{
    /// <summary>依執行順序排列的階段說明。</summary>
    public List<string> Steps { get; } = [];
    /// <summary>流程末端名稱；多於一個時匯出前應提醒使用者。</summary>
    public List<string> Endpoints { get; } = [];
    public List<string> Warnings { get; } = [];
    /// <summary>無法匯出的原因；有值時不能匯出。</summary>
    public string? Error { get; internal set; }
    public bool HasMultipleEndpoints => Endpoints.Count > 1;
    public bool CanExport => Error is null;
    /// <summary>各階段的訓練資料來源與授權。</summary>
    public Rt.VzTrainingProvenance? TrainingData => Manifest.TrainingData;
    /// <summary>含受限資料，只能以評估用途匯出。</summary>
    public bool EvaluationOnly => Manifest.TrainingData?.EvaluationOnly == true;
    /// <summary>正式匯出被授權規則阻擋（受限資料，或未記錄授權的外部權重且尚未在設定中開啟）。</summary>
    public bool BlocksReleaseExport => EvaluationOnly || ExternalData.TrainingProvenanceStore.BlocksUnrecordedRelease(Manifest.TrainingData);
    /// <summary>實際寫入的路徑（評估用匯出會加上「_僅評估」）。</summary>
    public string OutputPath { get; internal set; } = "";

    /// <summary>多末端提示文字；只有一個末端時為空字串。</summary>
    public string EndpointWarning => HasMultipleEndpoints
        ? $"此流程有 {Endpoints.Count} 個末端：{string.Join("、", Endpoints)}。\n匯出後一次呼叫會把所有分支都跑完，結果合併在同一份回傳中；任一分支判 NG，最終就是 NG。"
        : "";

    /// <summary>流程摘要文字，供畫面顯示。</summary>
    public string Describe() => Error is not null ? "目前無法匯出：" + Error : string.Join(Environment.NewLine, Steps.Select((s, i) => $"{i + 1}. {s}"));

    /// <summary>需要使用者在匯出前確認的內容；沒有時為空字串。</summary>
    public string ConfirmationText => string.Join(Environment.NewLine + Environment.NewLine,
        new[] { EndpointWarning, Warnings.Count == 0 ? "" : string.Join(Environment.NewLine, Warnings.Select(w => "・" + w)) }.Where(s => s.Length > 0));

    internal Rt.VzModelManifest Manifest { get; } = new() { FormatVersion = Rt.VzModelManifest.FlowFormatVersion, CompatibilityNote = VzModelPackager.CompatibilityNote };
    internal Rt.VzRuntimeConfig Config { get; } = new() { DeviceMode = Rt.VzDeviceMode.Auto, CpuThreadMode = "auto", StageConfigs = [], NgWhenNoInstance = true };
    internal Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>把整條流程（各 AI 模組、視圖轉換、綜合判定）匯出成單一 .vzmodel（格式版本 2）。</summary>
public static class VzFlowModelExporter
{
    private static readonly ComputeDeviceDecision ExportDevice = new() { Success = true, Requested = ComputeDeviceMode.Cpu, Resolved = ComputeDeviceMode.Cpu, CpuThreads = 1 };

    /// <summary>檢查流程並列出將匯出的內容，不寫檔。錯誤放在 <see cref="VzFlowExportPlan.Error"/>。</summary>
    public static VzFlowExportPlan Inspect(OpenProjectState project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var plan = new VzFlowExportPlan();
        try { Build(project, plan); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { plan.Error = ex.Message; }
        return plan;
    }

    /// <summary>匯出整條流程。先寫暫存檔再取代目標，取消或失敗都不會破壞既有檔案。</summary>
    /// <param name="progress">回報（說明、已完成、總數）。</param>
    public static VzFlowExportPlan Export(OpenProjectState project, string destinationPath, Action<string, int, int>? progress = null, CancellationToken cancellationToken = default, bool allowEvaluationOnly = false)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (string.IsNullOrWhiteSpace(destinationPath)) throw new VzModelException("匯出路徑不可空白。");
        cancellationToken.ThrowIfCancellationRequested();
        var plan = new VzFlowExportPlan();
        try { Build(project, plan); }
        catch (Exception ex) when (ex is not VzModelException and not OperationCanceledException) { throw new VzModelException(ex.Message, ex); }

        if (!ExternalData.TrainingProvenanceStore.AuthorizeExport(plan.Manifest.TrainingData, allowEvaluationOnly))
            throw new VzModelException(ExternalData.TrainingProvenanceStore.BlockMessage(plan.Manifest.TrainingData!));
        string full = Path.GetFullPath(plan.BlocksReleaseExport ? ExternalData.DataLicense.MarkFileName(destinationPath) : destinationPath);
        plan.OutputPath = full;
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        string temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        int total = plan.Files.Count + 1, done = 0;
        try
        {
            using (var fs = File.Create(temp))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, false, new UTF8Encoding(false)))
            {
                WriteText(zip, VzModelPackager.ManifestFileName, Rt.VzRuntimeJson.Serialize(plan.Manifest));
                WriteText(zip, VzModelPackager.RuntimeConfigFileName, Rt.VzRuntimeJson.Serialize(plan.Config));
                var buffer = new byte[1 << 20];
                foreach (var (name, path) in plan.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var owner = plan.Manifest.Stages.FirstOrDefault(s => s.WeightsFile == name || s.Flow?.AuxiliaryFile == name);
                    progress?.Invoke($"正在封裝「{owner?.Name ?? name}」的模型權重…", done, total);
                    cancellationToken.ThrowIfCancellationRequested();
                    using var src = File.OpenRead(path);
                    using var dst = zip.CreateEntry(VzModelPackager.WeightsFolderName + "/" + name, CompressionLevel.NoCompression).Open();
                    int n;
                    while ((n = src.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        dst.Write(buffer, 0, n);
                    }
                    done++;
                }
            }
            progress?.Invoke("正在寫入 .vzmodel…", done, total);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, full, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new VzModelException($"匯出 .vzmodel 失敗：{ex.Message}", ex);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return plan;
    }

    /// <summary>讀取 .vzmodel 的格式版本與整條流程清單。</summary>
    public static Rt.VzModelManifest ReadManifest(string path)
    {
        using var zip = VzModelPackager.OpenRead(path);
        var entry = zip.GetEntry(VzModelPackager.ManifestFileName) ?? throw new VzModelException(".vzmodel 缺少 manifest.json。");
        using var r = new StreamReader(entry.Open(), Encoding.UTF8);
        return Rt.VzRuntimeJson.Deserialize<Rt.VzModelManifest>(r.ReadToEnd(), "manifest.json");
    }

    internal static int PeekFormatVersion(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return 0;
            foreach (var p in doc.RootElement.EnumerateObject())
                if (string.Equals(p.Name, "formatVersion", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out int v))
                    return v;
        }
        catch (JsonException) { } // 交給原本的反序列化回報錯誤。
        return 0;
    }

    private static void WriteText(ZipArchive zip, string name, string text)
    {
        using var w = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        w.Write(text);
    }

    private static VzJsonBlock Block<T>(T value) => new(JsonSerializer.Serialize(value, JsonFileStore.Options));

    private static void Build(OpenProjectState project, VzFlowExportPlan plan)
    {
        var flow = project.Flow;
        var (ok, order, message) = FlowGraph.TopologicalSort(flow);
        if (!ok) throw new VzModelException(message);
        var input = FlowGraph.FindInputNode(flow) ?? throw new VzModelException("流程缺少輸入節點。");
        var reachable = FlowGraph.CollectReachableFromInput(flow);
        foreach (var n in flow.Nodes.Where(n => !reachable.Contains(n.Id)))
            plan.Warnings.Add($"「{n.DisplayName}」沒有連到輸入，不匯出。");
        var nodes = order.Where(reachable.Contains).Select(id => FlowGraph.FindNode(flow, id)!).Where(n => n.Id != input.Id).ToList();
        var spec = new VzFlowSpec { ProjectName = project.Document.Name, InputNodeId = input.Id, InputNodeName = input.DisplayName };
        plan.Manifest.Flow = spec;

        var unsupported = nodes.Where(n => n.Enabled && n.TypeId is not (ToolRegistry.ViewConverterTypeId or ToolRegistry.IntegrationTypeId)
            && !VzModuleModelExporter.NativeModuleTypeIds.Contains(n.TypeId)).ToList();
        if (unsupported.Count > 0)
            throw new VzModelException("下列模組無法在產線 .vzmodel 中執行，請移除或停用後再匯出：" + string.Join("、", unsupported.Select(n => $"{n.DisplayName}（{n.TypeId}）")));

        // 每個節點輸出所對應的階段；停用的節點沿用其上游。
        var outputOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [input.Id] = "" };
        var stages = new Dictionary<string, Rt.VzPipelineStageSpec>(StringComparer.OrdinalIgnoreCase);
        bool UsedDownstream(FlowNodeRecord n) => FlowGraph.CollectDescendants(flow, n.Id).Select(id => FlowGraph.FindNode(flow, id))
            .Any(d => d is { Enabled: true } && VzModuleModelExporter.NativeModuleTypeIds.Contains(d.TypeId));

        int index = 0;
        foreach (var node in nodes.Where(n => n.TypeId != ToolRegistry.IntegrationTypeId))
        {
            var parents = FlowGraph.Incoming(flow, node.Id).Where(e => outputOf.ContainsKey(e.FromNodeId)).ToList();
            string up = parents.Count > 0 ? outputOf[parents[0].FromNodeId] : "";
            outputOf[node.Id] = up;
            if (!node.Enabled) { plan.Warnings.Add($"「{node.DisplayName}」已停用，不匯出。"); continue; }
            if (parents.Count > 1) throw new VzModelException($"「{node.DisplayName}」有多條上游連線，產線流程不支援。");

            var stage = new Rt.VzPipelineStageSpec { Id = node.Id, Name = string.IsNullOrWhiteSpace(node.DisplayName) ? node.Id : node.DisplayName, SourceStageId = up, Backbone = "", Flow = new VzFlowStageSpec { TypeId = node.TypeId, InputStageId = up } };
            var cfg = new VzFlowStageConfig { StageId = node.Id, StageName = stage.Name };
            if (node.TypeId == ToolRegistry.ViewConverterTypeId)
            {
                if (!UsedDownstream(node)) continue;
                stage.Kind = Rt.VzPipelineStageKind.Crop;
                string desc = BuildCrop(project, node, parents.Count > 0 ? parents[0].FromNodeId : input.Id, stages, stage, cfg, plan);
                plan.Steps.Add($"{stage.Name}：{desc}");
            }
            else
            {
                BuildModel(project, node, ++index, stage, cfg, plan);
                if (FlowNodeRoles.Supports(node.TypeId) && node.Role == FlowNodeRole.LocateTarget) stage.Flow.Role = VzStageRole.Instance;
                plan.Steps.Add($"{stage.Name}（{node.TypeId}，{stage.Flow.TrainInputWidth}×{stage.Flow.TrainInputHeight}）" + (node.Role == FlowNodeRole.LocateTarget ? "：定位目標" : ""));
            }
            stages[node.Id] = stage;
            outputOf[node.Id] = node.Id;
            plan.Manifest.Stages.Add(stage);
            plan.Config.StageConfigs!.Add(cfg);
        }

        var first = plan.Manifest.Stages.FirstOrDefault(s => VzFlowEngine.IsModel(s.Kind)) ?? throw new VzModelException("流程中沒有可匯出的 AI 模組。");
        var m = plan.Manifest;
        m.Backbone = first.Backbone; m.InputChannels = first.InputChannels; m.ClassCount = first.Flow!.ClassCount;
        m.Classes = first.Classes.Select(c => new Rt.VzModelClassSpec { Id = c.Id, Name = c.Name }).ToList();
        m.TrainInputWidth = plan.Config.InputWidth = first.Flow.TrainInputWidth;
        m.TrainInputHeight = plan.Config.InputHeight = first.Flow.TrainInputHeight;

        var leaves = nodes.Where(n => n.Enabled && (n.TypeId == ToolRegistry.IntegrationTypeId || stages.ContainsKey(n.Id))
            && !FlowGraph.CollectDescendants(flow, n.Id).Select(id => FlowGraph.FindNode(flow, id))
                .Any(d => d is { Enabled: true } && (d.TypeId == ToolRegistry.IntegrationTypeId || stages.ContainsKey(d.Id)))).ToList();
        foreach (var leaf in leaves) { spec.Endpoints.Add(leaf.Id); plan.Endpoints.Add(leaf.DisplayName); }

        foreach (var node in nodes.Where(n => n.TypeId == ToolRegistry.IntegrationTypeId))
        {
            if (!node.Enabled) { plan.Warnings.Add($"「{node.DisplayName}」已停用，不匯出。"); continue; }
            BuildJudgment(project, node, stages, plan);
        }
        if (spec.DecisionMode == VzDecisionMode.AnyDefect)
            plan.Steps.Add("判定：有任何缺陷即為 NG");

        // 彙整各階段的訓練資料來源。
        var sources = plan.Files.Values.Select(f => Path.GetDirectoryName(f)!).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(d => ExternalData.TrainingProvenanceStore.ForExport(project, d, Path.GetFileName(d))).ToList();
        if (sources.Count > 0)
        {
            var all = ExternalData.TrainingProvenanceStore.Merge(sources);
            string? Join(Func<Rt.VzTrainingProvenance, string?> g)
            {
                if (sources.Count == 1) return g(sources[0]);
                var j = string.Join("；", sources.Where(s => !string.IsNullOrEmpty(g(s))).Select(s => $"{s.Sources.FirstOrDefault()?.StageId}：{g(s)}"));
                return j.Length == 0 ? null : j;
            }
            all.MixSummary = Join(s => s.MixSummary);
            all.PretrainedFrom = Join(s => s.PretrainedFrom);
            plan.Manifest.TrainingData = all;
        }

        // 用 SDK 實際的解析器驗證一次，確保匯出的檔案載得進去。
        plan.Config.Clamp();
        _ = new VzFlowEngine(Rt.VzRuntimeJson.Deserialize<Rt.VzModelManifest>(Rt.VzRuntimeJson.Serialize(m), "manifest.json"),
            Rt.VzRuntimeJson.Deserialize<Rt.VzRuntimeConfig>(Rt.VzRuntimeJson.Serialize(plan.Config), "runtime_config.json"),
            plan.Files, Rt.VzDeviceMode.Cpu, false, 1, VzNativeBackend.Instance);
    }

    private static bool IsCropped(Dictionary<string, Rt.VzPipelineStageSpec> stages, string id)
    {
        while (!string.IsNullOrEmpty(id) && stages.TryGetValue(id, out var s))
        {
            if (s.Flow!.Crop is { Mode: not VzCropMode.PassThrough }) return true;
            id = s.Flow.InputStageId;
        }
        return false;
    }

    private static string BuildCrop(OpenProjectState project, FlowNodeRecord node, string parentId, Dictionary<string, Rt.VzPipelineStageSpec> stages,
        Rt.VzPipelineStageSpec stage, VzFlowStageConfig cfg, VzFlowExportPlan plan)
    {
        var doc = new ViewConverterService().PeekOrDefault(project.RootPath, node.Id);
        var crop = stage.Flow!.Crop = new VzCropSpec();
        if (DynamicCropResolver.IsActive(project.RootPath, project.Flow, node.Id, doc))
        {
            var s = doc.DynamicCrop.Clone();
            s.Clamp();
            if (!stages.TryGetValue(parentId, out var src) || !VzFlowEngine.ProducesComponents(src.Kind))
                throw new VzModelException($"「{node.DisplayName}」啟用了動態裁切，但前一個模組不是已啟用的分割、非監督分割、檢測或定位。");
            bool nested = IsCropped(stages, src.Id);
            if (nested && src.Kind is Rt.VzPipelineStageKind.Detection or Rt.VzPipelineStageKind.Location)
                throw new VzModelException($"「{node.DisplayName}」的上游「{src.Name}」本身已在裁切視圖內執行，檢測與定位只支援在整張圖上做動態裁切。");
            if (nested && !s.EnableRotation)
                plan.Warnings.Add($"「{node.DisplayName}」位於多層裁切中：餘量超出上層裁切範圍的部分，工作站與 SDK 的處理可能略有不同。");
            if (s.EnableRotation && src.Kind is Rt.VzPipelineStageKind.Detection or Rt.VzPipelineStageKind.Location)
                plan.Warnings.Add($"「{node.DisplayName}」的上游只輸出方框，旋轉轉正不會生效。");
            stage.Flow.Crop = DynamicCropResolver.ToSpec(s);
            DynamicCropResolver.FillConfig(s, cfg);
            if (FlowGraph.FindNode(project.Flow, parentId)?.Role == FlowNodeRole.Defect)
                plan.Warnings.Add($"「{src.Name}」的角色設為「找缺陷」，它裁切用的區塊也會計入缺陷。若用途是找個體，請把角色改成「定位目標」。");
            else
                src.Flow!.Role = VzStageRole.Instance;
            return $"依「{src.Name}」的每個區塊動態裁切，餘量 {s.Padding} px，旋轉轉正{(s.EnableRotation ? "開" : "關")}";
        }
        if (doc.LocationAlign is { Enabled: true })
            throw new VzModelException($"「{node.DisplayName}」使用定位對齊，產線 .vzmodel 尚未支援；請改用「依上游結果動態裁切」。");

        var parent = FlowGraph.FindNode(project.Flow, parentId);
        bool plainPass = true;
        string desc = "沿用輸入影像";
        var snapshots = doc.Applied ? doc.LastApplied.Where(a => a.Views.Count > 0).ToList() : [];
        if (snapshots.Any(a => a.Views.Any(v => v.Source != ViewSourceKind.Default)))
        {
            var basis = snapshots[0];
            string Key(AppliedViewSnapshot a) => string.Join(";", a.Views.Select(v =>
            {
                var (w, h) = ViewImageCropper.GetOutputSize(v);
                return FormattableString.Invariant($"{v.Cx:0.##},{v.Cy:0.##},{w},{h},{v.AngleDeg:0.##}");
            }));
            if (snapshots.Any(a => Key(a) != Key(basis)))
                throw new VzModelException($"「{node.DisplayName}」在各張影像套用的視圖位置不同，產線無法決定用哪一組。請統一固定視圖，或改用動態裁切。");
            if (IsCropped(stages, stage.Flow.InputStageId))
                throw new VzModelException($"「{node.DisplayName}」的固定視圖位於另一層裁切之後，產線流程不支援。");
            foreach (var v in basis.Views)
            {
                var (w, h) = ViewImageCropper.GetOutputSize(v);
                crop.FixedViews.Add(new VzFixedView { CenterX = v.Cx, CenterY = v.Cy, Width = w, Height = h, AngleDeg = v.AngleDeg });
            }
            crop.Mode = VzCropMode.Fixed;
            plainPass = false;
            desc = $"{crop.FixedViews.Count} 個固定視圖";
            if (FlowGraph.Outgoing(project.Flow, node.Id).Any(e => FlowGraph.FindNode(project.Flow, e.ToNodeId)?.TypeId == "segment"))
                plan.Warnings.Add($"「{node.DisplayName}」使用固定視圖；分割訓練畫面仍以整張圖訓練與推理，匯出後則在固定視圖內推理。");
        }
        if (plainPass && parent is not null && DynamicCropResolver.IsSupportedSource(parent.TypeId))
            plan.Warnings.Add($"「{node.DisplayName}」接在「{parent.DisplayName}」之後但沒有啟用動態裁切，下游會直接處理同一張影像" +
                (parent.TypeId == "location" || parent.Role == FlowNodeRole.LocateTarget ? "。" : $"，「{parent.DisplayName}」的結果也會被當成缺陷。請到視圖轉換勾選「依上游結果動態裁切」。"));
        return desc;
    }

    private static void BuildModel(OpenProjectState project, FlowNodeRecord node, int index, Rt.VzPipelineStageSpec stage, VzFlowStageConfig cfg, VzFlowExportPlan plan)
    {
        string root = project.RootPath, id = node.Id;
        var f = stage.Flow!;
        var (kind, weightsName, backbone) = VzModuleModelExporter.ResolveModule(node.TypeId);
        stage.Kind = (Rt.VzPipelineStageKind)Enum.Parse(typeof(Rt.VzPipelineStageKind), kind.ToString());
        string dir = Path.Combine(root, StudioFormat.ModelsFolderName, id);
        string weights = node.TypeId == "segment" ? SegmentationTrainingService.WeightsPath(root, id) : BestCheckpointStore.ResolveInferWeights(dir, weightsName);
        if (!File.Exists(weights) || new FileInfo(weights).Length <= 0)
            throw new VzModelException($"「{node.DisplayName}」尚未訓練或找不到權重檔 {Path.GetFileName(weights)}，已拒絕匯出假模型。");
        // 各模組權重同名，加上序號避免互相覆蓋，並維持純 ASCII。
        stage.WeightsFile = $"stage{index}_{Path.GetFileName(weights).Replace(ExternalData.DataLicense.EvaluationOnlyLabel, ExternalData.DataLicense.EvaluationOnlyAscii)}";
        plan.Files[stage.WeightsFile] = weights;
        if (node.TypeId == "segment")
        {
            var cpuPt = Path.Combine(dir, "model.vzseg.cpu.pt");
            var cpuJson = Path.Combine(dir, "model.vzseg.cpu.json");
            if (File.Exists(cpuPt) && File.Exists(cpuJson))
            {
                var stem = Path.GetFileNameWithoutExtension(stage.WeightsFile);
                plan.Files[stem + ".cpu.pt"] = cpuPt;
                plan.Files[stem + ".cpu.json"] = cpuJson;
            }
        }

        string json;
        void Classes(IEnumerable<(int Id, string Name)> c) => stage.Classes = c.Select(x => new Rt.VzModelClassSpec { Id = x.Id, Name = x.Name }).ToList();
        switch (node.TypeId)
        {
            case "segment":
            {
                var svc = new SegmentationTrainingService();
                var meta = svc.TryLoadMeta(root, id) ?? throw new VzModelException($"「{node.DisplayName}」缺少模型中繼資料 {StudioFormat.ModelMetaFileName}。");
                var infer = svc.LoadThresholdsOrDefault(root, id);
                // 流程節點若指定了判定方式，匯出時覆寫推理參數，讓工作站與 SDK 用同一套規則。
                if (node.LabelDecisionMode.HasValue)
                    infer.LabelDecisionMode = node.LabelDecisionMode.Value;
                infer.Clamp();
                json = SegmentationTrainingService.BuildInferJson(meta, "", infer, ExportDevice);
                f.InferMode = infer.InferMode.ToString();
                f.StableTransform = infer.StableTransform;
                f.ColorPreprocess = meta.ColorPreprocessMode.ToString();
                if (meta.EnableTiling)
                {
                    var t = meta.GetTileSettings();
                    f.Tiling = new VzTilingSpec { TileWidth = t.TileWidth, TileHeight = t.TileHeight, TileOverlap = t.TileOverlap };
                }
                plan.Config.EnableFp16 |= infer.UseFp16;
                cfg.BatchSize = infer.BatchSize > 1 ? infer.BatchSize : 8;
                cfg.PixelThreshold = infer.PixelThreshold; cfg.RegionThreshold = infer.RegionThreshold; cfg.MinArea = infer.MinArea;
                cfg.LabelDecisionMode = infer.LabelDecisionMode == SegmentationLabelDecisionMode.ClassProbabilityThreshold
                    ? Rt.VzLabelDecisionMode.ClassProbabilityThreshold
                    : Rt.VzLabelDecisionMode.ArgMax;
                cfg.Advanced = Block(infer);
                Classes(new SegmentationService().PeekOrDefault(root, id).Palette.Classes.Where(c => c.Id > 0).Select(c => ((int)c.Id, c.Name)));
                break;
            }
            case "detection":
            {
                var infer = new DetectionTrainingService().LoadThresholdsOrDefault(root, id);
                infer.Clamp();
                json = DetectionTrainingService.BuildInferConfigJson(root, id, "", infer, null, ExportDevice);
                f.InferMode = infer.InferMode.ToString();
                plan.Config.EnableFp16 |= infer.UseFp16;
                cfg.ConfidenceThreshold = infer.ConfidenceThreshold;
                cfg.Advanced = Block(infer);
                Classes(new DetectionService().LoadOrCreate(project, id).Palette.Classes.Select(c => ((int)c.Id, c.Name)));
                break;
            }
            case "classify":
            {
                var infer = new ClassificationTrainingService().LoadInferOrDefault(root, id);
                infer.Clamp();
                json = ClassificationTrainingService.BuildInferConfigJson(root, id, "", infer, null, ExportDevice);
                f.InferMode = infer.InferMode.ToString();
                plan.Config.EnableFp16 |= infer.UseFp16;
                Classes(new ClassificationService().LoadOrCreate(project, id).Palette.Classes.Select(c => ((int)c.Id, c.Name)));
                break;
            }
            case "unsuper-segment":
            {
                var infer = new UnsupervisedSegTrainingService().LoadInferOrDefault(root, id);
                infer.Clamp();
                // PatchCore／EfficientAD 的得分固定在 0..1，避免沿用舊的邏輯類缺陷設定把閾值上限放到 2。
                bool nativeChannels = PatchCoreSupport.IsPatchCoreFile(weights) || EfficientAdSupport.IsEfficientAdFile(weights);
                if (nativeChannels) infer.LogicDefect = false;
                json = UnsupervisedSegTrainingService.BuildInferConfigJson(root, id, "", infer, null, ExportDevice);
                // 工作站固定以 3 通道送入；PatchCore／EfficientAD 保留影像原本的通道數，灰階才能以 1 通道推論。
                f.ImageChannels = nativeChannels ? 0 : 3;
                cfg.PixelThreshold = infer.PixelThreshold; cfg.RegionThreshold = infer.RegionThreshold;
                if (infer.FeatureMinArea >= 0 && infer.FeatureMinArea == Math.Floor(infer.FeatureMinArea)) cfg.MinArea = (int)infer.FeatureMinArea;
                cfg.Advanced = Block(infer);
                Classes([(1, "缺陷")]);
                break;
            }
            case "unsuper-classify":
            {
                var infer = new UnsupervisedClsTrainingService().LoadInferOrDefault(root, id);
                infer.Clamp();
                json = UnsupervisedClsTrainingService.BuildInferConfigJson(root, id, "", infer, null, ExportDevice);
                cfg.ConfidenceThreshold = infer.NgThreshold;
                string center = Path.Combine(dir, "latent-center.json");
                if (File.Exists(center)) { f.AuxiliaryFile = $"stage{index}_latent-center.json"; plan.Files[f.AuxiliaryFile] = center; }
                break;
            }
            case "ocr":
            {
                var infer = new OcrInferConfig();
                json = OcrTrainingService.BuildInferConfigJson(root, id, new OcrTrainConfig(), infer, ExportDevice);
                cfg.ConfidenceThreshold = infer.ConfidenceThreshold;
                f.Role = VzStageRole.Instance;
                Classes(new OcrService().LoadOrCreate(project, id).Palette.Classes.Where(c => c.Enabled)
                    .Select(c => ((int)c.Id, string.IsNullOrEmpty(c.Character) ? c.Name : c.Character)));
                break;
            }
            default:
            {
                var infer = new LocationInferConfig();
                infer.Clamp();
                json = LocationTrainingService.BuildInferConfigJson(root, id, new LocationTrainConfig(), infer, ExportDevice);
                cfg.ConfidenceThreshold = infer.ConfidenceThreshold;
                f.Role = VzStageRole.Instance;
                if (node.TypeId == "assembly-check")
                {
                    var doc = new AssemblyCheckService().LoadOrCreate(project, id);
                    Classes(doc.Palette.Classes.Select(c => ((int)c.Id, c.Name)));
                    if (doc.Layouts is { Count: > 0 })
                        f.LayoutExpectations = doc.Layouts.SelectMany(l => l.Regions).SelectMany(r => r.Expectations.Select(e => new VzLayoutExpectation
                        { RegionName = r.Name, ClassId = e.ClassId, ExpectedCount = e.ExpectedCount, X0 = r.Cx - r.Width / 2, Y0 = r.Cy - r.Height / 2, X1 = r.Cx + r.Width / 2, Y1 = r.Cy + r.Height / 2 })).ToList();
                }
                else
                    Classes(new LocationService().LoadOrCreate(project, id).Palette.Classes.Select(c => ((int)c.Id, c.Name)));
                break;
            }
        }

        var obj = JsonNode.Parse(json)!.AsObject();
        // 執行期才決定的欄位不寫進唯讀清單。
        foreach (var k in new[] { "weights", "deviceMode", "cpuThreads", "useFp16", "preferCuda", "precisionMode", "fastDecision", "centerPath" })
            obj.Remove(k);
        string Str(string k) => obj[k]?.GetValue<string>() ?? "";
        f.Architecture = Str("architecture") is { Length: > 0 } a ? a : backbone;
        stage.Backbone = Str("backbone") is { Length: > 0 } b ? b : f.Architecture;
        // YOLO11 推論必須依架構名稱分流；分割中繼檔的 backbone 仍可能是 UNet 線名。
        if (YoloArchitectureHelper.IsYoloFamily(f.Architecture))
            stage.Backbone = f.Architecture;
        if (obj["widthMultiplier"] is JsonNode wm) f.WidthMultiplier = wm.GetValue<double>();
        f.ChannelMode = Str("channelMode");
        stage.InputChannels = DetectionTrainingService.IsGrayChannel(f.ChannelMode) ? 1 : 3;
        f.ClassCount = obj["numClasses"]?.GetValue<int>() ?? Math.Max(1, stage.Classes.Count);
        f.TrainInputWidth = obj["inputWidth"]!.GetValue<int>();
        f.TrainInputHeight = obj["inputHeight"]!.GetValue<int>();
        cfg.InputWidth = f.TrainInputWidth;
        cfg.InputHeight = f.TrainInputHeight;
        f.NativeConfig = new VzJsonBlock(obj.ToFiniteJsonString());
    }

    private static void BuildJudgment(OpenProjectState project, FlowNodeRecord node, Dictionary<string, Rt.VzPipelineStageSpec> stages, VzFlowExportPlan plan)
    {
        string path = JudgmentService.DocumentPath(project.RootPath, node.Id);
        var doc = File.Exists(path) ? JsonFileStore.Read<JudgmentDocument>(path, "綜合判定檔") : JudgmentDocument.CreateDefault(node.Id);
        doc.NodeId = node.Id;
        new JudgmentService().SyncParticipants(project, doc);
        JudgmentEvaluator.EnsureDefaults(doc);
        if (doc.Mode == JudgmentMode.CSharpScript)
            throw new VzModelException($"綜合判定「{node.DisplayName}」使用 C# 腳本模式，產線 .vzmodel 不支援，請改用條件規則。");
        var conditions = doc.Classes.Where(c => !c.IsFallback).SelectMany(c => c.Conditions).ToList();
        var aggregation = JudgmentEvaluator.ResolveAggregation(doc);
        bool perInstance = aggregation != JudgmentAggregation.WholeImage && stages.Values.Any(s => s.Flow?.Crop?.Mode == VzCropMode.Components
            && stages.TryGetValue(s.Flow.InputStageId, out var src) && src.Flow?.Role == VzStageRole.Instance);
        if (perInstance && aggregation == JudgmentAggregation.AnyInstanceDefect)
        {
            // 此模式不看條件，移除後避免引用不到的舊條件擋住匯出。
            if (conditions.Count > 0) plan.Warnings.Add($"綜合判定「{node.DisplayName}」採「任一個體有缺陷即 NG」，已設定的條件不會生效。");
            foreach (var c in doc.Classes) c.Conditions.Clear();
            conditions.Clear();
            doc.Aggregation = JudgmentAggregation.AnyInstanceDefect;
        }
        else if (conditions.Count == 0 && !perInstance)
        {
            plan.Warnings.Add($"綜合判定「{node.DisplayName}」沒有任何條件，改用「有任何缺陷即 NG」。");
            return;
        }
        foreach (var c in conditions)
        {
            var part = doc.Participants.FirstOrDefault(p => string.Equals(p.NodeId, c.ModuleNodeId, StringComparison.OrdinalIgnoreCase))
                ?? doc.Participants.FirstOrDefault(p => string.Equals(p.DisplayName, string.IsNullOrWhiteSpace(c.ModuleNodeId) ? c.ModuleDisplayName : c.ModuleNodeId, StringComparison.OrdinalIgnoreCase));
            if (part is { Participates: true, IsInputLocked: false } && !(stages.TryGetValue(part.NodeId, out var s) && VzFlowEngine.IsModel(s.Kind)))
                throw new VzModelException($"綜合判定「{node.DisplayName}」的條件引用了「{part.DisplayName}」，但它沒有可匯出的推理結果。");
            if (part is null)
                plan.Warnings.Add($"綜合判定「{node.DisplayName}」有條件引用未連線的模組「{(string.IsNullOrEmpty(c.ModuleDisplayName) ? c.ModuleNodeId : c.ModuleDisplayName)}」，該條件會視為沒有結果。");
        }
        doc.ScriptSource = ""; doc.LastFinalClass = "";
        var st = new Rt.VzPipelineStageSpec { Id = node.Id, Name = node.DisplayName, Kind = Rt.VzPipelineStageKind.Judgment, Backbone = "", Flow = new VzFlowStageSpec { TypeId = node.TypeId } };
        plan.Manifest.Stages.Add(st);
        plan.Config.StageConfigs!.Add(new VzFlowStageConfig { StageId = node.Id, StageName = node.DisplayName, JudgmentRules = Block(doc) });
        plan.Manifest.Flow!.DecisionMode = VzDecisionMode.Judgment;
        plan.Steps.Add(perInstance
            ? (aggregation == JudgmentAggregation.AnyInstanceDefect ? $"{node.DisplayName}：任一個體有缺陷即 NG（找不到個體也判 NG）" : $"{node.DisplayName}：每個個體各自套用 {conditions.Count} 個條件，任一個體不合格即 NG")
            : $"{node.DisplayName}：{doc.Classes.Count} 個類別、{conditions.Count} 個條件");
    }
}
