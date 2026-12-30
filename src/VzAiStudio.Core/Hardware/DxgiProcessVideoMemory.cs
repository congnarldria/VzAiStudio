using System.Runtime.InteropServices;

namespace VzAiStudio.Core.Hardware;

/// <summary>
/// 以 DXGI QueryVideoMemoryInfo 讀取本程序在 NVIDIA 顯示卡上的本機顯存。
/// Windows WDDM 下這是作業系統提供的單一程序顯存帳，涵蓋 CUDA 內容與驅動配置。
/// </summary>
internal sealed class DxgiProcessVideoMemory
{
    private const uint NvidiaVendorId = 0x10DE;
    private readonly object _gate = new();
    private IDXGIAdapter3? _adapter3;
    private string? _adapterName;
    private long? _adapterTotalBytes;
    private bool _searched;
    private bool _nvidiaPresent;

    public DxgiVideoMemoryReading Query()
    {
        lock (_gate)
        {
            try
            {
                if (!OperatingSystem.IsWindows())
                {
                    return DxgiVideoMemoryReading.Cpu("目前不是 Windows，無法查詢 DXGI 顯存。");
                }

                EnsureAdapter();
                if (!_nvidiaPresent)
                {
                    return DxgiVideoMemoryReading.Cpu(
                        "沒有 NVIDIA 顯卡或找不到 nvcuda.dll，硬體使用狀態以 CPU 模式顯示。");
                }

                if (_adapter3 is null)
                {
                    return DxgiVideoMemoryReading.Unavailable(
                        "已偵測到 NVIDIA 顯示卡，但無法取得 IDXGIAdapter3，因此不能呼叫 QueryVideoMemoryInfo。");
                }

                int hr = _adapter3.QueryVideoMemoryInfo(0, DxgiMemorySegmentGroup.Local, out var info);
                if (hr < 0)
                {
                    return DxgiVideoMemoryReading.Unavailable(
                        "QueryVideoMemoryInfo 失敗（HRESULT 0x" + hr.ToString("X8") + "）。",
                        _adapterName,
                        _adapterTotalBytes);
                }

                long processBytes = unchecked((long)info.CurrentUsage);
                long budgetBytes = unchecked((long)info.Budget);
                long? adapterUsed = TryReadAdapterUsedBytes(_adapterTotalBytes);

                return new DxgiVideoMemoryReading
                {
                    State = VramReadState.Available,
                    ProcessBytes = processBytes,
                    BudgetBytes = budgetBytes > 0 ? budgetBytes : null,
                    AdapterTotalBytes = _adapterTotalBytes,
                    AdapterUsedBytes = adapterUsed,
                    AdapterName = _adapterName
                };
            }
            catch (Exception ex)
            {
                if (_nvidiaPresent || IsNvCudaPresent())
                {
                    return DxgiVideoMemoryReading.Unavailable("查詢 DXGI 顯存時發生例外：" + ex.Message);
                }

                return DxgiVideoMemoryReading.Cpu("查詢顯示卡時改採 CPU 模式：" + ex.Message);
            }
        }
    }

    private void EnsureAdapter()
    {
        if (_searched)
            return;
        _searched = true;
        _nvidiaPresent = false;
        _adapter3 = null;
        _adapterName = null;
        _adapterTotalBytes = null;

        var iidFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        int hr = CreateDXGIFactory1(ref iidFactory1, out var factory);
        if (hr < 0 || factory is null)
        {
            _nvidiaPresent = IsNvCudaPresent();
            return;
        }

        try
        {
            for (uint i = 0; ; i++)
            {
                hr = factory.EnumAdapters1(i, out var adapter1);
                if (hr < 0 || adapter1 is null)
                    break;

                try
                {
                    hr = adapter1.GetDesc1(out var desc);
                    if (hr < 0)
                        continue;
                    if (desc.VendorId != NvidiaVendorId)
                        continue;
                    if ((desc.Flags & 2) != 0) // DXGI_ADAPTER_FLAG_SOFTWARE
                        continue;

                    _nvidiaPresent = true;
                    _adapterName = desc.Description?.TrimEnd('\0') ?? "NVIDIA";
                    _adapterTotalBytes = desc.DedicatedVideoMemory > 0
                        ? unchecked((long)desc.DedicatedVideoMemory)
                        : null;

                    if (adapter1 is IDXGIAdapter3 adapter3)
                        _adapter3 = adapter3;
                    else
                    {
                        var iidAdapter3 = new Guid("645967A4-1392-4310-A798-8053CE3E93FD");
                        IntPtr unk = Marshal.GetIUnknownForObject(adapter1);
                        try
                        {
                            hr = Marshal.QueryInterface(unk, ref iidAdapter3, out IntPtr pAdapter3);
                            if (hr >= 0 && pAdapter3 != IntPtr.Zero)
                            {
                                _adapter3 = (IDXGIAdapter3)Marshal.GetObjectForIUnknown(pAdapter3);
                                Marshal.Release(pAdapter3);
                            }
                        }
                        finally
                        {
                            Marshal.Release(unk);
                        }
                    }

                    break;
                }
                finally
                {
                    if (!ReferenceEquals(adapter1, _adapter3))
                        Marshal.ReleaseComObject(adapter1);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(factory);
        }

        if (!_nvidiaPresent && IsNvCudaPresent())
            _nvidiaPresent = true;
    }

    private static long? TryReadAdapterUsedBytes(long? totalBytes)
    {
        if (totalBytes is null or <= 0)
            return null;
        if (!TryCuMemGetInfo(out long freeBytes, out long totalFromDriver))
            return null;
        long total = totalFromDriver > 0 ? totalFromDriver : totalBytes.Value;
        long used = total - freeBytes;
        return used >= 0 ? used : null;
    }

    private static bool TryCuMemGetInfo(out long freeBytes, out long totalBytes)
    {
        freeBytes = 0;
        totalBytes = 0;
        IntPtr mod = LoadLibrary("nvcuda.dll");
        if (mod == IntPtr.Zero)
            return false;

        try
        {
            var cuInit = GetDelegate<CuInitFn>(mod, "cuInit");
            var cuMemGetInfo = GetDelegate<CuMemGetInfoFn>(mod, "cuMemGetInfo_v2")
                               ?? GetDelegate<CuMemGetInfoFn>(mod, "cuMemGetInfo");
            if (cuInit is null || cuMemGetInfo is null)
                return false;
            if (cuInit(0) != 0)
                return false;

            UIntPtr free = UIntPtr.Zero;
            UIntPtr total = UIntPtr.Zero;
            // cuMemGetInfo 需要目前 CUDA 內容；沒有內容時誠實放棄全卡用量，不編數字。
            if (cuMemGetInfo(ref free, ref total) != 0)
                return false;
            freeBytes = unchecked((long)free.ToUInt64());
            totalBytes = unchecked((long)total.ToUInt64());
            return totalBytes > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsNvCudaPresent()
    {
        IntPtr mod = LoadLibrary("nvcuda.dll");
        if (mod == IntPtr.Zero)
            return false;
        FreeLibrary(mod);
        return true;
    }

    private static T? GetDelegate<T>(IntPtr module, string name) where T : class
    {
        IntPtr proc = GetProcAddress(module, name);
        if (proc == IntPtr.Zero)
            return null;
        return Marshal.GetDelegateForFunctionPointer(proc, typeof(T)) as T;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CuInitFn(uint flags);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CuMemGetInfoFn(ref UIntPtr free, ref UIntPtr total);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IDXGIFactory1 factory);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string lpFileName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr hModule);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);
}

internal sealed class DxgiVideoMemoryReading
{
    public VramReadState State { get; init; }
    public long? ProcessBytes { get; init; }
    public long? BudgetBytes { get; init; }
    public long? AdapterTotalBytes { get; init; }
    public long? AdapterUsedBytes { get; init; }
    public string? AdapterName { get; init; }
    public string? Error { get; init; }

    public static DxgiVideoMemoryReading Cpu(string reason) => new()
    {
        State = VramReadState.CpuMode,
        Error = reason
    };

    public static DxgiVideoMemoryReading Unavailable(string reason, string? adapterName = null, long? total = null) => new()
    {
        State = VramReadState.Unavailable,
        Error = reason,
        AdapterName = adapterName,
        AdapterTotalBytes = total
    };
}

internal enum DxgiMemorySegmentGroup
{
    Local = 0,
    NonLocal = 1
}

[StructLayout(LayoutKind.Sequential)]
internal struct DxgiQueryVideoMemoryInfo
{
    public ulong Budget;
    public ulong CurrentUsage;
    public ulong AvailableForReservation;
    public ulong CurrentReservation;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct DxgiAdapterDesc1
{
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
    public string Description;
    public uint VendorId;
    public uint DeviceId;
    public uint SubSysId;
    public uint Revision;
    public UIntPtr DedicatedVideoMemory;
    public UIntPtr DedicatedSystemMemory;
    public UIntPtr SharedSystemMemory;
    public long AdapterLuid;
    public uint Flags;
}

[ComImport]
[Guid("770aae78-f26f-4dba-a829-253c83d1b387")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDXGIFactory1
{
    void SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
    void SetPrivateDataInterface(ref Guid name, [MarshalAs(UnmanagedType.IUnknown)] object unknown);
    void GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
    void GetParent(ref Guid riid, out IntPtr parent);
    void EnumAdapters(uint adapter, out IntPtr ppAdapter);
    void MakeWindowAssociation(IntPtr windowHandle, uint flags);
    void GetWindowAssociation(out IntPtr windowHandle);
    void CreateSwapChain(IntPtr device, IntPtr desc, out IntPtr swapChain);
    void CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);
    [PreserveSig] int EnumAdapters1(uint adapter, out IDXGIAdapter1 ppAdapter);
    [PreserveSig] int IsCurrent();
}

[ComImport]
[Guid("29038f61-3839-4626-91fd-086879011a05")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDXGIAdapter1
{
    void SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
    void SetPrivateDataInterface(ref Guid name, [MarshalAs(UnmanagedType.IUnknown)] object unknown);
    void GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
    void GetParent(ref Guid riid, out IntPtr parent);
    [PreserveSig] int EnumOutputs(uint output, out IntPtr ppOutput);
    [PreserveSig] int GetDesc(IntPtr desc);
    [PreserveSig] int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);
    [PreserveSig] int GetDesc1(out DxgiAdapterDesc1 desc);
}

[ComImport]
[Guid("645967A4-1392-4310-A798-8053CE3E93FD")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDXGIAdapter3
{
    void SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
    void SetPrivateDataInterface(ref Guid name, [MarshalAs(UnmanagedType.IUnknown)] object unknown);
    void GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
    void GetParent(ref Guid riid, out IntPtr parent);
    [PreserveSig] int EnumOutputs(uint output, out IntPtr ppOutput);
    [PreserveSig] int GetDesc(IntPtr desc);
    [PreserveSig] int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);
    [PreserveSig] int GetDesc1(out DxgiAdapterDesc1 desc);
    [PreserveSig] int GetDesc2(IntPtr desc);
    [PreserveSig] int RegisterHardwareContentProtectionTeardownStatusEvent(IntPtr eventHandle, out uint cookie);
    void UnregisterHardwareContentProtectionTeardownStatus(uint cookie);
    [PreserveSig] int QueryVideoMemoryInfo(uint nodeIndex, DxgiMemorySegmentGroup memorySegmentGroup, out DxgiQueryVideoMemoryInfo info);
}
