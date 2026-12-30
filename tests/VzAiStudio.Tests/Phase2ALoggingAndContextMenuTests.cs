using VzAiStudio.Core.Diagnostics;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>
/// 階段 2A：studio.log 分級、例外堆疊、輪替，以及圖庫影像／流程節點內容摘要必須回傳真實專案資料。
/// </summary>
public sealed class Phase2ALoggingAndContextMenuTests
{
    [Fact]
    public void StudioLog_WritesInfoAndErrorWithFullExceptionStack()
    {
        var root = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var log = new StudioLogService(root);
            log.Info("開啟工程：測試工程（D:\\demo）");
            Exception captured;
            try
            {
                try { throw new InvalidOperationException("內層原因"); }
                catch (Exception inner) { throw new InvalidOperationException("外層錯誤", inner); }
            }
            catch (Exception ex) { captured = ex; }

            log.Error("單元測試", "發生錯誤", captured);
            log.BindingError("無法解析屬性 RoiTemplateSummaryText");

            var text = File.ReadAllText(log.FilePath);
            Assert.Contains("資訊", text);
            Assert.Contains("開啟工程：測試工程", text);
            Assert.Contains("[單元測試] 發生錯誤", text);
            Assert.Contains("外層錯誤", text);
            Assert.Contains("內層原因", text);
            Assert.Contains("InvalidOperationException", text);
            Assert.Contains(nameof(StudioLog_WritesInfoAndErrorWithFullExceptionStack), text);
            Assert.Contains("BINDING_ERROR", text);

            var errors = log.Read("錯誤");
            Assert.Single(errors);
            Assert.Contains("內層原因", errors[0].Message);
            Assert.Contains(nameof(StudioLog_WritesInfoAndErrorWithFullExceptionStack), errors[0].Message);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void StudioLog_RotatesWhenFileExceedsLimitAndKeepsFiveArchives()
    {
        var root = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var log = new StudioLogService(root, maxBytes: 400, keepFiles: 5);
            for (int i = 0; i < 80; i++)
                log.Info("輪替測試訊息 " + i + " " + new string('x', 40));

            Assert.True(File.Exists(log.FilePath));
            Assert.True(File.Exists(log.FilePath + ".1"));
            Assert.True(new FileInfo(log.FilePath).Length <= 400 + 200);
            for (int i = 1; i <= 5; i++)
                Assert.True(File.Exists(log.FilePath + "." + i), "缺少 studio.log." + i);
            Assert.False(File.Exists(log.FilePath + ".6"));

            var current = File.ReadAllText(log.FilePath);
            Assert.Contains("輪替測試訊息 79", current);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void ImageAndNodeSummaries_ReturnRealProjectData()
    {
        var root = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", Guid.NewGuid().ToString("N"));
        var projectRoot = Path.Combine(root, "工程");
        Directory.CreateDirectory(Path.Combine(projectRoot, "images"));
        Directory.CreateDirectory(Path.Combine(projectRoot, "models", "segment-1"));
        Directory.CreateDirectory(Path.Combine(projectRoot, "labels", "segment-1"));
        Directory.CreateDirectory(Path.Combine(projectRoot, "judgments"));
        try
        {
            var imagePath = Path.Combine(projectRoot, "images", "sample.png");
            File.WriteAllBytes(imagePath, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));

            var record = new ProjectImageRecord
            {
                Id = "img-1",
                FileName = "sample.png",
                RelativePath = "images/sample.png",
                FileSizeBytes = new FileInfo(imagePath).Length,
                Width = 1,
                Height = 1,
                JudgmentStatus = JudgmentStatus.Ng
            };
            File.WriteAllText(Path.Combine(projectRoot, "models", "segment-1", "split.json"),
                """
                {
                  "format": "vzsplit",
                  "nodeId": "segment-1",
                  "trainRatio": 0.5,
                  "trainImageIds": [ "img-1" ],
                  "testImageIds": []
                }
                """);
            File.WriteAllBytes(Path.Combine(projectRoot, "models", "segment-1", "model.vzseg.pt"), new byte[] { 1, 2, 3 });
            File.WriteAllText(Path.Combine(projectRoot, "labels", "segment-1", "palette.vzseg.json"),
                """
                {
                  "images": {
                    "img-1": { "imageId": "img-1", "status": "Ng" }
                  }
                }
                """);
            File.WriteAllText(Path.Combine(projectRoot, "judgments", "integration-1.vzjudge.json"), "{}");

            var flow = new FlowDocument
            {
                Nodes =
                {
                    new FlowNodeRecord { Id = "input-1", TypeId = "input", DisplayName = "輸入", Enabled = true },
                    new FlowNodeRecord { Id = "segment-1", TypeId = "segment", DisplayName = "牙傷分割", Enabled = true },
                    new FlowNodeRecord { Id = "integration-1", TypeId = "integration", DisplayName = "綜合判定", Enabled = false }
                },
                Edges =
                {
                    new FlowEdgeRecord { Id = "e1", FromNodeId = "input-1", ToNodeId = "segment-1" },
                    new FlowEdgeRecord { Id = "e2", FromNodeId = "segment-1", ToNodeId = "integration-1" }
                }
            };
            var project = new OpenProjectState
            {
                RootPath = projectRoot,
                Document = new ProjectDocument { Name = "摘要工程" },
                Catalog = new ImageCatalogDocument { Images = { record } },
                Flow = flow
            };

            var imageText = StudioContextSummaryService.DescribeImage(project, record, imagePath, "segment-1");
            Assert.Contains("檔名：sample.png", imageText);
            Assert.Contains(imagePath, imageText);
            Assert.Contains("解析度：1 × 1", imageText);
            Assert.Contains("通道數：", imageText);
            Assert.DoesNotContain("通道數：無法", imageText);
            Assert.Contains("訓練集", imageText);
            Assert.Contains("已標注（NG）", imageText);
            Assert.Contains("綜合判定結果：NG", imageText);

            var nodeText = StudioContextSummaryService.DescribeNode(project, flow, "segment-1");
            Assert.Contains("顯示名稱：牙傷分割", nodeText);
            Assert.Contains("節點 ID：segment-1", nodeText);
            Assert.Contains("節點類型：", nodeText);
            Assert.Contains("啟用狀態：啟用", nodeText);
            Assert.Contains("上游節點：輸入（input-1）", nodeText);
            Assert.Contains("下游節點：綜合判定（integration-1）", nodeText);
            Assert.Contains("model.vzseg.pt", nodeText);
            Assert.Contains("已標注影像數：1", nodeText);
            Assert.Contains("訓練集：1 張", nodeText);
            Assert.Contains("測試集：0 張", nodeText);

            var message = StudioContextSummaryService.AssignSplit(projectRoot, "segment-1", new[] { "img-1" }, toTrain: false);
            Assert.Contains("測試集", message);
            var split = StudioContextSummaryService.LoadSplit(projectRoot, "segment-1");
            Assert.Contains("img-1", split.TestImageIds);
            Assert.DoesNotContain("img-1", split.TrainImageIds);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
