using VzAiStudio.Sdk;
using VzAiStudio.SdkSample;

var parsed = SdkSampleArgs.Parse(args);
if (!string.IsNullOrWhiteSpace(parsed.Error))
{
    Console.Error.WriteLine(parsed.Error);
    return 2;
}

var options = new VzInferenceOptions
{
    DeviceMode = parsed.Device switch
    {
        "cuda" => VzDeviceMode.Cuda,
        "cpu" => VzDeviceMode.Cpu,
        _ => VzDeviceMode.Auto
    },
    MaxGpuCount = parsed.MaxGpu,
    CpuThreads = 0,
    StrictVerifyWeights = true
};

using var runner = new VzInferenceRunner(options);

if (parsed.Probe || (!parsed.Synthetic && string.IsNullOrWhiteSpace(parsed.Project) && string.IsNullOrWhiteSpace(parsed.Package)))
{
    var hw = runner.ProbeHardware();
    if (parsed.Json)
    {
        // --json 且後面還會輸出推理結果時，探測 JSON 改寫到標準錯誤，讓標準輸出只剩一份 JSON。
        SdkSampleConsole.ProbeJsonWriter(parsed).WriteLine(System.Text.Json.JsonSerializer.Serialize(hw, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }
    else
    {
        Console.WriteLine("=== VzAiStudio 硬體探測 ===");
        Console.WriteLine($"原生 DLL：{(hw.NativeDllLoaded ? "已載入" : "未載入")}");
        Console.WriteLine($"LibTorch：{(hw.LibTorchLinked ? "已連結 " + hw.TorchVersion : "未連結")}");
        Console.WriteLine($"CUDA：{(hw.CudaAvailable ? "可用" : "不可用")}；nvcuda／libcuda：{(hw.NvCudaPresent ? "存在" : "不存在")}");
        Console.WriteLine($"GPU：{(string.IsNullOrWhiteSpace(hw.GpuName) ? "（無）" : hw.GpuName)} × {hw.GpuCount}");
        Console.WriteLine($"預設裝置：{hw.DefaultDevice}；CPU 執行緒：{hw.CpuThreads}");
        Console.WriteLine(hw.Message);
        Console.WriteLine(VzInferenceRunner.CompatibilityHonesty);
    }

    if (parsed.Probe && !parsed.Synthetic && string.IsNullOrWhiteSpace(parsed.Project) && string.IsNullOrWhiteSpace(parsed.Package))
        return 0;
}

try
{
    string? tempRoot = null;
    if (parsed.Synthetic)
    {
        tempRoot = Path.Combine(Path.GetTempPath(), "VzAiStudioSdkSample", Guid.NewGuid().ToString("N"));
        var project = VzSyntheticDemo.CreateProject(tempRoot, "合成示範");
        runner.LoadProject(project);
        SdkSampleConsole.WriteStatus(parsed.Json, "已建立合成示範專案：" + project);
    }
    else if (!string.IsNullOrWhiteSpace(parsed.Package))
    {
        runner.LoadModelPackage(parsed.Package);
        SdkSampleConsole.WriteStatus(parsed.Json, "已載入模型封裝：" + parsed.Package);
    }
    else if (!string.IsNullOrWhiteSpace(parsed.Project))
    {
        runner.LoadProject(parsed.Project);
        SdkSampleConsole.WriteStatus(parsed.Json, "已載入專案：" + parsed.Project);
    }
    else
    {
        Console.Error.WriteLine("請指定 --project、--package 或 --synthetic。");
        return 2;
    }

    VzImageInput image;
    if (!string.IsNullOrWhiteSpace(parsed.Image))
    {
        image = VzImageInput.FromFile(parsed.Image);
        SdkSampleConsole.WriteStatus(parsed.Json, $"已用 FromFile 載入影像：{parsed.Image}（{image.Width}×{image.Height}，通道 {image.Channels}）");
        if (parsed.Raw)
        {
            var raw = image.Channels == 1
                ? VzImageInput.FromRawPixels(ToGray(image), image.Width, image.Height, 1)
                : VzImageInput.FromRawPixels(image.Rgb, image.Width, image.Height, 3);
            SdkSampleConsole.WriteStatus(parsed.Json, "已再用 FromRawPixels 建立同一張圖的原始緩衝區輸入。");
            image = raw;
        }
    }
    else if (parsed.Synthetic)
    {
        var bmp = Path.Combine(tempRoot!, "合成測試圖.bmp");
        VzSyntheticDemo.WriteNgBitmap(bmp);
        var fromFile = VzImageInput.FromFile(bmp);
        SdkSampleConsole.WriteStatus(parsed.Json, $"合成圖 FromFile：{bmp}（{fromFile.Width}×{fromFile.Height}）");
        image = parsed.Raw
            ? VzImageInput.FromRawPixels(fromFile.Rgb, fromFile.Width, fromFile.Height, 3)
            : fromFile;
        if (parsed.Raw)
            SdkSampleConsole.WriteStatus(parsed.Json, "合成圖已改走 FromRawPixels。");
        else
        {
            var rawDemo = VzImageInput.FromRawPixels(fromFile.Rgb, fromFile.Width, fromFile.Height, 3);
            SdkSampleConsole.WriteStatus(parsed.Json, $"同時示範 FromRawPixels：{rawDemo.Width}×{rawDemo.Height}，通道 {rawDemo.Channels}");
        }
    }
    else
    {
        Console.Error.WriteLine("請指定 --image 或 --synthetic。");
        return 2;
    }

    var result = runner.Infer(image);
    if (parsed.Json)
    {
        Console.WriteLine(result.ToJson(true));
    }
    else
    {
        Console.WriteLine("=== 推理結果 ===");
        Console.WriteLine($"成功：{result.Ok}");
        if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            Console.WriteLine("錯誤：" + result.ErrorMessage);
        Console.WriteLine($"要求裝置：{result.RequestedDevice}；實際裝置：{result.ResolvedDevice}；FP16：{result.UsedFp16}");
        Console.WriteLine("裝置說明：" + result.DeviceMessage);
        Console.WriteLine($"綜合判定：{result.Judgment.Verdict}；原因：{result.Judgment.Reason}");
        Console.WriteLine($"耗時：{result.TotalElapsedMs:0.00} ms");
        foreach (var node in result.Nodes)
            Console.WriteLine($"- {node.NodeName} [{node.ToolType}] {node.Status} {node.ElapsedMs:0.00} ms {node.NodeJudgment} {node.ErrorOrNote}");
    }

    return result.Ok ? 0 : 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine("範例執行失敗：" + ex.Message);
    return 1;
}

static byte[] ToGray(VzImageInput image)
{
    var gray = new byte[image.Width * image.Height];
    for (int i = 0; i < gray.Length; i++)
    {
        int p = i * 3;
        gray[i] = (byte)((image.Rgb[p] * 77 + image.Rgb[p + 1] * 150 + image.Rgb[p + 2] * 29) >> 8);
    }

    return gray;
}
