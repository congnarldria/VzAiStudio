using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 定位模組「選取／移動」與「保存測試結果為標注」的單元測試。
/// 全部在獨立暫存專案中執行，不需要 GPU，結束後刪除暫存目錄。
/// </summary>
public sealed class LocationSelectMoveAndSaveTestResultTests
{
    private sealed record Env(TempWorkspace Temp, string ProjectRoot, string NodeId, string ImageId);

    private static Env CreateLocationProject()
    {
        var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("定位選取移動測試");
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU8AAA==");
        tmp.Session.ImportImages([tmp.WriteDummyImage("螺絲.png", png)]);
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("location", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var node = flow.Document.Nodes.Last(n => n.TypeId == "location").Id;
        return new Env(tmp, project.RootPath, node, project.Catalog.Images[0].Id);
    }

    [Fact]
    public void SelectMove_HitTestPrecisePointAndRotatedBox_AndBlankClearsSelection()
    {
        var palette = LocationPaletteService.CreateDefault();
        var editor = new LocationEditorState(200, 120, palette);
        var precise = editor.AddPoint(40, 30);
        // 快速定位：水平線段 (100,60)-(160,60)，第三點往下拉 20，產生寬 60、高 20、角度 0 的框？
        // 再以斜線段產生真正旋轉的框。
        var rotated = editor.AddQuickLocate(120, 80, 160, 100, 120, 100);
        Assert.True(Math.Abs(rotated.AngleDeg) > 1);

        // 點在一般關鍵點內可命中
        Assert.True(editor.SelectAt(41, 31));
        Assert.Equal(precise.Id, editor.SelectedId);

        // 點在旋轉框內（沿框長軸方向偏移）可命中
        double rad = rotated.AngleDeg * Math.PI / 180.0;
        double alongX = rotated.Cx + Math.Cos(rad) * rotated.Width * 0.4;
        double alongY = rotated.Cy + Math.Sin(rad) * rotated.Width * 0.4;
        Assert.True(editor.SelectAt(alongX, alongY));
        Assert.Equal(editor.Points[1].Id, editor.SelectedId);

        // 旋轉框外、且不在其他點附近：取消選取
        Assert.False(editor.SelectAt(10, 110));
        Assert.Null(editor.SelectedId);
        Assert.Null(editor.SelectedPoint);
    }

    [Fact]
    public void SelectMove_MovesAndClampsToImageBounds_AndSupportsUndo()
    {
        var palette = LocationPaletteService.CreateDefault();
        var editor = new LocationEditorState(100, 80, palette);
        var p = editor.AddPoint(20, 20);
        Assert.True(editor.SelectAt(20, 20));

        editor.RecordUndo();
        Assert.True(editor.MoveSelectedTo(55.5, 44.25));
        Assert.Equal(55.5, p.X, 6);
        Assert.Equal(44.25, p.Y, 6);

        // 超出範圍會被限制在影像內
        Assert.True(editor.MoveSelectedTo(500, -30));
        Assert.Equal(100, p.X, 6);
        Assert.Equal(0, p.Y, 6);

        // 沒有選取時不能移動
        editor.ClearSelection();
        Assert.False(editor.MoveSelectedTo(10, 10));

        // 復原回到拖曳前的位置
        Assert.True(editor.Undo());
        Assert.Equal(20, editor.Points[0].X, 6);
        Assert.Equal(20, editor.Points[0].Y, 6);
    }

    [Fact]
    public void SelectMove_SavedPosition_SurvivesCloseAndReopen()
    {
        var env = CreateLocationProject();
        using var _ = env.Temp;
        const int w = 160, h = 120;
        var doc = env.Temp.Session.Locations.LoadOrCreate(env.Temp.Session.ActiveProject!, env.NodeId);
        var editor = new LocationEditorState(w, h, doc.Palette);
        editor.AddPoint(30, 30);
        editor.AddQuickLocate(80, 60, 130, 70, 80, 90);
        var ignore = new byte[w * h];

        // 選取一般關鍵點並移動
        Assert.True(editor.SelectAt(30, 30));
        editor.RecordUndo();
        Assert.True(editor.MoveSelectedTo(47.5, 52.25));
        // 選取旋轉框並移動
        var box = editor.Points[1];
        Assert.True(editor.SelectAt(box.X, box.Y));
        editor.RecordUndo();
        Assert.True(editor.MoveSelectedTo(box.X + 6, box.Y - 4));
        double bx = box.X, by = box.Y, bw = box.Width, bh = box.Height, ba = box.AngleDeg;

        env.Temp.Session.Locations.SaveView(env.ProjectRoot, doc, env.ImageId, ViewClipBuilder.FullViewId, w, h, editor.Points, ignore);

        // 以全新的工作階段重新開啟專案，模擬關閉重開
        var session = new StudioSession(env.Temp.SettingsDir);
        session.OpenProject(env.ProjectRoot);
        var loaded = session.Locations.LoadPoints(env.ProjectRoot, env.NodeId, env.ImageId, ViewClipBuilder.FullViewId);
        Assert.Equal(2, loaded.Count);
        Assert.Equal(47.5, loaded[0].X, 6);
        Assert.Equal(52.25, loaded[0].Y, 6);
        Assert.Equal(bx, loaded[1].X, 6);
        Assert.Equal(by, loaded[1].Y, 6);
        Assert.Equal(bw, loaded[1].Width, 6);
        Assert.Equal(bh, loaded[1].Height, 6);
        Assert.Equal(ba, loaded[1].AngleDeg, 6);
    }

    [Fact]
    public void SaveTestResult_WithPredictionCache_WritesBackAndSurvivesReopen()
    {
        var env = CreateLocationProject();
        using var _ = env.Temp;
        const int w = 160, h = 120;
        var session0 = env.Temp.Session;
        var doc = session0.Locations.LoadOrCreate(session0.ActiveProject!, env.NodeId);
        var editor = new LocationEditorState(w, h, doc.Palette);
        editor.AddPoint(10, 10);
        var ignore = new byte[w * h];
        ignore[3 * w + 3] = 1;
        session0.Locations.SaveView(env.ProjectRoot, doc, env.ImageId, ViewClipBuilder.FullViewId, w, h, editor.Points, ignore);

        // 模擬原生定位推理輸出的 JSON，解析後存成推理快取
        string json = "{\"ok\":true,\"elapsedMs\":12.5,\"device\":\"cpu\",\"points\":[" +
                      "{\"classId\":1,\"score\":0.91,\"x\":60.5,\"y\":40.25,\"angleDeg\":0,\"w\":8,\"h\":8}," +
                      "{\"classId\":1,\"score\":0.77,\"x\":110,\"y\":70,\"angleDeg\":26.565,\"w\":50,\"h\":20}],\"note\":\"x\"}";
        var cache = LocationTrainingService.ParseLocationCache(env.ImageId, json);
        Assert.Equal(2, cache.RawPoints.Count);
        Assert.Equal(12.5, cache.ElapsedMs, 6);
        session0.LocationTraining.SavePrediction(env.ProjectRoot, env.NodeId, cache);

        var result = SaveLocationTestResultAsLabel.ConvertFromDisk(session0.LocationTraining, env.ProjectRoot, env.NodeId, env.ImageId, w, h);
        Assert.True(result.Success);
        Assert.Equal(2, result.Points.Count);
        Assert.Contains("2 筆", result.Message);

        editor.ReplacePointsFromTestResult(result.Points);
        session0.Locations.SaveView(env.ProjectRoot, doc, env.ImageId, ViewClipBuilder.FullViewId, w, h, editor.Points, ignore);

        var session = new StudioSession(env.Temp.SettingsDir);
        session.OpenProject(env.ProjectRoot);
        var loaded = session.Locations.LoadPoints(env.ProjectRoot, env.NodeId, env.ImageId, ViewClipBuilder.FullViewId);
        Assert.Equal(2, loaded.Count);
        Assert.DoesNotContain(loaded, p => Math.Abs(p.X - 10) < 1e-6 && Math.Abs(p.Y - 10) < 1e-6);
        Assert.Equal(60.5, loaded[0].X, 6);
        Assert.Equal(40.25, loaded[0].Y, 6);
        Assert.Equal(0.91, loaded[0].Score, 6);
        Assert.Equal(110, loaded[1].X, 6);
        Assert.Equal(70, loaded[1].Y, 6);
        Assert.Equal(26.565, loaded[1].AngleDeg, 6);
        Assert.Equal(50, loaded[1].Width, 6);
        Assert.Equal(20, loaded[1].Height, 6);
        // 不學習區不受寫回影響
        Assert.Equal(1, session.Locations.LoadIgnore(env.ProjectRoot, env.NodeId, env.ImageId, ViewClipBuilder.FullViewId, w, h)[3 * w + 3]);
    }

    [Fact]
    public void SaveTestResult_WithoutPrediction_RefusesAndKeepsAnnotations()
    {
        var env = CreateLocationProject();
        using var _ = env.Temp;
        const int w = 64, h = 48;
        var session0 = env.Temp.Session;
        var doc = session0.Locations.LoadOrCreate(session0.ActiveProject!, env.NodeId);
        var editor = new LocationEditorState(w, h, doc.Palette);
        editor.AddPoint(12, 14);
        session0.Locations.SaveView(env.ProjectRoot, doc, env.ImageId, ViewClipBuilder.FullViewId, w, h, editor.Points, new byte[w * h]);

        Assert.Null(session0.LocationTraining.TryLoadPrediction(env.ProjectRoot, env.NodeId, env.ImageId));
        var result = SaveLocationTestResultAsLabel.ConvertFromDisk(session0.LocationTraining, env.ProjectRoot, env.NodeId, env.ImageId, w, h);
        Assert.False(result.Success);
        Assert.Empty(result.Points);
        Assert.Contains("請先", result.Message);

        var loaded = session0.Locations.LoadPoints(env.ProjectRoot, env.NodeId, env.ImageId, ViewClipBuilder.FullViewId);
        Assert.Single(loaded);
        Assert.Equal(12, loaded[0].X, 6);
        Assert.Equal(14, loaded[0].Y, 6);
    }

    [Fact]
    public void SaveTestResult_EmptySuccessfulPrediction_IsRealResultWithZeroPoints()
    {
        var cache = LocationTrainingService.ParseLocationCache("img", "{\"ok\":true,\"points\":[]}");
        var result = SaveLocationTestResultAsLabel.Convert(cache, 64, 48);
        Assert.True(result.Success);
        Assert.Empty(result.Points);
        Assert.Contains("0 筆", result.Message);
    }
}
