using System.Diagnostics;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Tooling;

namespace VzAiStudio.Core.DefectSynth;

/// <summary>影像修補介面。正式環境走 Python＋LoRA；測試與無模型時可 mock。</summary>
public interface IDefectSynthInpainter
{
    RgbImageBuffer Inpaint(RgbImageBuffer image, byte[] mask, DefectSynthKind kind, int seed, string? prompt = null);
}

/// <summary>
/// 可重現的 mock 修補：在遮罩內畫出牙傷暗紋或深褐色紅鏽，不呼叫 GPU。
/// 僅供單元測試與冒煙，不能取代 LoRA 微調後的正式生成。
/// </summary>
public sealed class DefectSynthMockInpainter : IDefectSynthInpainter
{
    public RgbImageBuffer Inpaint(RgbImageBuffer image, byte[] mask, DefectSynthKind kind, int seed, string? prompt = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(mask);
        _ = prompt;
        var rgb = (byte[])image.Rgb.Clone();
        var rng = new Random(seed);
        int w = image.Width, h = image.Height;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                if (i >= mask.Length || mask[i] == 0)
                    continue;
                int p = i * 3;
                if (kind == DefectSynthKind.Rust)
                {
                    // 深褐色中間層，符合紅鏽標註慣例。
                    rgb[p] = (byte)Math.Clamp(92 + rng.Next(-8, 9), 70, 120);
                    rgb[p + 1] = (byte)Math.Clamp(48 + rng.Next(-6, 7), 30, 70);
                    rgb[p + 2] = (byte)Math.Clamp(22 + rng.Next(-4, 5), 10, 40);
                }
                else
                {
                    int dark = Math.Clamp(image.Rgb[p] - 55 - rng.Next(0, 20), 8, 180);
                    rgb[p] = (byte)dark;
                    rgb[p + 1] = (byte)dark;
                    rgb[p + 2] = (byte)dark;
                }
            }
        }

        return new RgbImageBuffer(w, h, rgb, image.IsGrayscale);
    }
}

/// <summary>呼叫 repo 外 venv 的推論腳本。找不到模型時應改走 mock 或明確失敗。</summary>
public sealed class DefectSynthPythonInpainter : IDefectSynthInpainter
{
    private readonly string _externalRoot;
    private readonly string _scriptPath;
    private readonly bool _requireLora;

    public DefectSynthPythonInpainter(string? externalRoot = null, string? scriptPath = null, bool requireLora = true)
    {
        _externalRoot = DefectSynthPaths.ResolveExternalRoot(externalRoot);
        _scriptPath = scriptPath ?? FindInferScript();
        _requireLora = requireLora;
    }

    public RgbImageBuffer Inpaint(RgbImageBuffer image, byte[] mask, DefectSynthKind kind, int seed, string? prompt = null)
    {
        var python = DefectSynthPaths.VenvPython(_externalRoot);
        if (!File.Exists(python))
            throw new InvalidOperationException($"找不到缺陷圖生成 Python：{python}。請先執行 tools\\defect_synth\\setup_venv.ps1。");
        if (!File.Exists(_scriptPath))
            throw new InvalidOperationException($"找不到推論腳本：{_scriptPath}");

        var work = Path.Combine(Path.GetTempPath(), "VzAiStudioDefectSynth", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var imagePath = Path.Combine(work, "ok.bmp");
            var maskPath = Path.Combine(work, "mask.png");
            var outPath = Path.Combine(work, "out.bmp");
            WriteImage(imagePath, image);
            WriteMask(maskPath, image.Width, image.Height, mask);

            var kindName = kind == DefectSynthKind.Rust ? "rust" : "thread";
            var lora = DefectSynthPaths.LoraDir(_externalRoot, kindName);
            var args =
                $"\"{_scriptPath}\" --image \"{imagePath}\" --mask \"{maskPath}\" --output \"{outPath}\" " +
                $"--kind {kindName} --seed {seed} --root \"{_externalRoot}\"";
            if (_requireLora)
                args += " --require-lora";
            if (Directory.Exists(lora))
                args += $" --lora \"{lora}\"";
            if (string.Equals(Environment.GetEnvironmentVariable("VZ_DEFECT_SYNTH_CPU"), "1", StringComparison.Ordinal))
                args += " --cpu";
            var resolution = Environment.GetEnvironmentVariable("VZ_DEFECT_SYNTH_RESOLUTION");
            if (int.TryParse(resolution, out var res) && res >= 64)
                args += $" --resolution {res}";
            var steps = Environment.GetEnvironmentVariable("VZ_DEFECT_SYNTH_STEPS");
            if (int.TryParse(steps, out var stepCount) && stepCount > 0)
                args += $" --steps {stepCount}";
            if (!string.IsNullOrWhiteSpace(prompt))
                args += " --prompt \"" + prompt.Replace("\"", "'") + "\"";

            var psi = new ProcessStartInfo
            {
                FileName = python,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.Environment["VZ_DEFECT_SYNTH_ROOT"] = _externalRoot;
            psi.Environment["HF_HOME"] = DefectSynthPaths.HuggingFaceCacheDir(_externalRoot);
            psi.Environment["PYTHONUTF8"] = "1";

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("無法啟動缺陷圖生成 Python。");
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(10 * 60 * 1000);
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* 逾時後盡力結束 */ }
                throw new InvalidOperationException("缺陷圖生成逾時。");
            }

            if (proc.ExitCode != 0 || !File.Exists(outPath))
                throw new InvalidOperationException("缺陷圖生成失敗：" + (string.IsNullOrWhiteSpace(stderr) ? stdout : stderr));

            var decoded = StudioImageCodec.DecodeFile(outPath);
            if (decoded.Width != image.Width || decoded.Height != image.Height)
                throw new InvalidOperationException("生成圖尺寸與原圖不一致。");
            return decoded.Buffer;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { /* 暫存清理失敗可忽略 */ }
        }
    }

    public static string FindInferScript()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "defect_synth", "infer_inpaint.py"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tools", "defect_synth", "infer_inpaint.py")),
            Path.Combine(Directory.GetCurrentDirectory(), "tools", "defect_synth", "infer_inpaint.py")
        };
        foreach (var c in candidates)
        {
            if (File.Exists(c))
                return c;
        }

        return candidates[^1];
    }

    internal static void WriteImage(string path, RgbImageBuffer image)
    {
        if (image.IsGrayscale)
            GrayBmpCodec.Write(path, image.Width, image.Height, image.ToGrayscaleBytes());
        else
            VisionBmpCodec.Write(path, image);
    }

    internal static void WriteMask(string path, int width, int height, byte[] mask)
    {
        var gray = new byte[width * height];
        for (int i = 0; i < gray.Length; i++)
            gray[i] = mask[i] == 0 ? (byte)0 : (byte)255;
        GrayPngCodec.Write(path, width, height, gray);
    }
}

/// <summary>啟動 LoRA 訓練腳本。正式訓練須由使用者在 2080 Ti 上自行確認後執行。</summary>
public static class DefectSynthTrainer
{
    public static string BuildTrainCommand(string datasetDir, string kind, string? externalRoot = null, int steps = 1000)
    {
        var root = DefectSynthPaths.ResolveExternalRoot(externalRoot);
        var python = DefectSynthPaths.VenvPython(root);
        var script = FindTrainScript();
        return $"\"{python}\" \"{script}\" --dataset \"{datasetDir}\" --kind {kind} --root \"{root}\" --steps {steps} --fp16";
    }

    public static int RunTrain(string datasetDir, string kind, string? externalRoot = null, int steps = 1000, bool smoke = false)
    {
        var root = DefectSynthPaths.ResolveExternalRoot(externalRoot);
        var python = smoke ? FindSystemPython() : DefectSynthPaths.VenvPython(root);
        var script = FindTrainScript();
        if (!File.Exists(python) && !smoke)
            throw new InvalidOperationException($"找不到訓練用 Python：{python}");

        var args = $"\"{script}\" --dataset \"{datasetDir}\" --kind {kind} --root \"{root}\" --steps {steps} --fp16";
        if (smoke)
            args += " --smoke --mock";

        var psi = new ProcessStartInfo
        {
            FileName = python,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("無法啟動 LoRA 訓練腳本。");
        proc.WaitForExit(smoke ? 60_000 : 12 * 60 * 60 * 1000);
        return proc.HasExited ? proc.ExitCode : -1;
    }

    public static string FindTrainScript()
    {
        var candidates = new[]
        {
            Path.Combine(Directory.GetCurrentDirectory(), "tools", "defect_synth", "train_lora.py"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tools", "defect_synth", "train_lora.py"))
        };
        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    private static string FindSystemPython()
    {
        var venv = DefectSynthPaths.VenvPython();
        if (File.Exists(venv))
            return venv;
        return "python";
    }
}
