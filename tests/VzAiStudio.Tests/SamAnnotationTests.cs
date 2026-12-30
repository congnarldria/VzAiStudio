using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Segmentation.Sam;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Sam;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>SAM 前處理、提示組裝、遮罩還原、權重授權與草稿寫入。</summary>
public sealed class SamAnnotationTests
{
    [Fact]
    public void Geometry_KeepAspectRatio_ScalesLongestSideToInputSize()
    {
        var spec = new SamModelSpec { InputSize = 1024, KeepAspectRatio = true };
        var g = SamGeometry.For(spec, 200, 100);
        Assert.Equal(1024, g.ResizedWidth);
        Assert.Equal(512, g.ResizedHeight);
        Assert.Equal(51.2f, g.ToModelX(10), 3);
        Assert.Equal(51.2f, g.ToModelY(10), 3);
    }

    [Fact]
    public void Geometry_Stretch_MapsIndependently()
    {
        var spec = new SamModelSpec { InputSize = 1024, KeepAspectRatio = false };
        var g = SamGeometry.For(spec, 200, 100);
        Assert.Equal(1024, g.ResizedWidth);
        Assert.Equal(1024, g.ResizedHeight);
        Assert.Equal(51.2f, g.ToModelX(10), 3);
        Assert.Equal(102.4f, g.ToModelY(10), 3);
    }

    [Fact]
    public void BuildPrompts_AddsPixelCenterAndBoxCorners_ThenPadsWithoutBox()
    {
        var spec = new SamModelSpec { InputSize = 1024, KeepAspectRatio = true, PadWithNotAPoint = true };
        var g = SamGeometry.For(spec, 200, 100);
        var prompts = new SamPromptSnapshot([new SamPoint(10, 20, true), new SamPoint(4, 5, false)], null);
        var (coords, labels) = SamEngine.BuildPrompts(spec, g, prompts);

        Assert.Equal([1f, 0f, -1f], labels);
        Assert.Equal(g.ToModelX(10.5), coords[0], 4);
        Assert.Equal(g.ToModelY(20.5), coords[1], 4);
        Assert.Equal(g.ToModelX(4.5), coords[2], 4);
        Assert.Equal(g.ToModelY(5.5), coords[3], 4);
        Assert.Equal(0f, coords[4]);
        Assert.Equal(0f, coords[5]);
    }

    [Fact]
    public void BuildPrompts_BoxUsesLabelsTwoAndThree_WithoutPadPoint()
    {
        var spec = new SamModelSpec { InputSize = 100, KeepAspectRatio = false, PadWithNotAPoint = true };
        var g = SamGeometry.For(spec, 50, 50);
        var prompts = new SamPromptSnapshot([], new MaskRect(5, 6, 10, 8));
        var (coords, labels) = SamEngine.BuildPrompts(spec, g, prompts);
        Assert.Equal([2f, 3f], labels);
        Assert.Equal(g.ToModelX(5), coords[0], 4);
        Assert.Equal(g.ToModelY(6), coords[1], 4);
        Assert.Equal(g.ToModelX(15), coords[2], 4);
        Assert.Equal(g.ToModelY(14), coords[3], 4);
    }

    [Fact]
    public void Preprocess_PadsBottomRightWithPadColor_AndKeepsRgbOrder()
    {
        var image = RgbImageBuffer.CreateSolid(2, 1, 10, 20, 30);
        var spec = new SamModelSpec { InputSize = 4, KeepAspectRatio = true, PadColor = [1, 2, 3] };
        var g = SamGeometry.For(spec, 2, 1);
        Assert.Equal(4, g.ResizedWidth);
        Assert.Equal(2, g.ResizedHeight);
        var tensor = SamEngine.Preprocess(image, g, spec.PadColor);
        Assert.Equal(3 * 4 * 4, tensor.Length);
        // 左上角應接近原圖顏色。
        Assert.InRange(tensor[0], 9, 11);
        Assert.InRange(tensor[16], 19, 21);
        Assert.InRange(tensor[32], 29, 31);
        // 右下補邊使用 PadColor。
        int last = 4 * 4 - 1;
        Assert.Equal(1, tensor[last]);
        Assert.Equal(2, tensor[16 + last]);
        Assert.Equal(3, tensor[32 + last]);
    }

    [Fact]
    public void NormalizeInPlace_MapsMeanToZero()
    {
        var spec = new SamModelSpec { InputSize = 2, PixelMean = [10, 20, 30], PixelStd = [2, 4, 5] };
        var data = new float[12];
        Array.Fill(data, 10, 0, 4);
        Array.Fill(data, 20, 4, 4);
        Array.Fill(data, 30, 8, 4);
        SamEngine.NormalizeInPlace(data, spec);
        Assert.All(data, v => Assert.Equal(0, v, 5));
    }

    [Fact]
    public void ToMask_ThresholdsLogitsAboveZero_AndMatchesImageSize()
    {
        // 正方形且長邊已對齊輸入尺寸時，低解析 logits 會完整對應到原圖。
        var geometry = new SamGeometry(4, 4, 4, 4, 4, 4);
        var logits = new float[16];
        for (int i = 0; i < logits.Length; i++)
            logits[i] = i < 8 ? 1f : -1f;
        var prediction = new SamPrediction
        {
            Geometry = geometry,
            Candidates = [new SamCandidate(logits, 0.9f)]
        };
        var mask = prediction.ToMask();
        Assert.Equal(16, mask.Length);
        Assert.Contains((byte)1, mask);
        Assert.Contains((byte)0, mask);
    }

    [Fact]
    public void LicenseAllowList_AcceptsApacheAndRejectsNonCommercial()
    {
        Assert.True(SamWeightLocator.IsCommerciallyAllowed("Apache-2.0"));
        Assert.True(SamWeightLocator.IsCommerciallyAllowed("Apache License 2.0"));
        Assert.True(SamWeightLocator.IsCommerciallyAllowed("MIT"));
        Assert.True(SamWeightLocator.IsCommerciallyAllowed("BSD-3-Clause"));
        Assert.False(SamWeightLocator.IsCommerciallyAllowed("CC BY-NC 4.0"));
        Assert.False(SamWeightLocator.IsCommerciallyAllowed(""));
        Assert.False(SamWeightLocator.IsCommerciallyAllowed("Proprietary"));
    }

    [Fact]
    public void Probe_MissingDirectory_ExplainsWhereToPutWeights()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vz-sam-missing-" + Guid.NewGuid().ToString("N"));
        var status = SamWeightLocator.Probe(dir);
        Assert.False(status.Ready);
        Assert.Contains(dir, status.Reason);
        Assert.Contains("sam.json", status.Reason);
        Assert.Contains("不會假裝已載入", status.Reason);
    }

    [Fact]
    public void Probe_RejectsBadHashAndDisallowedLicense()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vz-sam-bad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "encoder.onnx"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(dir, "decoder.onnx"), [4, 5, 6]);
        File.WriteAllText(Path.Combine(dir, "sam.json"),
            """
            {"name":"x","license":"CC BY-NC 4.0","sourceUrl":"https://example.invalid","encoderSha256":"00","decoderSha256":"00"}
            """);
        var nc = SamWeightLocator.Probe(dir);
        Assert.False(nc.Ready);
        Assert.Contains("允許清單", nc.Reason);

        File.WriteAllText(Path.Combine(dir, "sam.json"),
            """
            {"name":"x","license":"Apache-2.0","sourceUrl":"https://example.invalid","encoderSha256":"00","decoderSha256":"00"}
            """);
        var hash = SamWeightLocator.Probe(dir);
        Assert.False(hash.Ready);
        Assert.Contains("SHA256", hash.Reason);
    }

    [Fact]
    public void Probe_AcceptsMatchingHashAndApacheLicense()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vz-sam-ok-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "encoder.onnx"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(dir, "decoder.onnx"), [5, 6, 7, 8]);
        string eh = SamWeightLocator.ComputeSha256(Path.Combine(dir, "encoder.onnx"));
        string dh = SamWeightLocator.ComputeSha256(Path.Combine(dir, "decoder.onnx"));
        File.WriteAllText(Path.Combine(dir, "sam.json"),
            $$"""
            {"name":"MobileSAM","license":"Apache-2.0","sourceUrl":"https://huggingface.co/enzim/MobileSAM-ONNX","encoderSha256":"{{eh}}","decoderSha256":"{{dh}}"}
            """);
        var status = SamWeightLocator.Probe(dir);
        Assert.True(status.Ready, status.Reason);
        Assert.Equal("MobileSAM", status.Manifest!.Name);
    }

    [Fact]
    public void Probe_AcceptsNestedVzsamManifestAndFlatManifest()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vz-sam-nested-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "encoder.onnx"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(dir, "decoder.onnx"), [5, 6, 7, 8]);
        string eh = SamWeightLocator.ComputeSha256(Path.Combine(dir, "encoder.onnx"));
        string dh = SamWeightLocator.ComputeSha256(Path.Combine(dir, "decoder.onnx"));
        File.WriteAllText(Path.Combine(dir, "sam.json"),
            $$$"""
            {"format":"vzsam","version":1,"source":"https://huggingface.co/enzim/MobileSAM-ONNX","license":"Apache-2.0","inputSize":1024,"maskSize":256,"resizeMode":"keep","padWithNotAPoint":true,"hasSingleMaskOutput":false,"padColor":[123.675,116.28,103.53],"encoder":{"file":"encoder.onnx","sha256":"{{{eh}}}"},"decoder":{"file":"decoder.onnx","sha256":"{{{dh}}}"}}
            """);
        var nested = SamWeightLocator.Probe(dir);
        Assert.True(nested.Ready, nested.Reason);
        Assert.Equal("encoder.onnx", nested.Manifest!.EncoderFile);
        Assert.Equal(eh, nested.Manifest.EncoderSha256);
        Assert.Contains("huggingface.co", nested.Manifest.SourceUrl);

        File.WriteAllText(Path.Combine(dir, "sam.json"),
            $$"""
            {"name":"MobileSAM","license":"Apache-2.0","sourceUrl":"https://huggingface.co/enzim/MobileSAM-ONNX","encoderSha256":"{{eh}}","decoderSha256":"{{dh}}"}
            """);
        var flat = SamWeightLocator.Probe(dir);
        Assert.True(flat.Ready, flat.Reason);
    }

    [Fact]
    public void CudaDriverProbe_DoesNotThrowWhenDriverMissing()
    {
        var present = SamDevice.IsCudaDriverPresent();
        var (tryCuda, status) = SamDevice.ResolveAttempt(ComputeDeviceMode.Auto, maxGpuCount: 1);
        if (!present)
        {
            Assert.False(tryCuda);
            Assert.Contains("CPU", status);
        }
        Assert.False(string.IsNullOrWhiteSpace(status) && tryCuda);
    }

    [Fact]
    public void Editor_AcceptDiscardAndDraftBrush_DoNotWriteUntilAccept()
    {
        var document = SegmentationService.CreateEmpty("node-sam");
        var editor = new SegmentationEditorState(document, new MaskCanvas(8, 8));
        var mask = new byte[64];
        mask[8 * 3 + 3] = 1;
        editor.SetSamPreview(mask);
        Assert.True(editor.HasSamPreview);
        Assert.Equal(0, editor.Canvas.Defect[8 * 3 + 3]);

        editor.BrushSize = 1;
        editor.StampSamDraft(4, 3, erase: false);
        Assert.Equal(1, editor.SamPreviewMask![8 * 3 + 4]);
        editor.StampSamDraft(3, 3, erase: true);
        Assert.Equal(0, editor.SamPreviewMask[8 * 3 + 3]);

        var discarded = editor.HasSamPreview;
        editor.DiscardSam();
        Assert.True(discarded);
        Assert.False(editor.HasSamPreview);
        Assert.All(editor.Canvas.Defect, v => Assert.Equal(0, v));

        editor.SetSamPreview(mask);
        var applied = editor.ApplySamPreview(subtract: false);
        Assert.True(applied.Success, applied.Message);
        Assert.Equal(editor.PaintValue(), editor.Canvas.Defect[8 * 3 + 3]);
        Assert.False(editor.HasSamPreview);
        Assert.Equal("#2ECC71", document.Palette.Classes[0].Color);
    }

    [Fact]
    public void FakeBackend_EngineCachesEmbeddingAndBuildsMask()
    {
        var image = RgbImageBuffer.CreateSolid(8, 8, 40, 80, 120);
        using var engine = new SamEngine(new FakeSamBackend());
        var embedding = engine.GetEmbedding(image);
        Assert.Equal(1, engine.CachedCount);
        Assert.Same(embedding, engine.GetEmbedding(image));
        var prediction = engine.Predict(embedding, new SamPromptSnapshot([new SamPoint(3, 3, true)], null));
        var mask = prediction.ToMask();
        Assert.Equal(64, mask.Length);
        Assert.Contains((byte)1, mask);
    }

    [Fact]
    public void CpuSmoke_SyntheticImage_ProducesMask_WhenLegalWeightsPresent()
    {
        // 只在明確指定權重目錄，或預設資料夾已放好 sam.json 時才跑煙霧測試。
        // 找不到合法權重就略過，避免測試假裝已載入模型。
        string dir = Environment.GetEnvironmentVariable(SamWeightLocator.EnvVarName) ?? "";
        if (string.IsNullOrWhiteSpace(dir))
            dir = SamWeightLocator.DefaultDirectory();
        if (!File.Exists(Path.Combine(dir, "sam.json")))
            return;

        var previous = Environment.GetEnvironmentVariable(SamWeightLocator.EnvVarName);
        Environment.SetEnvironmentVariable(SamWeightLocator.EnvVarName, dir);
        try
        {
            var status = SamWeightLocator.Probe();
            Assert.True(status.Ready, status.Reason);
            using var engine = SamRuntime.CreateEngine(ComputeDeviceMode.Cpu);
            Assert.Contains("CPU", engine.DeviceStatus);
            var image = RgbImageBuffer.CreateSolid(64, 48, 30, 30, 30);
            image.FillRect(16, 12, 28, 22, 220, 40, 40);
            var embedding = engine.GetEmbedding(image);
            var prediction = engine.Predict(embedding, new SamPromptSnapshot([new SamPoint(28, 22, true)], null));
            var mask = prediction.ToMask();
            Assert.Equal(64 * 48, mask.Length);
            Assert.Contains((byte)1, mask);
            StudioLogService.Default.Info($"SAM CPU 煙霧測試完成：前景像素 {mask.Count(v => v != 0)}｜{engine.DeviceStatus}");
        }
        finally
        {
            Environment.SetEnvironmentVariable(SamWeightLocator.EnvVarName, previous);
        }
    }

    private sealed class FakeSamBackend : ISamBackend
    {
        public SamModelSpec Spec { get; } = new() { InputSize = 32, MaskSize = 8, HasSingleMaskOutput = false, EncoderExpectsNormalized = false };
        public string DeviceStatus => "測試用 CPU（FP32）";
        public IReadOnlyList<SamTensor> Encode(float[] image, CancellationToken ct) =>
            [new SamTensor("image_embeddings", new float[1 * 4 * 2 * 2], [1, 4, 2, 2])];

        public SamDecoderOutput Decode(IReadOnlyList<SamTensor> features, float[] coords, float[] labels, CancellationToken ct)
        {
            var logits = new float[64];
            Array.Fill(logits, 1f);
            return new SamDecoderOutput(logits, [0.8f]);
        }

        public void Dispose() { }
    }
}
