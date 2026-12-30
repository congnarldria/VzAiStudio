using System.Diagnostics;
using System.IO.Pipes;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Segmentation.Sam;
using VzAiStudio.Core.Training;
using VzAiStudio.Sam;
using VzAiStudio.Sam.Worker;

namespace VzAiStudio.SamWorker;

/// <summary>
/// SAM 獨立 worker 進入點。
/// 只載入 ONNX Runtime 與 sam-cuda 的 CUDA 12.8 DLL，完全不載入 LibTorch。
/// 以具名管道常駐處理多次請求，避免每次重新載入模型。
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        string pipeName = "";
        int parentPid = 0;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--pipe" && i + 1 < args.Length)
                pipeName = args[++i];
            else if (args[i] == "--parent-pid" && i + 1 < args.Length)
                int.TryParse(args[++i], out parentPid);
        }

        if (string.IsNullOrWhiteSpace(pipeName))
        {
            Console.Error.WriteLine("用法：VzAiStudio.SamWorker --pipe <名稱> [--parent-pid <pid>]");
            return 2;
        }

        if (parentPid > 0)
            WatchParent(parentPid);

        try
        {
            using var server = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.None);
            server.WaitForConnection();
            return RunLoop(server);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("SAM worker 失敗：" + ex.Message);
            return 1;
        }
    }

    /// <summary>主行程結束時 worker 必須跟著結束，避免留下孤兒行程。</summary>
    private static void WatchParent(int parentPid)
    {
        var thread = new Thread(() =>
        {
            try
            {
                using var parent = Process.GetProcessById(parentPid);
                parent.WaitForExit();
            }
            catch
            {
                // 父行程已不存在時直接結束。
            }

            Environment.Exit(0);
        })
        {
            IsBackground = true,
            Name = "SamWorkerParentWatch"
        };
        thread.Start();
    }

    private static int RunLoop(Stream stream)
    {
        SamEngine? engine = null;
        bool usedCuda = false;
        string deviceStatus = "尚未載入 SAM。";
        try
        {
            while (true)
            {
                SamWorkerFrame frame;
                try
                {
                    frame = SamWorkerProtocol.ReadFrame(stream);
                }
                catch (EndOfStreamException)
                {
                    return 0;
                }

                switch (frame.Type)
                {
                    case SamWorkerMessageType.InitRequest:
                        HandleInit(stream, frame, ref engine, ref usedCuda, ref deviceStatus);
                        break;
                    case SamWorkerMessageType.PredictRequest:
                        HandlePredict(stream, frame, engine, deviceStatus);
                        break;
                    case SamWorkerMessageType.StatusRequest:
                        HandleStatus(stream, frame, engine, usedCuda, deviceStatus);
                        break;
                    case SamWorkerMessageType.ShutdownRequest:
                        SamWorkerProtocol.WriteFrame(stream, new SamWorkerFrame
                        {
                            Type = SamWorkerMessageType.ShutdownResponse,
                            RequestId = frame.RequestId,
                            Payload = []
                        });
                        return 0;
                    default:
                        WriteError(stream, frame.RequestId, "不支援的 SAM worker 訊息種類。");
                        break;
                }
            }
        }
        finally
        {
            engine?.Dispose();
        }
    }

    private static void HandleInit(
        Stream stream,
        SamWorkerFrame frame,
        ref SamEngine? engine,
        ref bool usedCuda,
        ref string deviceStatus)
    {
        try
        {
            var request = SamWorkerProtocol.DecodeInitRequest(frame.Payload);
            if (!string.IsNullOrWhiteSpace(request.ModelsDirectory))
                Environment.SetEnvironmentVariable(SamWeightLocator.EnvVarName, request.ModelsDirectory);

            var status = SamWeightLocator.Probe(request.ModelsDirectory);
            if (!status.Ready)
                throw new SamException(status.Reason);

            var mode = request.DeviceMode switch
            {
                1 => ComputeDeviceMode.Cuda,
                2 => ComputeDeviceMode.Cpu,
                _ => ComputeDeviceMode.Auto
            };

            engine?.Dispose();
            var backend = OnnxSamBackend.CreateForWorker(status, mode, request.CpuThreads, request.GpuIndex);
            engine = new SamEngine(backend);
            usedCuda = backend.UsedCuda;
            deviceStatus = backend.UsedCuda
                ? "SAM worker 使用 CUDA GPU（encoder CUDA，decoder CPU FP32）。"
                : backend.DeviceStatus;

            // worker 絕不可載入 LibTorch。若誤載入就視為失敗。
            var loaded = SamCudaRuntimeProbe.ListLoadedNativeModules();
            if (loaded.Any(IsLibTorchModule))
                throw new SamException("SAM worker 誤載入 LibTorch，已拒絕繼續。");

            SamWorkerProtocol.WriteFrame(stream, new SamWorkerFrame
            {
                Type = SamWorkerMessageType.InitResponse,
                RequestId = frame.RequestId,
                Payload = SamWorkerProtocol.EncodeInitResponse(new SamWorkerInitResponse
                {
                    Ok = true,
                    UsedCuda = usedCuda,
                    DeviceStatus = deviceStatus,
                    LoadedDlls = loaded
                })
            });
        }
        catch (Exception ex)
        {
            deviceStatus = ex.Message;
            SamWorkerProtocol.WriteFrame(stream, new SamWorkerFrame
            {
                Type = SamWorkerMessageType.InitResponse,
                RequestId = frame.RequestId,
                Payload = SamWorkerProtocol.EncodeInitResponse(new SamWorkerInitResponse
                {
                    Ok = false,
                    UsedCuda = false,
                    DeviceStatus = deviceStatus,
                    Error = ex.Message,
                    LoadedDlls = SamCudaRuntimeProbe.ListLoadedNativeModules()
                })
            });
        }
    }

    private static void HandlePredict(Stream stream, SamWorkerFrame frame, SamEngine? engine, string deviceStatus)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            if (engine is null)
                throw new SamException("SAM worker 尚未初始化。");

            var request = SamWorkerProtocol.DecodePredictRequest(frame.Payload);
            if (request.Width <= 0 || request.Height <= 0)
                throw new SamException("SAM worker 收到的影像尺寸不合法。");
            if (request.Rgb.Length < request.Width * request.Height * 3)
                throw new SamException("SAM worker 收到的 RGB 緩衝長度不足。");

            var image = new RgbImageBuffer(request.Width, request.Height, request.Rgb);
            var prompts = new SamPromptSnapshot(request.Points, request.Box);
            var embedding = engine.GetEmbedding(image);
            var prediction = engine.Predict(embedding, prompts);
            var mask = prediction.ToMask();
            SamWorkerProtocol.WriteFrame(stream, new SamWorkerFrame
            {
                Type = SamWorkerMessageType.PredictResponse,
                RequestId = frame.RequestId,
                Payload = SamWorkerProtocol.EncodePredictResponse(new SamWorkerPredictResponse
                {
                    Ok = true,
                    Width = request.Width,
                    Height = request.Height,
                    Mask = mask,
                    Score = prediction.Candidates[0].Score,
                    EncodeMilliseconds = embedding.EncodeMilliseconds,
                    DecodeMilliseconds = prediction.DecodeMilliseconds,
                    TotalMilliseconds = watch.Elapsed.TotalMilliseconds
                })
            });
            _ = deviceStatus;
        }
        catch (Exception ex)
        {
            SamWorkerProtocol.WriteFrame(stream, new SamWorkerFrame
            {
                Type = SamWorkerMessageType.PredictResponse,
                RequestId = frame.RequestId,
                Payload = SamWorkerProtocol.EncodePredictResponse(new SamWorkerPredictResponse
                {
                    Ok = false,
                    Error = ex.Message,
                    TotalMilliseconds = watch.Elapsed.TotalMilliseconds
                })
            });
        }
    }

    private static void HandleStatus(
        Stream stream,
        SamWorkerFrame frame,
        SamEngine? engine,
        bool usedCuda,
        string deviceStatus)
    {
        SamWorkerProtocol.WriteFrame(stream, new SamWorkerFrame
        {
            Type = SamWorkerMessageType.StatusResponse,
            RequestId = frame.RequestId,
            Payload = SamWorkerProtocol.EncodeStatusResponse(new SamWorkerStatusResponse
            {
                Ok = engine is not null,
                UsedCuda = usedCuda,
                DeviceStatus = deviceStatus,
                LoadedDlls = SamCudaRuntimeProbe.ListLoadedNativeModules(),
                Error = engine is null ? "SAM worker 尚未初始化。" : ""
            })
        });
    }

    private static void WriteError(Stream stream, uint requestId, string error)
    {
        SamWorkerProtocol.WriteFrame(stream, new SamWorkerFrame
        {
            Type = SamWorkerMessageType.ErrorResponse,
            RequestId = requestId,
            Payload = SamWorkerProtocol.EncodeError(error)
        });
    }

    private static bool IsLibTorchModule(string path)
    {
        string name = Path.GetFileName(path);
        return name.Equals("torch_cuda.dll", StringComparison.OrdinalIgnoreCase)
               || name.Equals("c10_cuda.dll", StringComparison.OrdinalIgnoreCase)
               || name.Equals("torch_cpu.dll", StringComparison.OrdinalIgnoreCase)
               || name.Equals("c10.dll", StringComparison.OrdinalIgnoreCase);
    }
}
