using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VzAiStudio.App.Services;

/// <summary>
/// 一張圖的唯讀像素區段。載入時寫入暫存檔，再以 PAGE_READONLY 對應；
/// 之後畫面與訓練都只能讀。參考計數歸零才 UnmapViewOfFile 與 CloseHandle。
/// </summary>
internal sealed class SharedPixelSection
{
    private const uint PageReadOnly = 0x02;
    private const uint FileMapRead = 0x0004;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint CreateAlways = 2;
    private const uint OpenExisting = 3;
    private const uint FileAttributeTemporary = 0x00000100;

    private readonly object _gate = new();
    private IntPtr _file = InvalidHandle;
    private IntPtr _section = IntPtr.Zero;
    private IntPtr _view = IntPtr.Zero;
    private int _refs = 1;
    private bool _released;

    private static readonly IntPtr InvalidHandle = new(-1);

    private SharedPixelSection()
    {
    }

    public int Width { get; private init; }
    public int Height { get; private init; }
    public int Stride { get; private init; }
    public int Channels { get; private init; }
    public string PixelFormatName { get; private init; } = "";
    public long ByteLength { get; private init; }
    public double DpiX { get; private init; }
    public double DpiY { get; private init; }
    public BitmapSource Bitmap { get; private init; } = null!;

    /// <summary>唯讀像素指標。最後一個參考釋放後不可再使用。</summary>
    public IntPtr Pixels
    {
        get
        {
            lock (_gate)
            {
                if (_released || _view == IntPtr.Zero)
                    throw new ObjectDisposedException(nameof(SharedPixelSection));
                return _view;
            }
        }
    }

    public int RefCount
    {
        get { lock (_gate) return _refs; }
    }

    public bool IsReleased
    {
        get { lock (_gate) return _released; }
    }

    public static SharedPixelSection Create(
        int width,
        int height,
        PixelFormat format,
        int stride,
        byte[] pixels,
        double dpiX,
        double dpiY)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        int channels = (format.BitsPerPixel + 7) / 8;
        long bytes = (long)stride * height;
        if (width <= 0 || height <= 0 || stride < width * channels || bytes <= 0 || bytes > int.MaxValue || pixels.Length < bytes)
            throw new ArgumentException("像素尺寸與 stride 不一致。");

        string path = Path.Combine(Path.GetTempPath(), "VzAiStudio-pixels-" + Guid.NewGuid().ToString("N") + ".bin");
        IntPtr writeFile = InvalidHandle;
        IntPtr readFile = InvalidHandle;
        IntPtr section = IntPtr.Zero;
        IntPtr view = IntPtr.Zero;
        bool createdOk = false;
        try
        {
            writeFile = CreateFile(path, GenericRead | GenericWrite, FileShareRead, IntPtr.Zero, CreateAlways, FileAttributeTemporary, IntPtr.Zero);
            if (writeFile == InvalidHandle)
                throw new IOException("無法建立像素暫存檔，Win32=" + Marshal.GetLastWin32Error());
            if (!WriteFile(writeFile, pixels, (int)bytes, out int written, IntPtr.Zero) || written != bytes)
                throw new IOException("無法寫入像素暫存檔，Win32=" + Marshal.GetLastWin32Error());
            if (!FlushFileBuffers(writeFile))
                throw new IOException("無法刷新像素暫存檔，Win32=" + Marshal.GetLastWin32Error());

            // 另開唯讀控制代碼，對應成 PAGE_READONLY。之後任何 FILE_MAP_WRITE 都會失敗。
            // 寫入控制代碼仍開著，第二次開啟必須允許對方繼續寫入，否則會得到共享衝突。
            readFile = CreateFile(path, GenericRead, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, FileAttributeTemporary, IntPtr.Zero);
            if (readFile == InvalidHandle)
                throw new IOException("無法以唯讀開啟像素暫存檔，Win32=" + Marshal.GetLastWin32Error());

            section = CreateFileMapping(readFile, IntPtr.Zero, PageReadOnly, 0, (uint)bytes, null);
            if (section == IntPtr.Zero)
                throw new IOException("CreateFileMapping 失敗，Win32=" + Marshal.GetLastWin32Error());

            view = MapViewOfFile(section, FileMapRead, 0, 0, (UIntPtr)bytes);
            if (view == IntPtr.Zero)
                throw new IOException("MapViewOfFile 失敗，Win32=" + Marshal.GetLastWin32Error());

            var bitmap = Imaging.CreateBitmapSourceFromMemorySection(section, width, height, format, stride, 0);
            bitmap.Freeze();
            if (!bitmap.IsFrozen || bitmap.Format != format || bitmap.PixelWidth != width || bitmap.PixelHeight != height)
                throw new InvalidOperationException("共用記憶體點陣圖格式與原圖不一致。");

            var created = new SharedPixelSection
            {
                Width = width,
                Height = height,
                Stride = stride,
                Channels = channels,
                PixelFormatName = format.ToString(),
                ByteLength = bytes,
                DpiX = dpiX > 0 ? dpiX : 96,
                DpiY = dpiY > 0 ? dpiY : 96,
                Bitmap = bitmap,
                _file = readFile,
                _section = section,
                _view = view,
                _tempPath = path
            };
            readFile = InvalidHandle;
            section = IntPtr.Zero;
            view = IntPtr.Zero;
            createdOk = true;
            return created;
        }
        finally
        {
            if (view != IntPtr.Zero)
                UnmapViewOfFile(view);
            if (section != IntPtr.Zero)
                CloseHandle(section);
            if (readFile != InvalidHandle)
                CloseHandle(readFile);
            if (writeFile != InvalidHandle)
                CloseHandle(writeFile);
            // 成功時暫存檔留給區段生命週期；失敗時立刻刪除，避免留下半成品。
            if (!createdOk)
            {
                try { File.Delete(path); } catch { }
            }
        }
    }

    private string _tempPath = "";

    public void AddRef()
    {
        lock (_gate)
        {
            if (_released || _refs <= 0)
                throw new ObjectDisposedException(nameof(SharedPixelSection));
            _refs++;
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            if (_released)
                return;
            _refs--;
            if (_refs > 0)
                return;
            ReleaseHandlesUnlocked();
        }
    }

    /// <summary>測試用：確認這個唯讀區段不能再以寫入方式對應。</summary>
    public bool TryMapWrite()
    {
        const uint fileMapWrite = 0x0002;
        lock (_gate)
        {
            if (_released || _section == IntPtr.Zero)
                return false;
            IntPtr writeView = MapViewOfFile(_section, fileMapWrite, 0, 0, (UIntPtr)ByteLength);
            if (writeView == IntPtr.Zero)
                return false;
            UnmapViewOfFile(writeView);
            return true;
        }
    }

    public void CopyPixels(byte[] destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (destination.Length < ByteLength)
            throw new ArgumentException("目的緩衝區太小。");
        Marshal.Copy(Pixels, destination, 0, (int)ByteLength);
    }

    private void ReleaseHandlesUnlocked()
    {
        _released = true;
        if (_view != IntPtr.Zero)
        {
            UnmapViewOfFile(_view);
            _view = IntPtr.Zero;
        }
        if (_section != IntPtr.Zero)
        {
            CloseHandle(_section);
            _section = IntPtr.Zero;
        }
        if (_file != InvalidHandle)
        {
            CloseHandle(_file);
            _file = InvalidHandle;
        }
        if (!string.IsNullOrEmpty(_tempPath))
        {
            try { File.Delete(_tempPath); } catch { }
            _tempPath = "";
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(IntPtr file, byte[] buffer, int bytes, out int written, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushFileBuffers(IntPtr file);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileMapping(IntPtr file, IntPtr attributes, uint protect, uint sizeHigh, uint sizeLow, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint offsetHigh, uint offsetLow, UIntPtr bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UnmapViewOfFile(IntPtr view);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
