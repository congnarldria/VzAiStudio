using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Tooling;

/// <summary>
/// 第 12 階段腳本沙箱：複用第 11 階段 Roslyn 檢查、collectible AssemblyLoadContext 與逾時保護。
/// </summary>
public sealed class VisionToolScriptEngine
{
    public const int DefaultTimeoutMs = 2000;

    public VisionScriptResult RunBlobInfer(string source, RgbImageBuffer image, VisionScriptView view) =>
        Run(source, "Infer", [typeof(VisionScriptImage), typeof(VisionScriptView)],
            [ToScriptImage(image), view], expectRegions: true);

    public VisionScriptResult RunMeasurementJudge(string source, List<MeasurementItemResult> items)
    {
        var ctx = new MeasurementScriptContext { Items = items };
        return Run(source, "Judge", [typeof(MeasurementScriptContext)], [ctx], expectRegions: false);
    }

    public VisionScriptResult RunCustomTrain(string source, RgbImageBuffer image, Dictionary<string, string> state)
    {
        var ctx = new CustomRegionTrainContext { Image = ToScriptImage(image), State = state };
        var result = Run(source, "Train", [typeof(CustomRegionTrainContext)], [ctx], expectRegions: false, allowVoid: true);
        result.State = ctx.State;
        return result;
    }

    public VisionScriptResult RunCustomInfer(string source, RgbImageBuffer image, VisionScriptView view, Dictionary<string, string> state)
    {
        var ctx = new CustomRegionInferContext { Image = ToScriptImage(image), View = view, State = state };
        return Run(source, "Infer", [typeof(CustomRegionInferContext)], [ctx], expectRegions: true);
    }

    public static VisionScriptResult? Inspect(string source)
    {
        var blocked = JudgmentScriptEngine.InspectSandbox(source ?? "");
        if (blocked is null)
            return null;
        return new VisionScriptResult
        {
            Success = false,
            SandboxBlocked = true,
            Message = blocked.Message.Replace("C# 腳本沙箱攔截", "傳統視覺腳本沙箱攔截", StringComparison.Ordinal)
        };
    }

    public static VisionScriptImage ToScriptImage(RgbImageBuffer image) => new()
    {
        Width = image.Width,
        Height = image.Height,
        Gray = VisionGeometry.ToGray(image),
        Rgb = image.Rgb
    };

    private VisionScriptResult Run(
        string userSource,
        string methodName,
        Type[] parameterTypes,
        object[] args,
        bool expectRegions,
        bool allowVoid = false,
        int timeoutMs = DefaultTimeoutMs)
    {
        var sandbox = Inspect(userSource);
        if (sandbox is not null)
            return sandbox;

        var compile = Compile(userSource, methodName);
        if (!compile.Success)
            return compile;

        timeoutMs = Math.Clamp(timeoutMs <= 0 ? DefaultTimeoutMs : timeoutMs, 50, 30000);
        VisionScriptResult? result = null;
        Exception? invokeError = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = Invoke(compile.Message, methodName, parameterTypes, args, expectRegions, allowVoid);
            }
            catch (Exception ex)
            {
                invokeError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "VisionToolScript"
        };

        thread.Start();
        if (!thread.Join(timeoutMs))
        {
            TryDelete(compile.Message);
            return new VisionScriptResult
            {
                Success = false,
                TimedOut = true,
                Message = $"C# 腳本執行超過 {timeoutMs} 毫秒，已中止等待。請檢查是否有無窮迴圈。"
            };
        }

        TryDelete(compile.Message);
        if (invokeError is not null)
        {
            var inner = invokeError is TargetInvocationException tie && tie.InnerException is not null
                ? tie.InnerException
                : invokeError;
            return new VisionScriptResult { Success = false, Message = "C# 腳本執行失敗：" + inner.Message };
        }

        return result ?? new VisionScriptResult { Success = false, Message = "C# 腳本沒有回傳結果。" };
    }

    private static VisionScriptResult Compile(string userSource, string methodName)
    {
        var wrapped = Wrap(userSource);
        var tree = CSharpSyntaxTree.ParseText(wrapped);
        var compilation = CSharpCompilation.Create(
            "VzVisionScript_" + Guid.NewGuid().ToString("N"),
            [tree],
            BuildReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release, allowUnsafe: false));

        var pePath = Path.Combine(Path.GetTempPath(), "VzAiStudioVision", Guid.NewGuid().ToString("N") + ".dll");
        Directory.CreateDirectory(Path.GetDirectoryName(pePath)!);
        using (var pe = File.Create(pePath))
        {
            var emit = compilation.Emit(pe);
            if (!emit.Success)
            {
                var errors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                var first = errors.FirstOrDefault();
                int line = 1;
                string reason = "編譯失敗。";
                if (first is not null)
                {
                    line = Math.Max(1, first.Location.GetLineSpan().StartLinePosition.Line);
                    reason = first.GetMessage();
                }

                TryDelete(pePath);
                return new VisionScriptResult
                {
                    Success = false,
                    ErrorLine = line,
                    Message = $"C# 腳本編譯失敗（第 {line} 行）：{reason}。需要入口 {methodName}。"
                };
            }
        }

        return new VisionScriptResult { Success = true, Message = pePath };
    }

    private static VisionScriptResult Invoke(
        string assemblyPath,
        string methodName,
        Type[] parameterTypes,
        object[] args,
        bool expectRegions,
        bool allowVoid)
    {
        var alc = new VisionLoadContext();
        try
        {
            var assembly = alc.LoadFromAssemblyPath(assemblyPath);
            var type = assembly.GetTypes().FirstOrDefault(t => t.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static) is not null);
            if (type is null)
                return new VisionScriptResult { Success = false, Message = $"找不到入口函數 public static {methodName}。" };

            var method = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static)!;
            var parameters = method.GetParameters();
            if (parameters.Length != parameterTypes.Length)
                return new VisionScriptResult { Success = false, Message = $"入口函數 {methodName} 參數數量不符。" };

            var value = method.Invoke(null, args);
            if (allowVoid && method.ReturnType == typeof(void))
                return new VisionScriptResult { Success = true, Message = "Train 完成。" };

            if (expectRegions)
            {
                var regions = value as List<VisionRegion> ?? (value as IEnumerable<VisionRegion>)?.ToList() ?? [];
                return new VisionScriptResult { Success = true, Regions = regions, Message = $"腳本輸出 {regions.Count} 個區域。" };
            }

            var text = value as string;
            if (string.IsNullOrWhiteSpace(text))
                return new VisionScriptResult { Success = false, Message = "條件腳本必須回傳非空白字串。" };
            return new VisionScriptResult { Success = true, Text = text.Trim(), Message = "條件腳本判定為「" + text.Trim() + "」。" };
        }
        finally
        {
            alc.Unload();
        }
    }

    private static string Wrap(string userSource) =>
        """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using VzAiStudio.Core.Tooling;

        public static class VzUserVisionScript
        {

        """ + userSource + Environment.NewLine + "}" + Environment.NewLine;

    private static IEnumerable<MetadataReference> BuildReferences()
    {
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(VisionRegion).Assembly.Location)
        };
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        foreach (var name in new[] { "System.Runtime.dll", "System.Collections.dll", "System.Linq.dll", "netstandard.dll" })
        {
            var path = Path.Combine(runtime, name);
            if (File.Exists(path))
                refs.Add(MetadataReference.CreateFromFile(path));
        }

        return refs;
    }

    private static void TryDelete(string? path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 暫存組件刪除失敗不影響結果。
        }
    }

    private sealed class VisionLoadContext : AssemblyLoadContext
    {
        public VisionLoadContext() : base(isCollectible: true)
        {
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (string.Equals(assemblyName.Name, typeof(VisionRegion).Assembly.GetName().Name, StringComparison.OrdinalIgnoreCase))
                return typeof(VisionRegion).Assembly;
            return null;
        }
    }
}
