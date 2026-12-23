namespace VzAiStudio.SdkSample;

/// <summary>範例程式命令列參數。</summary>
public sealed class SdkSampleArgs
{
    /// <summary>是否只探測硬體。</summary>
    public bool Probe { get; set; }

    /// <summary>專案資料夾。</summary>
    public string? Project { get; set; }

    /// <summary>模型封裝資料夾。</summary>
    public string? Package { get; set; }

    /// <summary>影像路徑。</summary>
    public string? Image { get; set; }

    /// <summary>是否產生合成測試圖並跑端到端示範。</summary>
    public bool Synthetic { get; set; }

    /// <summary>裝置：auto／cuda／cpu。</summary>
    public string Device { get; set; } = "auto";

    /// <summary>最大 GPU 數。0 強制 CPU。</summary>
    public int MaxGpu { get; set; } = 1;

    /// <summary>是否輸出 JSON。</summary>
    public bool Json { get; set; }

    /// <summary>是否改用 FromRawPixels 示範。</summary>
    public bool Raw { get; set; }

    /// <summary>解析錯誤。</summary>
    public string? Error { get; set; }

    /// <summary>解析命令列。</summary>
    public static SdkSampleArgs Parse(string[] args)
    {
        var parsed = new SdkSampleArgs();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "--probe":
                    parsed.Probe = true;
                    break;
                case "--synthetic":
                    parsed.Synthetic = true;
                    break;
                case "--json":
                    parsed.Json = true;
                    break;
                case "--raw":
                    parsed.Raw = true;
                    break;
                case "--project":
                    parsed.Project = Next(args, ref i, "--project", parsed);
                    break;
                case "--package":
                    parsed.Package = Next(args, ref i, "--package", parsed);
                    break;
                case "--image":
                    parsed.Image = Next(args, ref i, "--image", parsed);
                    break;
                case "--device":
                    parsed.Device = (Next(args, ref i, "--device", parsed) ?? "auto").Trim().ToLowerInvariant();
                    if (parsed.Device is not ("auto" or "cuda" or "cpu"))
                        parsed.Error = " --device 只接受 auto、cuda 或 cpu。";
                    break;
                case "--max-gpu":
                    var raw = Next(args, ref i, "--max-gpu", parsed);
                    if (!int.TryParse(raw, out int gpu) || gpu < 0)
                        parsed.Error = "--max-gpu 必須是 0 或正整數。";
                    else
                        parsed.MaxGpu = gpu;
                    break;
                case "--help":
                case "-h":
                    parsed.Error = HelpText();
                    break;
                default:
                    parsed.Error = $"無法辨識的參數：{a}\n{HelpText()}";
                    break;
            }
        }

        return parsed;
    }

    /// <summary>說明文字。</summary>
    public static string HelpText() =>
        """
        VzAiStudio.SdkSample — C# 二次開發推理範例
        用法：
          --probe
          --project <資料夾> 或 --package <模型包資料夾>
          --image <圖檔路徑> 或 --synthetic
          --device auto|cuda|cpu
          --max-gpu 0|1
          --json
          --raw
        本範例僅支援 VzAiStudio 自有格式，與阿丘 .vfmodel／AIDIRunner.dll 不相容。
        """;

    private static string? Next(string[] args, ref int i, string name, SdkSampleArgs parsed)
    {
        if (i + 1 >= args.Length)
        {
            parsed.Error = $"{name} 需要一個值。";
            return null;
        }

        return args[++i];
    }
}
