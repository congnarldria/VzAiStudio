using System.Diagnostics;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Segmentation.Sam;
using VzAiStudio.Core.Training;
using VzAiStudio.Sam;
using VzAiStudio.Sam.Worker;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>SAM worker 協定、sam.json 雙格式，以及沒有 GPU 時退回行程內 CPU。</summary>
public sealed class SamWorkerProtocolTests
{
    [Fact]
    public void Protocol_RoundtripsInitPredictAndStatusFrames()
    {
        using var ms = new MemoryStream();
        var init = new SamWorkerInitRequest
        {
            ModelsDirectory = @"C:\models\sam",
            DeviceMode = 0,
            GpuIndex = 1,
            CpuThreads = 4
        };
        SamWorkerProtocol.WriteFrame(ms, new SamWorkerFrame
        {
            Type = SamWorkerMessageType.InitRequest,
            RequestId = 7,
            Payload = SamWorkerProtocol.EncodeInitRequest(init)
        });
        ms.Position = 0;
        var frame = SamWorkerProtocol.ReadFrame(ms);
        Assert.Equal(SamWorkerMessageType.InitRequest, frame.Type);
        Assert.Equal(7u, frame.RequestId);
        var decoded = SamWorkerProtocol.DecodeInitRequest(frame.Payload);
        Assert.Equal(init.ModelsDirectory, decoded.ModelsDirectory);
        Assert.Equal(1, decoded.GpuIndex);
        Assert.Equal(4, decoded.CpuThreads);

        var predict = new SamWorkerPredictRequest
        {
            Width = 2,
            Height = 1,
            Rgb = [1, 2, 3, 4, 5, 6],
            Points = [new SamPoint(1, 0, true), new SamPoint(0, 0, false)],
            Box = new MaskRect(0, 0, 2, 1)
        };
        using var ms2 = new MemoryStream();
        SamWorkerProtocol.WriteFrame(ms2, new SamWorkerFrame
        {
            Type = SamWorkerMessageType.PredictRequest,
            RequestId = 8,
            Payload = SamWorkerProtocol.EncodePredictRequest(predict)
        });
        ms2.Position = 0;
        var predictFrame = SamWorkerProtocol.ReadFrame(ms2);
        var decodedPredict = SamWorkerProtocol.DecodePredictRequest(predictFrame.Payload);
        Assert.Equal(2, decodedPredict.Width);
        Assert.Equal(predict.Rgb, decodedPredict.Rgb);
        Assert.Equal(2, decodedPredict.Points.Count);
        Assert.True(decodedPredict.Points[0].Positive);
        Assert.False(decodedPredict.Points[1].Positive);
        Assert.Equal(new MaskRect(0, 0, 2, 1), decodedPredict.Box);

        var response = new SamWorkerPredictResponse
        {
            Ok = true,
            Width = 2,
            Height = 1,
            Mask = [1, 0],
            Score = 0.91f,
            EncodeMilliseconds = 12.5,
            DecodeMilliseconds = 3.25,
            TotalMilliseconds = 16
        };
        using var ms3 = new MemoryStream();
        SamWorkerProtocol.WriteFrame(ms3, new SamWorkerFrame
        {
            Type = SamWorkerMessageType.PredictResponse,
            RequestId = 9,
            Payload = SamWorkerProtocol.EncodePredictResponse(response)
        });
        ms3.Position = 0;
        var decodedResponse = SamWorkerProtocol.DecodePredictResponse(SamWorkerProtocol.ReadFrame(ms3).Payload);
        Assert.True(decodedResponse.Ok);
        Assert.Equal(response.Mask, decodedResponse.Mask);
        Assert.Equal(0.91f, decodedResponse.Score, 3);
        Assert.Equal(16, decodedResponse.TotalMilliseconds);

        var status = new SamWorkerStatusResponse
        {
            Ok = true,
            UsedCuda = true,
            DeviceStatus = "SAM worker 使用 CUDA GPU。",
            LoadedDlls = [@"C:\sam-cuda\cudart64_12.dll", @"C:\sam-worker\onnxruntime.dll"]
        };
        using var ms4 = new MemoryStream();
        SamWorkerProtocol.WriteFrame(ms4, new SamWorkerFrame
        {
            Type = SamWorkerMessageType.StatusResponse,
            RequestId = 10,
            Payload = SamWorkerProtocol.EncodeStatusResponse(status)
        });
        ms4.Position = 0;
        var decodedStatus = SamWorkerProtocol.DecodeStatusResponse(SamWorkerProtocol.ReadFrame(ms4).Payload);
        Assert.True(decodedStatus.UsedCuda);
        Assert.Contains("CUDA", decodedStatus.DeviceStatus);
        Assert.Equal(2, decodedStatus.LoadedDlls.Count);
    }

    [Fact]
    public void Protocol_RejectsBadMagic()
    {
        using var ms = new MemoryStream(new byte[16]);
        var ex = Assert.Throws<SamException>(() => SamWorkerProtocol.ReadFrame(ms));
        Assert.Contains("magic", ex.Message);
    }

    [Fact]
    public void ManifestReader_AcceptsLegacyAndVzsamFormats()
    {
        var legacy = SamManifestReader.Parse(
            """
            {"name":"MobileSAM","license":"Apache-2.0","sourceUrl":"https://example.invalid/legacy","encoderFile":"encoder.onnx","decoderFile":"decoder.onnx","encoderSha256":"aa","decoderSha256":"bb","keepAspectRatio":true}
            """);
        Assert.Equal("MobileSAM", legacy.Name);
        Assert.Equal("https://example.invalid/legacy", legacy.SourceUrl);
        Assert.Equal("aa", legacy.EncoderSha256);
        Assert.True(legacy.KeepAspectRatio);

        var vzsam = SamManifestReader.Parse(
            """
            {"format":"vzsam","version":1,"source":"https://example.invalid/vzsam","license":"Apache-2.0","inputSize":1024,"maskSize":256,"resizeMode":"letterbox","padWithNotAPoint":true,"hasSingleMaskOutput":false,"padColor":[1,2,3],"encoder":{"file":"enc.onnx","sha256":"cc"},"decoder":{"file":"dec.onnx","sha256":"dd"}}
            """);
        Assert.Equal("https://example.invalid/vzsam", vzsam.SourceUrl);
        Assert.Equal("enc.onnx", vzsam.EncoderFile);
        Assert.Equal("cc", vzsam.EncoderSha256);
        Assert.Equal("dec.onnx", vzsam.DecoderFile);
        Assert.Equal("dd", vzsam.DecoderSha256);
        Assert.True(vzsam.KeepAspectRatio);
        Assert.False(vzsam.HasSingleMaskOutput);
        Assert.Equal([1f, 2f, 3f], vzsam.PadColor);

        var stretch = SamManifestReader.Parse(
            """
            {"format":"vzsam","source":"https://example.invalid","license":"MIT","resizeMode":"stretch","encoder":{"file":"e.onnx","sha256":"11"},"decoder":{"file":"d.onnx","sha256":"22"}}
            """);
        Assert.False(stretch.KeepAspectRatio);
    }

    [Fact]
    public void Probe_AcceptsVzsamManifestWhenHashesMatch()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vz-sam-vzsam-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "encoder.onnx"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(dir, "decoder.onnx"), [5, 6, 7, 8]);
        string eh = SamWeightLocator.ComputeSha256(Path.Combine(dir, "encoder.onnx"));
        string dh = SamWeightLocator.ComputeSha256(Path.Combine(dir, "decoder.onnx"));
        File.WriteAllText(Path.Combine(dir, "sam.json"),
            "{\"format\":\"vzsam\",\"version\":1,\"source\":\"https://huggingface.co/enzim/MobileSAM-ONNX\",\"license\":\"Apache-2.0\",\"inputSize\":1024,\"maskSize\":256,\"resizeMode\":\"letterbox\",\"padWithNotAPoint\":true,\"hasSingleMaskOutput\":false,\"padColor\":[123.675,116.28,103.53],\"encoder\":{\"file\":\"encoder.onnx\",\"sha256\":\"" + eh + "\"},\"decoder\":{\"file\":\"decoder.onnx\",\"sha256\":\"" + dh + "\"}}");
        var status = SamWeightLocator.Probe(dir);
        Assert.True(status.Ready, status.Reason);
        Assert.Equal("Apache-2.0", status.Manifest!.License);
        Assert.Equal(eh, status.Manifest.EncoderSha256);
    }

    [Fact]
    public void WorkerStart_MissingExe_ReturnsTraditionalChineseError()
    {
        string previous = Environment.GetEnvironmentVariable(SamWorkerLocator.PathEnvVarName) ?? "";
        Environment.SetEnvironmentVariable(SamWorkerLocator.PathEnvVarName, Path.Combine(Path.GetTempPath(), "missing-sam-worker-" + Guid.NewGuid().ToString("N") + ".exe"));
        try
        {
            Assert.Equal("", SamWorkerLocator.FindWorkerExe());
            var weights = new SamWeightStatus { Ready = true, Directory = Path.GetTempPath(), Manifest = new SamManifest { License = "Apache-2.0" } };
            bool ok = SamWorkerClient.TryStart(weights, ComputeDeviceMode.Cuda, 0, 1, requireCuda: true, out var client, out var error);
            Assert.False(ok);
            Assert.Null(client);
            Assert.Contains("找不到 SAM worker", error);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SamWorkerLocator.PathEnvVarName, string.IsNullOrWhiteSpace(previous) ? null : previous);
        }
    }

    [Fact]
    public void WorkerProcess_InitWithoutWeights_FailsAndExitsCleanly()
    {
        string exe = SamWorkerLocator.FindWorkerExe();
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            return;

        string emptyDir = Path.Combine(Path.GetTempPath(), "vz-sam-worker-empty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(emptyDir);
        var weights = new SamWeightStatus { Ready = true, Directory = emptyDir, Manifest = new SamManifest { License = "Apache-2.0", Name = "SAM" } };
        bool ok = SamWorkerClient.TryStart(weights, ComputeDeviceMode.Cpu, 0, 1, requireCuda: false, out var client, out var error);
        Assert.False(ok);
        Assert.Null(client);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Equal(0, SamWorkerHost.ActiveCount);
    }

    [Fact]
    public void AnnotationSession_WithoutDriverOrWorkerCuda_FallsBackToCpu_WhenWeightsPresent()
    {
        // 雲端沒有 GPU。這個測試只在合法權重存在時，確認 Auto 會退回 CPU 而不是假裝 CUDA 成功。
        string dir = Environment.GetEnvironmentVariable(SamWeightLocator.EnvVarName) ?? "";
        if (string.IsNullOrWhiteSpace(dir))
            dir = SamWeightLocator.DefaultDirectory();
        if (!File.Exists(Path.Combine(dir, "sam.json")))
            return;

        using var session = SamRuntime.CreateAnnotationSession(ComputeDeviceMode.Auto);
        Assert.False(session.UsedWorkerCuda);
        Assert.Contains("CPU", session.DeviceStatus);
        if (!SamDevice.IsCudaDriverPresent())
            Assert.Contains("CPU", session.DeviceStatus);
        var image = RgbImageBuffer.CreateSolid(32, 24, 20, 20, 20);
        image.FillRect(8, 6, 12, 10, 200, 30, 30);
        var prediction = session.Predict(image, new SamPromptSnapshot([new SamPoint(12, 10, true)], null));
        Assert.Equal(32 * 24, prediction.Mask.Length);
        Assert.True(prediction.TotalMilliseconds >= 0);
    }

    [Fact]
    public void CpuEngine_StillWorks_WhenWeightsPresent()
    {
        string dir = Environment.GetEnvironmentVariable(SamWeightLocator.EnvVarName) ?? "";
        if (string.IsNullOrWhiteSpace(dir))
            dir = SamWeightLocator.DefaultDirectory();
        if (!File.Exists(Path.Combine(dir, "sam.json")))
            return;

        using var engine = SamRuntime.CreateEngine(ComputeDeviceMode.Cpu);
        Assert.Contains("CPU", engine.DeviceStatus);
        using var session = new SamEngineSession(engine);
        Assert.False(session.UsedWorkerCuda);
    }

    [Fact]
    public void GpuTests_AreNotClaimedPassingOnCloud()
    {
        // 沒有 nvcuda.dll 時，不得把 GPU 路徑當成已通過。
        if (!SamDevice.IsCudaDriverPresent())
        {
            Assert.False(SamDevice.IsCudaDriverPresent());
            var (tryCuda, status) = SamDevice.ResolveAttempt(ComputeDeviceMode.Auto, maxGpuCount: 1);
            Assert.False(tryCuda);
            Assert.Contains("CPU", status);
        }
    }

    [Fact]
    public void WorkerHost_ShutdownAll_DoesNotThrowWhenIdle()
    {
        SamRuntime.ShutdownWorkers();
        Assert.Equal(0, SamWorkerHost.ActiveCount);
    }
}
