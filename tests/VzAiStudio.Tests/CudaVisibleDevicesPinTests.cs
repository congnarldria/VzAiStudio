using VzAiStudio.Runtime;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>
/// CUDA_VISIBLE_DEVICES 隱藏全部裝置時，不得因為 nvcuda.dll 存在就預載 CUDA 執行期。
/// </summary>
public sealed class CudaVisibleDevicesPinTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("0", true)]
    [InlineData("0,1", true)]
    [InlineData("GPU-aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", true)]
    [InlineData("-1", false)]
    [InlineData(" -1 ", false)]
    [InlineData("", false)]
    [InlineData("-1,-1", false)]
    public void CudaVisibleDevicesAllowRuntime_ParsesHiddenDevices(string? value, bool expected)
    {
        string? previous = Environment.GetEnvironmentVariable("CUDA_VISIBLE_DEVICES");
        try
        {
            Environment.SetEnvironmentVariable("CUDA_VISIBLE_DEVICES", value);
            Assert.Equal(expected, LibTorchCudaPin.CudaVisibleDevicesAllowRuntime());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CUDA_VISIBLE_DEVICES", previous);
        }
    }

    [Fact]
    public void PrepareProcessCudaRuntime_WhenDevicesHidden_DoesNotLoadCudart()
    {
        string? previous = Environment.GetEnvironmentVariable("CUDA_VISIBLE_DEVICES");
        try
        {
            Environment.SetEnvironmentVariable("CUDA_VISIBLE_DEVICES", "-1");
            LibTorchCudaPin.PrepareProcessCudaRuntime();
            Assert.False(LibTorchCudaPin.CudaVisibleDevicesAllowRuntime());
            Assert.False(LibTorchCudaPin.TryGetLoadedModulePath("cudart64_12.dll", out _));
            Assert.False(LibTorchCudaPin.TryGetLoadedModulePath("torch_cuda.dll", out _));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CUDA_VISIBLE_DEVICES", previous);
        }
    }
}
