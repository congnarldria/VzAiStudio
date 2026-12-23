using System.Net;
using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Core.VlmDetection;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>第 13 階段：VLM 檢測標注、雙軌推理、過濾、評估、續訓與繼承。</summary>
public sealed class VlmDetectionPhase13Tests
{
    [Fact]
    public void PalettePrompt_IgnoreRegion_AndUniqueColors()
    {
        var palette = VlmPaletteService.CreateDefault();
        VlmPaletteService.SetPrompt(palette, 1, "表面細長刮痕 scratch");
        Assert.Equal("表面細長刮痕 scratch", palette.Classes[0].Prompt);
        VlmPaletteService.Add(palette, "髒污", prompt: "local stain");
        Assert.Equal(2, palette.Classes.Count);
        Assert.NotEqual(palette.Classes[0].Color, palette.Classes[1].Color);

        var editor = new VlmEditorState(32, 24, palette);
        var box = editor.AddFreeBox(20, 18, 4, 3);
        Assert.Equal(4, box.X);
        Assert.Equal(3, box.Y);
        editor.PaintIgnore(2, 2);
        Assert.Contains(editor.Ignore, v => v != 0);
        Assert.True(editor.Undo());
    }

    [Fact]
    public void FilterEngine_ScoreNmsAreaAspectTopN_RecalcWithoutRerun()
    {
        var raw = new List<VlmBox>
        {
            new() { ClassId = 1, ClassName = "刮痕", X = 0, Y = 0, Width = 20, Height = 20, Score = 0.95 },
            new() { ClassId = 1, ClassName = "刮痕", X = 2, Y = 2, Width = 20, Height = 20, Score = 0.80 },
            new() { ClassId = 1, ClassName = "刮痕", X = 50, Y = 50, Width = 2, Height = 2, Score = 0.90 },
            new() { ClassId = 2, ClassName = "髒污", X = 10, Y = 10, Width = 40, Height = 8, Score = 0.70 },
            new() { ClassId = 2, ClassName = "髒污", X = 60, Y = 10, Width = 40, Height = 4, Score = 0.85 }
        };
        var cfg = new VlmInferConfig
        {
            NmsIou = 0.3,
            MinArea = 20,
            MaxArea = 10000,
            MinAspectRatio = 1,
            MaxAspectRatio = 6,
            TopN = 2,
            ClassFilters =
            [
                new VlmClassFilter { ClassId = 1, ScoreThreshold = 0.5 },
                new VlmClassFilter { ClassId = 2, ScoreThreshold = 0.6 }
            ]
        };
        var kept = VlmFilterEngine.Apply(raw, cfg);
        Assert.Equal(2, kept.Count);
        Assert.DoesNotContain(kept, b => b.Width == 2);
        Assert.DoesNotContain(kept, b => b.ClassId == 2 && b.AspectRatio > 6);
        Assert.Equal(0.95, kept[0].Score);

        cfg.ClassFilters[0].ScoreThreshold = 0.99;
        var tighter = VlmFilterEngine.Apply(raw, cfg);
        Assert.DoesNotContain(tighter, b => b.ClassId == 1);
    }

    [Fact]
    public void Evaluation_IouMatch_PrecisionRecallMapAndConfusion()
    {
        var images = new List<VlmEvalImage>
        {
            new()
            {
                ImageId = "a",
                GroundTruth = [new VlmBox { ClassId = 1, X = 0, Y = 0, Width = 10, Height = 10 }],
                Prediction = [new VlmBox { ClassId = 1, X = 0, Y = 0, Width = 10, Height = 10, Score = 0.9 }]
            },
            new()
            {
                ImageId = "b",
                GroundTruth = [new VlmBox { ClassId = 1, X = 0, Y = 0, Width = 10, Height = 10 }],
                Prediction = []
            },
            new()
            {
                ImageId = "c",
                GroundTruth = [],
                Prediction = [new VlmBox { ClassId = 1, X = 20, Y = 20, Width = 8, Height = 8, Score = 0.8 }]
            },
            new()
            {
                ImageId = "d",
                GroundTruth = [],
                Prediction = []
            }
        };
        var names = new Dictionary<byte, string> { [1] = "刮痕" };
        var report = VlmEvaluationEngine.Evaluate(images, names, 0.5);
        Assert.Equal(1, report.TruePositive);
        Assert.Equal(1, report.FalsePositive);
        Assert.Equal(1, report.FalseNegative);
        Assert.Equal(1, report.TrueNegative);
        Assert.InRange(report.Precision, 0.49, 0.51);
        Assert.InRange(report.Recall, 0.49, 0.51);
        Assert.True(report.F1 > 0.4);
        Assert.True(report.MeanAveragePrecision > 0);
        Assert.Contains(report.ImageConfusion, c => c.Count > 0);
        Assert.Contains(report.RegionConfusion, c => c.Count > 0);
        Assert.Equal(4, report.Timings.Count);
    }

    [Fact]
    public async Task OpenAiClient_BuildsBase64Prompt_ParsesFence_Clamps_AndFailsHonestly()
    {
        var palette = VlmPaletteService.CreateDefault();
        VlmPaletteService.SetPrompt(palette, 1, "目標物件");
        var image = RgbImageBuffer.CreateSolid(40, 30, 12, 34, 56);
        image.FillRect(5, 5, 8, 8, 200, 10, 10);

        var handler = new FakeVlmHandler();
        var client = new VlmOpenAiClient(handler, _ => "test-key-not-from-repo");
        var settings = new VlmEndpointSettings
        {
            BaseUrl = "http://127.0.0.1:11434/v1",
            ModelName = "qwen2.5vl:7b",
            TimeoutSeconds = 15,
            ApiKeyEnvironmentVariable = "VZ_VLM_API_KEY"
        };

        var requestJson = client.BuildRequestJson(settings, palette, image);
        Assert.Contains("data:image/png;base64,", requestJson);
        Assert.Contains("目標物件", requestJson);
        Assert.Contains("className", client.BuildDetectionPrompt(palette, 40, 30));

        handler.Next = FakeVlmHandler.Ok("""
            {"choices":[{"message":{"content":"```json\n[{\"className\":\"目標\",\"x\":-4,\"y\":-2,\"w\":80,\"h\":90,\"score\":0.91,\"reason\":\"超出邊界\"}]\n```"}}]}
            """);
        var ok = await client.InferAsync(settings, palette, image);
        Assert.True(ok.Success, ok.Message);
        Assert.Single(ok.Boxes);
        Assert.InRange(ok.Boxes[0].X, 0, 40);
        Assert.InRange(ok.Boxes[0].Y, 0, 30);
        Assert.True(ok.Boxes[0].Right <= 40.01);
        Assert.True(ok.Boxes[0].Bottom <= 30.01);
        Assert.Contains("OpenAI-compatible", ok.Honesty);
        Assert.NotNull(handler.LastBody);
        Assert.Contains("data:image/png;base64,", handler.LastBody);
        Assert.Equal("Bearer test-key-not-from-repo", handler.LastAuth);

        handler.Next = FakeVlmHandler.Fail(HttpStatusCode.BadGateway, "upstream down");
        var httpFail = await client.InferAsync(settings, palette, image);
        Assert.False(httpFail.Success);
        Assert.Empty(httpFail.Boxes);
        Assert.Contains("HTTP 502", httpFail.Message);
        Assert.Contains("Ollama", httpFail.Message);

        handler.Next = FakeVlmHandler.Ok("""{"choices":[{"message":{"content":"這不是 JSON"}}]}""");
        var parseFail = await client.InferAsync(settings, palette, image);
        Assert.False(parseFail.Success);
        Assert.Empty(parseFail.Boxes);
        Assert.Contains("格式錯誤", parseFail.Message);

        var missing = await client.InferAsync(new VlmEndpointSettings(), palette, image);
        Assert.False(missing.Success);
        Assert.Empty(missing.Boxes);
        Assert.Contains("尚未設定", missing.Message);
    }

    [Fact]
    public void NativeAbi_Version5_VlmAdapterHonestWithoutLibTorch()
    {
        var bridge = new NativeSegmentationBridge();
        var probe = bridge.Probe();
        int api = bridge.GetApiVersion();
        if (probe.DllLoaded)
            Assert.Equal(5, api);
        else
            Assert.Equal(0, api);

        var train = bridge.TrainVlmAdapter("{}", "{\"samples\":[]}", Path.GetTempPath(), null, null);
        Assert.False(train.Success);
        Assert.False(string.IsNullOrWhiteSpace(train.Message));
        Assert.DoesNotContain("假曲線", train.Message ?? "");

        var infer = bridge.InferVlmAdapter("{}", new byte[12], 2, 2, 3);
        Assert.False(infer.Success);

        if (!probe.HasLibTorch)
        {
            var self = bridge.RunVlmAdapterSelfTest(Path.GetTempPath(), "cpu");
            Assert.False(self.Success);
            Assert.False(string.IsNullOrWhiteSpace(self.Message));
        }
        else
        {
            var work = Path.Combine(Path.GetTempPath(), "vz-vlm-self-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            var self = bridge.RunVlmAdapterSelfTest(work, "cpu");
            Assert.True(self.Success, self.Message);
            using var doc = JsonDocument.Parse(self.Json);
            Assert.True(doc.RootElement.GetProperty("cpuReloadOk").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("resumeOk").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("inheritOk").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("lossAfterTrain").GetDouble() < doc.RootElement.GetProperty("firstLoss").GetDouble());
        }
    }

    [Fact]
    public void LocalTrainService_WithoutLibTorch_DoesNotWriteFakeCurves()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId, imageId) = CreateVlmProject(tmp);
        var labels = tmp.Session.VlmDetections.LoadOrCreate(project, nodeId);
        tmp.Session.VlmDetections.SaveView(project.RootPath, labels, imageId, ViewClipBuilder.FullViewId, 16, 12,
            [new VlmBox { ClassId = 1, ClassName = "目標", X = 1, Y = 1, Width = 6, Height = 5 }], new byte[16 * 12]);

        var samples = new List<VlmTrainSample>
        {
            new()
            {
                ImageId = imageId,
                Width = 16,
                Height = 12,
                Channels = 3,
                Image = RgbImageBuffer.CreateSolid(16, 12, 20, 20, 20).Rgb,
                Ignore = new byte[16 * 12],
                Boxes = [new VlmBox { ClassId = 1, X = 1, Y = 1, Width = 6, Height = 5 }]
            }
        };
        var train = tmp.Session.VlmTraining.Train(project, nodeId, new VlmTrainConfig { Epochs = 1, InferSize = 128, DeviceMode = ComputeDeviceMode.Cpu }, labels.Palette, samples);
        var probe = tmp.Session.VlmTraining.Native.Probe();
        if (!probe.HasLibTorch)
        {
            Assert.False(train.Success);
            Assert.False(File.Exists(Path.Combine(VlmTrainingService.NodeDir(project.RootPath, nodeId), StudioFormat.CurvesFileName)));
        }
        else
        {
            Assert.True(train.Success, train.Message);
            Assert.True(File.Exists(Path.Combine(VlmTrainingService.NodeDir(project.RootPath, nodeId), StudioFormat.VlmWeightsFileName)));
        }
    }

    [Fact]
    public void ResumeInheritMetadata_FilterCache_VersionRollback_AndDeleteArchive()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId, imageId) = CreateVlmProject(tmp);
        var labels = tmp.Session.VlmDetections.LoadOrCreate(project, nodeId);
        VlmPaletteService.SetPrompt(labels.Palette, 1, "繁中提示詞 prompt");
        tmp.Session.VlmDetections.SaveDocument(project.RootPath, labels);
        tmp.Session.VlmDetections.SaveView(project.RootPath, labels, imageId, ViewClipBuilder.FullViewId, 16, 12,
            [new VlmBox { ClassId = 1, ClassName = "目標", X = 2, Y = 2, Width = 5, Height = 4 }], new byte[16 * 12]);

        var dir = VlmTrainingService.NodeDir(project.RootPath, nodeId);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, StudioFormat.VlmWeightsFileName), "weights"u8.ToArray());
        File.WriteAllBytes(Path.Combine(dir, StudioFormat.VlmOptimizerFileName), "optim"u8.ToArray());
        ResumeCheckpointStore.Save(dir, new ResumeMetaDocument
        {
            NodeId = nodeId,
            Module = "vlm-adapter",
            CompletedEpochs = 3,
            TargetEpochs = 8,
            WeightsFile = StudioFormat.VlmWeightsFileName,
            OptimizerFile = StudioFormat.VlmOptimizerFileName
        });
        File.WriteAllText(Path.Combine(dir, "inherit-meta.json"), """{"inheritWeightsPath":"D:/prev/model.vzvlm.pt","inheritedTensors":4}""");
        Assert.True(tmp.Session.VlmTraining.CanResume(project.RootPath, nodeId));
        Assert.Equal(3, tmp.Session.VlmTraining.TryLoadResumeMeta(project.RootPath, nodeId)!.CompletedEpochs);

        tmp.Session.VlmTraining.SavePrediction(project.RootPath, nodeId, new VlmPredictionCache
        {
            ImageId = imageId,
            Width = 16,
            Height = 12,
            Backend = "openai-compatible",
            Honesty = VlmOpenAiClient.Honesty,
            RawBoxes =
            [
                new VlmBox { ClassId = 1, ClassName = "目標", X = 2, Y = 2, Width = 5, Height = 4, Score = 0.9 },
                new VlmBox { ClassId = 1, ClassName = "目標", X = 3, Y = 3, Width = 5, Height = 4, Score = 0.2 }
            ]
        });
        var infer = new VlmInferConfig { ClassFilters = [new VlmClassFilter { ClassId = 1, ScoreThreshold = 0.5 }] };
        tmp.Session.VlmTraining.SaveThresholds(project.RootPath, nodeId, infer);
        var kept = tmp.Session.VlmTraining.RecalcFromCache(project.RootPath, nodeId, imageId, infer);
        Assert.Single(kept);

        var version = tmp.Session.SaveActiveProjectVersion("VLM基準");
        tmp.Session.VlmDetections.SaveView(project.RootPath, labels, imageId, ViewClipBuilder.FullViewId, 16, 12, [], new byte[16 * 12], VlmImageStatus.Ok);
        Assert.Empty(tmp.Session.VlmDetections.LoadBoxes(project.RootPath, nodeId, imageId, ViewClipBuilder.FullViewId));
        tmp.Session.RollbackActiveProject(version.Id);
        tmp.Session.CloseCurrentProject();
        var reopened = tmp.Session.OpenProject(project.RootPath);
        var restored = tmp.Session.VlmDetections.LoadBoxes(reopened.RootPath, nodeId, imageId, ViewClipBuilder.FullViewId);
        Assert.Single(restored);
        Assert.True(File.Exists(Path.Combine(reopened.RootPath, StudioFormat.ModelsFolderName, nodeId, StudioFormat.VlmWeightsFileName)));
        Assert.True(File.Exists(Path.Combine(reopened.RootPath, StudioFormat.ModelsFolderName, nodeId, "inherit-meta.json")));

        var flow = new FlowEditorState(reopened.Flow);
        flow.DeleteNode(nodeId, FlowDeleteMode.DisconnectDownstream);
        reopened.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        Assert.False(Directory.Exists(VlmDetectionService.NodeDir(reopened.RootPath, nodeId)));
        Assert.True(Directory.Exists(VlmDetectionService.DeletedArchiveDir(reopened.RootPath, nodeId)));
    }

    [Fact]
    public void JudgmentSampleBuilder_ReadsVlmBoxes()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId, imageId) = CreateVlmProject(tmp);
        var labels = tmp.Session.VlmDetections.LoadOrCreate(project, nodeId);
        tmp.Session.VlmDetections.SaveView(project.RootPath, labels, imageId, ViewClipBuilder.FullViewId, 16, 12,
            [new VlmBox { ClassId = 1, ClassName = "目標", X = 1, Y = 2, Width = 6, Height = 5 }], new byte[16 * 12]);
        tmp.Session.VlmTraining.SavePrediction(project.RootPath, nodeId, new VlmPredictionCache
        {
            ImageId = imageId,
            Width = 16,
            Height = 12,
            RawBoxes = [new VlmBox { ClassId = 1, ClassName = "目標", X = 1, Y = 2, Width = 6, Height = 5, Score = 0.88 }]
        });
        tmp.Session.VlmTraining.SaveThresholds(project.RootPath, nodeId, new VlmInferConfig
        {
            ClassFilters = [new VlmClassFilter { ClassId = 1, ScoreThreshold = 0.3 }]
        });

        var image = new JudgmentImage { Width = 16, Height = 12, GrayPixels = new byte[16 * 12] };
        var sample = JudgmentSampleBuilder.Build(project, project.Flow, imageId, image);
        var node = sample.Resolve(nodeId);
        Assert.NotNull(node);
        Assert.Contains("VLM", node!.SourceNote);
        Assert.Single(node.Regions);
        Assert.Equal("目標", node.Regions[0].ClassName);
        Assert.Equal(0.88, node.Regions[0].Score);
    }

    [Fact]
    public void ToolRegistry_Phase13Done_Phase14And15StillHonest()
    {
        Assert.True(ToolRegistry.GetRequired("vlm-detection").AlgorithmImplemented);
        Assert.Equal(13, ToolRegistry.GetRequired("vlm-detection").PlannedStage);
        foreach (var item in ToolRegistry.All.Where(t => t.PlannedStage >= 14))
            Assert.False(item.AlgorithmImplemented);
    }

    [Fact]
    public void PngEncoder_WritesValidSignatureAndDataUrl()
    {
        var image = RgbImageBuffer.CreateSolid(4, 3, 1, 2, 3);
        var png = VlmPngEncoder.EncodeRgb(image);
        Assert.Equal(137, png[0]);
        Assert.Equal(80, png[1]);
        Assert.StartsWith("data:image/png;base64,", VlmPngEncoder.ToDataUrl(image));
    }

    private static (OpenProjectState Project, string NodeId, string ImageId) CreateVlmProject(TempWorkspace tmp)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("VLM專案");
        tmp.Session.ImportImages([tmp.WriteDummyImage("vlm.png", "vlm"u8.ToArray())]);
        project.Catalog.Images[0].Width = 16;
        project.Catalog.Images[0].Height = 12;
        tmp.Session.SaveActiveProjectCatalog();
        var flow = new FlowEditorState(project.Flow);
        flow.AddNode("vlm-detection", flow.Document.Nodes[0].Id);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var nodeId = project.Flow.Nodes.First(n => n.TypeId == "vlm-detection").Id;
        return (project, nodeId, project.Catalog.Images[0].Id);
    }

    private sealed class FakeVlmHandler : HttpMessageHandler
    {
        public HttpResponseMessage Next { get; set; } = Ok("[]");
        public string? LastBody { get; private set; }
        public string? LastAuth { get; private set; }

        public static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        public static HttpResponseMessage Fail(HttpStatusCode code, string body) => new(code)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/plain")
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastAuth = request.Headers.Authorization?.ToString();
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return Next;
        }
    }
}
