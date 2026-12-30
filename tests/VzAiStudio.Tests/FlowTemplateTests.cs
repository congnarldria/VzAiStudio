using System.Text.Json;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging.Sources;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Templates;
using VzAiStudio.Core.Training;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>流程模板：序列化往返、套用、保留影像標註、自訂模板與舊版 schema。</summary>
public sealed class FlowTemplateTests
{
    [Fact]
    public void BuiltInTemplates_RoundTrip_KeepsParameters()
    {
        foreach (var original in BuiltInFlowTemplates.All())
        {
            var json = FlowTemplateSerializer.Serialize(original);
            var loaded = FlowTemplateSerializer.Deserialize(json);
            Assert.Equal(FlowTemplateSerializer.CanonicalJson(original), FlowTemplateSerializer.CanonicalJson(loaded));
            Assert.DoesNotContain("images/", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".vzseg.pt", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("defect.vzrle", json, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void OldSchema_WithoutVersion_StillLoads()
    {
        var json = """
            {
              "format": "vzflowtpl",
              "name": "舊版模板",
              "description": "缺少 schemaVersion 與 warmup",
              "flow": {
                "format": "vzflow",
                "formatVersion": 1,
                "nodes": [
                  { "id": "in1", "typeId": "input", "displayName": "輸入", "enabled": true, "x": 36, "y": 28 }
                ],
                "edges": []
              }
            }
            """;
        var doc = FlowTemplateSerializer.Deserialize(json);
        Assert.Equal(FlowTemplateSchema.CurrentVersion, doc.SchemaVersion);
        Assert.Equal("舊版模板", doc.Name);
        Assert.True(doc.Warmup.Enabled);
        Assert.Equal(3, doc.Warmup.MinRuns);
        Assert.NotNull(FlowGraph.FindInputNode(doc.Flow));
    }

    [Fact]
    public void CreateProject_WithTemplate_BuildsFlow()
    {
        using var env = TemplateTestEnv.Create();
        var created = env.Session.CreateProject("模板新建", "說明", BuiltInFlowTemplates.ClassifyId);
        Assert.Contains(created.Flow.Nodes, n => n.TypeId == "classify");
        Assert.Contains(created.Flow.Nodes, n => n.TypeId == ToolRegistry.ViewConverterTypeId);
        Assert.False(FlowValidator.Validate(created.Flow).HasErrors, FlowValidator.Validate(created.Flow).SummaryText);
        var cls = created.Flow.Nodes.First(n => n.TypeId == "classify");
        var train = env.Session.ClassificationTraining.LoadTrainOrDefault(created.RootPath, cls.Id);
        Assert.Equal(20, train.Epochs);
        Assert.Equal(128, train.InputWidth);
    }

    [Fact]
    public void ApplyBuiltIn_WritesFlowAndParameters()
    {
        using var env = TemplateTestEnv.Create();
        var template = BuiltInFlowTemplates.TwoStageGrayScrew();
        var result = env.Session.FlowTemplates.Apply(env.Project, template, backupExisting: true);
        Assert.True(result.Success, result.Message);

        var flow = env.Session.Flows.LoadOrCreate(env.Project.RootPath);
        Assert.Contains(flow.Nodes, n => n.DisplayName == "螺絲／端面定位");
        Assert.Contains(flow.Nodes, n => n.DisplayName == "牙傷分割");
        Assert.Contains(flow.Nodes, n => n.TypeId == ToolRegistry.ViewConverterTypeId);
        Assert.Contains(flow.Nodes, n => n.TypeId == ToolRegistry.IntegrationTypeId);
        Assert.False(FlowValidator.Validate(flow).HasErrors, FlowValidator.Validate(flow).SummaryText);

        var locate = flow.Nodes.First(n => n.DisplayName == "螺絲／端面定位");
        var trainPath = Path.Combine(SegmentationTrainingService.NodeDir(env.Project.RootPath, locate.Id), "train-ui-config.json");
        var train = JsonFileStore.Read<SegmentationTrainConfig>(trainPath, "訓練參數");
        Assert.Equal(ChannelMode.Grayscale, train.ChannelMode);

        var crop = flow.Nodes.First(n => n.DisplayName == "動態裁切");
        var view = env.Session.ViewConverters.PeekOrDefault(env.Project.RootPath, crop.Id);
        Assert.True(view.DynamicCrop.Enabled);
        Assert.False(view.DynamicCrop.EnableRotation);

        var defect = flow.Nodes.First(n => n.DisplayName == "牙傷分割");
        var labels = env.Session.Segmentations.PeekOrDefault(env.Project.RootPath, defect.Id);
        Assert.Contains(labels.Palette.Classes, c => c.Name == "牙傷" && c.Color == "#2ECC71");
    }

    [Fact]
    public void ApplyToExistingProject_DoesNotDeleteImagesOrAnnotations()
    {
        using var env = TemplateTestEnv.Create();
        var imagePath = Path.Combine(env.Root, "keep.bmp");
        WriteTinyBmp(imagePath);
        env.Session.Imports.ImportFiles(env.Project, [imagePath]);
        env.Session.SaveActiveProjectCatalog();
        Assert.Single(env.Project.Catalog.Images);

        var flow = new FlowEditorState(env.Project.Flow);
        var input = FlowGraph.FindInputNode(flow.Document)!.Id;
        var added = flow.AddNode("segment", input);
        Assert.True(added.Success, added.Message);
        env.Project.Flow = FlowGraph.Clone(flow.Document);
        env.Session.SaveActiveProjectFlow();
        var segId = env.Project.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        var labels = env.Session.Segmentations.LoadOrCreate(env.Project, segId);
        var imageId = env.Project.Catalog.Images[0].Id;
        labels.Images[imageId] = new VzAiStudio.Core.Segmentation.SegmentationImageRecord { ImageId = imageId };
        env.Session.Segmentations.SaveDocument(env.Project.RootPath, labels);
        var labelFile = SegmentationService.DocumentPath(env.Project.RootPath, segId);
        Assert.True(File.Exists(labelFile));

        var result = env.Session.FlowTemplates.Apply(env.Project, BuiltInFlowTemplates.SingleSegment(), backupExisting: true);
        Assert.True(result.Success, result.Message);
        Assert.False(string.IsNullOrWhiteSpace(result.BackupPath));
        Assert.True(Directory.Exists(result.BackupPath));

        var reopened = env.Session.Projects.Open(env.Project.RootPath);
        Assert.Single(reopened.Catalog.Images);
        var kept = reopened.Catalog.Images[0];
        Assert.Equal(imagePath, kept.SourceAddress);
        Assert.True(File.Exists(imagePath), "來源影像不可被刪除。");
        Assert.True(File.Exists(ImagePathResolver.ResolveReadablePath(reopened.RootPath, kept)), "套用模板後影像位址仍應可讀。");
        Assert.True(File.Exists(labelFile), "既有標註檔不可被刪除。");
        Assert.True(Directory.Exists(Path.Combine(env.Project.RootPath, "images")));
    }

    [Fact]
    public void CustomTemplate_SaveLoadImportExport_Works()
    {
        using var env = TemplateTestEnv.Create();
        env.Session.FlowTemplates.Apply(env.Project, BuiltInFlowTemplates.Classify(), backupExisting: false);
        env.Project.Flow = env.Session.Flows.LoadOrCreate(env.Project.RootPath);

        var captured = env.Session.FlowTemplates.Capture(env.Project, "現場分類", "客戶機台用");
        var saved = env.Session.Templates.SaveCustom(captured);
        var loaded = env.Session.Templates.Load(saved.Id);
        Assert.Equal("現場分類", loaded.Name);
        Assert.Equal(FlowTemplateSerializer.CanonicalJson(saved), FlowTemplateSerializer.CanonicalJson(loaded));

        var exportPath = Path.Combine(env.Root, "export.vzflowtpl.json");
        env.Session.Templates.ExportFile(saved.Id, exportPath);
        Assert.True(File.Exists(exportPath));

        env.Session.Templates.Delete(saved.Id);
        Assert.Null(env.Session.Templates.FindCustomPath(saved.Id));

        var imported = env.Session.Templates.ImportFile(exportPath);
        Assert.Equal("現場分類", imported.Name);
        Assert.Contains(env.Session.Templates.List(), i => i.Id == imported.Id && !i.BuiltIn);

        var copy = env.Session.Templates.Duplicate(BuiltInFlowTemplates.SingleSegmentId, "單段自訂");
        Assert.False(copy.BuiltIn);
        var renamed = env.Session.Templates.Rename(copy.Id, "單段自訂改名");
        Assert.Equal("單段自訂改名", renamed.Name);

        Assert.Throws<VzAiStudio.Core.Exceptions.StudioException>(() => env.Session.Templates.Delete(BuiltInFlowTemplates.SingleSegmentId));
    }

    [Fact]
    public void OpenStroke_CanEndOrCancel_WithoutLeavingHalfStroke()
    {
        var canvas = new VzAiStudio.Core.Segmentation.MaskCanvas(8, 8);
        var editor = new VzAiStudio.Core.Segmentation.SegmentationEditorState(
            VzAiStudio.Core.Services.SegmentationService.CreateEmpty("seg-stroke"), canvas)
        {
            BrushSize = 1
        };
        editor.BeginStroke();
        editor.PaintStamp(3, 3);
        Assert.True(editor.HasOpenStroke);
        Assert.NotEqual(0, canvas.Defect[canvas.Index(3, 3)]);

        editor.CancelStroke();
        Assert.False(editor.HasOpenStroke);
        Assert.Equal(0, canvas.Defect[canvas.Index(3, 3)]);

        editor.BeginStroke();
        editor.PaintStamp(2, 2);
        editor.EndStroke();
        Assert.False(editor.HasOpenStroke);
        Assert.NotEqual(0, canvas.Defect[canvas.Index(2, 2)]);
    }

    [Fact]
    public void Apply_KeepsExistingClassIds_WhenTemplateClassesDiffer()
    {
        using var env = TemplateTestEnv.Create();
        var imagePath = Path.Combine(env.Root, "mask.bmp");
        WriteTinyBmp(imagePath);
        env.Session.Imports.ImportFiles(env.Project, [imagePath]);
        env.Session.SaveActiveProjectCatalog();

        var flow = new FlowEditorState(env.Project.Flow);
        Assert.True(flow.AddNode("segment", FlowGraph.FindInputNode(flow.Document)!.Id).Success);
        env.Project.Flow = FlowGraph.Clone(flow.Document);
        env.Session.SaveActiveProjectFlow();
        var seg = env.Project.Flow.Nodes.First(n => n.TypeId == "segment");
        var labels = env.Session.Segmentations.LoadOrCreate(env.Project, seg.Id);
        labels.Palette.Classes = [new VzAiStudio.Core.Segmentation.LabelClass { Id = 1, Name = "刮痕", Color = "#2ECC71" }];
        var imageId = env.Project.Catalog.Images[0].Id;
        labels.Images[imageId] = new VzAiStudio.Core.Segmentation.SegmentationImageRecord
        {
            ImageId = imageId,
            Views = { ["full"] = new VzAiStudio.Core.Segmentation.SegmentationViewRecord { ViewId = "full", Width = 1, Height = 1, HasDefect = true } }
        };
        env.Session.Segmentations.SaveDocument(env.Project.RootPath, labels);
        var canvas = new VzAiStudio.Core.Segmentation.MaskCanvas(1, 1);
        canvas.Defect[0] = 1;
        env.Session.Segmentations.SaveCanvas(env.Project.RootPath, labels, imageId, "full", canvas);

        var conflicts = env.Session.FlowTemplates.DescribeClassConflicts(env.Project, BuiltInFlowTemplates.SingleSegment());
        Assert.NotEmpty(conflicts);

        var result = env.Session.FlowTemplates.Apply(env.Project, BuiltInFlowTemplates.SingleSegment(), backupExisting: true);
        Assert.True(result.Success, result.Message);
        env.Project.Flow = env.Session.Flows.LoadOrCreate(env.Project.RootPath);
        var kept = env.Project.Flow.Nodes.First(n => n.TypeId == "segment");
        Assert.Equal(seg.Id, kept.Id);
        var after = env.Session.Segmentations.PeekOrDefault(env.Project.RootPath, kept.Id);
        Assert.Contains(after.Palette.Classes, c => c.Id == 1 && c.Name == "刮痕");
        Assert.Contains(after.Palette.Classes, c => c.Name == "缺陷");
        var loaded = env.Session.Segmentations.LoadCanvas(env.Project.RootPath, kept.Id, imageId, "full", 1, 1);
        Assert.Equal(1, loaded.Defect[0]);
    }

    [Fact]
    public void Apply_BackupKeepsRemovedNodeAnnotations_AndRestoreBringsFlowBack()
    {
        using var env = TemplateTestEnv.Create();
        var flow = new FlowEditorState(env.Project.Flow);
        Assert.True(flow.AddNode("classify", FlowGraph.FindInputNode(flow.Document)!.Id).Success);
        env.Project.Flow = FlowGraph.Clone(flow.Document);
        env.Session.SaveActiveProjectFlow();
        var clsId = env.Project.Flow.Nodes.First(n => n.TypeId == "classify").Id;
        env.Session.Classifications.LoadOrCreate(env.Project, clsId);
        var oldFlowNames = env.Project.Flow.Nodes.Select(n => n.DisplayName).ToList();

        var result = env.Session.FlowTemplates.Apply(env.Project, BuiltInFlowTemplates.SingleSegment(), backupExisting: true);
        Assert.True(result.Success, result.Message);
        Assert.False(string.IsNullOrWhiteSpace(result.BackupPath));
        var backupLabels = Path.Combine(result.BackupPath!, "labels", clsId);
        Assert.True(Directory.Exists(backupLabels), "被移出流程的分類節點標註應留在備份。");
        Assert.True(Directory.Exists(Path.Combine(env.Project.RootPath, "labels", clsId)), "移除節點的標註目錄不可被刪掉。");

        var restored = env.Session.FlowTemplates.RestoreLastBackup(env.Project);
        Assert.True(restored.Success, restored.Message);
        env.Project.Flow = env.Session.Flows.LoadOrCreate(env.Project.RootPath);
        Assert.Equal(oldFlowNames, env.Project.Flow.Nodes.Select(n => n.DisplayName).ToList());
        Assert.Contains(env.Project.Flow.Nodes, n => n.Id == clsId);
    }

    [Fact]
    public void Apply_ConfirmedMapping_RemapsMaskClassIds()
    {
        using var env = TemplateTestEnv.Create();
        var imagePath = Path.Combine(env.Root, "map.bmp");
        WriteTinyBmp(imagePath);
        env.Session.Imports.ImportFiles(env.Project, [imagePath]);
        env.Session.SaveActiveProjectCatalog();

        var flow = new FlowEditorState(env.Project.Flow);
        Assert.True(flow.AddNode("segment", FlowGraph.FindInputNode(flow.Document)!.Id).Success);
        env.Project.Flow = FlowGraph.Clone(flow.Document);
        env.Session.SaveActiveProjectFlow();
        var seg = env.Project.Flow.Nodes.First(n => n.TypeId == "segment");
        var labels = env.Session.Segmentations.LoadOrCreate(env.Project, seg.Id);
        labels.Palette.Classes = [new VzAiStudio.Core.Segmentation.LabelClass { Id = 1, Name = "刮痕", Color = "#2ECC71" }];
        var imageId = env.Project.Catalog.Images[0].Id;
        labels.Images[imageId] = new VzAiStudio.Core.Segmentation.SegmentationImageRecord
        {
            ImageId = imageId,
            Views = { ["full"] = new VzAiStudio.Core.Segmentation.SegmentationViewRecord { ViewId = "full", Width = 1, Height = 1, HasDefect = true } }
        };
        env.Session.Segmentations.SaveDocument(env.Project.RootPath, labels);
        var canvas = new VzAiStudio.Core.Segmentation.MaskCanvas(1, 1);
        canvas.Defect[0] = 1;
        env.Session.Segmentations.SaveCanvas(env.Project.RootPath, labels, imageId, "full", canvas);

        var conflicts = env.Session.FlowTemplates.DescribeClassConflicts(env.Project, BuiltInFlowTemplates.SingleSegment());
        Assert.Single(conflicts);
        var options = new FlowTemplateApplyOptions
        {
            BackupExisting = true,
            ClassPolicy = FlowTemplateClassPolicy.ApplyConfirmedMapping,
            ConfirmedMappings =
            {
                [conflicts[0].NodeId] =
                [
                    new FlowTemplateClassMapEntry { OldId = 1, OldName = "刮痕", NewId = 1, NewName = "缺陷" }
                ]
            }
        };
        var result = env.Session.FlowTemplates.Apply(env.Project, BuiltInFlowTemplates.SingleSegment(), options);
        Assert.True(result.Success, result.Message);
        env.Project.Flow = env.Session.Flows.LoadOrCreate(env.Project.RootPath);
        var kept = env.Project.Flow.Nodes.First(n => n.TypeId == "segment");
        var after = env.Session.Segmentations.PeekOrDefault(env.Project.RootPath, kept.Id);
        Assert.Contains(after.Palette.Classes, c => c.Id == 1 && c.Name == "缺陷");
        Assert.DoesNotContain(after.Palette.Classes, c => c.Name == "刮痕");
        var loaded = env.Session.Segmentations.LoadCanvas(env.Project.RootPath, kept.Id, imageId, "full", 1, 1);
        Assert.Equal(1, loaded.Defect[0]);
    }

    [Fact]
    public void Apply_WithoutConfirmedMapping_RefusesWhenPolicyRequiresIt()
    {
        using var env = TemplateTestEnv.Create();
        var imagePath = Path.Combine(env.Root, "needmap.bmp");
        WriteTinyBmp(imagePath);
        env.Session.Imports.ImportFiles(env.Project, [imagePath]);
        env.Session.SaveActiveProjectCatalog();
        var flow = new FlowEditorState(env.Project.Flow);
        Assert.True(flow.AddNode("segment", FlowGraph.FindInputNode(flow.Document)!.Id).Success);
        env.Project.Flow = FlowGraph.Clone(flow.Document);
        env.Session.SaveActiveProjectFlow();
        var segId = env.Project.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        var labels = env.Session.Segmentations.LoadOrCreate(env.Project, segId);
        labels.Palette.Classes = [new VzAiStudio.Core.Segmentation.LabelClass { Id = 1, Name = "刮痕", Color = "#2ECC71" }];
        labels.Images[env.Project.Catalog.Images[0].Id] = new VzAiStudio.Core.Segmentation.SegmentationImageRecord
        {
            ImageId = env.Project.Catalog.Images[0].Id
        };
        env.Session.Segmentations.SaveDocument(env.Project.RootPath, labels);

        var result = env.Session.FlowTemplates.Apply(env.Project, BuiltInFlowTemplates.SingleSegment(), new FlowTemplateApplyOptions
        {
            BackupExisting = true,
            ClassPolicy = FlowTemplateClassPolicy.ApplyConfirmedMapping
        });
        Assert.False(result.Success);
        Assert.Contains("對應表", result.Message);
        Assert.Equal("刮痕", env.Session.Segmentations.PeekOrDefault(env.Project.RootPath, segId).Palette.Classes[0].Name);
    }

    [Fact]
    public void Apply_BackupPrefersUnsavedSnapshotLabels()
    {
        using var env = TemplateTestEnv.Create();
        var flow = new FlowEditorState(env.Project.Flow);
        Assert.True(flow.AddNode("segment", FlowGraph.FindInputNode(flow.Document)!.Id).Success);
        env.Project.Flow = FlowGraph.Clone(flow.Document);
        env.Session.SaveActiveProjectFlow();
        var segId = env.Project.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        env.Session.Segmentations.LoadOrCreate(env.Project, segId);

        var liveMarker = Path.Combine(env.Project.RootPath, "labels", segId, "committed-marker.txt");
        File.WriteAllText(liveMarker, "committed");
        var snapDir = Path.Combine(env.Project.RootPath, "temp", "template-unsaved-snapshot", "labels", segId);
        Directory.CreateDirectory(snapDir);
        File.WriteAllText(Path.Combine(snapDir, "unsaved-marker.txt"), "current-unsaved");

        var result = env.Session.FlowTemplates.Apply(env.Project, BuiltInFlowTemplates.SingleSegment(), backupExisting: true);
        Assert.True(result.Success, result.Message);
        Assert.True(File.Exists(Path.Combine(result.BackupPath!, "labels", segId, "unsaved-marker.txt")));
        Assert.False(File.Exists(Path.Combine(result.BackupPath!, "labels", segId, "committed-marker.txt")));
        Assert.True(File.Exists(liveMarker), "選擇不儲存時，工程現場仍應保留已提交標註。");
    }

    [Fact]
    public void Capture_DoesNotIncludeImagesOrWeights()
    {
        using var env = TemplateTestEnv.Create();
        env.Session.FlowTemplates.Apply(env.Project, BuiltInFlowTemplates.SingleSegment(), backupExisting: false);
        env.Project.Flow = env.Session.Flows.LoadOrCreate(env.Project.RootPath);
        var imagePath = Path.Combine(env.Root, "cap.bmp");
        WriteTinyBmp(imagePath);
        env.Session.Imports.ImportFiles(env.Project, [imagePath]);

        var captured = env.Session.FlowTemplates.Capture(env.Project, "擷取測試", "不應含圖");
        var json = FlowTemplateSerializer.Serialize(captured);
        Assert.DoesNotContain(imagePath, json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".bmp", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("model.vzseg", json, StringComparison.OrdinalIgnoreCase);
        using var parsed = JsonDocument.Parse(json);
        Assert.False(parsed.RootElement.TryGetProperty("images", out _));
    }

    private static void WriteTinyBmp(string path)
    {
        // 1×1 24 位元 BMP，不含任何外部素材。
        var bytes = new byte[58];
        bytes[0] = (byte)'B'; bytes[1] = (byte)'M';
        BitConverter.GetBytes(58).CopyTo(bytes, 2);
        BitConverter.GetBytes(54).CopyTo(bytes, 10);
        BitConverter.GetBytes(40).CopyTo(bytes, 14);
        BitConverter.GetBytes(1).CopyTo(bytes, 18);
        BitConverter.GetBytes(1).CopyTo(bytes, 22);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 26);
        BitConverter.GetBytes((short)24).CopyTo(bytes, 28);
        bytes[54] = 0x20; bytes[55] = 0x80; bytes[56] = 0x40;
        File.WriteAllBytes(path, bytes);
    }

    private sealed class TemplateTestEnv : IDisposable
    {
        public string Root { get; }
        public StudioSession Session { get; }
        public OpenProjectState Project { get; }

        private TemplateTestEnv(string root, StudioSession session, OpenProjectState project)
        {
            Root = root;
            Session = session;
            Project = project;
        }

        public static TemplateTestEnv Create()
        {
            var root = Path.Combine(Path.GetTempPath(), "VzTpl", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var session = new StudioSession(Path.Combine(root, "_settings"));
            session.CreateWorkspace(Path.Combine(root, "ws"), "模板測試");
            var project = session.CreateProject("模板工程");
            return new TemplateTestEnv(root, session, project);
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, true); } catch { /* 暫存清不掉不影響判定 */ }
        }
    }
}
