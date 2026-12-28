using System.Diagnostics;
using System.Text;
using System.Text.Json;
using VzAiStudio.SdkSample;

namespace VzAiStudio.Tests;

/// <summary>確認 SdkSample 加上 --json 時，標準輸出只有一份合法 JSON。</summary>
public class SdkSampleJsonOutputTests
{
    [Fact]
    public void StatusWriter_JsonMode_GoesToStandardError()
    {
        // --json：人類可讀狀態改走標準錯誤；沒有 --json：維持標準輸出。
        Assert.Same(Console.Error, SdkSampleConsole.StatusWriter(true));
        Assert.Same(Console.Out, SdkSampleConsole.StatusWriter(false));
    }

    [Theory]
    [InlineData("--probe")]
    [InlineData("--json")]
    public void ProbeJson_ProbeOnly_StaysOnStandardOutput(string flag)
    {
        var parsed = SdkSampleArgs.Parse([flag, "--json"]);
        Assert.False(SdkSampleConsole.WillWriteInferenceJson(parsed));
        Assert.Same(Console.Out, SdkSampleConsole.ProbeJsonWriter(parsed));
    }

    [Theory]
    [InlineData("--synthetic")]
    [InlineData("--project")]
    [InlineData("--package")]
    public void ProbeJson_WhenInferenceFollows_GoesToStandardError(string source)
    {
        string[] args = source == "--synthetic"
            ? ["--probe", "--synthetic", "--json"]
            : ["--probe", source, "某個資料夾", "--json"];
        var parsed = SdkSampleArgs.Parse(args);
        Assert.True(SdkSampleConsole.WillWriteInferenceJson(parsed));
        Assert.Same(Console.Error, SdkSampleConsole.ProbeJsonWriter(parsed));
    }

    [Fact]
    public async Task SyntheticJson_StandardOutput_IsStrictlyOneJsonDocument()
    {
        var exe = ResolveSdkSamplePath();
        Assert.True(File.Exists(exe), "找不到範例程式：" + exe);

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            CreateNoWindow = true
        };
        // 強制 CPU，確保沒有 CUDA 的電腦也能跑。
        foreach (var a in new[] { "--synthetic", "--device", "cpu", "--max-gpu", "0", "--json" })
            psi.ArgumentList.Add(a);

        using var process = Process.Start(psi)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(120_000), "範例程式逾時未結束。");
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        Assert.True(process.ExitCode == 0, $"結束碼 {process.ExitCode}；stderr：{stderr}");

        // 標準輸出去掉前後空白後必須以 '{' 開頭、以 '}' 結尾，且整份都能被嚴格解析。
        var trimmed = stdout.Trim();
        Assert.StartsWith("{", trimmed);
        Assert.EndsWith("}", trimmed);
        using var doc = JsonDocument.Parse(stdout);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("CPU", doc.RootElement.GetProperty("resolvedDevice").GetString());

        // 狀態說明（含 ASCII 片段 FromFile）應改出現在標準錯誤，而不是消失。用 ASCII 片段判斷，避免測試主機的主控台編碼把中文轉成問號而誤判。
        Assert.Contains("FromFile", stderr);
        Assert.DoesNotContain("FromFile", stdout);
    }

    [Fact]
    public async Task SyntheticWithoutJson_HumanStatus_StaysOnStandardOutput()
    {
        var exe = ResolveSdkSamplePath();
        Assert.True(File.Exists(exe), "找不到範例程式：" + exe);

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            CreateNoWindow = true
        };
        foreach (var a in new[] { "--synthetic", "--device", "cpu", "--max-gpu", "0" })
            psi.ArgumentList.Add(a);

        using var process = Process.Start(psi)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(120_000), "範例程式逾時未結束。");
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        Assert.True(process.ExitCode == 0, $"結束碼 {process.ExitCode}；stderr：{stderr}");
        // 沒有 --json 時，人類可讀輸出維持在標準輸出。
        Assert.Contains("FromFile", stdout);
        Assert.DoesNotContain("FromFile", stderr);
    }

    /// <summary>Windows 使用 .exe，Linux 使用無副檔名的執行檔。</summary>
    private static string ResolveSdkSamplePath()
    {
        var dir = AppContext.BaseDirectory;
        var windows = Path.Combine(dir, "VzAiStudio.SdkSample.exe");
        if (File.Exists(windows))
            return windows;
        return Path.Combine(dir, "VzAiStudio.SdkSample");
    }
}
