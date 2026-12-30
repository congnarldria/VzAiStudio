using System.Text.Json;
using System.Text.Json.Nodes;
using VzAiStudio.Core.IO;
using VzAiStudio.Runtime;
using VzAiStudio.Runtime.Pipeline;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>JSON 遇到 inf／NaN 時不得崩潰，寫出的內容必須是合法 JSON。</summary>
public sealed class FiniteJsonTests
{
    private sealed class Numbers
    {
        public double A { get; set; }
        public double? B { get; set; }
        public float C { get; set; }
        public List<double> List { get; set; } = [];
    }

    private static Numbers Bad() => new()
    {
        A = double.PositiveInfinity, B = double.NaN, C = float.NegativeInfinity, List = [1.5, double.NegativeInfinity, double.NaN]
    };

    [Fact]
    public void SystemTextJson_WritesFiniteNumbers_AndReadsBack()
    {
        string json = JsonSerializer.Serialize(Bad(), JsonFileStore.Options);
        using var doc = JsonDocument.Parse(json);
        var back = JsonSerializer.Deserialize<Numbers>(json, JsonFileStore.Options)!;

        Assert.Equal(double.MaxValue, back.A);
        Assert.Equal(float.MinValue, back.C);
        Assert.Equal(1.5, back.List[0]);
        Assert.Equal(double.MinValue, back.List[1]);
        Assert.True(double.IsNaN(back.List[2]));
    }

    [Fact]
    public void JsonNode_ReplacesNestedNonFiniteNumbers()
    {
        var node = new JsonObject
        {
            ["score"] = double.PositiveInfinity,
            ["loss"] = float.NaN,
            ["ok"] = 0.25,
            ["items"] = new JsonArray(double.NegativeInfinity, new JsonObject { ["x"] = double.NaN })
        };
        using var doc = JsonDocument.Parse(node.ToFiniteJsonString());
        var root = doc.RootElement;
        Assert.Equal(double.MaxValue, root.GetProperty("score").GetDouble());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("loss").ValueKind);
        Assert.Equal(0.25, root.GetProperty("ok").GetDouble());
        Assert.Equal(double.MinValue, root.GetProperty("items")[0].GetDouble());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("items")[1].GetProperty("x").ValueKind);
    }

    [Fact]
    public void RuntimeJson_WritesFiniteNumbers()
    {
        string json = VzRuntimeJson.Serialize(Bad());
        using var doc = JsonDocument.Parse(json);
        Assert.DoesNotContain("Infinity", json);
        Assert.DoesNotContain("NaN", json);
    }

    [Theory]
    [InlineData("""{"a":nan,"b":-nan(ind),"c":inf,"d":-inf,"e":-Infinity,"f":NaN}""", """{"a":0,"b":0,"c":0,"d":0,"e":0,"f":0}""")]
    [InlineData("""[1,inf,[nan],-1.5e-7]""", """[1,0,[0],-1.5e-7]""")]
    [InlineData("""{"m":"nan inf \" -inf","n":1e5,"t":true,"z":null}""", """{"m":"nan inf \" -inf","n":1e5,"t":true,"z":null}""")]
    [InlineData("", "{}")]
    [InlineData(null, "{}")]
    public void Sanitize_OnlyTouchesNonFiniteNumbers(string? raw, string expected)
    {
        string safe = VzJsonSafe.Sanitize(raw);
        Assert.Equal(expected, safe);
        using var doc = JsonDocument.Parse(safe);
    }

    [Fact]
    public void Sanitize_CanWriteNull() =>
        Assert.Equal("""{"loss":null}""", VzJsonSafe.Sanitize("""{"loss":-nan(ind)}""", "null"));
}
