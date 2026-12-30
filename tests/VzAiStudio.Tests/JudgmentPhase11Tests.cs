using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>第 11 階段：綜合判定條件 UI、C# 腳本、函數庫、AI Agent 與圖形化編輯。</summary>
public sealed class JudgmentPhase11Tests
{
    [Fact]
    public void FourteenFields_AreaSidesCountAngleScoreGray_AreEvaluated()
    {
        var sample = SampleWithScratch(area: 300, longSide: 40, shortSide: 8, angle: 12, score: 0.91, gray: 36);
        var doc = RuleDoc(c =>
        {
            c.ClassName = "刮傷";
            Enable(c.Area, 250);
            Enable(c.LongSide, 30);
            Enable(c.ShortSide, 5);
            Enable(c.Count, 0);
            Enable(c.Angle, 0);
            Enable(c.Score, 0.5);
            Enable(c.Gray, 20);
        });

        var result = JudgmentEvaluator.Evaluate(doc, sample);
        Assert.True(result.Success);
        Assert.Equal("NG", result.FinalClass);
    }

    [Fact]
    public void Position_MultipleRegions_InsideAndOverlap()
    {
        var sample = SampleWithScratch(area: 80, centerX: 20, centerY: 20);
        var doc = RuleDoc(c =>
        {
            c.PositionEnabled = true;
            c.PositionMode = JudgmentPositionMode.Inside;
            c.PositionRegions.Add(Rect(0, 0, 10, 10));
            c.PositionRegions.Add(Rect(15, 15, 20, 20));
        });
        Assert.Equal("NG", JudgmentEvaluator.Evaluate(doc, sample).FinalClass);

        doc.Classes[0].Conditions[0].PositionRegions.Clear();
        doc.Classes[0].Conditions[0].PositionRegions.Add(Rect(80, 80, 10, 10));
        Assert.Equal("OK", JudgmentEvaluator.Evaluate(doc, sample).FinalClass);

        doc.Classes[0].Conditions[0].PositionMode = JudgmentPositionMode.Overlap;
        doc.Classes[0].Conditions[0].PositionRegions.Clear();
        doc.Classes[0].Conditions[0].PositionRegions.Add(Rect(18, 18, 30, 30));
        Assert.Equal("NG", JudgmentEvaluator.Evaluate(doc, sample).FinalClass);
    }

    [Fact]
    public void Cluster_TwoPointCircle_CountsDefectsInsideRadius()
    {
        var image = JudgmentImage.Empty(64, 64);
        var node = new JudgmentNodeResult
        {
            NodeId = "seg1",
            DisplayName = "分割-1",
            TypeId = "segment",
            Regions =
            [
                Region("刮傷", 10, 10),
                Region("刮傷", 14, 12),
                Region("刮傷", 50, 50)
            ]
        };
        var sample = new JudgmentSample("img", image, [node]);
        var doc = RuleDoc(c =>
        {
            c.ClusterEnabled = true;
            c.ClusterCircle = new JudgmentRegionShape
            {
                IsTwoPointCircle = true,
                CircleX1 = 10,
                CircleY1 = 10,
                CircleX2 = 18,
                CircleY2 = 10
            };
            c.ClusterCount.Enabled = true;
            c.ClusterCount.Op = JudgmentCompareOp.GreaterOrEqual;
            c.ClusterCount.Min = 2;
        });
        Assert.Equal("NG", JudgmentEvaluator.Evaluate(doc, sample).FinalClass);

        doc.Classes[0].Conditions[0].ClusterCount.Min = 3;
        Assert.Equal("OK", JudgmentEvaluator.Evaluate(doc, sample).FinalClass);
    }

    [Fact]
    public void RoundnessContrastRelativeGray_UseGeometryAndImageMath()
    {
        var gray = new byte[32 * 32];
        for (int y = 8; y < 20; y++)
        for (int x = 8; x < 20; x++)
            gray[y * 32 + x] = 200;
        var image = new JudgmentImage { Width = 32, Height = 32, GrayPixels = gray };
        var region = new JudgmentRegion
        {
            NodeId = "seg1",
            ClassName = "刮傷",
            X = 8,
            Y = 8,
            Width = 12,
            Height = 12,
            Area = 144,
            CenterX = 14,
            CenterY = 14,
            Contour =
            [
                new JudgmentPoint(8, 8), new JudgmentPoint(20, 8), new JudgmentPoint(20, 20), new JudgmentPoint(8, 20)
            ]
        };
        JudgmentImageMath.FillRegionStats(image, region);
        Assert.True(region.Roundness > 0.7);
        Assert.True(region.MeanGray > 100);
        Assert.True(region.RelativeGray > 50);

        var sample = new JudgmentSample("img", image, [new JudgmentNodeResult { NodeId = "seg1", DisplayName = "分割-1", Regions = [region] }]);
        var doc = RuleDoc(c =>
        {
            Enable(c.Roundness, 0.5);
            Enable(c.Contrast, -1);
            c.RelativeGray.Enabled = true;
            c.RelativeGray.Op = JudgmentCompareOp.GreaterThan;
            c.RelativeGray.Min = 10;
        });
        Assert.Equal("NG", JudgmentEvaluator.Evaluate(doc, sample).FinalClass);
        Assert.True(JudgmentGeometry.MeasureWidth(0, 14, 31, 14, region.Contour) > 10);
        Assert.True(JudgmentGeometry.PointInPolygon(14, 14, region.Contour));
    }

    [Fact]
    public void AndNotLogic_Priority_AndInputAlwaysParticipates()
    {
        var sample = SampleWithScratch(area: 300, gray: 30);
        var doc = JudgmentDocument.CreateDefault("j1");
        doc.Participants.Add(new JudgmentParticipant { NodeId = "input", TypeId = "input", DisplayName = "輸入", IsInputLocked = true, Participates = false });
        doc.Participants.Add(new JudgmentParticipant { NodeId = "seg1", TypeId = "segment", DisplayName = "分割-1", Participates = true });
        JudgmentEvaluator.EnsureInputParticipates(doc);
        Assert.True(doc.Participants.First(p => p.IsInputLocked).Participates);

        var severe = new JudgmentClassRule { Name = "嚴重", Color = "#FF0000", Priority = 0 };
        severe.Conditions.Add(new JudgmentCondition
        {
            ModuleNodeId = "seg1",
            ClassName = "刮傷",
            Area = On(250),
            Gray = On(20)
        });
        var ng = doc.Classes.First(c => c.Name == "NG");
        ng.Priority = 1;
        ng.Conditions.Add(new JudgmentCondition { ModuleNodeId = "seg1", ClassName = "刮傷", Area = On(100) });
        doc.Classes.Insert(0, severe);
        Assert.Equal("嚴重", JudgmentEvaluator.Evaluate(doc, sample).FinalClass);

        ng.Conditions[0].NegateModule = true;
        ng.Conditions[0].Existence = JudgmentExistence.NotExists;
        severe.Conditions.Clear();
        Assert.Equal("OK", JudgmentEvaluator.Evaluate(doc, sample).FinalClass);

        var missing = SampleWithScratch(area: 10, gray: 5);
        Assert.Equal("NG", JudgmentEvaluator.Evaluate(doc, missing).FinalClass);
    }

    [Fact]
    public void UiConditions_GenerateCSharp_CompileAndMatchEvaluator()
    {
        var sample = SampleWithScratch(area: 300, gray: 36);
        var doc = RuleDoc(c =>
        {
            c.ClassName = "刮傷";
            Enable(c.Area, 250);
            Enable(c.Gray, 20);
        });
        var ui = JudgmentEvaluator.Evaluate(doc, sample);
        var script = JudgmentCSharpGenerator.Generate(doc);
        Assert.Contains("IntegrationClassifier", script);
        var run = new JudgmentScriptEngine().CompileAndRun(script, sample);
        Assert.True(run.Success, run.Message);
        Assert.Equal(ui.FinalClass, run.FinalClass);
    }

    [Fact]
    public void ScriptSandbox_BlocksFileAndProcess_ReportsLine_AndTimesOut()
    {
        var engine = new JudgmentScriptEngine();
        var sample = SampleWithScratch(10, 10);

        var file = engine.CompileAndRun("""
            public static string IntegrationClassifier(JudgmentSample sample)
            {
                var t = System.IO.File.ReadAllText("x");
                return t;
            }
            """, sample);
        Assert.False(file.Success);
        Assert.True(file.SandboxBlocked);
        Assert.Contains("沙箱", file.Message);

        var process = engine.Compile("""
            using System.Diagnostics;
            public static string IntegrationClassifier(JudgmentSample sample)
            {
                Process.Start("calc");
                return "NG";
            }
            """);
        Assert.False(process.Success);
        Assert.True(process.SandboxBlocked);

        var bad = engine.Compile("""
            public static string IntegrationClassifier(JudgmentSample sample)
            {
                return 123
            }
            """);
        Assert.False(bad.Success);
        Assert.True(bad.ErrorLine >= 1);
        Assert.Contains("第", bad.Message);
        Assert.Contains("行", bad.Message);

        var timeout = engine.CompileAndRun("""
            public static string IntegrationClassifier(JudgmentSample sample)
            {
                while (true) { }
                return "OK";
            }
            """, sample, timeoutMs: 400);
        Assert.False(timeout.Success);
        Assert.True(timeout.TimedOut);
    }

    [Fact]
    public void FunctionLibrary_CrudRegister_AndCallableFromScript()
    {
        using var tmp = new TempWorkspace();
        var lib = new JudgmentFunctionLibrary(tmp.SettingsDir);
        var doc = lib.LoadShared();
        var fn = lib.Add(doc, "IsBig", """
            public static bool IsBig(JudgmentSample sample)
            {
                return sample.GetRegions("seg1").Any(r => r.Area > 250);
            }
            """);
        lib.SaveShared(doc);
        Assert.Single(lib.LoadShared().Functions);

        lib.Rename(doc, fn.Id, "IsHuge");
        lib.UpdateSource(doc, fn.Id, """
            public static bool IsHuge(JudgmentSample sample)
            {
                return sample.GetRegions("seg1").Any(r => r.Area > 250);
            }
            """);
        lib.SetRegistered(doc, fn.Id, true);
        lib.SaveShared(doc);

        var sample = SampleWithScratch(area: 300);
        var run = new JudgmentScriptEngine().CompileAndRun("""
            public static string IntegrationClassifier(JudgmentSample sample)
            {
                return IsHuge(sample) ? "NG" : "OK";
            }
            """, sample, doc);
        Assert.True(run.Success, run.Message);
        Assert.Equal("NG", run.FinalClass);

        lib.SetRegistered(doc, fn.Id, false);
        var unregistered = new JudgmentScriptEngine().CompileAndRun("""
            public static string IntegrationClassifier(JudgmentSample sample)
            {
                return IsHuge(sample) ? "NG" : "OK";
            }
            """, sample, doc);
        Assert.False(unregistered.Success);

        lib.Delete(doc, fn.Id);
        Assert.Empty(doc.Functions);
        Assert.Contains("IsHuge", lib.InsertCallTemplate(new JudgmentLibraryFunction { Name = "IsHuge" }));
    }

    [Fact]
    public void AiAgent_OfflineChinese_ProducesUiAndExecutableScript_HonestWithoutNetwork()
    {
        using var tmp = new TempWorkspace();
        var agent = new JudgmentAiAgentService(tmp.SettingsDir);
        Assert.Contains("離線中文規則產生器", agent.DescribeCurrentMode());
        Assert.Contains("未連接外部廠商雲端", agent.DescribeCurrentMode());

        var flow = FlowGraph.CreateDefault();
        var editor = new FlowEditorState(flow);
        var added = editor.AddNode("segment", editor.Document.Nodes[0].Id);
        Assert.True(added.Success, added.Message);
        var segment = editor.Document.Nodes.First(n => n.TypeId == "segment");
        segment.DisplayName = "分割-1";

        var draft = agent.GenerateOffline("如果分割-1 檢出面積大於 250、平均灰階大於 20 的刮傷，就判 NG，其他 OK", editor.Document);
        Assert.True(draft.Success);
        Assert.True(draft.IsDraft);
        Assert.Equal(JudgmentAiAgentMode.OfflineRuleGenerator, draft.Mode);
        Assert.Contains("離線", draft.ModeHonestyText);
        Assert.NotNull(draft.UiDocument);
        Assert.Contains(draft.UiDocument!.Classes, c => c.Name == "NG");
        Assert.Contains("IntegrationClassifier", draft.ScriptSource);

        var sample = SampleWithScratch(area: 300, gray: 36);
        var ui = JudgmentEvaluator.Evaluate(draft.UiDocument, sample);
        var script = new JudgmentScriptEngine().CompileAndRun(draft.ScriptSource, sample);
        Assert.True(script.Success, script.Message);
        Assert.Equal("NG", ui.FinalClass);
        Assert.Equal(ui.FinalClass, script.FinalClass);

        var second = agent.GenerateOffline("如果沒有定位到關鍵點，或檢測-1 的缺件數量超過 2，判 缺件；否則 OK", editor.Document);
        Assert.Contains(second.UiDocument!.Classes, c => c.Name == "缺件");
        Assert.True(second.IsDraft);
    }

    [Fact]
    public void GraphicalEditor_BidirectionalSync_AndVersionRollback()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("判定專案");
        var flowEditor = new FlowEditorState(project.Flow);
        var added = flowEditor.AddNode(ToolRegistry.IntegrationTypeId, flowEditor.Document.Nodes[0].Id);
        Assert.True(added.Success, added.Message);
        project.Flow = flowEditor.Document;
        tmp.Session.SaveActiveProjectFlow();

        var nodeId = project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.IntegrationTypeId).Id;
        var doc = tmp.Session.Judgments.LoadOrCreate(project, nodeId);
        Assert.Contains(doc.Participants, p => p.IsInputLocked && p.Participates);

        var graph = new GraphicalRuleEditor();
        graph.Bind(doc);
        var ng = doc.Classes.First(c => c.Name == "NG");
        graph.AddCondition(ng.Id, "seg1", "分割-1");
        graph.SetThreshold(ng.Id, ng.Conditions[0].Id, JudgmentFieldKind.Area, 250);
        graph.ToggleNegate(ng.Id, ng.Conditions[0].Id);
        Assert.True(ng.Conditions[0].IsNegated);
        graph.ToggleNegate(ng.Id, ng.Conditions[0].Id);

        var cards = graph.BuildCards();
        Assert.Contains(cards, c => c.Kind == "class" && c.Title == "NG");
        Assert.Contains(cards.SelectMany(c => c.Children).SelectMany(g => g.Children), m => m.Kind == "module");

        graph.SyncFromUi(doc);
        var synced = graph.SyncToUi();
        Assert.Equal(doc.Classes[0].Conditions.Count, synced.Classes[0].Conditions.Count);
        Assert.Contains("IntegrationClassifier", graph.ToCSharp());

        tmp.Session.Judgments.Save(project.RootPath, doc);
        var version = tmp.Session.SaveActiveProjectVersion("判定初版");
        doc.Classes.First(c => c.Name == "NG").Name = "已改名";
        tmp.Session.Judgments.Save(project.RootPath, doc);

        tmp.Session.RollbackActiveProject(version.Id);
        var reopened = tmp.Session.ReopenActiveProject();
        var restored = tmp.Session.Judgments.LoadOrCreate(reopened, nodeId);
        Assert.Contains(restored.Classes, c => c.Name == "NG");
        Assert.DoesNotContain(restored.Classes, c => c.Name == "已改名");
        Assert.True(File.Exists(Path.Combine(reopened.RootPath, StudioFormat.JudgmentsFolderName, nodeId + StudioFormat.JudgmentFileSuffix)));
    }

    [Fact]
    public void DrawingEngine_SupportsPenCircleAndReedit()
    {
        var draw = new JudgmentDrawingEngine { Tool = JudgmentDrawTool.Pen };
        draw.BeginStroke(0, 0);
        draw.AddStrokePoint(10, 0);
        draw.AddStrokePoint(10, 10);
        var first = draw.EndStroke(0, 10);
        Assert.NotNull(first);
        Assert.Single(draw.Regions);

        draw.Tool = JudgmentDrawTool.TwoPointCircle;
        var circle = draw.CreateTwoPointCircle(5, 5, 12, 5);
        Assert.True(circle.IsTwoPointCircle);
        Assert.Equal(2, draw.Regions.Count);

        draw.Select(first!.Id);
        draw.EditExisting = true;
        draw.Tool = JudgmentDrawTool.Pen;
        draw.BeginStroke(1, 1);
        draw.AddStrokePoint(8, 1);
        draw.AddStrokePoint(8, 8);
        draw.EndStroke(1, 8);
        Assert.Equal(2, draw.Regions.Count);
    }

    private static JudgmentDocument RuleDoc(Action<JudgmentCondition> configure)
    {
        var doc = JudgmentDocument.CreateDefault("j1");
        var condition = new JudgmentCondition { ModuleNodeId = "seg1", ModuleDisplayName = "分割-1" };
        configure(condition);
        doc.Classes.First(c => c.Name == "NG").Conditions.Add(condition);
        return doc;
    }

    private static JudgmentSample SampleWithScratch(
        double area,
        double longSide = 20,
        double shortSide = 6,
        double angle = 0,
        double score = 0.9,
        double gray = 30,
        double centerX = 16,
        double centerY = 16)
    {
        var pixels = new byte[64 * 64];
        int x0 = Math.Clamp((int)Math.Floor(centerX - longSide * 0.5), 0, 63);
        int y0 = Math.Clamp((int)Math.Floor(centerY - shortSide * 0.5), 0, 63);
        int x1 = Math.Clamp((int)Math.Ceiling(centerX + longSide * 0.5), 0, 64);
        int y1 = Math.Clamp((int)Math.Ceiling(centerY + shortSide * 0.5), 0, 64);
        for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++)
            pixels[y * 64 + x] = (byte)Math.Clamp((int)Math.Round(gray), 0, 255);
        var image = new JudgmentImage { Width = 64, Height = 64, GrayPixels = pixels };
        var region = Region("刮傷", centerX, centerY);
        region.Area = area;
        region.LongSide = longSide;
        region.ShortSide = shortSide;
        region.AngleDeg = angle;
        region.Score = score;
        region.MeanGray = gray;
        region.Width = longSide;
        region.Height = shortSide;
        region.X = centerX - longSide * 0.5;
        region.Y = centerY - shortSide * 0.5;
        return new JudgmentSample("img", image, [
            new JudgmentNodeResult { NodeId = "seg1", DisplayName = "分割-1", TypeId = "segment", Regions = [region] }
        ]);
    }

    private static JudgmentRegion Region(string name, double x, double y) => new()
    {
        NodeId = "seg1",
        ClassName = name,
        CenterX = x,
        CenterY = y,
        X = x - 2,
        Y = y - 2,
        Width = 4,
        Height = 4,
        Area = 16
    };

    private static JudgmentRegionShape Rect(double x, double y, double w, double h) => new()
    {
        Points =
        [
            new JudgmentPoint(x, y),
            new JudgmentPoint(x + w, y),
            new JudgmentPoint(x + w, y + h),
            new JudgmentPoint(x, y + h)
        ]
    };

    private static void Enable(JudgmentNumericRange range, double min)
    {
        range.Enabled = true;
        range.Op = JudgmentCompareOp.GreaterThan;
        range.Min = min;
    }

    private static JudgmentNumericRange On(double min) =>
        new() { Enabled = true, Op = JudgmentCompareOp.GreaterThan, Min = min };
}
