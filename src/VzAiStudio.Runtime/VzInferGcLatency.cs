using System;
using System.Runtime;

namespace VzAiStudio.Runtime
{
    /// <summary>
    /// 推論工作階段開啟期間改用低延遲 GC。
    /// 12/30 同行程雙模型 CPU 壓測裡，兩個模型在同一毫秒結束、CPU 瞬間掉到 14%、私有記憶體下降，
    /// 符合行程層級的 GC 停頓，而不是 TorchScript 重新最佳化或單一模型重編。
    /// SustainedLowLatency 會避免完整 blocking GC；最後一個工作階段釋放後恢復原本模式。
    /// </summary>
    internal static class VzInferGcLatency
    {
        private static readonly object Gate = new object();
        private static int _refs;
        private static GCLatencyMode _previous = GCLatencyMode.Interactive;
        private static bool _changed;

        /// <summary>工作階段開啟時呼叫。可重複進入。</summary>
        public static void Enter()
        {
            lock (Gate)
            {
                if (_refs == 0)
                {
                    try
                    {
                        _previous = GCSettings.LatencyMode;
                        // NoGCRegion 無法涵蓋長時間產線；LowLatency 只擋 gen2，SustainedLowLatency 較適合連續推論。
                        if (_previous != GCLatencyMode.SustainedLowLatency && _previous != GCLatencyMode.NoGCRegion)
                        {
                            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
                            _changed = true;
                        }
                    }
                    catch
                    {
                        _changed = false;
                    }
                }
                _refs++;
            }
        }

        /// <summary>工作階段釋放時呼叫。計數歸零才恢復原本延遲模式。</summary>
        public static void Leave()
        {
            lock (Gate)
            {
                if (_refs <= 0) return;
                _refs--;
                if (_refs == 0 && _changed)
                {
                    try { GCSettings.LatencyMode = _previous; }
                    catch { }
                    _changed = false;
                }
            }
        }

        /// <summary>測試用：目前進入次數。</summary>
        internal static int DebugRefCount
        {
            get { lock (Gate) return _refs; }
        }

        /// <summary>測試用：是否已改過延遲模式。</summary>
        internal static bool DebugChanged
        {
            get { lock (Gate) return _changed; }
        }
    }
}
