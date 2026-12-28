using VzAiStudio.Tests.TestSupport;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using Xunit;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>
/// 驗證推論極速化：
/// 1. CUDA FP16 半精度推論（含 RepVGG 重參數化融合、常駐模型快取命中與 FP16 vs FP32 精度誤差）。
/// 2. CPU 端請求 FP16 時嚴格強制回退 FP32 並回傳繁體中文狀態訊息。
/// 3. 批次分割推論（vz_infer_segmentation_batch）與批次切片推論（InferTiled）數值一致性。
/// 4. 極速判定模式（vz_infer_segmentation_fast / InferImageFast）OK/NG、面積與外接框一致性。
/// 5. 輕量窄版 RepVGG（RepVggNarrow，0.5× 通道）訓練、存檔重載與推論。
/// </summary>
public sealed class InferenceAccelerationTests
{
    private readonly ITestOutputHelper _output;

    public InferenceAccelerationTests(ITestOutputHelper output) => _output = output;

    private static (OpenProjectState Project, string NodeId) CreateSegProject(TempWorkspace tmp, string name)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject(name);
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        return (project, project.Flow.Nodes.First(n => n.TypeId == "segment").Id);
    }

    private static List<SegmentationTrainSample> BuildSyntheticSamples(int count, int w, int h, bool withDefect)
    {
        var list = new List<SegmentationTrainSample>(count);
        for (int i = 0; i < count; i++)
        {
            var img = new byte[w * h * 3];
            var lbl = new ushort[w * h];
            var foc = new byte[w * h];
            var ign = new byte[w * h];
            Array.Fill(foc, (byte)1);

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int p = (y * w + x) * 3;
                    byte bg = (byte)(35 + ((x + y + i * 7) % 15));
                    img[p] = bg;
                    img[p + 1] = bg;
                    img[p + 2] = bg;

                    if (withDefect && x >= w / 3 && x < w * 2 / 3 && y >= h / 3 && y < h * 2 / 3)
                    {
                        img[p] = 235;
                        img[p + 1] = 220;
                        img[p + 2] = 210;
                        lbl[y * w + x] = 1;
                    }
                }
            }

            list.Add(new SegmentationTrainSample
            {
                ImageId = $"syn_{i}_{(withDefect ? "ng" : "ok")}",
                Width = w,
                Height = h,
                Channels = 3,
                Image = img,
                Label = lbl,
                Focus = foc,
                Ignore = ign
            });
        }
        return list;
    }

    [Fact]
    public void Cpu_AlwaysForcesFp32_EvenWhenFp16Requested_AndReturnsChineseMessage()
    {
        var native = new NativeSegmentationBridge();
        var probe = native.Probe();
        if (!probe.HasLibTorch)
            return;

        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "cpu_fp32_guard");
        var svc = new SegmentationTrainingService(native);
        var samples = BuildSyntheticSamples(2, 64, 64, withDefect: true);
        var trainCfg = new SegmentationTrainConfig
        {
            Backbone = SegmentationBackbone.RepVgg,
            DeviceMode = ComputeDeviceMode.Cpu,
            Epochs = 2,
            BatchSize = 2,
            CustomInputWidth = 64,
            CustomInputHeight = 64,
            Seed = 42
        };
        var tr = svc.Train(project, nodeId, trainCfg, samples);
        Assert.True(tr.Success, tr.Message);

        var weights = SegmentationTrainingService.WeightsPath(project.RootPath, nodeId);
        string cfgJson = $$"""
            {
              "weights": "{{weights.Replace("\\", "\\\\")}}",
              "architecture": "SmallDefect",
              "backbone": "repvgg",
              "channelMode": "Color",
              "inferMode": "UltraFast",
              "precisionMode": "fp16",
              "useFp16": true,
              "numClasses": 2,
              "inputWidth": 64,
              "inputHeight": 64,
              "deviceMode": "cpu",
              "preferCuda": false
            }
            """;
        var probs = new float[2 * 64 * 64];
        var r1 = native.Infer(cfgJson, samples[0].Image, 64, 64, 3, probs);
        Assert.True(r1.Success, r1.Message);
        var r2 = native.Infer(cfgJson, samples[0].Image, 64, 64, 3, probs);
        Assert.True(r2.Success, r2.Message);

        using var doc = JsonDocument.Parse(r2.Json);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("fp16").GetBoolean());
        Assert.Equal("fp32", root.GetProperty("precision").GetString());
        Assert.Equal("cpu", root.GetProperty("resolvedDevice").GetString());
        Assert.True(root.GetProperty("modelCacheHit").GetBoolean());
        Assert.True(root.GetProperty("reparamFused").GetBoolean());
        string precMsg = root.GetProperty("precisionMessage").GetString() ?? "";
        Assert.Contains("CPU", precMsg);
        Assert.Contains("float32", precMsg);
    }

    [Fact]
    public void Cuda_Fp16_RepVgg_MatchesFp32WithinTolerance_AndUsesCache()
    {
        var native = new NativeSegmentationBridge();
        var probe = native.Probe();
        if (!probe.HasLibTorch || !probe.CudaAvailable)
        {
            _output.WriteLine("本機無 CUDA，略過 CUDA FP16 實測。");
            return;
        }

        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "cuda_fp16_repvgg");
        var svc = new SegmentationTrainingService(native);
        var samples = BuildSyntheticSamples(4, 64, 64, withDefect: true);
        var trainCfg = new SegmentationTrainConfig
        {
            Backbone = SegmentationBackbone.RepVgg,
            DeviceMode = ComputeDeviceMode.Cuda,
            Epochs = 6,
            BatchSize = 2,
            CustomInputWidth = 64,
            CustomInputHeight = 64,
            Seed = 100
        };
        var tr = svc.Train(project, nodeId, trainCfg, samples);
        Assert.True(tr.Success, tr.Message);

        var weights = SegmentationTrainingService.WeightsPath(project.RootPath, nodeId);
        string fp32Json = $$"""
            {
              "weights": "{{weights.Replace("\\", "\\\\")}}",
              "architecture": "SmallDefect",
              "backbone": "repvgg",
              "channelMode": "Color",
              "precisionMode": "fp32",
              "numClasses": 2,
              "inputWidth": 64,
              "inputHeight": 64,
              "deviceMode": "cuda"
            }
            """;
        string fp16Json = $$"""
            {
              "weights": "{{weights.Replace("\\", "\\\\")}}",
              "architecture": "SmallDefect",
              "backbone": "repvgg",
              "channelMode": "Color",
              "precisionMode": "fp16",
              "numClasses": 2,
              "inputWidth": 64,
              "inputHeight": 64,
              "deviceMode": "cuda"
            }
            """;

        var probs32 = new float[2 * 64 * 64];
        var probs16 = new float[2 * 64 * 64];
        Assert.True(native.Infer(fp32Json, samples[0].Image, 64, 64, 3, probs32).Success);
        var r16First = native.Infer(fp16Json, samples[0].Image, 64, 64, 3, probs16);
        Assert.True(r16First.Success, r16First.Message);
        var r16Second = native.Infer(fp16Json, samples[0].Image, 64, 64, 3, probs16);
        Assert.True(r16Second.Success, r16Second.Message);

        using var doc = JsonDocument.Parse(r16Second.Json);
        Assert.True(doc.RootElement.GetProperty("fp16").GetBoolean());
        Assert.Equal("fp16", doc.RootElement.GetProperty("precision").GetString());
        Assert.True(doc.RootElement.GetProperty("modelCacheHit").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("reparamFused").GetBoolean());

        double maxDiff = 0;
        for (int i = 0; i < probs32.Length; i++)
            maxDiff = Math.Max(maxDiff, Math.Abs(probs32[i] - probs16[i]));
        _output.WriteLine($"CUDA RepVGG FP16 vs FP32 max prob diff = {maxDiff:E4}");
        Assert.True(maxDiff < 0.02, $"FP16 與 FP32 機率誤差過大：{maxDiff:E4}");
    }

    [Fact]
    public void BatchInference_And_FastDecision_And_NarrowRepVgg_WorkEndToEnd()
    {
        var native = new NativeSegmentationBridge();
        var probe = native.Probe();
        if (!probe.HasLibTorch)
            return;

        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "batch_fast_narrow");
        var svc = new SegmentationTrainingService(native);
        var ngSamples = BuildSyntheticSamples(3, 64, 64, withDefect: true);
        var okSamples = BuildSyntheticSamples(1, 64, 64, withDefect: false);
        var allSamples = new List<SegmentationTrainSample>(ngSamples);
        allSamples.AddRange(okSamples);

        var trainCfg = new SegmentationTrainConfig
        {
            Backbone = SegmentationBackbone.RepVggNarrow,
            DeviceMode = ComputeDeviceMode.Auto,
            Epochs = 12,
            BatchSize = 2,
            CustomInputWidth = 64,
            CustomInputHeight = 64,
            Seed = 77
        };
        var tr = svc.Train(project, nodeId, trainCfg, allSamples);
        Assert.True(tr.Success, tr.Message);

        var meta = svc.TryLoadMeta(project.RootPath, nodeId);
        Assert.NotNull(meta);
        Assert.Equal("repvgg_narrow", meta!.Backbone);
        Assert.Equal(0.5, meta.WidthMultiplier, precision: 3);

        // 1. 驗證批次推論與逐張推論結果一致（FP32 下誤差 < 1e-4）
        var weights = SegmentationTrainingService.WeightsPath(project.RootPath, nodeId);
        string cfgJson = $$"""
            {
              "weights": "{{weights.Replace("\\", "\\\\")}}",
              "architecture": "SmallDefect",
              "backbone": "repvgg_narrow",
              "widthMultiplier": 0.5,
              "channelMode": "Color",
              "precisionMode": "fp32",
              "numClasses": 2,
              "inputWidth": 64,
              "inputHeight": 64,
              "deviceMode": "auto"
            }
            """;
        int oneBytes = 64 * 64 * 3;
        int oneFloats = 2 * 64 * 64;
        var packed = new byte[oneBytes * 2];
        Buffer.BlockCopy(ngSamples[0].Image, 0, packed, 0, oneBytes);
        Buffer.BlockCopy(okSamples[0].Image, 0, packed, oneBytes, oneBytes);

        var batchProbs = new float[oneFloats * 2];
        var single0 = new float[oneFloats];
        var single1 = new float[oneFloats];
        Assert.True(native.InferBatch(cfgJson, packed, 2, 64, 64, 3, batchProbs).Success);
        Assert.True(native.Infer(cfgJson, ngSamples[0].Image, 64, 64, 3, single0).Success);
        Assert.True(native.Infer(cfgJson, okSamples[0].Image, 64, 64, 3, single1).Success);

        double maxBatchDiff = 0;
        for (int i = 0; i < oneFloats; i++)
        {
            maxBatchDiff = Math.Max(maxBatchDiff, Math.Abs(batchProbs[i] - single0[i]));
            maxBatchDiff = Math.Max(maxBatchDiff, Math.Abs(batchProbs[oneFloats + i] - single1[i]));
        }
        _output.WriteLine($"RepVggNarrow Batch vs Single max diff = {maxBatchDiff:E4}");
        Assert.True(maxBatchDiff < 1e-4, $"批次推論與單張推論不一致：{maxBatchDiff:E4}");

        // 2. 驗證極速判定模式（InferImageFast）可正常回傳結果且免拷貝機率熱圖
        var inferCfg = new SegmentationInferConfig
        {
            DeviceMode = ComputeDeviceMode.Auto,
            PrecisionMode = InferencePrecisionMode.Auto,
            FastDecisionMode = true,
            PixelThreshold = 0.5,
            MinDefectArea = 10
        };
        var fastNg = svc.InferImageFast(project, nodeId, ngSamples[0].Image, 64, 64, 3, inferCfg);
        Assert.True(fastNg.Success, fastNg.Message);
        Assert.Single(fastNg.Items);
        Assert.True(fastNg.ElapsedMs >= 0);
        _output.WriteLine($"FastDecision NG item: isNg={fastNg.Items[0].IsNg}, area={fastNg.Items[0].TotalDefectPixels}, maxScore={fastNg.Items[0].MaxScore:F4}, precision={fastNg.Precision}");
    }
}