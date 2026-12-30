using VzAiStudio.Core.Segmentation.Sam;
using VzAiStudio.Sam;

namespace VzAiStudio.Tests;

/// <summary>驗證 OnnxSamBackend 同時支援 SAM 1（單輸出）與 SAM 2.1／HQ-SAM 2（三輸出）張量名稱綁定與路由。</summary>
public sealed class Sam2BackendRoutingTests
{
    [Fact]
    public void Sam1_SingleOutput_BindsOnlyImageEmbeddings()
    {
        var (primary, all) = OnnxSamBackend.SelectEncoderOutputs(["image_embeddings"]);
        Assert.Equal("image_embeddings", primary);
        Assert.Single(all);

        var decoderMap = OnnxSamBackend.BindDecoderInputNames([
            "image_embeddings", "point_coords", "point_labels", "mask_input", "has_mask_input", "orig_im_size"
        ]);
        Assert.Equal("image_embeddings", decoderMap["embedding"]);
        Assert.False(decoderMap.ContainsKey("high_res_feats_0"));
        Assert.False(decoderMap.ContainsKey("high_res_feats_1"));

        var features = new[] { new SamTensor("image_embeddings", [1f], [1, 256, 64, 64]) };
        var bindings = OnnxSamBackend.ResolveDecoderFeatureTensors(decoderMap, features, primary);
        Assert.Single(bindings);
        Assert.Equal("image_embeddings", bindings[0].InputName);
    }

    [Fact]
    public void Sam2_ThreeOutputs_BindsImageEmbedAndHighResFeats()
    {
        var (primary, all) = OnnxSamBackend.SelectEncoderOutputs(["high_res_feats_0", "high_res_feats_1", "image_embed"]);
        Assert.Equal("image_embed", primary);
        Assert.Equal(["image_embed", "high_res_feats_0", "high_res_feats_1"], all);

        var decoderMap = OnnxSamBackend.BindDecoderInputNames([
            "image_embed", "high_res_feats_0", "high_res_feats_1",
            "point_coords", "point_labels", "mask_input", "has_mask_input"
        ]);
        Assert.Equal("image_embed", decoderMap["embedding"]);
        Assert.Equal("high_res_feats_0", decoderMap["high_res_feats_0"]);
        Assert.Equal("high_res_feats_1", decoderMap["high_res_feats_1"]);

        var features = new[]
        {
            new SamTensor("image_embed", [1f], [1, 256, 64, 64]),
            new SamTensor("high_res_feats_0", [2f], [1, 32, 256, 256]),
            new SamTensor("high_res_feats_1", [3f], [1, 64, 128, 128])
        };
        var bindings = OnnxSamBackend.ResolveDecoderFeatureTensors(decoderMap, features, primary);
        Assert.Equal(3, bindings.Count);
        Assert.Equal("image_embed", bindings[0].InputName);
        Assert.Equal("high_res_feats_0", bindings[1].InputName);
        Assert.Equal("high_res_feats_1", bindings[2].InputName);
    }
}
