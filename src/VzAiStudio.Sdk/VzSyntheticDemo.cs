using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Tooling;

namespace VzAiStudio.Sdk;

/// <summary>
/// 建立可供範例與測試使用的合成專案：輸入 → 視圖轉換 → 斑點分析 → 綜合判定。
/// 不需要 GPU 或 LibTorch。
/// </summary>
public static class VzSyntheticDemo
{
    /// <summary>在指定父目錄建立合成示範專案，並回傳專案根路徑。</summary>
    public static string CreateProject(string parentDirectory, string projectName = "SDK合成示範")
    {
        Directory.CreateDirectory(parentDirectory);
        var projects = new ProjectService();
        var created = projects.Create(parentDirectory, projectName, "第 15 階段 SDK 合成示範");
        var editor = new FlowEditorState(created.Flow);
        var input = FlowGraph.FindInputNode(editor.Document)!;
        var blob = editor.AddNode("blob-analysis", input.Id);
        if (!blob.Success)
            throw new InvalidOperationException(blob.Message);
        var integration = editor.AddNode(ToolRegistry.IntegrationTypeId, blob.CreatedNodeIds.Last());
        if (!integration.Success)
            throw new InvalidOperationException(integration.Message);
        new FlowService().Save(created.RootPath, editor.Document);
        created.Flow = editor.Document;

        var blobNode = created.Flow.Nodes.First(n => n.TypeId == "blob-analysis");
        var vision = new VisionToolService();
        var doc = vision.LoadOrCreate(created, blobNode.Id);
        doc.BlobThresholdMode = BlobThresholdMode.DarkTarget;
        vision.Save(created.RootPath, doc);

        var judgeNode = created.Flow.Nodes.First(n => n.TypeId == ToolRegistry.IntegrationTypeId);
        var judgments = new JudgmentService();
        var judge = judgments.LoadOrCreate(created, judgeNode.Id);
        var ng = judge.Classes.First(c => !c.IsFallback);
        ng.Conditions.Add(new JudgmentCondition
        {
            ModuleNodeId = blobNode.Id,
            ModuleDisplayName = blobNode.DisplayName,
            Existence = JudgmentExistence.Exists
        });
        judgments.Save(created.RootPath, judge);
        return created.RootPath;
    }

    /// <summary>建立 OK 圖：全白，沒有暗斑。</summary>
    public static VzImageInput CreateOkImage(int width = 64, int height = 64)
    {
        var rgb = RgbImageBuffer.CreateSolid(width, height, 240, 240, 240);
        return VzImageInput.FromRawPixels(ToGray(rgb), width, height, 1);
    }

    /// <summary>建立 NG 圖：白底加上暗色矩形斑點。</summary>
    public static VzImageInput CreateNgImage(int width = 64, int height = 64)
    {
        var rgb = RgbImageBuffer.CreateSolid(width, height, 240, 240, 240);
        rgb.FillRect(16, 16, 20, 18, 20, 20, 20);
        return VzImageInput.FromRawPixels(rgb.Rgb, width, height, 3);
    }

    /// <summary>把合成圖寫成 BMP，方便 FromFile 示範。</summary>
    public static string WriteNgBitmap(string path)
    {
        var rgb = RgbImageBuffer.CreateSolid(64, 64, 240, 240, 240);
        rgb.FillRect(16, 16, 20, 18, 20, 20, 20);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        VisionBmpCodec.Write(path, rgb);
        return path;
    }

    private static byte[] ToGray(RgbImageBuffer image)
    {
        var gray = new byte[image.Width * image.Height];
        for (int y = 0; y < image.Height; y++)
        for (int x = 0; x < image.Width; x++)
            gray[y * image.Width + x] = image.Gray(x, y);
        return gray;
    }
}
