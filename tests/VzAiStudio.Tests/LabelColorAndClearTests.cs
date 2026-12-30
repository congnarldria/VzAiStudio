using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>分割標籤預設綠色、舊紅色遷移、顏色寫入工程與清空標注。</summary>
public sealed class LabelColorAndClearTests
{
    private const string Green = "#2ECC71";
    private const string Red = "#E74C3C";

    private static (OpenProjectState Project, string NodeId) Setup(TempWorkspace tmp)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("顏色與清空");
        var flow = new FlowEditorState(project.Flow);
        var result = flow.AddNode("segment", project.Flow.Nodes[0].Id);
        Assert.True(result.Success, result.Message);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        return (project, project.Flow.Nodes.Last(n => n.TypeId == "segment").Id);
    }

    // 直接寫一份沒有 colorSchemeVersion 的舊版檔案。
    private static void WriteLegacy(string root, string nodeId, params string[] colors)
    {
        Directory.CreateDirectory(SegmentationService.NodeDir(root, nodeId));
        var classes = string.Join(",", colors.Select((c, i) => $"{{ \"id\": {i + 1}, \"name\": \"c{i + 1}\", \"color\": \"{c}\", \"visible\": true }}"));
        File.WriteAllText(SegmentationService.DocumentPath(root, nodeId),
            $"{{ \"format\": \"{StudioFormat.SegmentationFormatId}\", \"formatVersion\": 1, \"nodeId\": \"{nodeId}\", \"palette\": {{ \"classes\": [{classes}] }}, \"images\": {{}} }}");
    }

    private static SegmentationAnnotationDocument OnDisk(string root, string nodeId) =>
        JsonFileStore.Read<SegmentationAnnotationDocument>(SegmentationService.DocumentPath(root, nodeId), "分割標注檔");

    private static MaskCanvas Painted()
    {
        var canvas = new MaskCanvas(16, 16);
        for (int i = 20; i < 60; i++) { canvas.Defect[i] = 1; canvas.Focus[i] = 1; canvas.Ignore[i] = 1; }
        return canvas;
    }

    [Fact]
    public void 新建缺陷類別預設為綠色()
    {
        Assert.Equal(Green, LabelPaletteService.CreateDefault().Classes[0].Color);
        Assert.Equal(Green, new LabelClass().Color);
        var custom = new LabelPalette { Classes = [new LabelClass { Id = 1, Name = "a", Color = "#123456" }] };
        Assert.Equal(Green, LabelPaletteService.Add(custom, "b").Color);
        Assert.Equal(12, LabelPaletteService.CommonColors.Distinct().Count());
    }

    [Fact]
    public void 開啟舊工程時紅色遷移成綠色並寫回_自訂色保留()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId) = Setup(tmp);
        WriteLegacy(project.RootPath, nodeId, "#e74c3c", "#123456");

        tmp.Session.ReopenActiveProject();

        var saved = OnDisk(project.RootPath, nodeId).Palette;
        Assert.Equal(Green, saved.Classes[0].Color);
        Assert.Equal("#123456", saved.Classes[1].Color);
    }

    [Fact]
    public void 綠色已被占用時改用另一個綠色_且只遷移一次()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId) = Setup(tmp);
        WriteLegacy(project.RootPath, nodeId, Red, Green);
        var service = tmp.Session.Segmentations;

        Assert.Equal("#00C853", service.PeekOrDefault(project.RootPath, nodeId).Palette.Classes[0].Color);
        Assert.Equal(Red, OnDisk(project.RootPath, nodeId).Palette.Classes[0].Color);

        var doc = service.LoadOrCreate(project, nodeId);
        Assert.Equal("#00C853", OnDisk(project.RootPath, nodeId).Palette.Classes[0].Color);
        Assert.Equal(Green, doc.Palette.Classes[1].Color);

        // 使用者之後刻意選回紅色要保留。
        service.ChangeLabelColor(project.RootPath, doc, 1, Red);
        var reopened = tmp.Session.ReopenActiveProject();
        Assert.Equal(Red, service.LoadOrCreate(reopened, nodeId).Palette.Classes[0].Color);
    }

    [Fact]
    public void 顏色寫入工程並套用到疊圖推理與預覽()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId) = Setup(tmp);
        var service = tmp.Session.Segmentations;
        service.ChangeLabelColor(project.RootPath, service.LoadOrCreate(project, nodeId), 1, "#ff8000");

        var palette = service.LoadOrCreate(project, nodeId).Palette;
        Assert.Equal("#FF8000", palette.Classes[0].Color);

        var canvas = new MaskCanvas(16, 16);
        Array.Fill(canvas.Defect, (ushort)1);
        var full = new byte[256];
        Array.Fill(full, (byte)1);
        const int p = (8 * 16 + 8) * 4;
        // 人工標注與智能預覽仍用類別色；推論結果改為預設紅色，避免和綠色缺陷混在一起。
        foreach (var px in new[]
        {
            AnnotationOverlayComposer.ComposeBgra(canvas, palette, 0.5, null),
            AnnotationOverlayComposer.ComposeBgra(new MaskCanvas(16, 16), palette, 0.5, full)
        })
        {
            Assert.Equal((255, 128, 0), ((int)px[p + 2], (int)px[p + 1], (int)px[p]));
            Assert.True(px[p + 3] > 0);
        }

        var prediction = AnnotationOverlayComposer.ComposeBgra(
            new MaskCanvas(16, 16), palette, 0.5, null, new OverlayVisibilityOptions(), full);
        Assert.Equal((0xE7, 0x4C, 0x3C), ((int)prediction[p + 2], (int)prediction[p + 1], (int)prediction[p]));
        Assert.True(prediction[p + 3] > 0);
    }

    [Theory]
    [InlineData(AnnotationLayerType.Defect)]
    [InlineData(AnnotationLayerType.FocusLearning)]
    [InlineData(AnnotationLayerType.Ignore)]
    public void 清空目前圖層可復原並通知自動儲存(AnnotationLayerType layer)
    {
        var canvas = Painted();
        var editor = new SegmentationEditorState(SegmentationService.CreateEmpty("seg1"), canvas) { Layer = layer };
        int edited = 0;
        editor.AnnotationEdited += () => edited++;

        Assert.True(editor.ClearCurrentLayer().Success);
        Assert.Equal(1, edited);
        Assert.Equal(layer != AnnotationLayerType.Defect, canvas.HasAnyDefect());
        Assert.Equal(layer != AnnotationLayerType.FocusLearning, canvas.HasAny(canvas.Focus));
        Assert.Equal(layer != AnnotationLayerType.Ignore, canvas.HasAny(canvas.Ignore));

        Assert.False(editor.ClearCurrentLayer().Success);
        Assert.Equal(1, edited);

        Assert.True(editor.Undo());
        var original = Painted();
        Assert.Equal(original.Defect, canvas.Defect);
        Assert.Equal(original.Focus, canvas.Focus);
        Assert.Equal(original.Ignore, canvas.Ignore);
    }

    [Fact]
    public void 清空全部前先備份並寫入紀錄()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId) = Setup(tmp);
        var service = tmp.Session.Segmentations;
        var root = project.RootPath;
        var doc = service.LoadOrCreate(project, nodeId);
        service.SaveCanvas(root, doc, "img1", "full", Painted());
        service.SaveCanvas(root, doc, "img1", "v2", Painted());
        service.SaveAsOk(root, doc, "img2", "full", new MaskCanvas(16, 16));
        service.SaveCanvas(root, doc, "img3", "full", new MaskCanvas(16, 16));
        var before = File.ReadAllBytes(SegmentationService.MaskPath(root, nodeId, "img1", "full", StudioFormat.DefectMaskSuffix));
        Assert.Equal(2, service.CountAnnotatedImages(root, doc));

        var result = service.ClearAllAnnotations(root, doc, tmp.Session.Logs);

        Assert.Equal(2, result.ClearedImageCount);
        Assert.Equal(Path.Combine(root, "backup"), Path.GetDirectoryName(result.BackupDirectory));
        Assert.StartsWith($"labels-{nodeId}-", Path.GetFileName(result.BackupDirectory));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(result.BackupDirectory, "masks", "img1", "full" + StudioFormat.DefectMaskSuffix)));
        var backupDoc = JsonFileStore.Read<SegmentationAnnotationDocument>(Path.Combine(result.BackupDirectory, StudioFormat.SegmentationDocumentFileName), "備份");
        Assert.Equal(SegmentationImageStatus.Ng, backupDoc.Images["img1"].Status);

        var after = service.LoadOrCreate(project, nodeId);
        Assert.Equal(0, service.CountAnnotatedImages(root, after));
        Assert.False(service.LoadCanvas(root, nodeId, "img1", "v2", 16, 16).HasAnyDefect());
        Assert.Equal(Green, after.Palette.Classes[0].Color);
        Assert.Contains(result.BackupDirectory, File.ReadAllText(tmp.Session.Logs.FilePath));
    }

    [Fact]
    public void 備份失敗就不清空()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId) = Setup(tmp);
        var service = tmp.Session.Segmentations;
        var doc = service.LoadOrCreate(project, nodeId);
        service.SaveCanvas(project.RootPath, doc, "img1", "full", Painted());
        File.WriteAllText(Path.Combine(project.RootPath, "backup"), "佔住備份資料夾的位置");

        Assert.Throws<StudioException>(() => service.ClearAllAnnotations(project.RootPath, doc, tmp.Session.Logs));
        Assert.True(service.LoadCanvas(project.RootPath, nodeId, "img1", "full", 16, 16).HasAnyDefect());
    }

    [Fact]
    public void 介面有色塊清空按鈕且訓練提示正確()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src")))
            dir = dir.Parent;
        var xaml = File.ReadAllText(Path.Combine(dir!.FullName, "src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml"));
        Assert.Equal(2, xaml.Split("Click=\"OnLabelSwatchClick\"").Length - 1);
        Assert.Contains("Binding NewLabelColor", xaml);
        Assert.Contains("ToolTip=\"清空目前影像標注", xaml);
        Assert.Contains("ToolTip=\"清空此節點全部標注", xaml);
        Assert.Contains("ToolTip=\"訓練／測試／評估 — ", xaml);
        Assert.DoesNotContain("訓練參數 — 切換到右側訓練參數與推理參數分頁", xaml);
    }
}
