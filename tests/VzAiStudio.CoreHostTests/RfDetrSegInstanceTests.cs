using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Training;

namespace VzAiStudio.CoreHostTests;

/// <summary>RF-DETR-Seg 架構列舉、權重探測、RLE 遮罩與實例 JSON 解析。</summary>
public sealed class RfDetrSegInstanceTests
{
    [Fact]
    public void 分割架構列舉包含六個_RF_DETR_Seg_尺寸()
    {
        Assert.Equal(5, (int)SegmentationArchitecture.RfDetrSegNano);
        Assert.Equal(10, (int)SegmentationArchitecture.RfDetrSeg2XLarge);
        Assert.True(RfDetrSegArchitectureHelper.IsRfDetrSeg(SegmentationArchitecture.RfDetrSegNano));
        Assert.True(RfDetrSegArchitectureHelper.IsRfDetrSeg("RfDetrSegLarge"));
        Assert.False(RfDetrSegArchitectureHelper.IsRfDetrSeg(SegmentationArchitecture.Yolo11nSeg));
        Assert.Equal(312, RfDetrSegArchitectureHelper.DefaultInputSize(SegmentationArchitecture.RfDetrSegNano));
        Assert.Equal(768, RfDetrSegArchitectureHelper.DefaultInputSize(SegmentationArchitecture.RfDetrSeg2XLarge));
        Assert.Equal(6, DetrWeightCatalog.AllSegSpecs.Count);
        Assert.False(string.IsNullOrWhiteSpace(RfDetrSegArchitectureHelper.ResolveModelsDirectory()));
    }

    [Fact]
    public void 缺推論權重時探測失敗並提示轉檔指令()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vz-rfseg-missing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var status = DetrWeightCatalog.ProbeSeg("RfDetrSegNano", dir);
            Assert.False(status.Ready);
            Assert.Contains("convert_detr_torchscript.py", status.Message);
            Assert.Contains("--family rfdetr-seg --variant nano", status.Message);
            Assert.Contains("RfDetrSegNano.infer.torchscript.pt", status.Message);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void 只有推論_TorchScript_時_RF_DETR_Seg_探測成功()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vz-rfseg-ready-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "RfDetrSegNano.infer.torchscript.pt"), [1, 2, 3, 4]);
            var status = DetrWeightCatalog.ProbeSeg("RfDetrSegNano", dir);
            Assert.True(status.Ready);
            Assert.Contains("推論 TorchScript 已就緒", status.Message);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RLE_可來回還原二值遮罩()
    {
        byte[] mask = [0, 0, 1, 1, 1, 0, 1];
        var rle = RfDetrSegMaskCodec.EncodeRle(mask);
        var decoded = RfDetrSegMaskCodec.DecodeRle(rle, 7, 1);
        Assert.Equal(mask, decoded);
        Assert.Equal(new[] { 2, 3, 1, 1 }, rle);
    }

    [Fact]
    public void 實例_JSON_可解析類別分數框與遮罩()
    {
        const string json = """
            {"ok":true,"instances":[[{"classId":1,"score":0.91,"x":10,"y":20,"w":8,"h":6,"maskWidth":4,"maskHeight":2,"maskArea":3,"maskRle":[1,3,4]}]]}
            """;
        var items = RfDetrSegMaskCodec.ParseInstances(json, 0);
        Assert.Single(items);
        Assert.Equal(1, items[0].ClassId);
        Assert.Equal(0.91f, items[0].Score, 3);
        Assert.Equal(10, items[0].X);
        Assert.Equal(4, items[0].MaskWidth);
        Assert.Equal(2, items[0].MaskHeight);
        Assert.Equal(8, items[0].Mask.Length);
        Assert.Equal(3, items[0].Mask.Count(v => v != 0));
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
    }
}
