using System.Runtime.InteropServices;

namespace VzAiStudio.Core.Gallery;

/// <summary>讀取目前可用實體記憶體。讀不到時回傳 0，呼叫端應停止繼續預載。</summary>
public static class PhysicalMemoryInfo
{
    public static long GetAvailableBytes()
    {
        try
        {
            if (OperatingSystem.IsWindows() && TryGetWindowsAvailable(out long windowsAvailable))
                return windowsAvailable;

            var info = GC.GetGCMemoryInfo();
            return Math.Max(0, info.TotalAvailableMemoryBytes);
        }
        catch
        {
            return 0;
        }
    }

    private static bool TryGetWindowsAvailable(out long available)
    {
        available = 0;
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status))
            return false;
        available = status.AvailablePhysical > long.MaxValue ? long.MaxValue : (long)status.AvailablePhysical;
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
