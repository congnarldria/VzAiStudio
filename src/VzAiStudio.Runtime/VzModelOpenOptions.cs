namespace VzAiStudio.Runtime
{
    /// <summary>
    /// <see cref="VzModelSession.Open(string, VzModelOpenOptions)"/> 的選項。
    /// 可指定原生 DLL 與 LibTorch 目錄；未填時維持舊行為（exe 旁、PreferredNativeDirectory、VZ_LIBTORCH_DIR）。
    /// </summary>
    public sealed class VzModelOpenOptions
    {
        /// <summary>覆寫封裝內的裝置模式；null 表示沿用 runtime_config.json。</summary>
        public VzDeviceMode? DeviceMode { get; set; }

        /// <summary>覆寫 FP16；null 表示沿用封裝設定。CPU 仍強制 FP32。</summary>
        public bool? EnableFp16 { get; set; }

        /// <summary>此實例的 CPU intra-op 執行緒數，預設 1。</summary>
        public int CpuIntraThreads { get; set; } = 1;

        /// <summary>VzAiStudio.Native.dll 所在目錄。null 或空白表示不額外指定。</summary>
        public string? NativeDllDirectory { get; set; }

        /// <summary>
        /// LibTorch DLL 目錄（含 c10.dll、torch_cpu.dll），或 LibTorch 根目錄（會自動找 lib 子目錄）。
        /// null 或空白表示沿用 VZ_LIBTORCH_DIR 與舊搜尋順序。
        /// </summary>
        public string? LibTorchDirectory { get; set; }

        /// <summary>覆寫是否預熱。null 表示沿用 runtime_config.json（預設開啟）。</summary>
        public bool? EnableWarmup { get; set; }

        /// <summary>覆寫預熱最少次數。null 表示沿用 runtime_config。</summary>
        public int? WarmupMinRuns { get; set; }

        /// <summary>覆寫預熱最多次數。null 表示沿用 runtime_config。</summary>
        public int? WarmupMaxRuns { get; set; }

        /// <summary>覆寫連續兩次耗時的穩定比例。null 表示沿用 runtime_config。</summary>
        public double? WarmupStableRatio { get; set; }
    }
}
