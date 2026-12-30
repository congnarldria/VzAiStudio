using System.Diagnostics;
using System.Text;
using VzAiStudio.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace VzAiStudio.SdkSample.Tests;

public sealed class RuntimeSampleTests(ITestOutputHelper log)
{
    [Fact]
    public void Probe_WithoutNvCuda_DoesNotThrow()
    {
        var probe = VzNativeBridge.ProbeDevice();
        log.WriteLine(probe.Message);
        Assert.True(probe.DllLoaded || !string.IsNullOrWhiteSpace(probe.Message));
        if (!VzNativeBridge.IsNvCudaPresent())
            Assert.False(probe.CudaAvailable);
    }

    [Fact]
    public void CameraImage_GrayAndRgb_OddWidthStride()
    {
        const int grayW = 781, grayH = 8;
        int grayStride = (grayW + 3) & ~3;
        Assert.NotEqual(0, grayW % 4);
        var gray = new byte[grayStride * grayH];
        for (int y = 0; y < grayH; y++)
            for (int x = 0; x < grayW; x++)
                gray[y * grayStride + x] = (byte)(x + y);
        var g = new VzCameraImage(grayW, grayH, 1, gray, grayStride);
        Assert.True(g.HadRowPaddingStripped);
        Assert.Equal(grayW, g.Stride);
        Assert.Equal(grayW * grayH, g.Pixels.Length);
        Assert.Equal(5, g.Pixels[5]);

        const int rgbW = 782, rgbH = 6;
        int tight = rgbW * 3;
        int rgbStride = (tight + 3) & ~3;
        Assert.NotEqual(tight, rgbStride);
        var rgb = new byte[rgbStride * rgbH];
        for (int y = 0; y < rgbH; y++)
            for (int x = 0; x < rgbW; x++)
            {
                int i = y * rgbStride + x * 3;
                rgb[i] = 10; rgb[i + 1] = 20; rgb[i + 2] = 30;
            }
        var c = new VzCameraImage(rgbW, rgbH, 3, rgb, rgbStride);
        Assert.True(c.HadRowPaddingStripped);
        Assert.Equal(tight * rgbH, c.Pixels.Length);
        Assert.Equal(10, c.Pixels[0]);
        Assert.Equal(30, c.Pixels[2]);
    }

    [Fact]
    public void RuntimeConsole_Net472_SelfTest_Cpu_GrayAndColor()
    {
        SyntheticSampleFlow.RequireNative();
        RunChannel(color: false, SampleExe("VzAiStudio.RuntimeConsole", "net472"));
        RunChannel(color: true, SampleExe("VzAiStudio.RuntimeConsole", "net472"));
    }

    [Fact]
    public void RuntimeViewer_SelfTest_Cpu()
    {
        SyntheticSampleFlow.RequireNative();
        RunChannel(color: true, SampleExe("VzAiStudio.RuntimeViewer", "net10.0-windows"));
    }

    [Fact]
    public void Session_Dispose_ReleasesNativeCache_AndRejectsRun()
    {
        SyntheticSampleFlow.RequireNative();
        using var flow = SyntheticSampleFlow.Create(color: true);
        flow.WriteImage("odd.bmp", 781, 240, 2);
        flow.Export();

        int before;
        using (var session = VzModelSession.Open(flow.ModelPath, new VzModelOpenOptions { DeviceMode = VzDeviceMode.Cpu, EnableWarmup = false, CpuIntraThreads = 1 }))
        {
            session.Warmup(3);
            var image = LoadTight(Path.Combine(flow.ImageDir, "odd.bmp"), channels: 3);
            var result = session.Run(image, new VzRunOptions { KeepRawNativeJson = false });
            Assert.True(result.Instances.Count >= 1, "兩段流程應找出個體。");
            Assert.True(result.Defects.Count >= 1, "合成圖應找出缺陷。");
            Assert.NotEmpty(result.StageTimings);
            before = VzNativeBridge.SegModelCacheCount();
            Assert.True(before >= 1 || before < 0, "推論後分割快取應有模型，或舊 DLL 回傳 -1。");
        }

        int after = VzNativeBridge.SegModelCacheCount();
        if (before > 0)
            Assert.True(after < before, $"Dispose 後快取應下降：before={before} after={after}");

        using var disposed = VzModelSession.Open(flow.ModelPath, new VzModelOpenOptions { DeviceMode = VzDeviceMode.Cpu, EnableWarmup = false });
        disposed.Dispose();
        var ex = Assert.Throws<ObjectDisposedException>(() => disposed.Run(LoadTight(Path.Combine(flow.ImageDir, "odd.bmp"), 3)));
        Assert.Contains("已釋放", ex.Message);
    }

    [Fact]
    public void ForcedCuda_WithoutNvCuda_ReportsCudaUnavailable()
    {
        if (VzNativeBridge.IsNvCudaPresent())
            return;
        SyntheticSampleFlow.RequireNative();
        using var flow = SyntheticSampleFlow.Create(color: false);
        flow.WriteImage("g.bmp", 320, 240, 1);
        flow.Export();
        var ex = Assert.Throws<VzRuntimeException>(() =>
            VzModelSession.Open(flow.ModelPath, new VzModelOpenOptions { DeviceMode = VzDeviceMode.Cuda, EnableWarmup = false }));
        Assert.Equal(VzRuntimeErrorCode.CudaUnavailable, ex.Code);
        Assert.Contains("nvcuda.dll", ex.Message);
    }

    private void RunChannel(bool color, string exe)
    {
        Assert.True(File.Exists(exe), "找不到範例執行檔：" + exe);
        using var flow = SyntheticSampleFlow.Create(color);
        flow.WriteImage(color ? "c781.bmp" : "g781.bmp", 781, 240, 3);
        flow.WriteImage(color ? "c782.bmp" : "g782.bmp", 782, 200, 4);
        flow.Export();

        string csv = Path.Combine(flow.Root, "out.csv");
        var (code, output) = RunExe(exe, "--self-test", "--model", flow.ModelPath, "--folder", flow.ImageDir, "--csv", csv, "--device", "cpu", "--warmup", "4");
        log.WriteLine(output);
        Assert.Equal(0, code);
        Assert.Contains("SELFTEST ok", output);
        Assert.Contains("SELFTEST warmupRuns=", output);
        Assert.Contains("SELFTEST csv=2", output);
        Assert.True(File.Exists(csv));
        var lines = File.ReadAllLines(csv);
        Assert.True(lines.Length >= 3);
        if (!VzNativeBridge.IsNvCudaPresent())
            Assert.Contains("SELFTEST device=Cpu", output);
    }

    private static VzCameraImage LoadTight(string path, int channels)
    {
        if (channels == 1)
        {
            var img = VzAiStudio.Core.Imaging.GrayBmpCodec.Read(path);
            return new VzCameraImage(img.Width, img.Height, 1, img.Pixels);
        }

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

    private static (int ExitCode, string Output) RunExe(string exe, params string[] args)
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
        using var p = Process.Start(start)!;
        var err = p.StandardError.ReadToEndAsync();
        string text = p.StandardOutput.ReadToEnd();
        p.WaitForExit(10 * 60 * 1000);
        return (p.ExitCode, text + err.Result);
    }
}
