using System.Runtime.InteropServices;
using System.Text;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Imaging.Sources;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.VlmDetection;

namespace VzAiStudio.Core.Training;

/// <summary>
/// 把訓練樣本的像素與遮罩釘在記憶體，組成含指標的 JSON。
/// 原生呼叫期間必須保持此物件存活，結束後 Dispose 釋放租約。不再寫 temp\train 暫存檔。
/// </summary>
public sealed class TrainBufferPack : IDisposable
{
    private readonly List<GCHandle> _pins = [];
    private bool _disposed;

    public string Json { get; private set; } = "{}";

    public static TrainBufferPack PinSegmentation(
        IReadOnlyList<SegmentationTrainSample> samples,
        IReadOnlyList<SegmentationTrainSample>? validationSamples = null)
    {
        var pack = new TrainBufferPack();
        var sb = new StringBuilder();
        sb.Append("{\"samples\":[");
        pack.AppendSegmentation(sb, samples);
        sb.Append(']');
        if (validationSamples is { Count: > 0 })
        {
            sb.Append(",\"validationSamples\":[");
            pack.AppendSegmentation(sb, validationSamples);
            sb.Append(']');
        }

        sb.Append('}');
        pack.Json = sb.ToString();
        return pack;
    }

    public static TrainBufferPack PinImages(
        IReadOnlyList<(byte[] Image, int Width, int Height, int Channels, byte[]? Ignore, byte[]? Reference)> samples,
        Action<StringBuilder, int>? appendExtra = null)
    {
        var pack = new TrainBufferPack();
        var sb = new StringBuilder();
        sb.Append("{\"samples\":[");
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            if (i > 0) sb.Append(',');
            sb.Append('{');
            sb.Append("\"width\":").Append(s.Width).Append(',');
            sb.Append("\"height\":").Append(s.Height).Append(',');
            sb.Append("\"channels\":").Append(s.Channels).Append(',');
            pack.AppendPtr(sb, "imagePtr", "imageStride", s.Image, s.Width * s.Channels);
            if (s.Ignore is { Length: > 0 })
            {
                sb.Append(',');
                pack.AppendPtr(sb, "ignorePtr", "ignoreStride", s.Ignore, s.Width);
            }

            if (s.Reference is { Length: > 0 })
            {
                sb.Append(',');
                pack.AppendPtr(sb, "referencePtr", "referenceStride", s.Reference, s.Width * s.Channels);
            }

            appendExtra?.Invoke(sb, i);
            sb.Append('}');
        }

        sb.Append("]}");
        pack.Json = sb.ToString();
        return pack;
    }

    public static TrainBufferPack PinClassification(IReadOnlyList<ClassificationTrainSample> samples)
    {
        var pack = new TrainBufferPack();
        var sb = new StringBuilder();
        sb.Append("{\"samples\":[");
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            if (i > 0) sb.Append(',');
            sb.Append('{');
            sb.Append("\"width\":").Append(s.Width).Append(',');
            sb.Append("\"height\":").Append(s.Height).Append(',');
            sb.Append("\"channels\":").Append(s.Channels).Append(',');
            sb.Append("\"classId\":").Append(s.ClassId).Append(',');
            pack.AppendPtr(sb, "imagePtr", "imageStride", s.Image ?? [], Math.Max(1, s.Width * Math.Max(1, s.Channels)));
            if (s.ReferenceImage is { Length: > 0 })
            {
                sb.Append(',');
                pack.AppendPtr(sb, "referencePtr", "referenceStride", s.ReferenceImage, Math.Max(1, s.Width * Math.Max(1, s.Channels)));
            }

            sb.Append('}');
        }

        sb.Append("]}");
        pack.Json = sb.ToString();
        return pack;
    }

    public static TrainBufferPack PinDetection(IReadOnlyList<DetectionTrainSample> samples)
    {
        var pack = new TrainBufferPack();
        var sb = new StringBuilder();
        sb.Append("{\"samples\":[");
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            int pixels = Math.Max(0, s.Width * s.Height);
            var ignore = NormalizeMask(s.Ignore, pixels);
            if (i > 0) sb.Append(',');
            sb.Append('{');
            sb.Append("\"width\":").Append(s.Width).Append(',');
            sb.Append("\"height\":").Append(s.Height).Append(',');
            sb.Append("\"channels\":").Append(s.Channels).Append(',');
            pack.AppendPtr(sb, "imagePtr", "imageStride", s.Image ?? [], Math.Max(1, s.Width * Math.Max(1, s.Channels)));
            sb.Append(',');
            pack.AppendPtr(sb, "ignorePtr", "ignoreStride", ignore, Math.Max(1, s.Width));
            sb.Append(",\"boxes\":[");
            for (int b = 0; b < s.Boxes.Count; b++)
            {
                var box = s.Boxes[b];
                if (b > 0) sb.Append(',');
                sb.Append("{\"classId\":").Append(box.ClassId)
                    .Append(",\"x\":").Append(box.X.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",\"y\":").Append(box.Y.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",\"w\":").Append(box.Width.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",\"h\":").Append(box.Height.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append('}');
            }

            sb.Append("]}");
        }

        sb.Append("]}");
        pack.Json = sb.ToString();
        return pack;
    }

    public static TrainBufferPack PinUnsupervised(IReadOnlyList<UnsupervisedTrainSample> samples)
    {
        var pack = new TrainBufferPack();
        var sb = new StringBuilder();
        sb.Append("{\"samples\":[");
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            if (i > 0) sb.Append(',');
            sb.Append('{');
            sb.Append("\"width\":").Append(s.Width).Append(',');
            sb.Append("\"height\":").Append(s.Height).Append(',');
            sb.Append("\"channels\":").Append(s.Channels).Append(',');
            int stride = s.Stride > 0 ? s.Stride : Math.Max(1, s.Width * Math.Max(1, s.Channels));
            pack.AppendPtr(sb, "imagePtr", "imageStride", s.Image ?? [], stride);
            sb.Append(",\"label\":\"").Append(s.Status == UnsupervisedImageStatus.Ng ? "NG" : "OK").Append('"');
            sb.Append('}');
        }

        sb.Append("]}");
        pack.Json = sb.ToString();
        return pack;
    }

    public static TrainBufferPack PinLocation(IReadOnlyList<LocationTrainSample> samples)
    {
        var pack = new TrainBufferPack();
        var sb = new StringBuilder("{\"samples\":[");
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            int pixels = Math.Max(0, s.Width * s.Height);
            if (i > 0) sb.Append(',');
            sb.Append('{');
            sb.Append("\"width\":").Append(s.Width).Append(',');
            sb.Append("\"height\":").Append(s.Height).Append(',');
            sb.Append("\"channels\":").Append(s.Channels).Append(',');
            pack.AppendPtr(sb, "imagePtr", "imageStride", s.Image ?? [], Math.Max(1, s.Width * Math.Max(1, s.Channels)));
            sb.Append(',');
            pack.AppendPtr(sb, "ignorePtr", "ignoreStride", NormalizeMask(s.Ignore, pixels), Math.Max(1, s.Width));
            sb.Append(",\"keypoints\":[");
            for (int p = 0; p < s.Points.Count; p++)
            {
                var pt = s.Points[p];
                if (p > 0) sb.Append(',');
                sb.Append("{\"classId\":").Append(pt.ClassId)
                    .Append(",\"x\":").Append(pt.X.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",\"y\":").Append(pt.Y.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",\"angle\":").Append(pt.AngleDeg.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",\"w\":").Append(pt.Width.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",\"h\":").Append(pt.Height.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append('}');
            }

            sb.Append("]}");
        }

        sb.Append("]}");
        pack.Json = sb.ToString();
        return pack;
    }

    public static TrainBufferPack PinOcr(IReadOnlyList<OcrTrainSample> samples)
    {
        var pack = new TrainBufferPack();
        var sb = new StringBuilder("{\"samples\":[");
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            if (i > 0) sb.Append(',');
            sb.Append('{');
            sb.Append("\"width\":").Append(s.Width).Append(',');
            sb.Append("\"height\":").Append(s.Height).Append(',');
            sb.Append("\"channels\":").Append(s.Channels).Append(',');
            pack.AppendPtr(sb, "imagePtr", "imageStride", s.Image ?? [], Math.Max(1, s.Width * Math.Max(1, s.Channels)));
            sb.Append(",\"chars\":[");
            for (int b = 0; b < s.Boxes.Count; b++)
            {
                var box = s.Boxes[b];
                if (b > 0) sb.Append(',');
                sb.Append("{\"classId\":").Append(box.ClassId)
                    .Append(",\"x\":").Append(box.X.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",\"y\":").Append(box.Y.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",\"w\":").Append(box.Width.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",\"h\":").Append(box.Height.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append('}');
            }

            sb.Append("]}");
        }

        sb.Append("]}");
        pack.Json = sb.ToString();
        return pack;
    }

    public static TrainBufferPack PinVlm(IReadOnlyList<VlmTrainSample> samples)
    {
        var pack = new TrainBufferPack();
        var sb = new StringBuilder();
        sb.Append("{\"samples\":[");
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            int pixels = Math.Max(0, s.Width * s.Height);
            if (i > 0) sb.Append(',');
            sb.Append('{');
            sb.Append("\"width\":").Append(s.Width).Append(',');
            sb.Append("\"height\":").Append(s.Height).Append(',');
            sb.Append("\"channels\":").Append(s.Channels).Append(',');
            pack.AppendPtr(sb, "imagePtr", "imageStride", s.Image ?? [], Math.Max(1, s.Width * Math.Max(1, s.Channels)));
            sb.Append(',');
            pack.AppendPtr(sb, "ignorePtr", "ignoreStride", NormalizeMask(s.Ignore, pixels), Math.Max(1, s.Width));
            sb.Append(",\"boxes\":[");
            for (int b = 0; b < s.Boxes.Count; b++)
            {
                var box = s.Boxes[b];
                if (b > 0) sb.Append(',');
                sb.Append("{\"classId\":").Append(box.ClassId)
                    .Append(",\"className\":\"").Append((box.ClassName ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"')
                    .Append(",\"x\":").Append(box.X.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",\"y\":").Append(box.Y.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",\"w\":").Append(box.Width.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",\"h\":").Append(box.Height.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append('}');
            }

            sb.Append("]}");
        }

        sb.Append("]}");
        pack.Json = sb.ToString();
        return pack;
    }

    public IntPtr Pin(byte[] data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        _pins.Add(handle);
        return handle.AddrOfPinnedObject();
    }

    public void AppendPtr(StringBuilder sb, string ptrKey, string strideKey, byte[] data, int stride)
    {
        var ptr = Pin(data);
        sb.Append('"').Append(ptrKey).Append("\":\"").Append(ptr.ToInt64()).Append("\",");
        sb.Append('"').Append(strideKey).Append("\":").Append(stride);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var pin in _pins)
        {
            if (pin.IsAllocated)
                pin.Free();
        }

        _pins.Clear();
    }

    private void AppendSegmentation(StringBuilder sb, IReadOnlyList<SegmentationTrainSample> samples)
    {
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            int pixels = Math.Max(0, s.Width * s.Height);
            var image = s.Image ?? [];
            var labelBytes = new byte[Math.Max(s.Label.Length, pixels) * 2];
            int labelCount = Math.Min(s.Label.Length, pixels);
            for (int p = 0; p < labelCount; p++)
            {
                labelBytes[p * 2] = (byte)(s.Label[p] & 0xFF);
                labelBytes[p * 2 + 1] = (byte)(s.Label[p] >> 8);
            }

            var focus = NormalizeMask(s.Focus, pixels);
            var ignore = NormalizeMask(s.Ignore, pixels);
            if (i > 0) sb.Append(',');
            sb.Append('{');
            sb.Append("\"width\":").Append(s.Width).Append(',');
            sb.Append("\"height\":").Append(s.Height).Append(',');
            sb.Append("\"channels\":").Append(s.Channels).Append(',');
            AppendPtr(sb, "imagePtr", "imageStride", image, Math.Max(1, s.Width * Math.Max(1, s.Channels)));
            sb.Append(',');
            AppendPtr(sb, "labelPtr", "labelStride", labelBytes, Math.Max(1, s.Width * 2));
            sb.Append(',');
            AppendPtr(sb, "focusPtr", "focusStride", focus, Math.Max(1, s.Width));
            sb.Append(',');
            AppendPtr(sb, "ignorePtr", "ignoreStride", ignore, Math.Max(1, s.Width));
            if (s.ReferenceImage is { Length: > 0 })
            {
                sb.Append(',');
                AppendPtr(sb, "referencePtr", "referenceStride", s.ReferenceImage, Math.Max(1, s.Width * Math.Max(1, s.Channels)));
            }

            sb.Append('}');
        }
    }

    private static byte[] NormalizeMask(byte[]? mask, int pixels)
    {
        if (pixels <= 0)
            return [];
        if (mask is { Length: var n } && n >= pixels)
            return mask;
        var filled = new byte[pixels];
        if (mask is { Length: > 0 })
            Buffer.BlockCopy(mask, 0, filled, 0, Math.Min(mask.Length, pixels));
        return filled;
    }
}

/// <summary>訓練前把樣本轉成模型通道，不改原始樣本陣列。</summary>
public static class TrainChannelPrepare
{
    public static void Apply(SegmentationTrainSample sample, int targetChannels)
    {
        var converted = ChannelLayoutConverter.ConvertForModel(
            sample.Image, sample.Width, sample.Height, sample.Width * Math.Max(1, sample.Channels),
            sample.Channels, targetChannels);
        sample.Image = converted.Data;
        sample.Channels = converted.Channels;
        if (sample.ReferenceImage is { Length: > 0 })
        {
            int srcCh = sample.ReferenceImage.Length >= sample.Width * sample.Height * 3 ? 3 : 1;
            var refConverted = ChannelLayoutConverter.ConvertForModel(
                sample.ReferenceImage, sample.Width, sample.Height, sample.Width * srcCh, srcCh, targetChannels);
            sample.ReferenceImage = refConverted.Data;
        }
    }
}
