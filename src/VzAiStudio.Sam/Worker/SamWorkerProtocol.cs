using System.Buffers.Binary;
using System.Text;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Segmentation.Sam;

namespace VzAiStudio.Sam.Worker;

/// <summary>SAM worker 二進位協定的訊息種類。用具名管道傳送，常駐處理多次請求。</summary>
public enum SamWorkerMessageType : ushort
{
    InitRequest = 1,
    InitResponse = 2,
    PredictRequest = 3,
    PredictResponse = 4,
    StatusRequest = 5,
    StatusResponse = 6,
    ShutdownRequest = 7,
    ShutdownResponse = 8,
    ErrorResponse = 9
}

/// <summary>一幀協定資料。Payload 依訊息種類解讀。</summary>
public sealed class SamWorkerFrame
{
    public SamWorkerMessageType Type { get; init; }
    public uint RequestId { get; init; }
    public byte[] Payload { get; init; } = [];
}

/// <summary>初始化請求：權重目錄、裝置、GPU 索引與 CPU 執行緒。</summary>
public sealed class SamWorkerInitRequest
{
    public string ModelsDirectory { get; init; } = "";
    public int DeviceMode { get; init; }
    public int GpuIndex { get; init; }
    public int CpuThreads { get; init; }
}

/// <summary>初始化結果：是否成功、是否實際使用 CUDA、狀態文字與已載入 DLL 路徑。</summary>
public sealed class SamWorkerInitResponse
{
    public bool Ok { get; init; }
    public bool UsedCuda { get; init; }
    public string DeviceStatus { get; init; } = "";
    public string Error { get; init; } = "";
    public IReadOnlyList<string> LoadedDlls { get; init; } = [];
}

/// <summary>一次預測請求：原圖 RGB 與提示點／框。</summary>
public sealed class SamWorkerPredictRequest
{
    public int Width { get; init; }
    public int Height { get; init; }
    public byte[] Rgb { get; init; } = [];
    public IReadOnlyList<SamPoint> Points { get; init; } = [];
    public MaskRect? Box { get; init; }
}

/// <summary>一次預測結果：原圖大小遮罩、分數與耗時。</summary>
public sealed class SamWorkerPredictResponse
{
    public bool Ok { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public byte[] Mask { get; init; } = [];
    public float Score { get; init; }
    public double EncodeMilliseconds { get; init; }
    public double DecodeMilliseconds { get; init; }
    public double TotalMilliseconds { get; init; }
    public string Error { get; init; } = "";
}

/// <summary>狀態查詢結果，含實際裝置與目前已載入的 CUDA／ONNX DLL 路徑。</summary>
public sealed class SamWorkerStatusResponse
{
    public bool Ok { get; init; }
    public bool UsedCuda { get; init; }
    public string DeviceStatus { get; init; } = "";
    public IReadOnlyList<string> LoadedDlls { get; init; } = [];
    public string Error { get; init; } = "";
}

/// <summary>
/// SAM worker 具名管道二進位協定。
/// 幀頭 16 bytes：magic VZSW、version、type、payload 長度、requestId，其後為 payload。
/// </summary>
public static class SamWorkerProtocol
{
    public const uint Magic = 0x57535A56; // 'VZSW' little-endian
    public const ushort Version = 1;
    public const int HeaderSize = 16;
    public const int MaxPayloadBytes = 256 * 1024 * 1024;

    public static void WriteFrame(Stream stream, SamWorkerFrame frame)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(frame);
        byte[] payload = frame.Payload ?? [];
        if (payload.Length > MaxPayloadBytes)
            throw new SamException("SAM worker 訊息超過大小上限。");

        Span<byte> header = stackalloc byte[HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..], (ushort)frame.Type);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..], frame.RequestId);
        stream.Write(header);
        if (payload.Length > 0)
            stream.Write(payload);
        stream.Flush();
    }

    public static SamWorkerFrame ReadFrame(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Span<byte> header = stackalloc byte[HeaderSize];
        ReadExact(stream, header);
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (magic != Magic)
            throw new SamException("SAM worker 協定 magic 不符。");
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
        if (version != Version)
            throw new SamException("SAM worker 協定版本不符。");
        var type = (SamWorkerMessageType)BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        uint requestId = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
        if (length < 0 || length > MaxPayloadBytes)
            throw new SamException("SAM worker 訊息長度不合法。");
        var payload = length == 0 ? [] : new byte[length];
        if (length > 0)
            ReadExact(stream, payload);
        return new SamWorkerFrame { Type = type, RequestId = requestId, Payload = payload };
    }

    public static byte[] EncodeInitRequest(SamWorkerInitRequest request)
    {
        using var ms = new MemoryStream();
        WriteString(ms, request.ModelsDirectory);
        WriteInt32(ms, request.DeviceMode);
        WriteInt32(ms, request.GpuIndex);
        WriteInt32(ms, request.CpuThreads);
        return ms.ToArray();
    }

    public static SamWorkerInitRequest DecodeInitRequest(byte[] payload)
    {
        using var ms = new MemoryStream(payload, writable: false);
        return new SamWorkerInitRequest
        {
            ModelsDirectory = ReadString(ms),
            DeviceMode = ReadInt32(ms),
            GpuIndex = ReadInt32(ms),
            CpuThreads = ReadInt32(ms)
        };
    }

    public static byte[] EncodeInitResponse(SamWorkerInitResponse response)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(response.Ok ? (byte)1 : (byte)0);
        ms.WriteByte(response.UsedCuda ? (byte)1 : (byte)0);
        WriteString(ms, response.DeviceStatus);
        WriteString(ms, response.Error);
        WriteStringList(ms, response.LoadedDlls);
        return ms.ToArray();
    }

    public static SamWorkerInitResponse DecodeInitResponse(byte[] payload)
    {
        using var ms = new MemoryStream(payload, writable: false);
        return new SamWorkerInitResponse
        {
            Ok = ReadByte(ms) != 0,
            UsedCuda = ReadByte(ms) != 0,
            DeviceStatus = ReadString(ms),
            Error = ReadString(ms),
            LoadedDlls = ReadStringList(ms)
        };
    }

    public static byte[] EncodePredictRequest(SamWorkerPredictRequest request)
    {
        using var ms = new MemoryStream();
        WriteInt32(ms, request.Width);
        WriteInt32(ms, request.Height);
        WriteBytes(ms, request.Rgb);
        WriteInt32(ms, request.Points.Count);
        foreach (var p in request.Points)
        {
            WriteInt32(ms, p.X);
            WriteInt32(ms, p.Y);
            ms.WriteByte(p.Positive ? (byte)1 : (byte)0);
        }

        ms.WriteByte(request.Box is null ? (byte)0 : (byte)1);
        if (request.Box is { } box)
        {
            WriteInt32(ms, box.X);
            WriteInt32(ms, box.Y);
            WriteInt32(ms, box.Width);
            WriteInt32(ms, box.Height);
        }

        return ms.ToArray();
    }

    public static SamWorkerPredictRequest DecodePredictRequest(byte[] payload)
    {
        using var ms = new MemoryStream(payload, writable: false);
        int width = ReadInt32(ms);
        int height = ReadInt32(ms);
        byte[] rgb = ReadBytes(ms);
        int count = ReadInt32(ms);
        if (count < 0 || count > 4096)
            throw new SamException("SAM worker 提示點數量不合法。");
        var points = new SamPoint[count];
        for (int i = 0; i < count; i++)
            points[i] = new SamPoint(ReadInt32(ms), ReadInt32(ms), ReadByte(ms) != 0);
        MaskRect? box = null;
        if (ReadByte(ms) != 0)
            box = new MaskRect(ReadInt32(ms), ReadInt32(ms), ReadInt32(ms), ReadInt32(ms));
        return new SamWorkerPredictRequest
        {
            Width = width,
            Height = height,
            Rgb = rgb,
            Points = points,
            Box = box
        };
    }

    public static byte[] EncodePredictResponse(SamWorkerPredictResponse response)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(response.Ok ? (byte)1 : (byte)0);
        WriteInt32(ms, response.Width);
        WriteInt32(ms, response.Height);
        WriteBytes(ms, response.Mask);
        WriteSingle(ms, response.Score);
        WriteDouble(ms, response.EncodeMilliseconds);
        WriteDouble(ms, response.DecodeMilliseconds);
        WriteDouble(ms, response.TotalMilliseconds);
        WriteString(ms, response.Error);
        return ms.ToArray();
    }

    public static SamWorkerPredictResponse DecodePredictResponse(byte[] payload)
    {
        using var ms = new MemoryStream(payload, writable: false);
        return new SamWorkerPredictResponse
        {
            Ok = ReadByte(ms) != 0,
            Width = ReadInt32(ms),
            Height = ReadInt32(ms),
            Mask = ReadBytes(ms),
            Score = ReadSingle(ms),
            EncodeMilliseconds = ReadDouble(ms),
            DecodeMilliseconds = ReadDouble(ms),
            TotalMilliseconds = ReadDouble(ms),
            Error = ReadString(ms)
        };
    }

    public static byte[] EncodeStatusResponse(SamWorkerStatusResponse response)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(response.Ok ? (byte)1 : (byte)0);
        ms.WriteByte(response.UsedCuda ? (byte)1 : (byte)0);
        WriteString(ms, response.DeviceStatus);
        WriteString(ms, response.Error);
        WriteStringList(ms, response.LoadedDlls);
        return ms.ToArray();
    }

    public static SamWorkerStatusResponse DecodeStatusResponse(byte[] payload)
    {
        using var ms = new MemoryStream(payload, writable: false);
        return new SamWorkerStatusResponse
        {
            Ok = ReadByte(ms) != 0,
            UsedCuda = ReadByte(ms) != 0,
            DeviceStatus = ReadString(ms),
            Error = ReadString(ms),
            LoadedDlls = ReadStringList(ms)
        };
    }

    public static byte[] EncodeError(string error)
    {
        using var ms = new MemoryStream();
        WriteString(ms, error);
        return ms.ToArray();
    }

    public static string DecodeError(byte[] payload)
    {
        using var ms = new MemoryStream(payload, writable: false);
        return ReadString(ms);
    }

    private static void ReadExact(Stream stream, Span<byte> buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = stream.Read(buffer[offset..]);
            if (n <= 0)
                throw new EndOfStreamException("SAM worker 管道已關閉。");
            offset += n;
        }
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        stream.Write(buf);
    }

    private static int ReadInt32(Stream stream)
    {
        Span<byte> buf = stackalloc byte[4];
        ReadExact(stream, buf);
        return BinaryPrimitives.ReadInt32LittleEndian(buf);
    }

    private static void WriteSingle(Stream stream, float value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(buf, value);
        stream.Write(buf);
    }

    private static float ReadSingle(Stream stream)
    {
        Span<byte> buf = stackalloc byte[4];
        ReadExact(stream, buf);
        return BinaryPrimitives.ReadSingleLittleEndian(buf);
    }

    private static void WriteDouble(Stream stream, double value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(buf, value);
        stream.Write(buf);
    }

    private static double ReadDouble(Stream stream)
    {
        Span<byte> buf = stackalloc byte[8];
        ReadExact(stream, buf);
        return BinaryPrimitives.ReadDoubleLittleEndian(buf);
    }

    private static byte ReadByte(Stream stream)
    {
        int v = stream.ReadByte();
        if (v < 0)
            throw new EndOfStreamException("SAM worker 管道已關閉。");
        return (byte)v;
    }

    private static void WriteString(Stream stream, string? value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value ?? "");
        WriteInt32(stream, bytes.Length);
        if (bytes.Length > 0)
            stream.Write(bytes);
    }

    private static string ReadString(Stream stream)
    {
        int length = ReadInt32(stream);
        if (length < 0 || length > MaxPayloadBytes)
            throw new SamException("SAM worker 字串長度不合法。");
        if (length == 0)
            return "";
        var bytes = new byte[length];
        ReadExact(stream, bytes);
        return Encoding.UTF8.GetString(bytes);
    }

    private static void WriteBytes(Stream stream, byte[]? value)
    {
        byte[] bytes = value ?? [];
        WriteInt32(stream, bytes.Length);
        if (bytes.Length > 0)
            stream.Write(bytes);
    }

    private static byte[] ReadBytes(Stream stream)
    {
        int length = ReadInt32(stream);
        if (length < 0 || length > MaxPayloadBytes)
            throw new SamException("SAM worker 位元組長度不合法。");
        if (length == 0)
            return [];
        var bytes = new byte[length];
        ReadExact(stream, bytes);
        return bytes;
    }

    private static void WriteStringList(Stream stream, IReadOnlyList<string>? values)
    {
        var list = values ?? [];
        WriteInt32(stream, list.Count);
        foreach (var item in list)
            WriteString(stream, item);
    }

    private static IReadOnlyList<string> ReadStringList(Stream stream)
    {
        int count = ReadInt32(stream);
        if (count < 0 || count > 4096)
            throw new SamException("SAM worker 清單長度不合法。");
        var list = new string[count];
        for (int i = 0; i < count; i++)
            list[i] = ReadString(stream);
        return list;
    }
}
