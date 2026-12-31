using VzAiStudio.Runtime;
using Xunit;

namespace VzAiStudio.CoreHostTests;

/// <summary>推論緩衝池單元測試。GC 延遲模式已撤掉，不再當作尖峰修正。</summary>
public sealed class InferBufferAndGcLatencyTests
{
    [Fact]
    public void BufferPool_ReusesReturnedArraysOnSameThread()
    {
        var first = VzInferBufferPool.RentFloats(4096);
        VzInferBufferPool.ReturnFloats(first);
        var second = VzInferBufferPool.RentFloats(2048);
        Assert.Same(first, second);
        Assert.True(second.Length >= 2048);
        VzInferBufferPool.ReturnFloats(second);

        var bytes = VzInferBufferPool.RentBytes(8192);
        VzInferBufferPool.ReturnBytes(bytes);
        var again = VzInferBufferPool.RentBytes(1024);
        Assert.Same(bytes, again);
        VzInferBufferPool.ReturnBytes(again);
    }
}
