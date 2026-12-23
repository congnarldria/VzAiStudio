using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace VzAiStudio.Core.Judgment;

/// <summary>
/// C# 腳本沙箱：Roslyn 編譯、語法樹封鎖危險 API、collectible AssemblyLoadContext、執行逾時。
/// </summary>
public sealed class JudgmentScriptEngine
{
    public const int DefaultTimeoutMs = 2000;

    private static readonly HashSet<string> BlockedNamespaces = new(StringComparer.Ordinal)
    {
        "System.IO",
        "System.Net",
        "System.Net.Http",
        "System.Net.Sockets",
        "System.Diagnostics",
        "System.Reflection",
        "System.Runtime.InteropServices",
        "System.Runtime.Loader",
        "System.Threading.Tasks",
        "Microsoft.Win32"
    };

    private static readonly HashSet<string> BlockedIdentifiers = new(StringComparer.Ordinal)
    {
        "File", "Directory", "FileInfo", "DirectoryInfo", "Path", "FileStream", "StreamReader", "StreamWriter",
        "Process", "ProcessStartInfo", "Environment", "AppDomain", "Assembly", "Activator", "Marshal",
        "DllImport", "HttpClient", "WebClient", "Socket", "TcpClient", "UdpClient", "Dns",
        "AssemblyLoadContext", "RuntimeHelpers", "GCHandle", "NativeLibrary"
    };

    public JudgmentScriptResult CompileAndRun(
        string userSource,
        JudgmentSample sample,
        JudgmentFunctionLibraryDocument? library = null,
        int timeoutMs = DefaultTimeoutMs)
    {
        var compile = Compile(userSource, library);
        if (!compile.Success)
            return compile;

        timeoutMs = Math.Clamp(timeoutMs <= 0 ? DefaultTimeoutMs : timeoutMs, 50, 30000);
        JudgmentScriptResult? result = null;
        Exception? invokeError = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = Invoke(compile.Message, sample);
            }
            catch (Exception ex)
            {
                invokeError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "JudgmentScript"
        };

        // compile.Message 暫存組件路徑，Invoke 內會卸載。
        thread.Start();
        if (!thread.Join(timeoutMs))
        {
            TryDelete(compile.FinalClass);
            return new JudgmentScriptResult
            {
                Success = false,
                TimedOut = true,
                Message = $"C# 腳本執行超過 {timeoutMs} 毫秒，已中止等待。請檢查是否有無窮迴圈。"
            };
        }

        TryDelete(compile.FinalClass);
        if (invokeError is not null)
        {
            var inner = invokeError is TargetInvocationException tie && tie.InnerException is not null
                ? tie.InnerException
                : invokeError;
            return new JudgmentScriptResult
            {
                Success = false,
                Message = "C# 腳本執行失敗：" + inner.Message
            };
        }

        return result ?? new JudgmentScriptResult { Success = false, Message = "C# 腳本沒有回傳結果。" };
    }

    public JudgmentScriptResult Compile(string userSource, JudgmentFunctionLibraryDocument? library = null)
    {
        userSource ??= "";
        var sandbox = InspectSandbox(userSource);
        if (sandbox is not null)
            return sandbox;

        if (library is not null)
        {
            foreach (var fn in library.Functions.Where(f => f.Registered))
            {
                var blocked = InspectSandbox(fn.Source);
                if (blocked is not null)
                {
                    blocked.Message = $"已註冊函數「{fn.Name}」未通過沙箱檢查：{blocked.Message}";
                    return blocked;
                }
            }
        }

        var wrapped = Wrap(userSource, library, out int preambleLines);
        var tree = CSharpSyntaxTree.ParseText(wrapped);
        var compilation = CSharpCompilation.Create(
            "VzJudgmentScript_" + Guid.NewGuid().ToString("N"),
            [tree],
            BuildReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release, allowUnsafe: false));

        var pePath = Path.Combine(Path.GetTempPath(), "VzAiStudioJudgment", Guid.NewGuid().ToString("N") + ".dll");
        Directory.CreateDirectory(Path.GetDirectoryName(pePath)!);
        using var pe = File.Create(pePath);
        var emit = compilation.Emit(pe);
        pe.Dispose();

        if (!emit.Success)
        {
            TryDelete(pePath);
            var errors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            var first = errors.FirstOrDefault();
            int line = 0;
            string reason = "編譯失敗。";
            if (first is not null)
            {
                var span = first.Location.GetLineSpan();
                line = Math.Max(1, span.StartLinePosition.Line + 1 - preambleLines);
                reason = first.GetMessage();
            }

            var all = string.Join("；", errors.Select(d =>
            {
                var span = d.Location.GetLineSpan();
                int userLine = Math.Max(1, span.StartLinePosition.Line + 1 - preambleLines);
                return $"第 {userLine} 行：{d.GetMessage()}";
            }));

            return new JudgmentScriptResult
            {
                Success = false,
                ErrorLine = line,
                Message = $"C# 腳本編譯失敗（第 {line} 行）：{reason}。{all}"
            };
        }

        return new JudgmentScriptResult
        {
            Success = true,
            Message = pePath,
            FinalClass = pePath
        };
    }

    public static JudgmentScriptResult? InspectSandbox(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source ?? "");
        var root = tree.GetCompilationUnitRoot();

        foreach (var usingDir in root.Usings)
        {
            var name = usingDir.Name?.ToString() ?? "";
            if (IsBlockedNamespace(name))
            {
                return Block($"禁止使用命名空間 {name}。");
            }
        }

        foreach (var node in root.DescendantNodes())
        {
            if (node is UnsafeStatementSyntax)
                return Block("禁止使用 unsafe。");

            if (node is IdentifierNameSyntax id && BlockedIdentifiers.Contains(id.Identifier.ValueText))
                return Block($"禁止使用危險 API：{id.Identifier.ValueText}。");

            if (node is QualifiedNameSyntax qn && IsBlockedNamespace(qn.ToString()))
                return Block($"禁止使用命名空間 {qn}。");

            if (node is MemberAccessExpressionSyntax member)
            {
                var text = member.ToString();
                if (text.Contains("System.IO", StringComparison.Ordinal) ||
                    text.Contains("System.Net", StringComparison.Ordinal) ||
                    text.Contains("System.Diagnostics", StringComparison.Ordinal) ||
                    text.Contains("System.Reflection", StringComparison.Ordinal) ||
                    text.Contains("System.Runtime.InteropServices", StringComparison.Ordinal) ||
                    text.Contains("Environment.", StringComparison.Ordinal))
                    return Block($"禁止使用危險 API：{text}。");
            }
        }

        if ((source ?? "").Contains("System.IO.File", StringComparison.Ordinal) ||
            (source ?? "").Contains("System.Diagnostics.Process", StringComparison.Ordinal))
            return Block("禁止使用 System.IO.File 或 System.Diagnostics.Process。");

        return null;
    }

    private static JudgmentScriptResult Invoke(string assemblyPath, JudgmentSample sample)
    {
        var alc = new JudgmentLoadContext();
        try
        {
            var assembly = alc.LoadFromAssemblyPath(assemblyPath);
            var type = assembly.GetTypes().FirstOrDefault(t =>
                t.GetMethod("IntegrationClassifier", BindingFlags.Public | BindingFlags.Static) is not null);
            if (type is null)
            {
                return new JudgmentScriptResult
                {
                    Success = false,
                    Message = "找不到入口函數 public static string IntegrationClassifier(JudgmentSample sample)。"
                };
            }

            var method = type.GetMethod("IntegrationClassifier", BindingFlags.Public | BindingFlags.Static)!;
            var parameters = method.GetParameters();
            if (parameters.Length != 1 || parameters[0].ParameterType != typeof(JudgmentSample) || method.ReturnType != typeof(string))
            {
                return new JudgmentScriptResult
                {
                    Success = false,
                    Message = "入口函數簽章必須是 public static string IntegrationClassifier(JudgmentSample sample)。"
                };
            }

            var value = method.Invoke(null, [sample]) as string;
            if (string.IsNullOrWhiteSpace(value))
            {
                return new JudgmentScriptResult
                {
                    Success = false,
                    Message = "IntegrationClassifier 必須回傳非空白的類別名稱字串。"
                };
            }

            return new JudgmentScriptResult
            {
                Success = true,
                FinalClass = value.Trim(),
                Message = $"C# 腳本判定為「{value.Trim()}」。"
            };
        }
        finally
        {
            alc.Unload();
        }
    }

    private static string Wrap(string userSource, JudgmentFunctionLibraryDocument? library, out int preambleLines)
    {
        var prefix = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using VzAiStudio.Core.Judgment;

            public static class VzUserJudgmentScript
            {

            """;
        var librarySource = library is null ? "" : new JudgmentFunctionLibrary(Path.GetTempPath()).BuildCompileUnitPrefix(library);
        var body = userSource.Contains("IntegrationClassifier", StringComparison.Ordinal)
            ? userSource
            : userSource + Environment.NewLine + """
                public static string IntegrationClassifier(JudgmentSample sample)
                {
                    return "OK";
                }
                """;

        var wrapped = prefix + librarySource + body + Environment.NewLine + "}" + Environment.NewLine;
        preambleLines = prefix.Split('\n').Length - 1 + librarySource.Split('\n').Length - (librarySource.Length == 0 ? 0 : 1);
        if (librarySource.Length == 0)
            preambleLines = prefix.Replace("\r\n", "\n").Split('\n').Length - 1;
        else
            preambleLines = (prefix + librarySource).Replace("\r\n", "\n").Split('\n').Length - 1;
        return wrapped;
    }

    private static IEnumerable<MetadataReference> BuildReferences()
    {
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(JudgmentSample).Assembly.Location)
        };

        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        foreach (var name in new[] { "System.Runtime.dll", "System.Collections.dll", "System.Linq.dll", "System.Console.dll", "netstandard.dll" })
        {
            var path = Path.Combine(runtime, name);
            if (File.Exists(path))
                refs.Add(MetadataReference.CreateFromFile(path));
        }

        return refs;
    }

    private static bool IsBlockedNamespace(string name) =>
        BlockedNamespaces.Any(ns => name.Equals(ns, StringComparison.Ordinal) || name.StartsWith(ns + ".", StringComparison.Ordinal));

    private static JudgmentScriptResult Block(string reason) => new()
    {
        Success = false,
        SandboxBlocked = true,
        Message = "C# 腳本沙箱攔截：" + reason
    };

    private static void TryDelete(string? path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 暫存組件刪除失敗不影響判定結果。
        }
    }

    private sealed class JudgmentLoadContext : AssemblyLoadContext
    {
        public JudgmentLoadContext() : base(isCollectible: true)
        {
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (string.Equals(assemblyName.Name, typeof(JudgmentSample).Assembly.GetName().Name, StringComparison.OrdinalIgnoreCase))
                return typeof(JudgmentSample).Assembly;
            return null;
        }
    }
}
