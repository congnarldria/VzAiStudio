using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Factory;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>第 14 階段：工廠模式、報表、資料包、標注互轉、硬體、清理、快捷鍵與偏好設定。</summary>
public sealed class Phase14ToolsTests
{
    [Fact]
    public void FactoryFilter_Statistics_AndPredictionConfusion()
    {
        var images = new List<FactoryImageRecord>
        {
            new() { Id = "a", FileName = "刮痕-01.png", TagIds = ["t1"], Inferred = true, PredictedOk = false, PredictedClass = "刮痕", MaxScore = 0.9, TotalArea = 40, DetectCount = 2 },
            new() { Id = "b", FileName = "良品-02.png", TagIds = ["t2"], Inferred = true, PredictedOk = true, PredictedClass = "OK", MaxScore = 0.1, TotalArea = 0, DetectCount = 0 },
            new() { Id = "c", FileName = "刮痕-03.png", TagIds = ["t1"], Inferred = false, PredictedClass = "", MaxScore = 0, TotalArea = 0, DetectCount = 0 }
        };

        var filtered = FactoryFilterEngine.Apply(images, new FactoryFilterQuery
        {
            NameContains = "刮痕",
            ImageTagIds = ["t1"],
            PredictedNg = true,
            MinScore = 0.5,
            MaxArea = 80,
            MinDetectCount = 1
        });
        Assert.Single(filtered);
        Assert.Equal("a", filtered[0].Id);

        var items = new List<FactoryDetectionItem>
        {
            new() { ClassName = "刮痕", X = 3, Y = 4, Area = 20, LongSide = 10, ShortSide = 2, Width = 10, Height = 2, Score = 0.9 },
            new() { ClassName = "刮痕", X = 6, Y = 8, Area = 12, LongSide = 6, ShortSide = 2, Width = 6, Height = 2, Score = 0.8 }
        };
        var stats = FactoryStatisticsEngine.Build("segment", items);
        Assert.Contains(stats, s => s.Dimension == "類別" && s.Key == "刮痕" && s.Count == 2);
        Assert.Contains(stats, s => s.Dimension == "面積");
        Assert.Contains(stats, s => s.Dimension == "長邊");
        Assert.Contains(stats, s => s.Dimension == "短邊");
        Assert.Equal(["類別"], FactoryStatDimensions.ForType("classify"));
        Assert.Contains("角度", FactoryStatDimensions.ForType("location"));
        Assert.DoesNotContain("類別", FactoryStatDimensions.ForType("unsuper-segment"));
        Assert.Contains("寬度", FactoryStatDimensions.ForType("detection"));
        Assert.Contains("位置", FactoryStatDimensions.ForType("ocr"));

        var results = new List<FactoryImageResult>
        {
            new() { ImageId = "a", Items = items }
        };
        var countMatrix = FactoryConfusionEngine.Build(images, results, new FactoryFilterQuery { NameContains = "刮痕" }, regionLevel: true, probability: false);
        Assert.Equal(["刮痕"], countMatrix.PredictedLabels);
        Assert.Equal(2, countMatrix.Values[0]);
        var probMatrix = FactoryConfusionEngine.Build(images, results, null, regionLevel: false, probability: true);
        Assert.True(probMatrix.Probability);
        Assert.Equal(1.0, probMatrix.Values.Sum(), 3);
        Assert.False(countMatrix.RegionLevel == false && countMatrix.PredictedLabels.Count == 0);
    }

    [Fact]
    public void FactoryMode_BlocksAnnotation_AndSupportsImportAddBack()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("工廠專案");
        var source = tmp.WriteDummyImage("問題圖.png");
        tmp.Session.ImportImages([source]);
        var regularId = project.Catalog.Images[0].Id;

        var imported = tmp.Session.Factory.ImportFromRegularInput(project, [regularId], ["tag-a"]);
        Assert.Single(imported);
        Assert.Contains("tag-a", imported[0].TagIds);

        var local = tmp.Session.Factory.ImportLocalFiles(project, [tmp.WriteDummyImage("本機.png")]);
        Assert.Single(local);

        Assert.Throws<StudioException>(() => FactoryModeService.EnsureNotAnnotating(true));
        FactoryModeService.EnsureNotAnnotating(false);

        // 本機匯入的工廠影像內容與常規 Input 不同，加回後常規清單應增加一張。
        var added = tmp.Session.Factory.AddBackToRegularInput(project, local[0].Id, tmp.Session.Imports);
        Assert.False(string.IsNullOrWhiteSpace(added.FileName));
        Assert.True(project.Catalog.Images.Count >= 2);
    }

    [Fact]
    public void ReportExport_WritesHtmlAndCsv()
    {
        using var tmp = new TempWorkspace();
        var request = new ReportExportRequest
        {
            ProjectName = "報表專案",
            ModuleName = "分割-1",
            TypeId = "segment",
            FilterSummary = "名稱含刮痕",
            Images =
            [
                new FactoryImageRecord { Id = "a", FileName = "a.png", Inferred = true, PredictedOk = false, PredictedClass = "刮痕", MaxScore = 0.8, TotalArea = 12, DetectCount = 1 }
            ],
            Statistics = [new FactoryStatRow { Dimension = "類別", Key = "刮痕", Count = 1 }],
            Confusion = new FactoryConfusionMatrix { PredictedLabels = ["刮痕"], Values = [1], Total = 1 }
        };
        var result = new ReportExportService().Export(Path.Combine(tmp.Root, "reports"), request);
        Assert.True(File.Exists(result.HtmlPath));
        Assert.True(File.Exists(result.CsvPath));
        var html = File.ReadAllText(result.HtmlPath);
        var csv = File.ReadAllText(result.CsvPath);
        Assert.Contains("摘要指標", html);
        Assert.Contains("預測混淆矩陣", html);
        Assert.Contains("逐圖明細", html);
        Assert.Contains("a.png", csv);
        Assert.Contains("刮痕", csv);
    }

    [Fact]
    public void DataPackage_ExportImport_AndThreeAndTags()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("資料包專案");
        tmp.Session.ImportImages([tmp.WriteDummyImage("keep.png"), tmp.WriteDummyImage("drop.png")]);
        var t1 = tmp.Session.Tags.Add(project, TagKind.Image, "線別A");
        var t2 = tmp.Session.Tags.Add(project, TagKind.Image, "班別B");
        var t3 = tmp.Session.Tags.Add(project, TagKind.Image, "站點C");
        tmp.Session.Tags.ApplyImageTags(project, [project.Catalog.Images[0].Id], [t1.Id, t2.Id, t3.Id]);
        tmp.Session.Tags.ApplyImageTags(project, [project.Catalog.Images[1].Id], [t1.Id]);

        var flow = new FlowEditorState(project.Flow);
        flow.AddNode("segment", flow.Document.Nodes[0].Id);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var node = project.Flow.Nodes.First(n => n.TypeId == "segment");

        var exportDir = Path.Combine(tmp.Root, "pack");
        tmp.Session.Packages.Export(project, node.Id, node.TypeId, node.DisplayName, exportDir, new ModulePackageExportOptions
        {
            IncludeImages = true,
            IncludeLabels = true,
            AsZip = false
        });
        Assert.True(File.Exists(Path.Combine(exportDir, "manifest.json")));

        Assert.True(ModuleDataPackageService.MatchesAndTags([t1.Id, t2.Id, t3.Id], [t1.Id, t2.Id, t3.Id]));
        Assert.False(ModuleDataPackageService.MatchesAndTags([t1.Id], [t1.Id, t2.Id, t3.Id]));
        Assert.Throws<StudioException>(() => tmp.Session.Packages.Import(project, exportDir, node.Id, new ModulePackageImportOptions
        {
            AndTagIds = ["1", "2", "3", "4"]
        }, tmp.Session.Imports));

        using var tmp2 = new TempWorkspace();
        tmp2.CreateWorkspaceFolder();
        var dest = tmp2.Session.CreateProject("匯入目標");
        var destFlow = new FlowEditorState(dest.Flow);
        destFlow.AddNode("segment", destFlow.Document.Nodes[0].Id);
        dest.Flow = destFlow.Document;
        tmp2.Session.SaveActiveProjectFlow();
        var destNode = dest.Flow.Nodes.First(n => n.TypeId == "segment");
        int imported = tmp2.Session.Packages.Import(dest, exportDir, destNode.Id, new ModulePackageImportOptions
        {
            ImportImages = true,
            ImportLabels = true,
            AndTagIds = [t1.Id, t2.Id, t3.Id]
        }, tmp2.Session.Imports);
        Assert.Equal(1, imported);
        Assert.Contains(dest.Catalog.Images, i => i.FileName == "keep.png");
        Assert.DoesNotContain(dest.Catalog.Images, i => i.FileName == "drop.png");
    }

    [Fact]
    public void AnnotationConversion_AndThirdPartyImport()
    {
        var canvas = new MaskCanvas(20, 16);
        canvas.Defect[canvas.Index(4, 5)] = 1;
        canvas.Defect[canvas.Index(5, 5)] = 1;
        canvas.Defect[canvas.Index(4, 6)] = 1;
        var palette = LabelPaletteService.CreateDefault();
        var boxes = AnnotationConversionService.SegmentationToDetection(canvas, palette);
        Assert.NotEmpty(boxes);
        var restored = AnnotationConversionService.DetectionToSegmentation(boxes, 20, 16);
        Assert.True(restored.HasAnyDefect());

        var ocr = AnnotationConversionService.DetectionToOcr(boxes, 20, 16);
        var back = AnnotationConversionService.OcrToDetection(ocr, 20, 16);
        Assert.Equal(boxes.Count, back.Count);

        var points = AnnotationConversionService.DetectionToLocation(boxes, 20, 16);
        var locBoxes = AnnotationConversionService.LocationToDetection(points, 20, 16);
        Assert.Equal(boxes.Count, locBoxes.Count);
        var assembly = AnnotationConversionService.DetectionToAssembly(boxes, 20, 16);
        Assert.Equal(points.Count, assembly.Count);

        using var tmp = new TempWorkspace();
        var labelme = Path.Combine(tmp.Root, "a.json");
        File.WriteAllText(labelme, """
            {"imagePath":"part.png","imageWidth":32,"imageHeight":24,"shapes":[{"label":"刮痕","shape_type":"rectangle","points":[[2,3],[10,12]]}]}
            """);
        var imported = ThirdPartyAnnotationImportService.ImportLabelme(labelme);
        Assert.Single(imported.Boxes);
        Assert.Equal(2, imported.Boxes[0].X);
        Assert.Equal(3, imported.Boxes[0].Y);

        var xml = Path.Combine(tmp.Root, "b.xml");
        File.WriteAllText(xml, """
            <annotation><filename>part.png</filename><size><width>32</width><height>24</height></size>
            <object><name>刮痕</name><bndbox><xmin>1</xmin><ymin>2</ymin><xmax>8</xmax><ymax>9</ymax></bndbox></object></annotation>
            """);
        var xmlImported = ThirdPartyAnnotationImportService.ImportLabelImgXml(xml);
        Assert.Single(xmlImported.Boxes);

        var json = Path.Combine(tmp.Root, "c.json");
        File.WriteAllText(json, """[{"x":1,"y":2,"width":5,"height":6}]""");
        var jsonImported = ThirdPartyAnnotationImportService.ImportLabelImgJson(json);
        Assert.Single(jsonImported.Boxes);
    }

    [Fact]
    public void ModelExport_HonestyNote_AndQueueAndNewOnlyPlan()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("模型專案");
        tmp.Session.ImportImages([tmp.WriteDummyImage("old.png"), tmp.WriteDummyImage("new.png")]);
        var flow = new FlowEditorState(project.Flow);
        flow.AddNode("segment", flow.Document.Nodes[0].Id);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var node = project.Flow.Nodes.First(n => n.TypeId == "segment");
        var modelDir = Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, node.Id);
        Directory.CreateDirectory(modelDir);
        File.WriteAllText(Path.Combine(modelDir, "model.vzseg.pt"), "fake-weights-for-export-test");
        File.WriteAllText(Path.Combine(modelDir, StudioFormat.ModelMetaFileName), "{\"architecture\":\"Simple\"}");

        var dest = Path.Combine(tmp.Root, "export");
        tmp.Session.ModelExport.Export(project, node.Id, node.TypeId, node.DisplayName, dest);
        var manifest = tmp.Session.ModelExport.ReadManifest(dest);
        Assert.Contains("不能被其他軟體載入", manifest.CompatibilityNote);
        Assert.DoesNotContain("\u963f\u4e18", manifest.CompatibilityNote);
        Assert.DoesNotContain(".vfmodel", manifest.CompatibilityNote);
        var readme = File.ReadAllText(Path.Combine(dest, "README.txt"));
        Assert.Contains("不能被其他軟體載入", readme);
        Assert.DoesNotContain("\u963f\u4e18", readme);
        Assert.DoesNotContain(".vfmodel", readme);
        Assert.Equal(ModelExportService.HonestyNote, "VzAiStudio 自有格式，不能被其他軟體載入");

        var queue = tmp.Session.TrainingQueue;
        var first = queue.Enqueue(project.RootPath, node.Id, node.TypeId, "第一項");
        var second = queue.Enqueue(project.RootPath, node.Id, node.TypeId, "第二項");
        queue.Move(second.Id, -1);
        Assert.Equal(second.Id, queue.Load().Items.OrderBy(i => i.Order).First().Id);
        queue.Cancel(first.Id);
        Assert.Equal(TrainingQueueStatus.Cancelled, queue.Load().Items.First(i => i.Id == first.Id).Status);

        var predDir = Path.Combine(modelDir, StudioFormat.PredictionsFolderName);
        Directory.CreateDirectory(predDir);
        File.WriteAllText(Path.Combine(predDir, project.Catalog.Images[0].Id + StudioFormat.PredictionCacheSuffix), "cached");
        var plan = BatchInferenceService.PlanNewOnly(project, node.Id, "segment");
        Assert.Single(plan.Targets);
        Assert.Equal(1, plan.SkippedAlreadyInferred);
        Assert.Equal(2, BatchInferenceService.PlanAll(project).Targets.Count);

        var insight = tmp.Session.ModelInsight.Load(project.RootPath, node.Id);
        Assert.True(insight.HasInfo);
        Assert.False(insight.HasCurves);
        Assert.Contains("尚無", insight.HonestyMessage);
    }

    [Fact]
    public void Hardware_GpuZeroForcesCpu_AndAutoFallbackWithoutCuda()
    {
        var gpuZero = ComputeDeviceSelector.Resolve(ComputeDeviceMode.Cuda, cudaAvailable: true, requestedFp16: true, cpuThreads: 0, maxGpuCount: 0);
        Assert.True(gpuZero.Success);
        Assert.Equal(ComputeDeviceMode.Cpu, gpuZero.Resolved);
        Assert.False(gpuZero.UseCuda);
        Assert.False(gpuZero.UseFp16);
        Assert.Contains("最大 GPU 數量為 0", gpuZero.Message);

        var auto = ComputeDeviceSelector.Resolve(ComputeDeviceMode.Auto, cudaAvailable: false, requestedFp16: true);
        Assert.True(auto.Success);
        Assert.Equal(ComputeDeviceMode.Cpu, auto.Resolved);
        Assert.False(auto.UseFp16);
        Assert.Equal("未偵測到可用 CUDA 顯卡，自動改用 CPU 執行", auto.Message);

        var cuda = ComputeDeviceSelector.Resolve(ComputeDeviceMode.Cuda, cudaAvailable: false, requestedFp16: true);
        Assert.False(cuda.Success);
        Assert.Contains("未偵測到可用 CUDA 顯卡", cuda.Message);

        // 這個測試會改寫行程共用的硬體設定；結束時必須還原，避免平行執行的其他測試讀到「最大 GPU 數量為 0」而被強制改用 CPU。
        var previousHardware = HardwareRuntime.Current;
        try
        {
        var settings = HardwareSettingsDocument.CreateDefault();
        settings.Train.MaxGpuCount = 0;
        settings.Infer.MaxGpuCount = 0;
        HardwareRuntime.Apply(settings);
        var train = HardwareRuntime.ResolveTrain(ComputeDeviceMode.Auto, cudaAvailable: true, requestedFp16: true);
        var infer = HardwareRuntime.ResolveInfer(ComputeDeviceMode.Cuda, cudaAvailable: true, requestedFp16: true);
        Assert.Equal(ComputeDeviceMode.Cpu, train.Resolved);
        Assert.Equal(ComputeDeviceMode.Cpu, infer.Resolved);
        Assert.False(train.UseFp16);
        Assert.False(infer.UseFp16);
        }
        finally
        {
            HardwareRuntime.Apply(previousHardware);
        }
    }

    [Fact]
    public void CleanupScan_DoesNotDeleteProtectedFiles()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("清理專案");
        tmp.Session.ImportImages([tmp.WriteDummyImage("keep.png")]);
        var imagePath = tmp.Session.ActiveProject!.Catalog.Images[0].SourceAddress!;
        var cache = Path.Combine(project.RootPath, StudioFormat.CacheFolderName, "thumb-cache.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        File.WriteAllBytes(cache, new byte[32]);
        var model = Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, "keep-model.pt");
        Directory.CreateDirectory(Path.GetDirectoryName(model)!);
        File.WriteAllText(model, "model");

        var scan = tmp.Session.ScanActiveProjectCleanup();
        Assert.Contains(scan.Items, i => i.RelativePath.Contains("thumb-cache.bin"));
        Assert.DoesNotContain(scan.Items, i => i.RelativePath.Contains("keep.png"));
        Assert.DoesNotContain(scan.Items, i => i.RelativePath.Contains("keep-model.pt"));

        var cleaned = tmp.Session.CleanupActiveProject();
        Assert.True(cleaned.DeletedFileCount >= 1);
        Assert.False(File.Exists(cache));
        Assert.True(File.Exists(imagePath));
        Assert.True(File.Exists(model));
    }

    [Fact]
    public void Shortcuts_WindowLayout_Preferences_AndRecentProjectsPersist()
    {
        Assert.Contains(ShortcutCatalog.All, s => s.Gesture == "Ctrl+O");
        Assert.Contains(ShortcutCatalog.All, s => s.Gesture == "Ctrl+S");
        Assert.Contains(ShortcutCatalog.All, s => s.Gesture == "Ctrl+Z");
        Assert.Contains(ShortcutCatalog.All, s => s.Gesture == "Ctrl+Y");
        Assert.Contains(ShortcutCatalog.All, s => s.Gesture == "Space");
        Assert.Contains(ShortcutCatalog.All, s => s.Gesture == "Delete");
        Assert.Contains(ShortcutCatalog.All, s => s.Gesture == "F5");
        Assert.Contains(ShortcutCatalog.All, s => s.Gesture == "Ctrl+L");
        Assert.Contains(ShortcutCatalog.All, s => s.Gesture == "F12");
        Assert.Contains(ShortcutCatalog.All, s => s.Gesture == "↑ / ↓");
        Assert.Contains(ShortcutCatalog.All, s => s.Gesture == "Home / End");

        using var tmp = new TempWorkspace();
        tmp.Session.Preferences.SaveWindowLayout(new WindowLayoutSettingsDocument
        {
            ShowRulers = false,
            ShowGuideLines = true,
            ShowCoordinates = false,
            ShowImageInfoBar = false,
            ShowAdvancedParameters = true,
            ShowOkNgBadge = false
        });
        var layout = tmp.Session.Preferences.LoadWindowLayout();
        Assert.False(layout.ShowRulers);
        Assert.True(layout.ShowGuideLines);
        Assert.False(layout.ShowCoordinates);
        Assert.True(layout.ShowAdvancedParameters);
        Assert.False(layout.ShowOkNgBadge);

        tmp.Session.Preferences.SavePreferences(new StudioPreferencesDocument
        {
            ThemeName = "深色工業",
            DefaultDeviceMode = ComputeDeviceMode.Cpu,
            ShowAutoSaveVersionHint = false,
            DefaultWorkspaceFolder = @"D:\中文工作區",
            DefaultProjectFolder = @"D:\中文專案",
            LogLevel = "警告"
        });
        var pref = tmp.Session.Preferences.LoadPreferences();
        Assert.Equal(ComputeDeviceMode.Cpu, pref.DefaultDeviceMode);
        Assert.Equal(@"D:\中文工作區", pref.DefaultWorkspaceFolder);
        Assert.Equal("警告", pref.LogLevel);

        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("最近專案");
        tmp.Session.CloseCurrentProject();
        var recent = tmp.Session.ListRecentProjects();
        Assert.Contains(recent, r => r.Name == "最近專案" || r.Path == project.RootPath);

        var preview = ParameterPreviewEngine.Preview(new ParameterPreviewRequest
        {
            ImageWidth = 100,
            ImageHeight = 80,
            RotateMinDeg = -10,
            RotateMaxDeg = 10,
            Scale = 1.2,
            RoiX = 10,
            RoiY = 8,
            RoiWidth = 40,
            RoiHeight = 30
        }, 25);
        Assert.Equal(10, preview.PreviewAngleDeg);
        Assert.Equal(4, preview.RotatedCorners.Count);
        Assert.All(preview.RotatedCorners, p =>
        {
            Assert.InRange(p.X, 0, 100);
            Assert.InRange(p.Y, 0, 80);
        });
    }

    [Fact]
    public void ModelExport_ExcludesPredictionCachesAndTrainCache()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("模型匯出過濾測試");
        var flow = new FlowEditorState(project.Flow);
        flow.AddNode("segment", flow.Document.Nodes[0].Id);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var node = project.Flow.Nodes.First(n => n.TypeId == "segment");

        var modelDir = Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, node.Id);
        var predDir = Path.Combine(modelDir, StudioFormat.PredictionsFolderName);
        var cacheDir = Path.Combine(modelDir, "train-cache");
        Directory.CreateDirectory(predDir);
        Directory.CreateDirectory(cacheDir);
        File.WriteAllText(Path.Combine(modelDir, "model.vzseg.pt"), "weights");
        File.WriteAllText(Path.Combine(modelDir, StudioFormat.ModelMetaFileName), "{\"architecture\":\"SmallDefect\"}");
        File.WriteAllText(Path.Combine(predDir, "img01" + StudioFormat.PredictionCacheSuffix), "cached-prob-map");
        File.WriteAllText(Path.Combine(cacheDir, "sample01.bin"), "train-temp");

        var dest = Path.Combine(tmp.Root, "export-clean");
        tmp.Session.ModelExport.Export(project, node.Id, node.TypeId, node.DisplayName, dest);
        var manifest = tmp.Session.ModelExport.ReadManifest(dest);

        Assert.Contains("model.vzseg.pt", manifest.Files);
        Assert.Contains(StudioFormat.ModelMetaFileName, manifest.Files);
        Assert.DoesNotContain(manifest.Files, f => f.StartsWith(StudioFormat.PredictionsFolderName + "/", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(manifest.Files, f => f.StartsWith("train-cache/", StringComparison.OrdinalIgnoreCase));
        Assert.False(Directory.Exists(Path.Combine(dest, StudioFormat.PredictionsFolderName)));
        Assert.False(Directory.Exists(Path.Combine(dest, "train-cache")));
    }
}
