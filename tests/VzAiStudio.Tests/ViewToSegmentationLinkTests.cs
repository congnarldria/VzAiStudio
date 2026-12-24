using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// VZA-9：視圖轉換 → 分割 的遮罩修復與資料連動。
/// 分割工作區的畫面狀態（SegmentationViewModel）位於 WPF 專案，測試專案未參考它，
/// 因此這裡測試它所依賴的 Core 邏輯：寫回追蹤器、尺寸檢查、上游已套用視圖解析、幾何比對與多視圖合併。
/// </summary>
public sealed class ViewToSegmentationLinkTests
{
    private sealed record Env(OpenProjectState Project, string VcId, string SegId, string ImageA, string ImageB);

    private static Env CreateLinkedProject(TempWorkspace tmp, bool secondImage = true)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("視圖分割連動");
        var files = new List<string> { tmp.WriteDummyImage("a.png", "a"u8.ToArray()) };
        if (secondImage)
            files.Add(tmp.WriteDummyImage("b.png", "b"u8.ToArray()));
        tmp.Session.ImportImages(files);
        foreach (var img in project.Catalog.Images)
        {
            img.Width = 16;
            img.Height = 12;
        }

        tmp.Session.SaveActiveProjectCatalog();
        var flow = new FlowEditorState(project.Flow);
        var input = flow.Document.Nodes[0].Id;
        Assert.True(flow.AddNode(ToolRegistry.ViewConverterTypeId, input).Success);
        var vc = flow.Document.Nodes.First(n => n.TypeId == ToolRegistry.ViewConverterTypeId).Id;
        Assert.True(flow.AddNode("segment", vc).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var seg = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        var ids = project.Catalog.Images.Select(i => i.Id).ToList();
        return new Env(project, vc, seg, ids[0], ids.Count > 1 ? ids[1] : ids[0]);
    }

    private static ViewItem MakeView(string id, double cx, double cy, double w, double h, double angle = 0) => new()
    {
        ViewId = id,
        TransformGroupId = "g-" + id,
        Cx = cx,
        Cy = cy,
        Width = w,
        Height = h,
        AngleDeg = angle
    };

    /// <summary>寫入上游視圖轉換文件。applied=true 時同時寫入 LastApplied 快照。</summary>
    private static void WriteViews(TempWorkspace tmp, Env env, bool applied, Dictionary<string, List<ViewItem>> views, Dictionary<string, List<ViewItem>>? lastApplied = null)
    {
        var doc = ViewConverterService.CreateEmpty(env.VcId);
        foreach (var (imageId, list) in views)
            doc.Images[imageId] = new ImageViewState { ImageId = imageId, Views = list.Select(v => v.Clone()).ToList() };
        doc.Applied = applied;
        var snapshotSource = lastApplied ?? (applied ? views : null);
        if (snapshotSource is not null)
        {
            doc.LastApplied = snapshotSource.Select(p => new AppliedViewSnapshot
            {
                ImageId = p.Key,
                Views = p.Value.Select(v => v.Clone()).ToList()
            }).ToList();
        }

        tmp.Session.ViewConverters.Save(env.Project.RootPath, doc);
    }

    private static void WriteRawMask(TempWorkspace tmp, Env env, string imageId, string viewId, int w, int h, bool withContent)
    {
        var canvas = new MaskCanvas(w, h);
        if (withContent)
            canvas.Defect[0] = 1;
        var dir = Path.GetDirectoryName(SegmentationService.MaskPath(env.Project.RootPath, env.SegId, imageId, viewId, ".defect.vzrle"))!;
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(SegmentationService.MaskPath(env.Project.RootPath, env.SegId, imageId, viewId, ".defect.vzrle"), MaskRleCodec.EncodeUInt16(w, h, canvas.Defect));
        File.WriteAllBytes(SegmentationService.MaskPath(env.Project.RootPath, env.SegId, imageId, viewId, ".focus.vzrle"), MaskRleCodec.EncodeBytes(w, h, canvas.Focus));
        File.WriteAllBytes(SegmentationService.MaskPath(env.Project.RootPath, env.SegId, imageId, viewId, ".ignore.vzrle"), MaskRleCodec.EncodeBytes(w, h, canvas.Ignore));
    }

    // ───────── (a)(b) 寫回追蹤器 ─────────

    [Fact]
    public void Tracker_BeforeRealCanvasLoaded_NeverPersists_SoNo1x1PlaceholderIsWritten()
    {
        var tracker = new SegmentationCanvasLoadTracker();
        // 建構時：只有 1×1 佔位畫布
        Assert.False(tracker.IsLoaded);
        Assert.Null(tracker.PersistTarget);

        // 載入影像、ReloadViews 期間
        tracker.BeginLoad();
        Assert.False(tracker.CanPersist);
        Assert.Null(tracker.PersistTarget);
    }

    [Fact]
    public void Tracker_PersistTarget_IsTheImageAndViewTheCanvasWasLoadedFor()
    {
        var tracker = new SegmentationCanvasLoadTracker();
        tracker.BeginLoad();
        tracker.MarkLoaded("imageA", "viewA", writeBlocked: false);
        Assert.Equal(("imageA", "viewA"), tracker.PersistTarget);

        // 換到 B：畫面選取已變成 B，但在 B 載入完成前，寫回目標仍必須是 A
        var beforeSwitch = tracker.PersistTarget;
        Assert.Equal("imageA", beforeSwitch!.Value.ImageId);
        tracker.BeginLoad();
        Assert.Null(tracker.PersistTarget);

        tracker.MarkLoaded("imageB", "full", writeBlocked: false);
        Assert.Equal(("imageB", "full"), tracker.PersistTarget);
    }

    [Fact]
    public void Tracker_WriteBlocked_PreventsPersist()
    {
        var tracker = new SegmentationCanvasLoadTracker();
        tracker.MarkLoaded("imageA", "viewA", writeBlocked: true);
        Assert.True(tracker.IsLoaded);
        Assert.Null(tracker.PersistTarget);
    }

    // ───────── (c) 尺寸不符 ─────────

    [Fact]
    public void BlankSizeMismatch_IsDetectedAsBlank_AndCanBeRebuilt()
    {
        using var tmp = new TempWorkspace();
        var env = CreateLinkedProject(tmp, secondImage: false);
        var doc = tmp.Session.Segmentations.LoadOrCreate(env.Project, env.SegId);
        WriteRawMask(tmp, env, env.ImageA, "full", 1, 1, withContent: false);

        var inspection = tmp.Session.Segmentations.InspectMaskSize(env.Project.RootPath, env.SegId, env.ImageA, "full", 16, 12);
        Assert.True(inspection.AnyFileExists);
        Assert.True(inspection.SizeMismatch);
        Assert.True(inspection.MismatchedFilesBlank);
        Assert.False(inspection.AnyContent);
        Assert.Equal(1, inspection.StoredWidth);
        Assert.Equal(1, inspection.StoredHeight);

        // 原本的讀取會丟出尺寸不符
        Assert.ThrowsAny<Exception>(() => tmp.Session.Segmentations.LoadCanvas(env.Project.RootPath, env.SegId, env.ImageA, "full", 16, 12));

        // 空白 → 允許自動重建
        tmp.Session.Segmentations.DeleteMaskFiles(env.Project.RootPath, env.SegId, env.ImageA, "full");
        var canvas = tmp.Session.Segmentations.LoadCanvas(env.Project.RootPath, env.SegId, env.ImageA, "full", 16, 12);
        Assert.Equal(16, canvas.Width);
        Assert.Equal(12, canvas.Height);
        _ = doc;
    }

    [Fact]
    public void NonBlankSizeMismatch_IsDetectedAsContent_AndIsNotDeletedAutomatically()
    {
        using var tmp = new TempWorkspace();
        var env = CreateLinkedProject(tmp, secondImage: false);
        tmp.Session.Segmentations.LoadOrCreate(env.Project, env.SegId);
        WriteRawMask(tmp, env, env.ImageA, "full", 4, 4, withContent: true);
        var path = SegmentationService.MaskPath(env.Project.RootPath, env.SegId, env.ImageA, "full", ".defect.vzrle");
        var before = File.ReadAllBytes(path);

        var inspection = tmp.Session.Segmentations.InspectMaskSize(env.Project.RootPath, env.SegId, env.ImageA, "full", 16, 12);
        Assert.True(inspection.SizeMismatch);
        Assert.False(inspection.MismatchedFilesBlank);
        Assert.True(inspection.AnyContent);
        Assert.False(tmp.Session.Segmentations.IsStoredMaskBlank(env.Project.RootPath, env.SegId, env.ImageA, "full"));

        // 檢查本身不會動到檔案
        Assert.Equal(before, File.ReadAllBytes(path));

        // 合併時也不刪除，而是列入未併入清單
        var doc = tmp.Session.Segmentations.PeekOrDefault(env.Project.RootPath, env.SegId);
        var merged = tmp.Session.Segmentations.LoadMergedCanvas(env.Project.RootPath, doc, env.ImageA, 16, 12);
        Assert.Single(merged.Unreadable);
        Assert.Contains("原檔保留", merged.Unreadable[0]);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    // ───────── (d) 讀 LastApplied 與預設切到套用視圖 ─────────

    [Fact]
    public void Upstream_AppliedSnapshot_IsUsed_NotLiveUnappliedEdits()
    {
        using var tmp = new TempWorkspace();
        var env = CreateLinkedProject(tmp, secondImage: false);
        var appliedView = MakeView("applied1", 8, 6, 16, 12);
        var liveEdited = MakeView("applied1", 4, 3, 6, 4);
        WriteViews(tmp, env, applied: true,
            views: new() { [env.ImageA] = [liveEdited] },
            lastApplied: new() { [env.ImageA] = [appliedView] });

        var r = SegmentationUpstreamViews.Resolve(env.Project.Flow, env.SegId, env.ImageA,
            id => tmp.Session.ViewConverters.PeekOrDefault(env.Project.RootPath, id));
        Assert.True(r.HasUpstream);
        Assert.True(r.Applied);
        var v = Assert.Single(r.AppliedViews);
        Assert.Equal(16, v.Width);
        Assert.Equal(12, v.Height);
        Assert.Equal(8, v.Cx);
        // 預設視圖＝第一個已套用視圖（不是整張圖）
        Assert.Equal("applied1", r.AppliedViews[0].ViewId);
    }

    [Fact]
    public void Upstream_NotApplied_FallsBackSafely_WithChineseNote()
    {
        using var tmp = new TempWorkspace();
        var env = CreateLinkedProject(tmp, secondImage: false);
        WriteViews(tmp, env, applied: false, views: new() { [env.ImageA] = [MakeView("live1", 4, 3, 6, 4)] });

        var r = SegmentationUpstreamViews.Resolve(env.Project.Flow, env.SegId, env.ImageA,
            id => tmp.Session.ViewConverters.PeekOrDefault(env.Project.RootPath, id));
        Assert.True(r.HasUpstream);
        Assert.False(r.Applied);
        Assert.Empty(r.AppliedViews);
        Assert.Contains("尚未按「應用」", r.StatusNote);
    }

    [Fact]
    public void Upstream_NoViewConverter_UsesFullImage()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("無視圖");
        var flow = new FlowEditorState(project.Flow);
        flow.AddNode("segment", flow.Document.Nodes[0].Id);
        // 預設流程已內含視圖轉換，這裡改接成「輸入 → 分割」以測試沒有上游視圖轉換的情況。
        foreach (var vcNode in flow.Document.Nodes.Where(n => n.TypeId == ToolRegistry.ViewConverterTypeId).ToList())
            flow.Document.Edges.RemoveAll(e => e.FromNodeId == vcNode.Id || e.ToNodeId == vcNode.Id);
        flow.Document.Nodes.RemoveAll(n => n.TypeId == ToolRegistry.ViewConverterTypeId);
        flow.Document.Edges.Add(new FlowEdgeRecord { FromNodeId = flow.Document.Nodes.First(n => n.TypeId == ToolRegistry.InputTypeId).Id, ToNodeId = flow.Document.Nodes.First(n => n.TypeId == "segment").Id });
        project.Flow = flow.Document;
        var seg = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        var r = SegmentationUpstreamViews.Resolve(project.Flow, seg, "x", _ => new ViewConverterDocument());
        Assert.False(r.HasUpstream);
        Assert.Empty(r.AppliedViews);
    }

    // ───────── (e) 幾何改變偵測 ─────────

    [Fact]
    public void GeometryChange_IsDetected_OnlyWhenRecordedAndDifferent()
    {
        var record = new SegmentationViewRecord { ViewId = "v1", Width = 16, Height = 12 };
        var view = MakeView("v1", 8, 6, 16, 12);
        // 舊檔沒有幾何紀錄 → 不視為改變
        Assert.False(SegmentationUpstreamViews.GeometryDiffers(record, view));

        record.SetViewGeometry(view);
        Assert.True(record.HasViewGeometry);
        Assert.False(SegmentationUpstreamViews.GeometryDiffers(record, MakeView("v1", 8, 6, 16, 12)));

        Assert.True(SegmentationUpstreamViews.GeometryDiffers(record, MakeView("v1", 7, 6, 16, 12)));
        Assert.True(SegmentationUpstreamViews.GeometryDiffers(record, MakeView("v1", 8, 6, 10, 12)));
        Assert.True(SegmentationUpstreamViews.GeometryDiffers(record, MakeView("v1", 8, 6, 16, 12, angle: 15)));
    }

    [Fact]
    public void GeometryRecord_SurvivesResave_AndJsonRoundTrip()
    {
        using var tmp = new TempWorkspace();
        var env = CreateLinkedProject(tmp, secondImage: false);
        var doc = tmp.Session.Segmentations.LoadOrCreate(env.Project, env.SegId);
        var canvas = new MaskCanvas(16, 12);
        canvas.Defect[5] = 1;
        tmp.Session.Segmentations.SaveCanvas(env.Project.RootPath, doc, env.ImageA, "v1", canvas);
        tmp.Session.Segmentations.SetViewGeometry(env.Project.RootPath, doc, env.ImageA, "v1", MakeView("v1", 8, 6, 16, 12, 5));

        // 再次保存遮罩不應清掉幾何紀錄
        canvas.Defect[6] = 1;
        tmp.Session.Segmentations.SaveCanvas(env.Project.RootPath, doc, env.ImageA, "v1", canvas);
        var reloaded = tmp.Session.Segmentations.PeekOrDefault(env.Project.RootPath, env.SegId);
        var rec = reloaded.Images[env.ImageA].Views["v1"];
        Assert.True(rec.HasViewGeometry);
        Assert.Equal(5, rec.ViewAngleDeg);
        Assert.Equal(1, canvas.Defect[5]);
        // 幾何改變只是偵測，不會刪除遮罩
        Assert.True(SegmentationUpstreamViews.GeometryDiffers(rec, MakeView("v1", 8, 6, 16, 12, 30)));
        var loaded = tmp.Session.Segmentations.LoadCanvas(env.Project.RootPath, env.SegId, env.ImageA, "v1", 16, 12);
        Assert.Equal(1, loaded.Defect[5]);
        Assert.Equal(1, loaded.Defect[6]);
    }

    // ───────── (f) 訓練端讀取套用視圖遮罩 ─────────

    [Fact]
    public void MergedCanvas_IncludesMasksDrawnOnAppliedViewTabs()
    {
        using var tmp = new TempWorkspace();
        var env = CreateLinkedProject(tmp);
        var doc = tmp.Session.Segmentations.LoadOrCreate(env.Project, env.SegId);

        // 使用者在已套用視圖分頁畫的標註
        var viewCanvas = new MaskCanvas(16, 12);
        viewCanvas.Defect[3 * 16 + 4] = 1;
        viewCanvas.Ignore[10] = 1;
        viewCanvas.Focus[11] = 1;
        tmp.Session.Segmentations.SaveCanvas(env.Project.RootPath, doc, env.ImageA, "applied1", viewCanvas);

        // 舊流程只讀 full → 讀不到
        var fullOnly = tmp.Session.Segmentations.LoadCanvas(env.Project.RootPath, env.SegId, env.ImageA, "full", 16, 12);
        Assert.False(fullOnly.HasAnyDefect());

        var merged = tmp.Session.Segmentations.LoadMergedCanvas(env.Project.RootPath, doc, env.ImageA, 16, 12);
        Assert.Equal(1, merged.Canvas.Defect[3 * 16 + 4]);
        Assert.Equal(1, merged.Canvas.Ignore[10]);
        Assert.Equal(1, merged.Canvas.Focus[11]);
        Assert.Contains("applied1", merged.MergedViewIds);
        Assert.Empty(merged.Unreadable);
    }

    [Fact]
    public void MergedCanvas_CombinesFullAndViews_AndIgnoresBlank1x1LegacyFiles()
    {
        using var tmp = new TempWorkspace();
        var env = CreateLinkedProject(tmp);
        var doc = tmp.Session.Segmentations.LoadOrCreate(env.Project, env.SegId);
        var full = new MaskCanvas(16, 12);
        full.Defect[0] = 1;
        tmp.Session.Segmentations.SaveCanvas(env.Project.RootPath, doc, env.ImageA, "full", full);
        var view = new MaskCanvas(16, 12);
        view.Defect[100] = 1;
        tmp.Session.Segmentations.SaveCanvas(env.Project.RootPath, doc, env.ImageA, "applied1", view);
        // 另一張影像只剩舊版空白 1×1
        WriteRawMask(tmp, env, env.ImageB, "full", 1, 1, withContent: false);

        var merged = tmp.Session.Segmentations.LoadMergedCanvas(env.Project.RootPath, doc, env.ImageA, 16, 12);
        Assert.Equal(1, merged.Canvas.Defect[0]);
        Assert.Equal(1, merged.Canvas.Defect[100]);

        var other = tmp.Session.Segmentations.LoadMergedCanvas(env.Project.RootPath, doc, env.ImageB, 16, 12);
        Assert.False(other.Canvas.HasAnyDefect());
        Assert.Empty(other.Unreadable);
        // 空白 1×1 沒有被合併流程刪除（只有開啟分割工作區時才會自動重建）
        Assert.True(File.Exists(SegmentationService.MaskPath(env.Project.RootPath, env.SegId, env.ImageB, "full", ".defect.vzrle")));
    }

    [Fact]
    public void SwitchingImages_OldMaskIsSavedBackToItsOwnImage()
    {
        using var tmp = new TempWorkspace();
        var env = CreateLinkedProject(tmp);
        var doc = tmp.Session.Segmentations.LoadOrCreate(env.Project, env.SegId);
        var tracker = new SegmentationCanvasLoadTracker();

        // 載入 A 並畫一筆
        tracker.BeginLoad();
        tracker.MarkLoaded(env.ImageA, "full", false);
        var canvasA = new MaskCanvas(16, 12);
        canvasA.Defect[7] = 1;

        // 換到 B：先依追蹤器寫回 A
        var target = tracker.PersistTarget;
        Assert.NotNull(target);
        tmp.Session.Segmentations.SaveCanvas(env.Project.RootPath, doc, target!.Value.ImageId, target.Value.ViewId, canvasA);
        tracker.BeginLoad();
        Assert.Null(tracker.PersistTarget); // B 尚未載入，不會把 A 的畫布寫到 B
        tracker.MarkLoaded(env.ImageB, "full", false);

        var a = tmp.Session.Segmentations.LoadCanvas(env.Project.RootPath, env.SegId, env.ImageA, "full", 16, 12);
        var b = tmp.Session.Segmentations.LoadCanvas(env.Project.RootPath, env.SegId, env.ImageB, "full", 16, 12);
        Assert.Equal(1, a.Defect[7]);
        Assert.False(b.HasAnyDefect());
        Assert.False(File.Exists(SegmentationService.MaskPath(env.Project.RootPath, env.SegId, env.ImageB, "full", ".defect.vzrle")));
    }
}
