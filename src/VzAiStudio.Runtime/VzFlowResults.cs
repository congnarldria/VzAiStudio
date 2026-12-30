using Newtonsoft.Json;

namespace VzAiStudio.Runtime
{
    /// <summary>軸對齊矩形（像素）。X、Y 為左上角，Width、Height 為涵蓋的像素數。</summary>
    public readonly struct VzRect : IEquatable<VzRect>
    {
        public VzRect(int x, int y, int width, int height) { X = x; Y = y; Width = width; Height = height; }
        public int X { get; }
        public int Y { get; }
        public int Width { get; }
        public int Height { get; }
        /// <summary>右邊界（不含）。</summary>
        [JsonIgnore] public int Right => X + Width;
        /// <summary>下邊界（不含）。</summary>
        [JsonIgnore] public int Bottom => Y + Height;

        public bool Equals(VzRect o) => X == o.X && Y == o.Y && Width == o.Width && Height == o.Height;
        public override bool Equals(object? obj) => obj is VzRect r && Equals(r);
        public override int GetHashCode() { unchecked { return ((X * 397 ^ Y) * 397 ^ Width) * 397 ^ Height; } }
        public static bool operator ==(VzRect a, VzRect b) => a.Equals(b);
        public static bool operator !=(VzRect a, VzRect b) => !a.Equals(b);
        public override string ToString() => $"({X}, {Y}, {Width}, {Height})";
    }

    /// <summary>只涵蓋外框範圍的二值遮罩。Data 逐列排列，255 表示屬於該區域。</summary>
    public sealed class VzMask
    {
        public VzMask(VzRect bounds, byte[] data) { Bounds = bounds; Data = data; }
        /// <summary>遮罩左上角在原圖的位置與大小。</summary>
        public VzRect Bounds { get; }
        public byte[] Data { get; }

        /// <summary>原圖座標 (x, y) 是否落在遮罩內。</summary>
        public bool Contains(int x, int y)
        {
            int lx = x - Bounds.X, ly = y - Bounds.Y;
            return lx >= 0 && ly >= 0 && lx < Bounds.Width && ly < Bounds.Height && Data[ly * Bounds.Width + lx] != 0;
        }
    }

    /// <summary>第一段分割找出的一個個體（例如一顆螺絲）。</summary>
    public sealed class VzInstanceResult
    {
        /// <summary>個體索引，從 0 開始，依掃描順序（由上而下、由左而右）。</summary>
        public int Index { get; set; }
        /// <summary>多層裁切時的上層個體索引；沒有則為 -1。</summary>
        public int ParentIndex { get; set; } = -1;
        public string StageId { get; set; } = "";
        public int ClassId { get; set; }
        public string ClassName { get; set; } = "";
        /// <summary>原圖座標的軸對齊外框（不含裁切餘量）。</summary>
        public VzRect Rect { get; set; }
        /// <summary>實際送入下一段的裁切範圍（含餘量，原圖座標）。沒有裁切時為空矩形。</summary>
        public VzRect CropRect { get; set; }
        public int Area { get; set; }
        public double Score { get; set; }
        /// <summary>裁切使用的旋轉角度；未旋轉為 0。</summary>
        public double AngleDeg { get; set; }
        /// <summary>此個體底下的缺陷數量。</summary>
        public int DefectCount { get; set; }
        /// <summary>此個體是否合格。預設看有沒有缺陷；綜合判定採逐一個體條件時依條件判定。</summary>
        public bool IsOk { get; set; } = true;
        /// <summary>此個體的判定類別，預設為 OK 或 NG。</summary>
        public string DecisionClass { get; set; } = "OK";
        [JsonIgnore] public VzMask? Mask { get; set; }
        internal bool Judged;
    }

    /// <summary>分類或非監督分類的結果。</summary>
    public sealed class VzClassResult
    {
        public string StageId { get; set; } = "";
        public int InstanceIndex { get; set; } = -1;
        public int ClassId { get; set; }
        public string ClassName { get; set; } = "";
        public double Score { get; set; }
        public bool IsNg { get; set; }
        public VzRect Rect { get; set; }
    }

    /// <summary><see cref="VzModelSession.Run(VzCameraImage, VzRunOptions?)"/> 的選項。</summary>
    public sealed class VzRunOptions
    {
        /// <summary>是否回傳個體與缺陷遮罩，預設 false 以節省時間與記憶體。</summary>
        public bool ReturnMasks { get; set; }
        /// <summary>在階段與視圖之間檢查；取消時擲出 <see cref="OperationCanceledException"/>。</summary>
        public CancellationToken CancellationToken { get; set; }
        /// <summary>
        /// 是否保留各階段原生 JSON，預設 true。false 時結果的 RawNativeJson 為空字串，可省記憶體。
        /// 若 runtime_config.json 的 keepRawNativeJson 也是 false，同樣不保留。
        /// </summary>
        public bool KeepRawNativeJson { get; set; } = true;
    }
}
