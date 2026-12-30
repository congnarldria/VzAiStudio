using VzAiStudio.Core.Deployment;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.ExternalData;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.VlmDetection;
using VzAiStudio.Runtime;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>公開資料匯入、混入、來源紀錄與授權把關（全部使用合成資料）。</summary>
public sealed class ExternalDataTests : IDisposable
{
    private readonly TempWorkspace _tmp = new();
    private readonly OpenProjectState _p;
    private int _seed;
    private const string Node = "seg1";

    public ExternalDataTests()
    {
        _tmp.CreateWorkspaceFolder();
        _p = _tmp.Session.CreateProject("公開資料測試");
        _p.Flow = FlowGraph.CreateDefault();
        _p.Flow.Nodes.Add(new FlowNodeRecord { Id = Node, TypeId = "segment", DisplayName = "分割" });
        _p.Flow.Edges.Add(new FlowEdgeRecord { Id = "e1", FromNodeId = _p.Flow.Nodes[0].Id, ToNodeId = Node });
    }

    public void Dispose()
    {
        LicenseExportPolicy.ResetForTests();
        _tmp.Dispose();
    }

    private string F(string rel) { var f = Path.Combine(_tmp.Root, "data", rel.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(f)!); return f; }
    private void Txt(string rel, string s) => File.WriteAllText(F(rel), s);
    private string Gray(string rel, int w = 40, int h = 20) { GrayPngCodec.Write(F(rel), w, h, Enumerable.Repeat((byte)(++_seed), w * h).ToArray()); return F(rel); }
    private string Rgb(string rel, int w = 30, int h = 30) { File.WriteAllBytes(F(rel), VlmPngEncoder.EncodeRgb(RgbImageBuffer.CreateSolid(w, h, 200, (byte)(++_seed), 10))); return F(rel); }

    private const string Part = "0 0 0 1 0 1 1 0 1";
    private const string Scratch = "1 0.25 0.25 0.5 0.25 0.5 0.75 0.25 0.75";
    private const string Dent = "2 0.5 0.5 0.75 0.5 0.75 1 0.5 1";

    private ExternalDataset Yolo(string name = "yolo")
    {
        Txt($"{name}/data.yaml", "path: ../x\ntrain: images/train\nval: images/val\nnames:\n  0: part\n  1: 'scratch' # 刮傷\n  2: dent\n");
        Gray($"{name}/images/train/a.png"); Txt($"{name}/labels/train/a.txt", Scratch + "\n" + Part);
        Rgb($"{name}/images/train/b.png"); Txt($"{name}/labels/train/b.txt", Part + "\n" + Dent);
        Gray($"{name}/images/val/c.png", 64, 48); Txt($"{name}/labels/val/c.txt", Part);
        Gray($"{name}/images/val/d.png");
        return ExternalDatasetReader.Read(Path.Combine(_tmp.Root, "data", name));
    }

    private static VzTrainingDataSource Src(string tier = DataLicense.Commercial, string id = "syn") => new()
    { SourceId = id, Name = "合成" + id, License = tier == DataLicense.Commercial ? "CC BY 4.0" : "CC BY-NC-SA 4.0", LicenseTier = tier, Version = "1", Sha256 = "abc" };

    private static Dictionary<string, string> Map => new() { ["scratch"] = "牙傷", ["dent"] = "牙傷" };

    private ExternalImportResult Import(ExternalDataset ds, VzTrainingDataSource? s = null, EmptyImagePolicy e = EmptyImagePolicy.AsOk, bool gray = false) =>
        ExternalDatasetImporter.Import(_tmp.Session, _p, Node, ds, new ExternalImportOptions { Source = s ?? Src(), ClassMap = Map, EmptyImages = e, ConvertToGrayscale = gray });

    private string Own() => _tmp.Session.Imports.ImportFiles(_p, [Gray($"own/o{_seed}.png")]).ImportedImages[0].Id;
    private string ModelDir => SegmentationTrainingService.NodeDir(_p.RootPath, Node);

    [Theory]
    [InlineData("CC BY-NC-SA 4.0", DataLicense.NonCommercial)]
    [InlineData("cc-by-nc-4.0", DataLicense.NonCommercial)]
    [InlineData("Non-commercial use", DataLicense.NonCommercial)]
    [InlineData("CC BY 4.0", DataLicense.Commercial)]
    [InlineData("Apache 2.0", DataLicense.Commercial)]
    [InlineData("GPL-3.0", DataLicense.Unclear)]
    [InlineData("", DataLicense.Unclear)]
    public void 授權文字判斷(string text, string tier) => Assert.Equal(tier, DataLicense.Guess(text));

    [Fact]
    public void 非商用文字不能宣告成可商用() => Assert.Equal(DataLicense.NonCommercial, DataLicense.Resolve(DataLicense.Commercial, "CC BY-NC 4.0"));

    [Fact]
    public void 讀取YOLO並匯入_合併類別_不同尺寸與灰階彩色()
    {
        var ds = Yolo();
        Assert.Equal(["part", "scratch", "dent"], ds.Classes);
        Assert.Equal([3, 1, 1], ds.ShapeCounts());
        var r = Import(ds);
        Assert.Equal(0, r.Failed);
        Assert.Equal(2, r.LabeledImages); Assert.Equal(1, r.OkImages); Assert.Equal(1, r.SkippedUnlabeled);
        Assert.Equal(1, r.ClassIds["牙傷"]);
        Assert.Equal(2, r.AddedToTrain); Assert.Equal(1, r.AddedToTest);

        var a = _p.Catalog.Images.Single(i => i.FileName == "a.png");
        Assert.Equal("公開資料", a.ExternalSource!.Tag);
        Assert.Equal("train", a.ExternalSource.SourceSplit);
        Assert.Single(a.TagIds);
        var m = _tmp.Session.Segmentations.LoadCanvas(_p.RootPath, Node, a.Id, "full", 40, 20).Defect;
        Assert.Equal(100, m.Count(v => v == 1));
        Assert.Equal(1, m[5 * 40 + 10]); Assert.Equal(0, m[5 * 40 + 9]);
        var doc = _tmp.Session.Segmentations.LoadOrCreate(_p, Node);
        Assert.Equal("牙傷", Assert.Single(doc.Palette.Classes).Name);
        var c = _p.Catalog.Images.Single(i => i.FileName == "c.png");
        Assert.Equal(SegmentationImageStatus.Ok, doc.Images[c.Id].Status);

        // 重讀圖庫仍保留來源；再匯入一次不重複。
        var saved = File.ReadAllText(Directory.GetFiles(_p.RootPath, StudioFormat.ImageCatalogFileName, SearchOption.AllDirectories).First());
        Assert.Contains("externalSource", saved);
        Assert.Equal(3, Import(ds).SkippedDuplicate);
        var ver = new VersionService().SaveCurrent(_p, "v1");
        Assert.All(ver.Images, i => Assert.Equal("syn", i.ExternalSource!.SourceId));
    }

    [Fact]
    public void 轉灰階_重疊時小區域在上_可停止()
    {
        var ds = Yolo();
        var map = new Dictionary<string, string> { ["part"] = "零件", ["scratch"] = "刮傷" };
        var r = ExternalDatasetImporter.Import(_tmp.Session, _p, Node, ds, new ExternalImportOptions { Source = Src(), ClassMap = map, ConvertToGrayscale = true, MaxImages = 2 });
        Assert.Equal(2, r.ImageIds.Count);
        foreach (var i in _p.Catalog.Images) Assert.True(StudioImageCodec.DecodeFile(ProjectService.ResolveImagePath(_p.RootPath, i)).IsGrayscale);
        var m = _tmp.Session.Segmentations.LoadCanvas(_p.RootPath, Node, r.ImageIds[0], "full", 40, 20).Defect;
        Assert.Equal(r.ClassIds["刮傷"], m[10 * 40 + 15]);
        Assert.Equal(r.ClassIds["零件"], m[0]);

        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.True(ExternalDatasetImporter.Import(_tmp.Session, _p, Node, ds, new ExternalImportOptions { Source = Src(), ClassMap = map }, ct: cts.Token).Cancelled);
    }

    [Fact]
    public void 讀取COCO多邊形與RLE()
    {
        Gray("coco/train2017/a.png");
        Gray("coco/train2017/b.png");
        Txt("coco/annotations/instances_train2017.json", """
        {"licenses":[{"name":"CC BY-NC 4.0"}],
         "images":[{"id":1,"file_name":"a.png","width":40,"height":20},{"id":2,"file_name":"b.png","width":40,"height":20}],
         "categories":[{"id":0,"name":"unused"},{"id":7,"name":"scratch"}],
         "annotations":[{"id":1,"image_id":1,"category_id":7,"segmentation":[[0,0,10,0,10,10,0,10]]},
                        {"id":2,"image_id":2,"category_id":7,"segmentation":{"size":[20,40],"counts":[25,3,772]}}]}
        """);
        var ds = ExternalDatasetReader.Read(Path.Combine(_tmp.Root, "data", "coco"));
        Assert.Equal(ExternalDatasetFormat.Coco, ds.Format);
        Assert.Equal("scratch", Assert.Single(ds.Classes));
        Assert.All(ds.Images, i => Assert.Equal("train", i.Split));
        var src = ExternalDatasetImporter.SuggestSource(ds);
        Assert.Equal(DataLicense.NonCommercial, src.LicenseTier);
        Assert.Throws<StudioException>(() => Import(ds, src));
        ExternalDataRegistry.SetEvaluationMode(_p.RootPath, true);
        var r = Import(ds, src);
        Assert.Equal(100, _tmp.Session.Segmentations.LoadCanvas(_p.RootPath, Node, r.ImageIds[0], "full", 40, 20).Defect.Count(v => v == 1));
        var m = _tmp.Session.Segmentations.LoadCanvas(_p.RootPath, Node, r.ImageIds[1], "full", 40, 20).Defect;
        Assert.Equal(3, m.Count(v => v == 1));
        Assert.Equal(1, m[5 * 40 + 1]); // COCO RLE 以直行為主序
        Assert.Equal(new[] { 5, 3, 12, 3 }, ExternalRasterizer.DecodeCompressedRle("53<0"));
    }

    [Fact]
    public void 遮罩資料夾由描述檔定義版面()
    {
        Gray("m/set/test/good/000.png");
        Gray("m/set/test/crack/000.png");
        var mask = new byte[800]; mask[41] = 255;
        GrayPngCodec.Write(F("m/set/ground_truth/crack/000_mask.png"), 40, 20, mask);
        JsonFileStore.Write(F("m/vz-dataset.json"), new ExternalDatasetDescriptor
        {
            Id = "syn", Name = "合成遮罩", License = "CC BY-NC-SA 4.0", Format = ExternalDatasetFormat.MaskFolder,
            MaskLayout = new MaskFolderLayout { ImageRoot = "test", MaskRoot = "ground_truth", MaskSuffix = "_mask", OkFolders = ["good"], ClassFromFolder = true },
            SuggestedMapping = new() { ["crack"] = "牙傷" }
        });
        var ds = ExternalDatasetReader.Read(Path.Combine(_tmp.Root, "data", "m", "set"));
        var opt = new ExternalImportOptions { Source = Src(), ClassMap = ExternalDatasetImporter.SuggestMapping(ds, []) };
        ExternalDataRegistry.SetEvaluationMode(_p.RootPath, true);
        Assert.Throws<StudioException>(() => ExternalDatasetImporter.Import(_tmp.Session, _p, Node, ds, opt));
        var r = ExternalDatasetImporter.Import(_tmp.Session, _p, Node, ds, new ExternalImportOptions { Source = ds.Descriptor!.ToSource(), ClassMap = opt.ClassMap, EmptyImages = EmptyImagePolicy.AsOk });
        Assert.Equal(1, r.LabeledImages); Assert.Equal(1, r.OkImages); Assert.Equal(2, r.AddedToTest);
    }

    private static SegmentationTrainSample S(string id, bool fg = true) => new() { ImageId = id, Width = 2, Height = 1, Channels = 1, Image = [1, 2], Label = [fg ? (ushort)1 : (ushort)0, 0] };

    [Fact]
    public void 混入比例與權重_不動原劃分()
    {
        var own = Enumerable.Range(0, 4).Select(_ => Own()).ToList();
        _tmp.Session.Training.SaveSplit(_p.RootPath, new DatasetSplitDocument { NodeId = Node, TrainImageIds = own[..3], TestImageIds = own[3..] });
        var ext = Import(Yolo()).ImageIds;
        var split = _tmp.Session.Training.LoadSplitOrDefault(_p.RootPath, Node);
        Assert.Equal(own[3..], split.TestImageIds);
        Assert.Equal(6, split.TrainImageIds.Count);

        var look = new ExternalSourceLookup(_p);
        Assert.NotNull(look.Find(ext[0] + "__v1"));
        var train = own.Select(i => S(i)).Concat(new[] { S(ext[0]), S(ext[1]), S(ext[2], false) }).ToList();
        Assert.Same(train, ExternalSampleMixer.Apply(look, new(), train, null).Train);
        var half = ExternalSampleMixer.Apply(look, new ExternalMixSettings { MaxRatio = 0.5, ValidateOnOwnOnly = true }, train, [S(own[0]), S(ext[0])]);
        Assert.Equal(6, half.Train.Count);
        Assert.Single(half.Train, s => !s.Label.Any(v => v != 0));
        Assert.Single(half.Validation!);
        Assert.Equal(10, ExternalSampleMixer.Apply(look, new ExternalMixSettings { Weight = 2 }, train, null).Train.Count);
        Assert.Equal(4, ExternalSampleMixer.Apply(look, new ExternalMixSettings { MaxRatio = 0 }, train, null).Train.Count);
    }

    [Fact]
    public void 自家與公開資料分開評估()
    {
        var own = Own(); var own2 = Own();
        var names = new Dictionary<byte, string> { [1] = "牙傷" };
        EvaluationImageSample Ev(string id, ushort gt, ushort pr) => new() { ImageId = id, Width = 2, Height = 1, InTestSet = true, GroundTruth = [gt, 0], Prediction = [pr, 0] };
        Assert.Null(SourceEvaluation.Evaluate(_p, Node, [Ev(own, 1, 1)], names));
        var ext = Import(Yolo()).ImageIds;
        var g = SourceEvaluation.Evaluate(_p, Node, [Ev(own, 1, 1), Ev(own2, 0, 1), Ev(ext[0], 1, 0)], names)!;
        Assert.Equal(2, g.Count);
        Assert.False(g[0].IsExternal);
        Assert.Equal((1, 1, 1), (g[0].TestDetected, g[0].TestFalseAlarm, g[0].TestOkImages));
        Assert.Equal((1, 0), (g[1].TestFgImages, g[1].TestDetected));
    }

    private void FakeModel(VzTrainingProvenance? prov)
    {
        _tmp.Session.Training.SaveMeta(_p.RootPath, new ModelMetaDocument { NodeId = Node, NumClasses = 2, InputWidth = 64, InputHeight = 64, TrainingData = prov });
        File.WriteAllBytes(SegmentationTrainingService.WeightsWritePath(_p.RootPath, Node), [1, 2, 3]);
        if (prov is not null) { TrainingProvenanceStore.Save(ModelDir, prov); TrainingProvenanceStore.RenameSegmentWeights(ModelDir, prov.EvaluationOnly); }
    }

    private VzTrainingProvenance Collect(IEnumerable<string> ids, TrainMode mode = TrainMode.Regular, string? pre = null) =>
        TrainingProvenanceStore.Collect(_p, new ExternalSourceLookup(_p), ModelDir, mode, pre, ids);

    [Fact]
    public void 一般模型也在manifest記錄來源()
    {
        var own = Own();
        FakeModel(null);
        var dst = Path.Combine(_tmp.Root, "a.vzmodel");
        Assert.Equal(dst, VzFlowModelExporter.Export(_p, dst).OutputPath);
        Assert.Equal("own", VzFlowModelExporter.ReadManifest(dst).TrainingData!.Sources.Single().SourceId);

        var ext = Import(Yolo()).ImageIds;
        FakeModel(Collect([own, .. ext]));
        VzFlowModelExporter.Export(_p, dst);
        var t = VzFlowModelExporter.ReadManifest(dst).TrainingData!;
        Assert.False(t.EvaluationOnly);
        Assert.Equal("Release", t.ExportPurpose);
        var s = t.Sources.Single(x => x.SourceId == "syn");
        Assert.Equal(("CC BY 4.0", DataLicense.Commercial, 3, Node), (s.License, s.LicenseTier, s.SampleCount, s.StageId));
        VzModuleModelExporter.ExportNode(_p, Node, dst);
        Assert.Equal(2, VzModelPackager.ReadManifest(dst).TrainingData!.Sources.Count);
    }

    [Fact]
    public void 受限資料_訓練需評估模式_正式匯出被擋()
    {
        ExternalDataRegistry.SetEvaluationMode(_p.RootPath, true);
        var ext = Import(Yolo(), Src(DataLicense.NonCommercial)).ImageIds;
        ExternalDataRegistry.SetEvaluationMode(_p.RootPath, false);
        var blocked = _tmp.Session.Training.Train(_p, Node, new SegmentationTrainConfig(), [S(ext[0])]);
        Assert.False(blocked.Success); Assert.StartsWith("已阻擋", blocked.Message);
        bool ran = false;
        var g = TrainingProvenanceStore.Guard(_p, () => ModelDir, TrainMode.Regular, null, ext, () => { ran = true; return new NativeCallResult(); });
        Assert.False(ran); Assert.Contains("評估／實驗模式", g.Message);

        FakeModel(Collect(ext));
        Assert.EndsWith("model.vzseg.僅評估.pt", SegmentationTrainingService.WeightsPath(_p.RootPath, Node));
        var dst = Path.Combine(_tmp.Root, "b.vzmodel");
        var plan = VzFlowModelExporter.Inspect(_p);
        Assert.True(plan.EvaluationOnly);
        Assert.Throws<VzModelException>(() => VzFlowModelExporter.Export(_p, dst));
        Assert.Throws<VzModelException>(() => VzModuleModelExporter.ExportNode(_p, Node, dst));
        Assert.Throws<StudioException>(() => new ModelExportService().Export(_p, Node, "segment", "s", Path.Combine(_tmp.Root, "pkg")));
        Assert.Throws<StudioException>(() => Import(Yolo(), Src())); // 同一來源不能改用較寬鬆的等級重新匯入
        Assert.False(File.Exists(dst));

        var done = VzFlowModelExporter.Export(_p, dst, allowEvaluationOnly: true);
        Assert.EndsWith("b_僅評估.vzmodel", done.OutputPath);
        var man = VzFlowModelExporter.ReadManifest(done.OutputPath);
        Assert.True(man.TrainingData!.EvaluationOnly);
        Assert.Equal("Evaluation", man.TrainingData.ExportPurpose);
        Assert.Contains("僅評估", man.TrainingData.RestrictionNote);
        Assert.Equal("stage1_model.vzseg.EVAL-ONLY.pt", man.Stages[0].WeightsFile);

        // 改名後的 .vzmodel 仍帶限制。
        File.Move(done.OutputPath, dst);
        Assert.True(Collect([Own()], pre: dst).EvaluationOnly);

        var one = VzModuleModelExporter.ExportNode(_p, Node, Path.Combine(_tmp.Root, "c.vzmodel"), default, true);
        Assert.True(VzModelPackager.ReadManifest(one).TrainingData!.EvaluationOnly);
        Assert.EndsWith("pkg_僅評估", new ModelExportService().Export(_p, Node, "segment", "s", Path.Combine(_tmp.Root, "pkg"), true));
    }

    [Fact]
    public void 預訓練模型繼承限制_並檢查結構()
    {
        ExternalDataRegistry.SetEvaluationMode(_p.RootPath, true);
        var ext = Import(Yolo(), Src(DataLicense.NonCommercial)).ImageIds;
        FakeModel(Collect(ext));
        var pub = PretrainedModelPublisher.Publish(_p, Node, Path.Combine(_tmp.Root, "pre"), "母模型");
        Assert.True(pub.EvaluationOnly);
        Assert.Contains("僅評估", Path.GetFileName(pub.WeightsPath));
        Assert.True(Collect(ext, TrainMode.Resume).EvaluationOnly);

        var own = Own();
        var child = Collect([own], pre: pub.WeightsPath);
        Assert.True(child.EvaluationOnly);
        Assert.Equal("Inherited", child.Sources.Single(s => s.SourceId == "syn").Usage);

        var meta = PretrainedModelPublisher.TryReadMeta(pub.WeightsPath)!;
        var cfg = new SegmentationTrainConfig();
        PretrainedModelPublisher.ApplyStructure(meta, cfg);
        Assert.Equal(64, cfg.CustomInputWidth);
        Assert.Empty(PretrainedModelPublisher.CheckCompatibility(pub.WeightsPath, meta));
        meta.NumClasses = 4;
        Assert.Empty(PretrainedModelPublisher.CheckCompatibility(pub.WeightsPath, meta));
        Assert.Contains("類別數不同", PretrainedModelPublisher.DescribePartialLoad(pub.WeightsPath, meta));
        meta.Architecture = "OtherArch";
        Assert.Single(PretrainedModelPublisher.CheckCompatibility(pub.WeightsPath, meta));
    }

    [Fact]
    public void 通道與類別不一致時說明部分載入()
    {
        var src = new PartialWeightLoad.SourceStructure
        {
            Architecture = "SmallDefect",
            ChannelMode = "Color",
            NumClasses = 3
        };
        var text = PartialWeightLoad.DescribeMismatch(src, "Gray", 5, "SmallDefect");
        Assert.Contains("輸入通道不同", text);
        Assert.Contains("類別數不同", text);
        Assert.Contains("重新初始化", text);
        Assert.DoesNotContain("架構不同", text);

        var json = """{"ok":true,"partialLoadNote":"已從母模型載入 12 個張量。下列層未載入並已重新初始化：head.weight。","partialLoadSkipped":["head.weight"]}""";
        var note = PartialWeightLoad.DescribeFromNativeJson(json);
        Assert.Contains("未載入的層", note);
        Assert.Contains("head.weight", note);
    }

    [Fact]
    public void 未記錄授權的外部權重預設阻擋正式匯出()
    {
        LicenseExportPolicy.ResetForTests();
        var weights = Path.Combine(_tmp.Root, "ext-unrecorded.pt");
        File.WriteAllBytes(weights, [1, 2, 3]);
        var child = Collect([Own()], pre: weights);
        Assert.True(child.HasUnrecordedWeights);
        Assert.False(child.EvaluationOnly);
        FakeModel(child);

        var dst = Path.Combine(_tmp.Root, "unrec.vzmodel");
        var plan = VzFlowModelExporter.Inspect(_p);
        Assert.True(plan.BlocksReleaseExport);
        Assert.Throws<VzModelException>(() => VzFlowModelExporter.Export(_p, dst));
        Assert.Contains("偏好設定", TrainingProvenanceStore.BlockMessage(child));
        Assert.False(File.Exists(dst));

        var eval = VzFlowModelExporter.Export(_p, dst, allowEvaluationOnly: true);
        Assert.EndsWith("unrec_僅評估.vzmodel", eval.OutputPath);
        Assert.Equal("Evaluation", VzFlowModelExporter.ReadManifest(eval.OutputPath).TrainingData!.ExportPurpose);

        LicenseExportPolicy.Apply(true, DateTimeOffset.UtcNow, "測試明確允許未記錄權重正式匯出。");
        var released = VzFlowModelExporter.Export(_p, Path.Combine(_tmp.Root, "unrec-ok.vzmodel"));
        Assert.Equal("Release", VzFlowModelExporter.ReadManifest(released.OutputPath).TrainingData!.ExportPurpose);
        Assert.True(VzFlowModelExporter.ReadManifest(released.OutputPath).TrainingData!.UnrecordedReleaseAllowed);
    }

    [Fact]
    public void 版本還原與重訓不殘留受限權重()
    {
        ExternalDataRegistry.SetEvaluationMode(_p.RootPath, true);
        var ext = Import(Yolo(), Src(DataLicense.NonCommercial)).ImageIds;
        var bad = Collect(ext);
        FakeModel(bad);
        File.WriteAllBytes(Path.Combine(ModelDir, StudioFormat.ModelBestWeightsFileName), [9]);
        ModelVersionComparisonEngine.RecordSnapshot(_p.RootPath, Node, new ModelVersionSnapshot { VersionId = "vbad" });

        var own = Own();
        TrainingProvenanceStore.RenameSegmentWeights(ModelDir, false);
        var good = Collect([own]);
        var scope = new TrainingProvenanceStore.Scope(ModelDir, good);
        File.WriteAllBytes(SegmentationTrainingService.WeightsWritePath(_p.RootPath, Node), [4, 5]);
        File.SetLastWriteTimeUtc(SegmentationTrainingService.WeightsWritePath(_p.RootPath, Node), DateTime.UtcNow.AddSeconds(5));
        scope.Complete(true);
        Assert.False(File.Exists(Path.Combine(ModelDir, StudioFormat.ModelBestWeightsFileName)));
        _tmp.Session.Training.SaveMeta(_p.RootPath, new ModelMetaDocument { NodeId = Node, NumClasses = 2, InputWidth = 64, InputHeight = 64, TrainingData = good });
        ModelVersionComparisonEngine.RecordSnapshot(_p.RootPath, Node, new ModelVersionSnapshot { VersionId = "vgood" });

        var pkg = new ModelExportService().Export(_p, Node, "segment", "s", Path.Combine(_tmp.Root, "pkg"));
        Assert.False(Directory.Exists(Path.Combine(pkg, StudioFormat.ModelVersionsFolderName)));

        Assert.True(ModelVersionComparisonEngine.RestoreVersion(_p.RootPath, Node, "vbad").Success);
        Assert.True(TrainingProvenanceStore.ForExport(_p, ModelDir).EvaluationOnly);
        Assert.False(File.Exists(SegmentationTrainingService.WeightsWritePath(_p.RootPath, Node)));
        Assert.True(ModelVersionComparisonEngine.RestoreVersion(_p.RootPath, Node, "vgood").Success);
        Assert.False(TrainingProvenanceStore.ForExport(_p, ModelDir).EvaluationOnly);
        Assert.Equal(SegmentationTrainingService.WeightsWritePath(_p.RootPath, Node), SegmentationTrainingService.WeightsPath(_p.RootPath, Node));
    }

    [Fact]
    public void 其他模組訓練後寫入來源_失敗時不留紀錄()
    {
        var own = Own();
        var dir = DetectionTrainingService.NodeDir(_p.RootPath, "det1");
        TrainingProvenanceStore.Guard(_p, () => dir, TrainMode.Regular, null, [own], () => new NativeCallResult { Success = false });
        Assert.Null(TrainingProvenanceStore.TryLoad(dir));
        TrainingProvenanceStore.Guard(_p, () => dir, TrainMode.Regular, null, [own], () =>
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, StudioFormat.ModelMetaFileName), "{\"inputWidth\":64}");
            return new NativeCallResult { Success = true };
        });
        var json = File.ReadAllText(Path.Combine(dir, StudioFormat.ModelMetaFileName));
        Assert.Contains("inputWidth", json);
        Assert.Equal("own", TrainingProvenanceStore.ReadFromManifest(json)!.Sources[0].SourceId);
    }

    [Fact]
    public void 模組資料包帶著來源_登記表遺失時視為不明()
    {
        ExternalDataRegistry.SetEvaluationMode(_p.RootPath, true);
        Import(Yolo(), Src(DataLicense.NonCommercial));
        var svc = new ModuleDataPackageService();
        var pkg = svc.Export(_p, Node, "segment", "s", Path.Combine(_tmp.Root, "dpack"), new ModulePackageExportOptions());
        var other = _tmp.Session.CreateProject("另一工程");
        Assert.Throws<StudioException>(() => svc.Import(other, pkg, Node, new ModulePackageImportOptions(), _tmp.Session.Imports));
        ExternalDataRegistry.SetEvaluationMode(other.RootPath, true);
        svc.Import(other, pkg, Node, new ModulePackageImportOptions(), _tmp.Session.Imports);
        var reg = ExternalDataRegistry.Load(other.RootPath);
        Assert.NotEmpty(other.Catalog.Images);
        Assert.All(other.Catalog.Images, i => Assert.Equal(DataLicense.NonCommercial, reg.SourceOf(i)!.LicenseTier));

        File.Delete(ExternalDataRegistry.PathOf(_p.RootPath));
        FakeModel(null);
        Assert.True(TrainingProvenanceStore.ForExport(_p, ModelDir).EvaluationOnly);
    }
}
