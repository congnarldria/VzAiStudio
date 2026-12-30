using VzAiStudio.Tests;
using Xunit;

namespace VzAiStudio.HeadlessTests;

/// <summary>CUDA 可用時執行；否則在探索階段標示略過並寫明原因，不會當成通過。</summary>
public sealed class CudaFactAttribute : FactAttribute
{
    public CudaFactAttribute()
    {
        if (!NativeRuntimeDiag.TryCuda(out var reason))
            Skip = reason;
    }
}

/// <summary>CUDA 理論測試：沒有可用 CUDA 時略過並說明原因。</summary>
public sealed class CudaTheoryAttribute : TheoryAttribute
{
    public CudaTheoryAttribute()
    {
        if (!NativeRuntimeDiag.TryCuda(out var reason))
            Skip = reason;
    }
}
