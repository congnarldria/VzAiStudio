using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 「可鎖定單一標籤」：鎖定後缺陷圖層繪製類別固定，並隨分割標注檔保存／載入。
/// </summary>
public sealed class SegmentationLabelLockTests
{
    private static LabelPalette ThreeClasses()
    {
        var palette = LabelPaletteService.CreateDefault();
        LabelPaletteService.Add(palette, "刮痕");
        LabelPaletteService.Add(palette, "髒污");
        return palette;
    }

    [Fact]
    public void Default_IsUnlocked_AndKeepsPreviousBehaviour()
    {
        var palette = ThreeClasses();
        Assert.Null(palette.LockedLabelId);
        palette.UseDefaultLabel = true;
        palette.DefaultLabelId = 2;
        palette.SelectedLabelId = 3;
        Assert.Equal(2, LabelPaletteService.ResolvePaintId(palette));

        palette.UseDefaultLabel = false;
        Assert.Equal(3, LabelPaletteService.ResolvePaintId(palette));
    }

    [Fact]
    public void LockedLabel_OverridesDefaultAndSelection()
    {
        var palette = ThreeClasses();
        palette.LockedLabelId = 2;
        palette.UseDefaultLabel = true;
        palette.DefaultLabelId = 1;
        palette.SelectedLabelId = 3;
        Assert.Equal(2, LabelPaletteService.ResolvePaintId(palette));

        palette.UseDefaultLabel = false;
        Assert.Equal(2, LabelPaletteService.ResolvePaintId(palette));
    }

    [Fact]
    public void EditorPaintValue_UsesLockedLabel_OnDefectLayerOnly()
    {
        var palette = ThreeClasses();
        palette.LockedLabelId = 3;
        palette.SelectedLabelId = 1;
        palette.UseDefaultLabel = false;
        var document = new SegmentationAnnotationDocument { NodeId = "n", Palette = palette };
        var editor = new SegmentationEditorState(document, new MaskCanvas(16, 16));

        editor.Layer = AnnotationLayerType.Defect;
        Assert.Equal(3, editor.PaintValue());

        editor.Layer = AnnotationLayerType.Ignore;
        Assert.Equal(1, editor.PaintValue());
        editor.Layer = AnnotationLayerType.FocusLearning;
        Assert.Equal(1, editor.PaintValue());
    }

    [Fact]
    public void BrushStroke_WritesLockedClassId()
    {
        var palette = ThreeClasses();
        palette.LockedLabelId = 2;
        palette.SelectedLabelId = 1;
        palette.UseDefaultLabel = false;
        var canvas = new MaskCanvas(20, 20);
        var document = new SegmentationAnnotationDocument { NodeId = "n", Palette = palette };
        var editor = new SegmentationEditorState(document, canvas) { Layer = AnnotationLayerType.Defect };

        byte paint = (byte)editor.PaintValue();
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.Defect, 10, 10, 3, BrushShape.Square, paint, MaskClip.Full(20, 20), false, null);
        Assert.Equal(2, canvas.Defect[canvas.Index(10, 10)]);
    }

    [Fact]
    public void DeletingLockedClass_ReleasesLock()
    {
        var palette = ThreeClasses();
        palette.LockedLabelId = 3;
        palette.Classes.RemoveAll(c => c.Id == 3);
        LabelPaletteService.Normalize(palette);
        Assert.Null(palette.LockedLabelId);
        Assert.Equal(palette.DefaultLabelId, LabelPaletteService.ResolvePaintId(palette));
    }

    [Fact]
    public void Clone_CopiesLockedLabel()
    {
        var palette = ThreeClasses();
        palette.LockedLabelId = 2;
        Assert.Equal((byte)2, palette.Clone().LockedLabelId);
    }

    [Fact]
    public void LockedLabel_SurvivesSaveAndReload()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var session = tmp.Session;
        var project = session.CreateProject("鎖定標籤測試");
        var flow = new FlowEditorState(project.Flow);
        flow.AddNode("segment", flow.Document.Nodes[0].Id);
        project.Flow = flow.Document;
        session.SaveActiveProjectFlow();
        var nodeId = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        var service = session.Segmentations;
        var doc = service.LoadOrCreate(project, nodeId);
        doc.Palette = ThreeClasses();
        doc.Palette.LockedLabelId = 3;
        service.SaveDocument(project.RootPath, doc);

        var reloaded = service.LoadOrCreate(project, nodeId);
        Assert.Equal((byte)3, reloaded.Palette.LockedLabelId);
        Assert.Equal(3, LabelPaletteService.ResolvePaintId(reloaded.Palette));
    }


    [Fact]
    public void SegmentationWindow_HasLockCheckbox()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? xaml = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml");
            if (File.Exists(candidate)) { xaml = candidate; break; }
            dir = dir.Parent;
        }

        Assert.NotNull(xaml);
        var text = File.ReadAllText(xaml!);
        Assert.Contains("IsLabelLocked", text);
        Assert.Contains("鎖定單一標籤", text);
    }
}
