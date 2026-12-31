using System;
using System.Collections.Generic;

namespace VzAiStudio.Runtime
{
    /// <summary>
    /// 推論熱路徑的執行緒區域緩衝池。兩段式分割每次都會配置機率圖、裁切圖與前處理輸出，
    /// 這些陣列多半落在大型物件堆積；反覆配置會迫使 GC 做完整回收，造成同行程多模型一起停頓。
    /// 只在單一推論執行緒內重用，不跨模型共用，也不包住原生推論。
    /// </summary>
    internal static class VzInferBufferPool
    {
        [ThreadStatic] private static byte[]? _bytes;
        [ThreadStatic] private static float[]? _floats;
        [ThreadStatic] private static List<byte[]>? _byteBag;
        [ThreadStatic] private static List<float[]>? _floatBag;

        /// <summary>租借至少 length 的位元組緩衝。內容未清零，呼叫端必須自行覆寫或清零。</summary>
        public static byte[] RentBytes(int length)
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            if (length == 0) return Array.Empty<byte>();
            var bag = _byteBag;
            if (bag != null)
            {
                for (int i = bag.Count - 1; i >= 0; i--)
                {
                    var hit = bag[i];
                    if (hit.Length >= length)
                    {
                        bag.RemoveAt(i);
                        return hit;
                    }
                }
            }
            var cur = _bytes;
            if (cur != null && cur.Length >= length)
            {
                _bytes = null;
                return cur;
            }
            return new byte[length];
        }

        /// <summary>歸還位元組緩衝。過大或過多的陣列直接丟棄，避免池本身變成洩漏。</summary>
        public static void ReturnBytes(byte[]? buffer)
        {
            if (buffer == null || buffer.Length == 0) return;
            if (_bytes == null || buffer.Length >= _bytes.Length)
            {
                if (_bytes != null)
                    BagBytes().Add(_bytes);
                _bytes = buffer;
                TrimByteBag();
                return;
            }
            BagBytes().Add(buffer);
            TrimByteBag();
        }

        /// <summary>租借至少 length 的 float 緩衝。內容未清零。</summary>
        public static float[] RentFloats(int length)
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            if (length == 0) return Array.Empty<float>();
            var bag = _floatBag;
            if (bag != null)
            {
                for (int i = bag.Count - 1; i >= 0; i--)
                {
                    var hit = bag[i];
                    if (hit.Length >= length)
                    {
                        bag.RemoveAt(i);
                        return hit;
                    }
                }
            }
            var cur = _floats;
            if (cur != null && cur.Length >= length)
            {
                _floats = null;
                return cur;
            }
            return new float[length];
        }

        /// <summary>歸還 float 緩衝。</summary>
        public static void ReturnFloats(float[]? buffer)
        {
            if (buffer == null || buffer.Length == 0) return;
            if (_floats == null || buffer.Length >= _floats.Length)
            {
                if (_floats != null)
                    BagFloats().Add(_floats);
                _floats = buffer;
                TrimFloatBag();
                return;
            }
            BagFloats().Add(buffer);
            TrimFloatBag();
        }

        /// <summary>測試用：目前執行緒池裡可重用的位元組緩衝數。</summary>
        internal static int DebugByteCount => (_bytes == null ? 0 : 1) + (_byteBag == null ? 0 : _byteBag.Count);

        /// <summary>測試用：目前執行緒池裡可重用的 float 緩衝數。</summary>
        internal static int DebugFloatCount => (_floats == null ? 0 : 1) + (_floatBag == null ? 0 : _floatBag.Count);

        private static List<byte[]> BagBytes() => _byteBag ??= new List<byte[]>(8);

        private static List<float[]> BagFloats() => _floatBag ??= new List<float[]>(8);

        private static void TrimByteBag()
        {
            var bag = _byteBag;
            if (bag == null) return;
            while (bag.Count > 8)
                bag.RemoveAt(0);
        }

        private static void TrimFloatBag()
        {
            var bag = _floatBag;
            if (bag == null) return;
            while (bag.Count > 8)
                bag.RemoveAt(0);
        }
    }
}
