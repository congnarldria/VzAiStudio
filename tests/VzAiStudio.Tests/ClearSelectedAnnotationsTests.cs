using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>清除選中圖片標註：只清選取項、先寫入 backup、可從備份還原。</summary>
public sealed class ClearSelectedAnnotationsTests
{
    [Fact]
    public void ConfirmMessage_IncludesExactSelectedCount()
    {
        var text = VzAiStudio.App.ViewModels.SegmentationViewModel.BuildClearSelectedConfirmMessage(3);
        Assert.Contains("將清除 3 張圖片的標註", text);
        Assert.Contains("backup", text);
    }

    [Fact]
    public void ClearSelected_BacksUpThenClearsOnlySelectedImages()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId) = Setup(tmp);
        var service = tmp.Session.Segmentations;
        var root = project.RootPath;
        var doc = service.LoadOrCreate(project, nodeId);
        service.SaveCanvas(root, doc, "img1", "full", Painted(1));
        service.SaveCanvas(root, doc, "img2", "full", Painted(2));
        service.SaveCanvas(root, doc, "img3", "full", Painted(3));
        var img2Before = File.ReadAllBytes(SegmentationService.MaskPath(root, nodeId, "img2", "full", StudioFormat.DefectMaskSuffix));

        var result = service.ClearSelectedAnnotations(root, doc, ["img1", "img3"], tmp.Session.Logs);

        Assert.Equal(2, result.ClearedImageCount);
        Assert.Equal(Path.Combine(root, "backup"), Path.GetDirectoryName(result.BackupDirectory));
        Assert.StartsWith($"labels-{nodeId}-", Path.GetFileName(result.BackupDirectory));
        Assert.True(File.Exists(Path.Combine(result.BackupDirectory, "masks", "img1", "full" + StudioFormat.DefectMaskSuffix)));
        Assert.True(File.Exists(Path.Combine(result.BackupDirectory, StudioFormat.SegmentationDocumentFileName)));

        var after = service.LoadOrCreate(project, nodeId);
        Assert.False(service.LoadCanvas(root, nodeId, "img1", "full", 16, 16).HasAnyDefect());
        Assert.False(service.LoadCanvas(root, nodeId, "img3", "full", 16, 16).HasAnyDefect());
        Assert.True(service.LoadCanvas(root, nodeId, "img2", "full", 16, 16).HasAnyDefect());
        Assert.Equal(img2Before, File.ReadAllBytes(SegmentationService.MaskPath(root, nodeId, "img2", "full", StudioFormat.DefectMaskSuffix)));
        Assert.Equal(SegmentationImageStatus.Unlabeled, after.Images["img1"].Status);
        Assert.Equal(SegmentationImageStatus.Ng, after.Images["img2"].Status);
    }

    [Fact]
    public void RestoreFromBackup_BringsSelectedImagesBack()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId) = Setup(tmp);
        var service = tmp.Session.Segmentations;
        var root = project.RootPath;
        var doc = service.LoadOrCreate(project, nodeId);
        service.SaveCanvas(root, doc, "img1", "full", Painted(1));
        service.SaveCanvas(root, doc, "img2", "full", Painted(2));
        var img1Before = File.ReadAllBytes(SegmentationService.MaskPath(root, nodeId, "img1", "full", StudioFormat.DefectMaskSuffix));

        var result = service.ClearSelectedAnnotations(root, doc, ["img1"], tmp.Session.Logs);
        Assert.False(service.LoadCanvas(root, nodeId, "img1", "full", 16, 16).HasAnyDefect());

        service.RestoreSelectedAnnotationsFromBackup(root, doc, result.BackupDirectory, ["img1"], tmp.Session.Logs);

        Assert.True(service.LoadCanvas(root, nodeId, "img1", "full", 16, 16).HasAnyDefect());
        Assert.Equal(img1Before, File.ReadAllBytes(SegmentationService.MaskPath(root, nodeId, "img1", "full", StudioFormat.DefectMaskSuffix)));
        Assert.True(service.LoadCanvas(root, nodeId, "img2", "full", 16, 16).HasAnyDefect());
        var restored = JsonFileStore.Read<SegmentationAnnotationDocument>(SegmentationService.DocumentPath(root, nodeId), "分割標注檔");
        Assert.Equal(SegmentationImageStatus.Ng, restored.Images["img1"].Status);
    }

    private static (OpenProjectState Project, string NodeId) Setup(TempWorkspace tmp)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("清除選中");
        var flow = new FlowEditorState(project.Flow);
        var result = flow.AddNode("segment", project.Flow.Nodes[0].Id);
        Assert.True(result.Success, result.Message);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        return (project, project.Flow.Nodes.Last(n => n.TypeId == "segment").Id);
    }

    private static MaskCanvas Painted(byte value)
    {
        var canvas = new MaskCanvas(16, 16);
        for (int i = 20; i < 60; i++)
            canvas.Defect[i] = value;
        return canvas;
    }
}
