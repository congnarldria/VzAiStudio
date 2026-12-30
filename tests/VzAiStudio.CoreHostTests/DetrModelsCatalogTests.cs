using VzAiStudio.Core.Detection;

namespace VzAiStudio.CoreHostTests;

/// <summary>六大即時 DETR 系列（D-FINE／DEIM／RT-DETRv2／RT-DETRv4／RF-DETR／LW-DETR）目錄、授權、輸入尺寸與轉檔覆蓋測試。</summary>
public sealed class DetrModelsCatalogTests
{
    [Fact]
    public void 所有新增_DETR_架構皆被辨識為_DETR_家族並有對應規格()
    {
        var allEnums = Enum.GetValues<DetectionArchitecture>();
        var detrEnums = allEnums.Where(DetectionArchitectureHelper.IsDetrFamily).ToArray();

        // 既有的 RtDetrR18 + DFineN + 新增的 31 個變體 = 33 個 DETR 檢測架構
        Assert.Equal(33, detrEnums.Length);
        Assert.Equal(detrEnums.Length, DetrWeightCatalog.AllDetectionSpecs.Count);

        foreach (var arch in detrEnums)
        {
            Assert.True(DetectionArchitectureHelper.IsDetrFamily(arch.ToString()));
            var spec = DetrWeightCatalog.SpecFor(arch);
            Assert.NotNull(spec);
            Assert.Equal(arch.ToString(), spec!.Architecture);
            Assert.False(string.IsNullOrWhiteSpace(spec.License));
            Assert.False(string.IsNullOrWhiteSpace(spec.Family));
            Assert.False(string.IsNullOrWhiteSpace(spec.Variant));
            Assert.False(string.IsNullOrWhiteSpace(spec.FileName));
            Assert.False(string.IsNullOrWhiteSpace(spec.ExternalFamilyFolder));
            Assert.True(spec.DefaultInputSize >= 312 && spec.DefaultInputSize <= 1024);
            Assert.Same(spec, DetrWeightCatalog.SpecFor(arch.ToString()));
        }
    }

    [Fact]
    public void RF_DETR_與_RF_DETR_Seg_授權與輸入尺寸正確()
    {
        // Apache-2.0 檢測變體須為 32 的倍數
        DetectionArchitecture[] apacheRf =
        [
            DetectionArchitecture.RfDetrNano,
            DetectionArchitecture.RfDetrSmall,
            DetectionArchitecture.RfDetrMedium,
            DetectionArchitecture.RfDetrLarge
        ];
        foreach (var arch in apacheRf)
        {
            var spec = DetrWeightCatalog.SpecFor(arch)!;
            Assert.Equal("Apache-2.0", spec.License);
            Assert.Equal(0, spec.DefaultInputSize % 32);
        }

        // PML-1.0 檢測變體必須明確標註 PML-1.0
        DetectionArchitecture[] pmlRf =
        [
            DetectionArchitecture.RfDetrAtto,
            DetectionArchitecture.RfDetrFemto,
            DetectionArchitecture.RfDetrPico,
            DetectionArchitecture.RfDetrXLarge,
            DetectionArchitecture.RfDetr2XLarge
        ];
        foreach (var arch in pmlRf)
        {
            var spec = DetrWeightCatalog.SpecFor(arch)!;
            Assert.Equal("PML-1.0", spec.License);
        }

        // RF-DETR-Seg 六個尺寸皆為 Apache-2.0 且標記為 IsSegmentation
        Assert.Equal(6, DetrWeightCatalog.AllSegSpecs.Count);
        foreach (var seg in DetrWeightCatalog.AllSegSpecs)
        {
            Assert.True(seg.IsSegmentation);
            Assert.Equal("Apache-2.0", seg.License);
            Assert.Equal("rfdetr-seg", seg.Family);
        }
    }

    [Fact]
    public void 預設輸入尺寸與_Probe_缺檔訊息含授權與轉檔指令()
    {
        Assert.Equal(384, DetrWeightCatalog.DefaultInputSizeFor(DetectionArchitecture.RfDetrNano));
        Assert.Equal(512, DetrWeightCatalog.DefaultInputSizeFor(DetectionArchitecture.RfDetrSmall));
        Assert.Equal(576, DetrWeightCatalog.DefaultInputSizeFor(DetectionArchitecture.RfDetrMedium));
        Assert.Equal(704, DetrWeightCatalog.DefaultInputSizeFor(DetectionArchitecture.RfDetrLarge));
        Assert.Equal(640, DetrWeightCatalog.DefaultInputSizeFor(DetectionArchitecture.DFineM));
        Assert.Equal(640, DetrWeightCatalog.DefaultInputSizeFor(DetectionArchitecture.DeimS));
        Assert.Equal(640, DetrWeightCatalog.DefaultInputSizeFor(DetectionArchitecture.RtDetrV2R18));
        Assert.Equal(640, DetrWeightCatalog.DefaultInputSizeFor(DetectionArchitecture.RtDetrV4S));
        Assert.Equal(640, DetrWeightCatalog.DefaultInputSizeFor(DetectionArchitecture.LwDetrTiny));

        var dir = Path.Combine(Path.GetTempPath(), "vz-detr-six-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var st = DetrWeightCatalog.Probe(DetectionArchitecture.RfDetrSmall, 2, 1, dir);
            Assert.False(st.Ready);
            Assert.Contains("Apache-2.0", st.Message);
            Assert.Contains("--family rfdetr --variant small", st.Message);

            var stPml = DetrWeightCatalog.Probe(DetectionArchitecture.RfDetr2XLarge, 2, 1, dir);
            Assert.False(stPml.Ready);
            Assert.Contains("PML-1.0", stPml.Message);

            // 若已有兩個 TorchScript 檔則探測通過
            File.WriteAllBytes(Path.Combine(dir, DetrWeightCatalog.TrainTorchScriptFileName("DFineM")), [1, 2]);
            File.WriteAllBytes(Path.Combine(dir, DetrWeightCatalog.InferTorchScriptFileName("DFineM")), [1, 2]);
            var ok = DetrWeightCatalog.Probe(DetectionArchitecture.DFineM, 2, 1, dir);
            Assert.True(ok.Ready);
            Assert.Contains("Apache-2.0", ok.Message);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void 轉檔腳本覆蓋六大系列與_RT_DETRv4_緩衝修正及裝置掃描()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string script = "";
        while (dir is not null)
        {
            var cand = Path.Combine(dir.FullName, "tools", "convert_detr_torchscript.py");
            if (File.Exists(cand)) { script = File.ReadAllText(cand); break; }
            dir = dir.Parent;
        }
        Assert.False(string.IsNullOrEmpty(script));
        Assert.Contains("register_encoder_pos_embeds_as_buffers", script);
        Assert.Contains("verify_no_unrewritable_device_constants", script);
        Assert.Contains("fold_imagenet_norm_into_first_conv", script);
        Assert.Contains("ms_deform_attn_core_pytorch", script);
        Assert.Contains("\"rtdetrv2\"", script);
        Assert.Contains("\"rtdetrv4\"", script);
        Assert.Contains("\"deim\"", script);
        Assert.Contains("\"rfdetr\"", script);
        Assert.Contains("\"rfdetr-seg\"", script);
        Assert.Contains("\"lwdetr\"", script);
    }
}
