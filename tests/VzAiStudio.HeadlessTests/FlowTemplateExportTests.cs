using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Templates;
using VzAiStudio.Core.Training;
using Xunit;

namespace VzAiStudio.HeadlessTests;

/// <summary>套用模板後，工程設定正確且可用 FlowCli export-flow 匯出。</summary>
public sealed class FlowTemplateExportTests
{
    [Fact]
    public void ApplySingleSegment_ThenExportFlow()
    {
        if (SyntheticFlow.NativeDir is null)
            return;

        var root = Path.Combine(Path.GetTempPath(), "VzTplExport", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var session = new StudioSession(Path.Combine(root, "_settings"));
            session.CreateWorkspace(Path.Combine(root, "ws"), "匯出工作區");
            var project = session.CreateProject("匯出工程");
            var applied = session.FlowTemplates.Apply(project, BuiltInFlowTemplates.SingleSegment(), backupExisting: false);
            Assert.True(applied.Success, applied.Message);
            project.Flow = session.Flows.LoadOrCreate(project.RootPath);

            var seg = project.Flow.Nodes.First(n => n.TypeId == "segment");
            var labels = session.Segmentations.LoadOrCreate(project, seg.Id);
            labels.Palette.Classes =
            [
                new VzAiStudio.Core.Segmentation.LabelClass { Id = 1, Name = "亮點", Color = "#2ECC71" },
                new VzAiStudio.Core.Segmentation.LabelClass { Id = 2, Name = "暗點", Color = "#00E676" }
            ];
            session.Segmentations.SaveDocument(project.RootPath, labels);

            using var synth = SyntheticFlow.Create(color: true, FlowShape.Single);
            var trainedDir = SegmentationTrainingService.NodeDir(synth.Project.RootPath, "seg2");
            var destDir = SegmentationTrainingService.NodeDir(project.RootPath, seg.Id);
            Directory.CreateDirectory(destDir);
            foreach (var file in Directory.GetFiles(trainedDir))
                File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), true);

            var train = new SegmentationTrainConfig { ChannelMode = ChannelMode.Color, DeviceMode = ComputeDeviceMode.Cpu };
            File.WriteAllText(Path.Combine(destDir, "train-ui-config.json"),
                System.Text.Json.JsonSerializer.Serialize(train, VzAiStudio.Core.IO.JsonFileStore.Options));

            var judge = project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.IntegrationTypeId);
            session.Judgments.LoadOrCreate(project, judge.Id);

            var modelPath = Path.Combine(root, "flow.vzmodel");
            var cli = SyntheticFlow.RunCli("export-flow", "--project", project.RootPath, "--out", modelPath, "--eval");
            Assert.True(cli.ExitCode == 0, cli.Output);
            Assert.True(File.Exists(modelPath), "export-flow 應產出 .vzmodel。");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* 暫存清不掉不影響判定 */ }
        }
    }
}
