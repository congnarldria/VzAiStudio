// 共用 Core 原始碼時補上的最小替身；只提供被引用到的成員。
namespace VzAiStudio.Runtime.Shared.IO { internal static class VzIoPlaceholder { } }
namespace VzAiStudio.Runtime.Shared.Format { internal static class VzFormatPlaceholder { } }
namespace VzAiStudio.Runtime.Shared.Imaging { internal static class VzImagingPlaceholder { } }
namespace VzAiStudio.Runtime.Shared.Models { internal static class VzModelsPlaceholder { } }
namespace VzAiStudio.Runtime.Shared.Services { internal static class VzServicesPlaceholder { } }
namespace VzAiStudio.Runtime.Shared.Flow
{
    internal static class ToolRegistry { public const string InputTypeId = "input"; }
}
namespace VzAiStudio.Runtime.Shared.Segmentation
{
    internal sealed class RgbImageBuffer
    {
        public int Width { get; set; } public int Height { get; set; } public byte[] GrayPixels { get; set; } = [];
        public byte Gray(int x, int y) => GrayPixels[y * Width + x];
    }
}
namespace VzAiStudio.Runtime.Shared.Training
{
    // 僅供訓練設定型別編譯，產線推論不會用到。
    internal static class PretrainedWeightsLoader
    {
        public const double DefaultFineTuneLrScale = 0.25;
        public static double ClampFineTuneLrScale(double scale) => double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0 ? DefaultFineTuneLrScale : Math.Max(0.01, Math.Min(2.0, scale));
    }
}
namespace VzAiStudio.Runtime.Shared.Exceptions
{
    internal sealed class StudioException : VzRuntimeException { public StudioException(string message) : base(message) { } }
}
namespace VzAiStudio.Runtime.Shared.Viewing
{
    // 分割自動切塊不帶視圖遮罩，這裡只補足編譯所需型別。
    internal readonly record struct ViewPoint(double X, double Y);
    internal sealed class ViewMaskRegion { }
    internal static class ViewMaskEngine
    {
        public static bool IsTileFullyMasked(AutoSplitTile tile, double w, double h, IReadOnlyList<ViewMaskRegion> masks, bool invert) => false;
    }
    internal static class ViewGeometry
    {
        public const double Epsilon = 1e-9;
        public static void EnsureFinite(double value, string roleName)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                throw new VzAiStudio.Runtime.Shared.Exceptions.StudioException($"{roleName}不是有效數值。");
        }
    }
}
