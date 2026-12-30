using Newtonsoft.Json.Linq;

namespace VzAiStudio.Runtime.Pipeline
{
    /// <summary>推論後端抽象。正式執行走原生 DLL；單元測試可注入固定輸出以驗證座標與判定。</summary>
    internal interface IVzInferenceBackend
    {
        string Segment(string config, byte[] images, int count, int width, int height, int channels, float[] probabilities);
        string Run(VzPipelineStageKind kind, string config, byte[] image, int width, int height, int channels, float[]? map);
    }

    internal sealed class VzNativeBackend : IVzInferenceBackend
    {
        public static readonly VzNativeBackend Instance = new VzNativeBackend();

        public string Segment(string config, byte[] images, int count, int width, int height, int channels, float[] probabilities) =>
            VzNativeBridge.InferSegmentationBatch(config, images, count, width, height, channels, probabilities);

        public string Run(VzPipelineStageKind kind, string config, byte[] image, int w, int h, int c, float[]? map)
        {
            switch (kind)
            {
                case VzPipelineStageKind.Detection: return VzNativeBridge.InferDetection(config, image, w, h, c);
                case VzPipelineStageKind.Classification: return VzNativeBridge.InferClassification(config, image, w, h, c, map!);
                case VzPipelineStageKind.Location:
                case VzPipelineStageKind.AssemblyCheck: return VzNativeBridge.InferLocation(config, image, w, h, c);
                case VzPipelineStageKind.Ocr: return VzNativeBridge.InferOcr(config, image, w, h, c);
                case VzPipelineStageKind.UnsupervisedSegmentation: return VzNativeBridge.InferUnsuperSeg(config, image, w, h, c, map!);
                case VzPipelineStageKind.UnsupervisedAnomaly: return VzNativeBridge.InferUnsuperCls(config, image, w, h, c, map!);
                default: throw new VzRuntimeException($"不支援的流程階段種類：{kind}");
            }
        }
    }

    internal static class VzJ
    {
        public static double Num(JObject o, string key, double fallback = 0)
        {
            var t = o[key];
            return t != null && (t.Type == JTokenType.Float || t.Type == JTokenType.Integer) ? t.Value<double>() : fallback;
        }

        public static IEnumerable<JObject> Items(JObject o, params string[] keys)
        {
            foreach (var k in keys)
                if (o[k] is JArray a) return a.OfType<JObject>();
            return Array.Empty<JObject>();
        }
    }
}
