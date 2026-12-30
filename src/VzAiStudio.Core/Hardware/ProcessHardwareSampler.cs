using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VzAiStudio.Core.Hardware;

/// <summary>
/// 讀取本程式 RAM 與 VRAM。RAM 用私有位元組；VRAM 用 DXGI 本程序用量。
/// 任何一步失敗都回報原因，絕不填入估計值。
/// </summary>
public sealed class ProcessHardwareSampler
{
    private readonly DxgiProcessVideoMemory _dxgi = new();

    public HardwareUsageSnapshot Sample()
    {
        long? privateBytes = null;
        long? workingSet = null;
        long? systemTotal = null;
        string? ramError = null;

        try
        {
            if (!TryReadProcessRam(out long priv, out long ws, out string? ramFail))
                ramError = ramFail ?? "無法讀取本程式記憶體計數器。";
            else
            {
                privateBytes = priv;
                workingSet = ws;
            }
        }
        catch (Exception ex)
        {
            ramError = "讀取 RAM 失敗：" + ex.Message;
        }

        try
        {
            if (!TryReadSystemRamTotal(out long total, out string? sysFail))
            {
                if (string.IsNullOrWhiteSpace(ramError))
                    ramError = sysFail;
            }
            else
            {
                systemTotal = total;
            }
        }
        catch (Exception ex)
        {
            if (string.IsNullOrWhiteSpace(ramError))
                ramError = "讀取系統記憶體失敗：" + ex.Message;
        }

        var vram = _dxgi.Query();
        return new HardwareUsageSnapshot
        {
            SampledAt = DateTimeOffset.Now,
            RamPrivateBytes = privateBytes,
            RamWorkingSetBytes = workingSet,
            SystemRamTotalBytes = systemTotal,
            RamError = ramError,
            VramState = vram.State,
            VramProcessBytes = vram.ProcessBytes,
            VramBudgetBytes = vram.BudgetBytes,
            VramAdapterTotalBytes = vram.AdapterTotalBytes,
            VramAdapterUsedBytes = vram.AdapterUsedBytes,
            AdapterName = vram.AdapterName,
            VramError = vram.Error
        };
    }

    private static bool TryReadProcessRam(out long privateBytes, out long workingSet, out string? error)
    {
        privateBytes = 0;
        workingSet = 0;
        error = null;
        var counters = new ProcessMemoryCountersEx
        {
            cb = (uint)Marshal.SizeOf<ProcessMemoryCountersEx>()
        };
        if (!GetProcessMemoryInfo(GetCurrentProcess(), ref counters, counters.cb))
        {
            // 與 stage5 硬體對話框相同，改讀 Process.WorkingSet64；私有位元組用 PrivateMemorySize64。
            try
            {
                using var proc = Process.GetCurrentProcess();
                proc.Refresh();
                privateBytes = proc.PrivateMemorySize64;
                workingSet = proc.WorkingSet64;
                if (privateBytes <= 0)
                {
                    error = "GetProcessMemoryInfo 失敗（Win32 " + Marshal.GetLastWin32Error() + "），且 PrivateMemorySize64 無效。";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = "GetProcessMemoryInfo 失敗（Win32 " + Marshal.GetLastWin32Error() + "）：" + ex.Message;
                return false;
            }
        }

        privateBytes = (long)counters.PrivateUsage.ToUInt64();
        workingSet = (long)counters.WorkingSetSize.ToUInt64();
        if (privateBytes <= 0)
        {
            error = "私有位元組讀值無效。";
            return false;
        }

        return true;
    }

    private static bool TryReadSystemRamTotal(out long totalBytes, out string? error)
    {
        totalBytes = 0;
        error = null;
        var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0)
        {
            error = "GlobalMemoryStatusEx 失敗，無法取得系統實體記憶體總量。";
            return false;
        }

        totalBytes = (long)status.ullTotalPhys;
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(
        IntPtr hProcess,
        ref ProcessMemoryCountersEx counters,
        uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);
}
