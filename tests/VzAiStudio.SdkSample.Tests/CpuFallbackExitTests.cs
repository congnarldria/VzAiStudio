using System.Diagnostics;
using System.Text;
using VzAiStudio.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace VzAiStudio.SdkSample.Tests;

/// <summary>
/// CUDA 不可用時，Auto 必須回退 CPU，且重複載入、推論、Dispose、結束行程都要以結束碼 0 離開。
/// 雲端沒有 NVIDIA 驅動；實機則靠 CUDA_VISIBLE_DEVICES=-1 模擬沒有可用 GPU。
/// </summary>
public sealed class CpuFallbackExitTests(ITestOutputHelper log)
{
    [Fact]
    public void Session_AutoFallback_LoadInferDispose_Repeated()
    {
        SyntheticSampleFlow.RequireNative();
        string? previous = Environment.GetEnvironmentVariable("CUDA_VISIBLE_DEVICES");
        try
        {
            Environment.SetEnvironmentVariable("CUDA_VISIBLE_DEVICES", "-1");
            using var flow = SyntheticSampleFlow.Create(color: true);
            flow.WriteImage("a.bmp", 320, 240, 2);
            flow.Export();
            var image = LoadTight(Path.Combine(flow.ImageDir, "a.bmp"));

            for (int i = 0; i < 8; i++)
            {
                using var session = VzModelSession.Open(flow.ModelPath, new VzModelOpenOptions
                {
                    DeviceMode = VzDeviceMode.Auto,
                    EnableWarmup = false,
                    CpuIntraThreads = 1
                });
                Assert.Equal(VzDeviceMode.Cpu, session.ResolvedDevice);
                Assert.Contains("CPU", session.DeviceStatusMessage);
                Assert.Contains("FP32", session.DeviceStatusMessage);
                Assert.False(session.UsedFp16);
                session.Warmup(3);
                var result = session.Run(image, new VzRunOptions { KeepRawNativeJson = false });
                Assert.Equal(VzDeviceMode.Cpu, result.ResolvedDevice);
                session.Dispose();
                session.Dispose();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("CUDA_VISIBLE_DEVICES", previous);
        }
    }

    [Fact]
    public void RuntimeViewer_ProbeOnly_CudaHidden_ExitZero_Repeated()
    {
        SyntheticSampleFlow.RequireNative();
        string exe = SampleExe("VzAiStudio.RuntimeViewer", "net10.0-windows");
        Assert.True(File.Exists(exe), "找不到範例執行檔：" + exe);
        for (int i = 0; i < 12; i++)
        {
            // RuntimeViewer 沒有參數會開 WinForms 視窗，探測必須帶參數才會走 SampleHost。
            var (code, output) = RunExe(exe, hideCuda: true, "--device", "auto");
            log.WriteLine($"viewer probe #{i + 1} exit={code}");
            log.WriteLine(output);
            Assert.Equal(0, code);
            Assert.Contains("CUDA：不可用", output);
            Assert.DoesNotContain("-1073741819", output);
        }
    }

    [Fact]
    public void RuntimeConsole_ProbeOnly_CudaHidden_ExitZero_Repeated()
    {
        SyntheticSampleFlow.RequireNative();
        string exe = SampleExe("VzAiStudio.RuntimeConsole", "net472");
        Assert.True(File.Exists(exe), "找不到範例執行檔：" + exe);
        for (int i = 0; i < 12; i++)
        {
            var (code, output) = RunExe(exe, hideCuda: true, "--device", "auto");
            log.WriteLine($"console probe #{i + 1} exit={code}");
            Assert.Equal(0, code);
            Assert.Contains("CUDA：不可用", output);
        }
    }

    [Fact]
    public void RuntimeViewer_AutoInfer_CudaHidden_ExitZero_Repeated()
    {
        SyntheticSampleFlow.RequireNative();
        using var flow = SyntheticSampleFlow.Create(color: true);
        flow.WriteImage("c781.bmp", 781, 240, 3);
        flow.WriteImage("c782.bmp", 782, 200, 4);
        flow.Export();

        string exe = SampleExe("VzAiStudio.RuntimeViewer", "net10.0-windows");
        Assert.True(File.Exists(exe), "找不到範例執行檔：" + exe);

        for (int i = 0; i < 6; i++)
        {
            string csv = Path.Combine(flow.Root, $"out-auto-{i}.csv");
            var (code, output) = RunExe(
                exe,
                hideCuda: true,
                "--model", flow.ModelPath,
                "--folder", flow.ImageDir,
                "--csv", csv,
                "--device", "auto",
                "--warmup", "4");
            log.WriteLine($"viewer auto #{i + 1} exit={code}");
            log.WriteLine(output);
            Assert.Equal(0, code);
            Assert.Contains("自動回退至 CPU（FP32）", output);
            Assert.True(File.Exists(csv));
            Assert.True(File.ReadAllLines(csv).Length >= 3);
        }
    }

    [Fact]
    public void RuntimeSamples_CpuAndCudaModes_CudaHidden_DoNotCrash()
    {
        SyntheticSampleFlow.RequireNative();
        using var flow = SyntheticSampleFlow.Create(color: false);
        flow.WriteImage("g.bmp", 320, 240, 1);
        flow.Export();

        foreach (var (project, tfm) in new[]
                 {
                     ("VzAiStudio.RuntimeViewer", "net10.0-windows"),
                     ("VzAiStudio.RuntimeConsole", "net472")
                 })
        {
            string exe = SampleExe(project, tfm);
            string csvCpu = Path.Combine(flow.Root, project + "-cpu.csv");
            var cpu = RunExe(exe, hideCuda: true, "--model", flow.ModelPath, "--folder", flow.ImageDir, "--csv", csvCpu, "--device", "cpu", "--warmup", "3");
            log.WriteLine(cpu.Output);
            Assert.Equal(0, cpu.ExitCode);
            Assert.Contains("強制使用 CPU（FP32）", cpu.Output);

            string csvCuda = Path.Combine(flow.Root, project + "-cuda.csv");
            var cuda = RunExe(exe, hideCuda: true, "--model", flow.ModelPath, "--folder", flow.ImageDir, "--csv", csvCuda, "--device", "cuda", "--warmup", "3");
            log.WriteLine(cuda.Output);
            Assert.NotEqual(unchecked((int)0xC0000005), cuda.ExitCode);
            Assert.NotEqual(-1073741819, cuda.ExitCode);
            Assert.NotEqual(0, cuda.ExitCode);
            Assert.Contains("CUDA", cuda.Output);
        }
    }

    private static VzCameraImage LoadTight(string path)
    {
        using var bmp = new System.Drawing.Bitmap(path);
        var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        try
        {
            int stride = Math.Abs(data.Stride);
            var buf = new byte[stride * bmp.Height];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, buf, 0, buf.Length);
            for (int y = 0; y < bmp.Height; y++)
                for (int x = 0, i = y * stride; x < bmp.Width; x++, i += 3)
                    (buf[i], buf[i + 2]) = (buf[i + 2], buf[i]);
            return new VzCameraImage(bmp.Width, bmp.Height, 3, buf, stride);
        }
        finally { bmp.UnlockBits(data); }
    }

    private static string SampleExe(string project, string tfm)
    {
        string repo = FindRepoRoot();
        string config = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        return Path.Combine(repo, "samples", project, "bin", config, tfm, project + ".exe");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VzAiStudio.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到方案根目錄。");
    }

    private static (int ExitCode, string Output) RunExe(string exe, bool hideCuda, params string[] args)
    {
        var start = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(exe)!
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        if (hideCuda)
            start.Environment["CUDA_VISIBLE_DEVICES"] = "-1";
        string? torch = Environment.GetEnvironmentVariable("VZ_LIBTORCH_DIR");
        if (!string.IsNullOrWhiteSpace(torch))
            start.Environment["VZ_LIBTORCH_DIR"] = torch;
        using var p = Process.Start(start)!;
        var err = p.StandardError.ReadToEndAsync();
        string text = p.StandardOutput.ReadToEnd();
        if (!p.WaitForExit(10 * 60 * 1000))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("範例行程逾時：" + exe);
        }
        return (p.ExitCode, text + err.Result);
    }
}
