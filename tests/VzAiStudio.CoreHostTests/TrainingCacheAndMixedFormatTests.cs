using VzAiStudio.Core.Gallery;
using VzAiStudio.Core.Training;
using Xunit;

namespace VzAiStudio.Tests;

public class TrainingCacheAndMixedFormatTests
{
    private sealed class FakeLease : IDisposable
    {
        public FakeLease(byte[] pixels) => Pixels = pixels;
        public byte[] Pixels { get; }
        public int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }

    [Fact]
    public void CacheHit_CopiesFromLease_AndReleasesLease()
    {
        var cached = new byte[] { 10, 20, 30 };
        var lease = new FakeLease(cached);
        int addressReads = 0;

        var result = TrainingPixelCacheGate.Read<FakeLease, byte[]>(
            cacheEnabled: true,
            tryAcquire: () => lease,
            copyFromLease: l => (byte[])l.Pixels.Clone(),
            readByAddress: () => { addressReads++; return new byte[] { 1 }; },
            out var origin);

        Assert.Equal(TrainingPixelOrigin.MemoryCache, origin);
        Assert.Equal(cached, result);
        Assert.NotSame(cached, result);
        Assert.Equal(1, lease.DisposeCount);
        Assert.Equal(0, addressReads);
    }

    [Fact]
    public void CacheHit_CopyCanBeConverted_WithoutChangingCachedBuffer()
    {
        // 模擬 BGR 彩圖快取；轉灰階只作用在複本。
        var cached = new byte[] { 10, 20, 200, 30, 40, 50 };
        var snapshot = (byte[])cached.Clone();
        var lease = new FakeLease(cached);

        var gray = TrainingPixelCacheGate.Read<FakeLease, byte[]>(
            cacheEnabled: true,
            tryAcquire: () => lease,
            copyFromLease: l =>
            {
                var copy = (byte[])l.Pixels.Clone();
                var g = new byte[copy.Length / 3];
                for (int i = 0; i < g.Length; i++)
                    g[i] = (byte)((copy[i * 3] + copy[i * 3 + 1] + copy[i * 3 + 2]) / 3);
                return g;
            },
            readByAddress: () => throw new InvalidOperationException("不應回退"),
            out var origin);

        Assert.Equal(TrainingPixelOrigin.MemoryCache, origin);
        Assert.Equal(2, gray.Length);
        Assert.Equal(snapshot, cached);
        Assert.Equal(1, lease.DisposeCount);
    }

    [Fact]
    public void CacheMiss_FallsBackToAddress()
    {
        int addressReads = 0;
        var result = TrainingPixelCacheGate.Read<FakeLease, string>(
            cacheEnabled: true,
            tryAcquire: () => null,
            copyFromLease: _ => "cache",
            readByAddress: () => { addressReads++; return "address"; },
            out var origin);

        Assert.Equal(TrainingPixelOrigin.Address, origin);
        Assert.Equal("address", result);
        Assert.Equal(1, addressReads);
    }

    [Fact]
    public void CacheDisabled_DoesNotAcquire_AndReadsByAddress()
    {
        int acquires = 0;
        var lease = new FakeLease(new byte[] { 1 });
        var result = TrainingPixelCacheGate.Read<FakeLease, string>(
            cacheEnabled: false,
            tryAcquire: () => { acquires++; return lease; },
            copyFromLease: _ => "cache",
            readByAddress: () => "address",
            out var origin);

        Assert.Equal(TrainingPixelOrigin.Address, origin);
        Assert.Equal("address", result);
        Assert.Equal(0, acquires);
        Assert.Equal(0, lease.DisposeCount);
    }

    [Fact]
    public void LeaseReadFailure_ReleasesLease_AndFallsBackToAddress()
    {
        var lease = new FakeLease(new byte[] { 1 });
        Exception? logged = null;
        var result = TrainingPixelCacheGate.Read<FakeLease, string>(
            cacheEnabled: true,
            tryAcquire: () => lease,
            copyFromLease: _ => throw new InvalidOperationException("區段已釋放"),
            readByAddress: () => "address",
            out var origin,
            ex => logged = ex);

        Assert.Equal(TrainingPixelOrigin.Address, origin);
        Assert.Equal("address", result);
        Assert.Equal(1, lease.DisposeCount);
        Assert.IsType<InvalidOperationException>(logged);
    }

    [Fact]
    public void AcquireFailure_FallsBackToAddress()
    {
        var result = TrainingPixelCacheGate.Read<FakeLease, string>(
            cacheEnabled: true,
            tryAcquire: () => throw new IOException("檔案狀態讀取失敗"),
            copyFromLease: _ => "cache",
            readByAddress: () => "address",
            out var origin);

        Assert.Equal(TrainingPixelOrigin.Address, origin);
        Assert.Equal("address", result);
    }

    [Fact]
    public void AddressFailure_IsPropagated()
    {
        Assert.Throws<FileNotFoundException>(() => TrainingPixelCacheGate.Read<FakeLease, string>(
            cacheEnabled: true,
            tryAcquire: () => null,
            copyFromLease: _ => "cache",
            readByAddress: () => throw new FileNotFoundException("來源位址不存在"),
            out _));
    }

    [Theory]
    [InlineData(true, 2, 3, MixedFormatTrainingDecision.ConfirmDiscardColor)]
    [InlineData(true, 2, 0, MixedFormatTrainingDecision.ConfirmDiscardColor)]
    [InlineData(true, 0, 3, MixedFormatTrainingDecision.None)]
    [InlineData(false, 2, 3, MixedFormatTrainingDecision.WarnMixed)]
    [InlineData(false, 2, 0, MixedFormatTrainingDecision.None)]
    [InlineData(false, 0, 3, MixedFormatTrainingDecision.None)]
    [InlineData(true, 0, 0, MixedFormatTrainingDecision.None)]
    public void MixedFormatAdvice_DecidesByModelAndSampleFormats(bool grayModel, int color, int gray, MixedFormatTrainingDecision expected)
    {
        Assert.Equal(expected, MixedFormatTrainingAdvice.Decide(grayModel, color, gray));
    }

    [Fact]
    public void MixedFormatAdvice_CountsChannels_AndIgnoresUnknown()
    {
        Assert.Equal(MixedFormatTrainingDecision.WarnMixed, MixedFormatTrainingAdvice.Decide(false, new[] { 1, 3, 4 }));
        Assert.Equal(MixedFormatTrainingDecision.ConfirmDiscardColor, MixedFormatTrainingAdvice.Decide(true, new[] { 1, 3 }));
        MixedFormatTrainingAdvice.CountChannels(new[] { 1, 3, 3, 2 }, out int color, out int gray);
        Assert.Equal(2, color);
        Assert.Equal(1, gray);
    }

    [Fact]
    public void MixedFormatAdvice_MessagesAreTraditionalChineseWarnings_AndConfirmDefaultsToCancel()
    {
        Assert.True(MixedFormatTrainingAdvice.DefaultIsCancel);
        string confirm = MixedFormatTrainingAdvice.BuildColorDiscardConfirmMessage(3);
        Assert.StartsWith("⚠", confirm);
        Assert.Contains("3 張彩圖", confirm);
        Assert.Contains("不建議", confirm);
        Assert.Contains("是否仍要繼續？", confirm);

        string mixed = MixedFormatTrainingAdvice.BuildMixedWarningMessage(4, 2);
        Assert.StartsWith("⚠", mixed);
        Assert.Contains("彩色 4 張", mixed);
        Assert.Contains("灰階 2 張", mixed);
        Assert.Contains("不建議", mixed);
        Assert.StartsWith("⚠", MixedFormatTrainingAdvice.MixedWarningTitle);
    }
}
