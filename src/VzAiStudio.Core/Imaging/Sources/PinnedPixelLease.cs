using System.Runtime.InteropServices;

namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>以 GCHandle 釘選的像素租約。Dispose 後指標失效。</summary>
public sealed class PinnedPixelLease : IImagePixelLease
{
    private GCHandle _handle;
    private bool _disposed;

    public PinnedPixelLease(byte[] buffer, int width, int height, int stride, int channels, ImagePixelFormat format)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "影像寬高必須大於 0。");
        if (channels is not (1 or 3))
            throw new ArgumentOutOfRangeException(nameof(channels), "通道數只支援 1 或 3。");
        int minStride = checked(width * channels);
        if (stride < minStride)
            throw new ArgumentOutOfRangeException(nameof(stride), "stride 不可小於寬 × 通道數。");
        long needed = (long)stride * (height - 1) + minStride;
        if (buffer.Length < needed)
            throw new ArgumentException("像素緩衝長度不足。", nameof(buffer));

        Buffer = buffer;
        Width = width;
        Height = height;
        Stride = stride;
        Channels = channels;
        Format = format;
        _handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
    }

    public byte[] Buffer { get; }
    public IntPtr Pointer => _disposed ? IntPtr.Zero : _handle.AddrOfPinnedObject();
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public int Channels { get; }
    public ImagePixelFormat Format { get; }
    public bool IsAlive => !_disposed && _handle.IsAllocated;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_handle.IsAllocated)
            _handle.Free();
    }
}
