using System.Runtime.CompilerServices;

namespace VzAiStudio.Runtime.Shared
{
    /// <summary>讓 Core 原始碼在 net472 也能編譯的相容函式（由建置時轉寫呼叫）。</summary>
    internal static class VzCompat
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int Clamp(int v, int min, int max) { if (min > max) throw new ArgumentException("min > max"); return v < min ? min : v > max ? max : v; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static long Clamp(long v, long min, long max) { if (min > max) throw new ArgumentException("min > max"); return v < min ? min : v > max ? max : v; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static float Clamp(float v, float min, float max) { if (min > max) throw new ArgumentException("min > max"); return v < min ? min : v > max ? max : v; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static double Clamp(double v, double min, double max) { if (min > max) throw new ArgumentException("min > max"); return v < min ? min : v > max ? max : v; }
        internal static byte Clamp(byte v, byte min, byte max) => (byte)Clamp((int)v, min, max);
        internal static void ThrowIfNull(object? value, string? name = null) { if (value == null) throw new ArgumentNullException(name); }
        internal static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
        internal static bool IsDefined<T>(T v) where T : struct => Enum.IsDefined(typeof(T), v);
        internal static double Cbrt(double v) => v < 0 ? -Math.Pow(-v, 1.0 / 3.0) : Math.Pow(v, 1.0 / 3.0);
    }

    internal static class VzCompatF
    {
        internal const float PI = (float)Math.PI;
        internal static float Cos(float v) => (float)Math.Cos(v);
        internal static float Sin(float v) => (float)Math.Sin(v);
        internal static float Sqrt(float v) => (float)Math.Sqrt(v);
        internal static float Abs(float v) => Math.Abs(v);
        internal static float Max(float a, float b) => Math.Max(a, b);
        internal static float Min(float a, float b) => Math.Min(a, b);
    }

    /// <summary>簡易緩衝池：只保留少量陣列，取用時短暫上鎖，不包住任何推論工作。</summary>
    internal sealed class VzCompatPool<T>
    {
        internal static readonly VzCompatPool<T> Shared = new VzCompatPool<T>();
        private readonly System.Collections.Concurrent.ConcurrentBag<T[]> _bag = new System.Collections.Concurrent.ConcurrentBag<T[]>();
        internal T[] Rent(int n)
        {
            if (_bag.TryTake(out var a) && a.Length >= n && a.Length <= Math.Max(n * 2L, 1024)) return a;
            return new T[n];
        }
        internal void Return(T[] a, bool clearArray = false) { if (a != null && _bag.Count < 16) _bag.Add(a); }
    }
}

#if NETFRAMEWORK
namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }
}

namespace System
{
    internal readonly struct Index
    {
        private readonly int _value;
        public Index(int value, bool fromEnd = false) { _value = fromEnd ? ~value : value; }
        public static implicit operator Index(int value) => new Index(value);
        public int GetOffset(int length) => _value < 0 ? length + _value + 1 : _value;
    }

    internal readonly struct Range
    {
        public Index Start { get; }
        public Index End { get; }
        public Range(Index start, Index end) { Start = start; End = end; }
        public static Range StartAt(Index start) => new Range(start, new Index(0, true));
        public static Range EndAt(Index end) => new Range(0, end);
        public static Range All => new Range(0, new Index(0, true));
    }
}
#endif
