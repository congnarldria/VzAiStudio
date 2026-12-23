using System.Text.Json;
using VzAiStudio.Core.Format;

namespace VzAiStudio.Core.Services;

public sealed class ModelCurvePoint
{
    public int Epoch { get; set; }
    public double Loss { get; set; }
    public double Metric { get; set; }
}

public sealed class ModelInsightSnapshot
{
    public bool HasCurves { get; set; }
    public bool HasTiming { get; set; }
    public bool HasInfo { get; set; }
    public string HonestyMessage { get; set; } = "";
    public List<ModelCurvePoint> Curves { get; set; } = new();
    public double TotalMs { get; set; }
    public double MeanMs { get; set; }
    public double MaxMs { get; set; }
    public string InfoText { get; set; } = "";
}

/// <summary>讀取真實訓練曲線、耗時與模型資訊。沒有紀錄時誠實回報尚無資料。</summary>
public sealed class ModelInsightService
{
    public ModelInsightSnapshot Load(string projectRoot, string nodeId)
    {
        var dir = Path.Combine(projectRoot, StudioFormat.ModelsFolderName, nodeId);
        var snap = new ModelInsightSnapshot();
        if (!Directory.Exists(dir))
        {
            snap.HonestyMessage = "尚無資料：此模組還沒有模型資料夾。";
            return snap;
        }

        var curvesPath = Path.Combine(dir, StudioFormat.CurvesFileName);
        if (File.Exists(curvesPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(curvesPath));
                var root = doc.RootElement;
                JsonElement arr = root;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("points", out var pts))
                    arr = pts;
                else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("curves", out var c))
                    arr = c;
                if (arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        snap.Curves.Add(new ModelCurvePoint
                        {
                            Epoch = item.TryGetProperty("epoch", out var e) ? e.GetInt32() : snap.Curves.Count + 1,
                            Loss = item.TryGetProperty("loss", out var l) ? l.GetDouble() : 0,
                            Metric = item.TryGetProperty("accuracy", out var a) ? a.GetDouble()
                                : item.TryGetProperty("recall", out var r) ? r.GetDouble() : 0
                        });
                    }
                }

                snap.HasCurves = snap.Curves.Count > 0;
            }
            catch
            {
                snap.HasCurves = false;
            }
        }

        var evalPath = Path.Combine(dir, StudioFormat.EvalReportFileName);
        var metaPath = Path.Combine(dir, StudioFormat.ModelMetaFileName);
        if (File.Exists(evalPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(evalPath));
                var root = doc.RootElement;
                if (root.TryGetProperty("timing", out var timing) || root.TryGetProperty("Timing", out timing))
                {
                    snap.TotalMs = ReadNum(timing, "totalMs", "TotalMs");
                    snap.MeanMs = ReadNum(timing, "meanMs", "MeanMs", "averageMs");
                    snap.MaxMs = ReadNum(timing, "maxMs", "MaxMs");
                    snap.HasTiming = snap.TotalMs > 0 || snap.MeanMs > 0 || snap.MaxMs > 0;
                }
            }
            catch
            {
                snap.HasTiming = false;
            }
        }

        if (File.Exists(metaPath))
        {
            snap.HasInfo = true;
            snap.InfoText = File.ReadAllText(metaPath);
        }
        else
        {
            var weights = Directory.GetFiles(dir, "model.*.pt");
            if (weights.Length > 0)
            {
                snap.HasInfo = true;
                snap.InfoText = "權重檔：\n" + string.Join('\n', weights.Select(Path.GetFileName));
            }
        }

        if (!snap.HasCurves && !snap.HasTiming && !snap.HasInfo)
            snap.HonestyMessage = "尚無資料：還沒有真實訓練曲線、耗時或模型資訊，不會繪製假曲線。";
        else if (!snap.HasCurves)
            snap.HonestyMessage = "尚無訓練曲線資料。";
        return snap;
    }

    private static double ReadNum(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number)
                return v.GetDouble();
        }

        return 0;
    }
}
