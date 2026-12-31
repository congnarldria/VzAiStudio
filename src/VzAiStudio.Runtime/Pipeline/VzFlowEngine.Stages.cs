using System.Diagnostics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VzAiStudio.Runtime.Shared.Anomaly;
using VzAiStudio.Runtime.Shared.Detection;
using VzAiStudio.Runtime.Shared.Judgment;
using VzAiStudio.Runtime.Shared.Segmentation;
using VzAiStudio.Runtime.Shared.Training;
using VzAiStudio.Runtime.Shared.Viewing;
using Frame = VzAiStudio.Runtime.Pipeline.VzImageOps.Frame;

namespace VzAiStudio.Runtime.Pipeline
{
    internal sealed partial class VzFlowEngine
    {
        private static byte[] ModelInput(Stage st, Frame f, out int channels)
        {
            channels = st.Flow.ImageChannels == 1 || st.Flow.ImageChannels == 3 ? st.Flow.ImageChannels : f.Channels;
            return channels == 1 ? f.Gray() : f.Rgb();
        }

        private static JObject ParseNative(string raw, Stage st, Ctx ctx, bool track = true)
        {
            JObject root;
            try { root = JObject.Parse(VzJsonSafe.Sanitize(raw)); }
            catch (JsonException ex) { throw new VzRuntimeException($"階段「{st.Spec.Name}」的推論結果無法解析：{ex.Message}", ex); }
            if (track) ctx.R.NativeElapsedMs += VzJ.Num(root, "elapsedMs", VzJ.Num(root, "totalMs"));
            if (ctx.KeepRaw)
            {
                string key = StageRawKey(st);
                if (!ctx.RawByStage.TryGetValue(key, out var list))
                    ctx.RawByStage[key] = list = new List<string>();
                list.Add(raw ?? "");
            }
            return root;
        }

        /// <summary>原生 JSON 物件的鍵：優先用階段名稱，空白時用識別碼。</summary>
        private static string StageRawKey(Stage st) =>
            string.IsNullOrWhiteSpace(st.Spec.Name) ? st.Spec.Id : st.Spec.Name;

        private void RunModel(Stage st, StageOut o, string json, Ctx ctx)
        {
            var node = new JudgmentNodeResult { NodeId = st.Spec.Id, DisplayName = st.Spec.Name ?? "", TypeId = st.Flow.TypeId ?? "" };
            if (_judging) ctx.Nodes.Add(node);
            for (int i = 0; i < o.Views.Count; i++) o.Found.Add(new List<Found>());

            var kind = st.Spec.Kind;
            if (kind == VzPipelineStageKind.Segmentation)
            {
                RunSegmentation(st, o, json, ctx);
            }
            else
            {
                var classes = new List<VzClassResult>();
                var points = new List<JudgmentLocation>();
                var pointIds = new List<int>();
                for (int i = 0; i < o.Views.Count; i++)
                {
                    ctx.Token.ThrowIfCancellationRequested();
                    var v = o.Views[i];
                    var preSw = Stopwatch.StartNew();
                    var pixels = ModelInput(st, v.F!, out int ch);
                    bool needMap = kind == VzPipelineStageKind.Classification || kind == VzPipelineStageKind.UnsupervisedSegmentation || kind == VzPipelineStageKind.UnsupervisedAnomaly;
                    float[]? map = needMap ? new float[checked(v.T.Width * v.T.Height)] : null;
                    ctx.PreprocessMs += preSw.Elapsed.TotalMilliseconds;
                    var inferSw = Stopwatch.StartNew();
                    var root = ParseNative(_backend.Run(kind, json, pixels, v.T.Width, v.T.Height, ch, map), st, ctx);
                    ctx.InferMs += inferSw.Elapsed.TotalMilliseconds;
                    var postSw = Stopwatch.StartNew();
                    var found = o.Found[i];
                    switch (kind)
                    {
                        case VzPipelineStageKind.UnsupervisedSegmentation:
                            foreach (var r in UnsupervisedSegPostProcess.Apply(map!, v.T.Width, v.T.Height, st.USeg!).Regions)
                                found.Add(FromRegion(1, "缺陷", r.MinX, r.MinY, r.MaxX, r.MaxY, r.Area, r.LongSide, r.ShortSide, r.Score, r.Score, r.PixelIndices));
                            break;
                        case VzPipelineStageKind.Detection:
                        {
                            var raw = VzJ.Items(root, "boxes").Select(b => new DetectionBox
                            {
                                ClassId = (byte)VzJ.Num(b, "classId", 1), Score = VzJ.Num(b, "score"),
                                X = VzJ.Num(b, "x"), Y = VzJ.Num(b, "y"), Width = VzJ.Num(b, "w"), Height = VzJ.Num(b, "h")
                            }).ToList();
                            foreach (var b in DetectionNmsEngine.Apply(raw, st.Det!).OrderBy(b => b.Y).ThenBy(b => b.X))
                                found.Add(FromBox(b.ClassId, st.Name(b.ClassId), b.X, b.Y, b.Width, b.Height, b.Score));
                            break;
                        }
                        case VzPipelineStageKind.Classification:
                        case VzPipelineStageKind.UnsupervisedAnomaly:
                        {
                            var cr = new VzClassResult { StageId = st.Spec.Id, InstanceIndex = v.Instance, Rect = v.T.MapRect(0, 0, v.T.Width, v.T.Height, ctx.Image.Width, ctx.Image.Height) };
                            if (kind == VzPipelineStageKind.Classification)
                            {
                                cr.ClassId = (int)VzJ.Num(root, "classId", 1);
                                cr.ClassName = st.Name(cr.ClassId);
                                cr.Score = VzJ.Num(root, "confidence");
                                cr.IsNg = IsNgClass(cr.ClassName);
                            }
                            else
                            {
                                cr.Score = VzJ.Num(root, "score");
                                cr.IsNg = cr.Score >= st.NgThreshold;
                                cr.ClassName = cr.IsNg ? "NG" : "OK";
                            }
                            if (cr.IsNg) ctx.Reasons.Add($"「{st.Spec.Name}」判定為 {cr.ClassName}。");
                            classes.Add(cr);
                            ctx.R.Classifications.Add(cr);
                            break;
                        }
                        case VzPipelineStageKind.Ocr:
                            foreach (var b in VzJ.Items(root, "chars", "boxes"))
                            {
                                int id = (int)VzJ.Num(b, "classId", 1);
                                // 調色盤中未啟用的字元不會匯出，這裡略過。
                                if (st.Names.Count > 0 && !st.Names.ContainsKey(id)) continue;
                                found.Add(FromBox(id, b.Value<string>("text") ?? st.Name(id), VzJ.Num(b, "x"), VzJ.Num(b, "y"), VzJ.Num(b, "w", VzJ.Num(b, "width")), VzJ.Num(b, "h", VzJ.Num(b, "height")), VzJ.Num(b, "score")));
                            }
                            found.Sort((p, q) => p.X.CompareTo(q.X));
                            break;
                        default:
                            foreach (var b in VzJ.Items(root, "points", "keypoints"))
                            {
                                int id = Math.Max(1, Math.Min(255, (int)VzJ.Num(b, "classId", 1)));
                                double w = VzJ.Num(b, "w", VzJ.Num(b, "width", 8)), h = VzJ.Num(b, "h", VzJ.Num(b, "height", w));
                                double x = VzJ.Num(b, "x"), y = VzJ.Num(b, "y");
                                var f = FromBox(id, st.Name(id), x - w / 2, y - h / 2, w, h, VzJ.Num(b, "score", 1));
                                f.Angle = VzJ.Num(b, "angleDeg", VzJ.Num(b, "angle"));
                                found.Add(f);
                                v.T.ToOriginal(x, y, out double ox, out double oy);
                                points.Add(new JudgmentLocation { NodeId = st.Spec.Id, ClassName = f.Name, X = ox, Y = oy, AngleDeg = f.Angle + v.T.AngleDeg, Score = f.Score, Width = w, Height = h, InstanceIndex = v.Instance });
                                pointIds.Add(id);
                            }
                            break;
                    }
                    ctx.PostprocessMs += postSw.Elapsed.TotalMilliseconds;
                }
                var finishSw = Stopwatch.StartNew();
                FinishModule(st, o, node, classes, points, pointIds, ctx);
                ctx.PostprocessMs += finishSw.Elapsed.TotalMilliseconds;
            }
            node.IsLocateTarget = st.Flow.Role == VzStageRole.Instance;
            var cropSt = CropOf(st);
            if (cropSt != null && _judging)
            {
                node.PerInstance = true;
                ctx.Scoped[node.NodeId] = ctx.Out.TryGetValue(cropSt.Spec.Id, out var co) ? co.Views.Select(v => v.Instance).Where(k => k >= 0).ToList() : new List<int>();
            }
            for (int i = 0; i < o.Views.Count; i++)
                foreach (var f in o.Found[i]) Emit(st, o.Views[i], f, node, ctx);
            // 定位目標階段後面沒有動態裁切時，也要回報找不到個體。
            if (st.Flow.Role == VzStageRole.Instance && kind != VzPipelineStageKind.Location && kind != VzPipelineStageKind.AssemblyCheck && kind != VzPipelineStageKind.Ocr
                && _config.NgWhenNoInstance != false && o.Views.Count > 0 && o.Found.All(f => f.Count == 0)
                && !_stages.Any(s => s.Flow.Crop != null && s.Flow.Crop.Mode == VzCropMode.Components && string.Equals(s.Flow.InputStageId, st.Spec.Id, StringComparison.OrdinalIgnoreCase)))
                ctx.Reasons.Add($"「{st.Spec.Name}」找不到個體。");
            if (kind == VzPipelineStageKind.Ocr && node.OcrChars.Count > 0)
                node.OcrStrings.Add(string.Concat(node.OcrChars.Select(c => c.Text)));
            if (_judging)
                node.ClassNames = node.Regions.Select(r => r.ClassName).Concat(node.Locations.Select(l => l.ClassName))
                    .Concat(node.ClassResult == null ? new string[0] : new[] { node.ClassResult.ClassName })
                    .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static void FinishModule(Stage st, StageOut o, JudgmentNodeResult node, List<VzClassResult> classes, List<JudgmentLocation> points, List<int> ids, Ctx ctx)
        {
            var kind = st.Spec.Kind;
            if (kind == VzPipelineStageKind.Classification || kind == VzPipelineStageKind.UnsupervisedAnomaly)
            {
                var pick = classes.Where(c => c.IsNg).OrderByDescending(c => c.Score).FirstOrDefault() ?? classes.OrderByDescending(c => c.Score).FirstOrDefault();
                foreach (var c in classes)
                    if (c.InstanceIndex >= 0)
                        node.InstanceClasses.Add(new JudgmentClassResult { NodeId = st.Spec.Id, ClassName = c.ClassName, Judgment = c.ClassName, Score = c.Score, InstanceIndex = c.InstanceIndex });
                node.ClassResult = new JudgmentClassResult { NodeId = st.Spec.Id, ClassName = pick?.ClassName ?? "", Judgment = pick?.ClassName ?? "", Score = pick?.Score ?? 0 };
                return;
            }
            if (o.Views.Count == 0) return;
            if (kind == VzPipelineStageKind.AssemblyCheck && st.Flow.LayoutExpectations != null)
            {
                foreach (var e in st.Flow.LayoutExpectations)
                {
                    int n = 0;
                    for (int i = 0; i < points.Count; i++)
                        if (ids[i] == e.ClassId && points[i].X >= e.X0 && points[i].X <= e.X1 && points[i].Y >= e.Y0 && points[i].Y <= e.Y1) n++;
                    if (n != e.ExpectedCount) ctx.Reasons.Add($"「{st.Spec.Name}」{e.RegionName} 類別{e.ClassId} 期望 {e.ExpectedCount} 實際 {n}。");
                }
            }
            else if ((kind == VzPipelineStageKind.Ocr || kind == VzPipelineStageKind.Location || kind == VzPipelineStageKind.AssemblyCheck) && o.Found.All(f => f.Count == 0))
                ctx.Reasons.Add($"「{st.Spec.Name}」沒有找到任何結果。");
            node.Locations.AddRange(points);
        }

        private void RunSegmentation(Stage st, StageOut o, string json, Ctx ctx)
        {
            var cfg = st.Seg!;
            var inputs = new Frame[o.Views.Count];
            var maps = new ProbabilityMap?[o.Views.Count];
            var plain = new List<int>();
            for (int i = 0; i < o.Views.Count; i++)
            {
                ctx.Token.ThrowIfCancellationRequested();
                var preSw = Stopwatch.StartNew();
                var srcPx = ModelInput(st, o.Views[i].F!, out int ch);
                ctx.TrackBytes(srcPx, o.Views[i].F!.Data);
                int w = o.Views[i].T.Width, h = o.Views[i].T.Height;
                var px = SegmentationColorPreprocess.Apply(srcPx, w, h, ch, st.Preprocess);
                ctx.TrackBytes(px, srcPx);
                if (st.Preprocess != SegmentationColorPreprocessMode.StandardRgb && px.Length >= checked(w * h * 3)) ch = 3;
                // 分桶補邊預設關閉。若開啟，只在右下補 0，不改變原像素，推論後再裁回。
                if (_config.CropPadMultiple > 1)
                {
                    VzCropBucket.PadSize(w, h, _config.CropPadMultiple, out int pw, out int ph);
                    if (pw != w || ph != h)
                    {
                        px = VzCropBucket.Pad(px, w, h, ch, pw, ph);
                        w = pw; h = ph;
                    }
                }
                inputs[i] = new Frame(w, h, ch, px);
                ctx.PreprocessMs += preSw.Elapsed.TotalMilliseconds;
                var tileSw = Stopwatch.StartNew();
                maps[i] = SegmentTiled(st, inputs[i], json, ctx);
                if (maps[i] != null) ctx.InferMs += tileSw.Elapsed.TotalMilliseconds;
                if (maps[i] == null) plain.Add(i);
            }
            // 同尺寸的裁切圖合併成批次一次推論。
            foreach (var g in plain.GroupBy(i => (inputs[i].Width, inputs[i].Height, inputs[i].Channels)))
            {
                var idx = g.ToList();
                var inferSw = Stopwatch.StartNew();
                var res = SegmentBatch(st, json, idx.Select(i => inputs[i].Data).ToList(), g.Key.Item1, g.Key.Item2, g.Key.Item3, ctx);
                ctx.InferMs += inferSw.Elapsed.TotalMilliseconds;
                for (int k = 0; k < idx.Count; k++) maps[idx[k]] = res[k];
            }
            for (int i = 0; i < o.Views.Count; i++)
            {
                ctx.Token.ThrowIfCancellationRequested();
                var postSw = Stopwatch.StartNew();
                var map = maps[i]!;
                int origW = o.Views[i].T.Width, origH = o.Views[i].T.Height;
                if (map.Width != origW || map.Height != origH)
                {
                    map = new ProbabilityMap
                    {
                        Width = origW,
                        Height = origH,
                        NumClasses = map.NumClasses,
                        Scores = VzCropBucket.CropScores(map.Scores, map.NumClasses, map.Width, map.Height, origW, origH)
                    };
                }
                byte[]? gray = cfg.MinBackgroundGrayDiff > 0 || st.NeedJudgment ? o.Views[i].F!.Gray() : null;
                                foreach (var r in SegmentationThresholdEngine.Apply(map, cfg, gray).Regions)
                {
                    double max = r.Score;
                    int baseIdx = r.ClassId * map.Width * map.Height;
                    var ids = r.PixelIndices;
                    for (int k = 0; k < ids.Count; k++) { float s = map.Scores[baseIdx + ids[k]]; if (s > max) max = s; }
                    o.Found[i].Add(FromRegion(r.ClassId, st.Name(r.ClassId), r.MinX, r.MinY, r.MaxX, r.MaxY, r.Area, r.LongSide, r.ShortSide, r.Score, max, ids));
                }
                ctx.PostprocessMs += postSw.Elapsed.TotalMilliseconds;
            }
        }

        private ProbabilityMap? SegmentTiled(Stage st, Frame f, string json, Ctx ctx)
        {
            if (st.Tiling != null)
            {
                var tiles = SegmentationTileEngine.GenerateGrid(f.Width, f.Height, st.Tiling);
                if (tiles.Count == 1 && tiles[0].Width == f.Width && tiles[0].Height == f.Height) return null;
                var preds = new List<(SegmentationTileRect, ProbabilityMap)>(tiles.Count);
                foreach (var g in tiles.GroupBy(t => (t.Width, t.Height)))
                {
                    var items = g.ToList();
                    var res = SegmentBatch(st, json, items.Select(t => SegmentationTileEngine.CropImage(f.Data, f.Width, f.Height, f.Channels, t)).ToList(), g.Key.Item1, g.Key.Item2, f.Channels, ctx);
                    for (int i = 0; i < items.Count; i++) preds.Add((items[i], res[i]));
                }
                return SegmentationTileEngine.Stitch(f.Width, f.Height, st.Classes, preds, st.Tiling.TileOverlap);
            }
            var split = st.Seg!.AutoSplit;
            if (!split.Enabled || (f.Width <= split.TileWidth && f.Height <= split.TileHeight)) return null;
            var crops = AutoTilingEngine.Generate(f.Width, f.Height, split).Select(t =>
            {
                int x0 = Math.Max(0, Math.Min(f.Width - 1, (int)Math.Round(t.X)));
                int y0 = Math.Max(0, Math.Min(f.Height - 1, (int)Math.Round(t.Y)));
                int tw = Math.Max(1, Math.Min(f.Width - x0, (int)Math.Round(t.Width)));
                int th = Math.Max(1, Math.Min(f.Height - y0, (int)Math.Round(t.Height)));
                var d = VzImageOps.Extract(f, VzViewTransform.Identity(f.Width, f.Height).Translate(x0, y0, tw, th), ctx.RentBytes).Data;
                return (Tile: t, Data: d, W: tw, H: th);
            });
            var list = new List<TileProbabilityStitcher.TilePrediction>();
            foreach (var g in crops.GroupBy(c => (c.W, c.H)))
            {
                var items = g.ToList();
                var res = SegmentBatch(st, json, items.Select(c => c.Data).ToList(), g.Key.Item1, g.Key.Item2, f.Channels, ctx);
                for (int i = 0; i < items.Count; i++) list.Add(new TileProbabilityStitcher.TilePrediction { Tile = items[i].Tile, Map = res[i] });
            }
            return TileProbabilityStitcher.Stitch(f.Width, f.Height, st.Classes, list);
        }

        private List<ProbabilityMap> SegmentBatch(Stage st, string json, List<byte[]> imgs, int w, int h, int ch, Ctx ctx)
        {
            var maps = new List<ProbabilityMap>(imgs.Count);
            int one = checked(w * h * ch), oneP = checked(st.Classes * w * h);
            // 機率圖每批控制在約 128 MB 內。
            int chunk = Math.Max(1, Math.Min(st.Batch, (32 << 20) / oneP));
            for (int off = 0; off < imgs.Count; off += chunk)
            {
                ctx.Token.ThrowIfCancellationRequested();
                int n = Math.Min(chunk, imgs.Count - off);
                byte[] packed = imgs[off];
                if (n > 1)
                {
                    packed = ctx.RentBytes(checked(n * one));
                    for (int i = 0; i < n; i++) Buffer.BlockCopy(imgs[off + i], 0, packed, i * one, one);
                }
                // 機率圖改走執行緒區域池，避免每張圖都配置大型物件堆積。
                int probNeed = n * oneP;
                var probs = ctx.RentFloats(probNeed);
                var root = ParseNative(_backend.Segment(json, packed, n, w, h, ch, probs), st, ctx);
                ctx.AnyCall = true;
                var hit = root["modelCacheHit"];
                if (hit == null || hit.Type != JTokenType.Boolean || !hit.Value<bool>()) ctx.AllCached = false;
                for (int i = 0; i < n; i++)
                {
                    var s = probs;
                    if (n > 1)
                    {
                        s = ctx.RentFloats(oneP);
                        Buffer.BlockCopy(probs, i * oneP * 4, s, 0, oneP * 4);
                    }
                    maps.Add(new ProbabilityMap { Width = w, Height = h, NumClasses = st.Classes, Scores = s });
                }
            }
            return maps;
        }

        private static Found FromRegion(int id, string name, int x0, int y0, int x1, int y1, int area, double l, double s, double score, double max, IReadOnlyList<int>? px) => new Found
        {
            C = new VzComponent { ClassId = id, MinX = x0, MinY = y0, MaxX = x1, MaxY = y1, Area = area, Pixels = px },
            X = x0, Y = y0, W = Math.Max(1, x1 - x0 + 1), H = Math.Max(1, y1 - y0 + 1), Long = l, Short = s, Score = score, MaxScore = max, Name = name
        };

        private static Found FromBox(int id, string name, double x, double y, double w, double h, double score)
        {
            int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
            return new Found
            {
                C = new VzComponent { ClassId = id, MinX = x0, MinY = y0, MaxX = Math.Max(x0, (int)Math.Ceiling(x + w) - 1), MaxY = Math.Max(y0, (int)Math.Ceiling(y + h) - 1), Area = Math.Max(1, (int)Math.Round(w * h)) },
                X = x, Y = y, W = w, H = h, Long = Math.Max(w, h), Short = Math.Min(w, h), Score = score, MaxScore = score, Name = name
            };
        }

        private static void Emit(Stage st, View v, Found f, JudgmentNodeResult node, Ctx ctx)
        {
            var t = v.T;
            int W = ctx.Image.Width, H = ctx.Image.Height;
            var kind = st.Spec.Kind;
            var rect = t.MapRect(f.X, f.Y, f.W, f.H, W, H);
            bool aligned = t.IsAxisAligned;
            List<int>? mapped = null;
            var px = f.C.Pixels;
            if (px != null && px.Count > 0)
            {
                if (aligned)
                {
                    if (ctx.Masks || st.NeedStats)
                    {
                        mapped = new List<int>(px.Count);
                        for (int i = 0; i < px.Count; i++)
                        {
                            int x = px[i] % t.Width + t.OffsetX, y = px[i] / t.Width + t.OffsetY;
                            if (x >= 0 && y >= 0 && x < W && y < H) mapped.Add(y * W + x);
                        }
                    }
                }
                else
                {
                    // 旋轉視圖：用實際像素反查原圖，外框比直接旋轉外接矩形緊。
                    var set = new HashSet<int>(px);
                    mapped = new List<int>(px.Count);
                    int x0 = W, y0 = H, x1 = -1, y1 = -1;
                    for (int y = rect.Y; y < rect.Bottom; y++)
                        for (int x = rect.X; x < rect.Right; x++)
                        {
                            t.ToView(x + 0.5, y + 0.5, out double vx, out double vy);
                            int ix = (int)Math.Floor(vx), iy = (int)Math.Floor(vy);
                            if (ix < 0 || iy < 0 || ix >= t.Width || iy >= t.Height || !set.Contains(iy * t.Width + ix)) continue;
                            mapped.Add(y * W + x);
                            if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y;
                        }
                    if (x1 >= 0) rect = new VzRect(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
                }
            }
            VzMask? mask = null;
            if (ctx.Masks && mapped != null)
            {
                var data = new byte[rect.Width * rect.Height];
                foreach (int i in mapped) data[(i / W - rect.Y) * rect.Width + i % W - rect.X] = 255;
                mask = new VzMask(rect, data);
            }

            if (st.Flow.Role == VzStageRole.Instance)
            {
                f.Instance = new VzInstanceResult { Index = ctx.R.Instances.Count, ParentIndex = v.Instance, StageId = st.Spec.Id, ClassId = f.C.ClassId, ClassName = f.Name, Rect = rect, Area = f.C.Area, Score = f.Score, AngleDeg = f.Angle, Mask = mask };
                ctx.R.Instances.Add(f.Instance);
            }
            else
            {
                ctx.R.Defects.Add(new VzDefectRegion { InstanceIndex = v.Instance, StageId = st.Spec.Id, ClassId = f.C.ClassId, ClassName = f.Name, AreaPixels = f.C.Area, Score = f.Score, MeanProbability = f.Score, MaxProbability = f.MaxScore, X = rect.X, Y = rect.Y, Width = rect.Width, Height = rect.Height, Mask = mask });
                ctx.DefectCount++;
                for (int p = v.Instance; p >= 0; p = ctx.R.Instances[p].ParentIndex) ctx.R.Instances[p].DefectCount++;
            }

            if (!st.NeedJudgment || kind == VzPipelineStageKind.Location || kind == VzPipelineStageKind.AssemblyCheck) return;
            double jx = aligned ? f.X + t.OffsetX : rect.X, jy = aligned ? f.Y + t.OffsetY : rect.Y;
            double jw = aligned ? f.W : rect.Width, jh = aligned ? f.H : rect.Height;
            if (kind == VzPipelineStageKind.Ocr)
            {
                node.OcrChars.Add(new JudgmentOcrChar { InstanceIndex = v.Instance, NodeId = st.Spec.Id, Text = f.Name, ClassName = f.Name, X = jx, Y = jy, Width = jw, Height = jh, Score = f.Score });
                return;
            }
            bool isMask = px != null;
            node.Regions.Add(new JudgmentRegion
            {
                InstanceIndex = v.Instance, NodeId = st.Spec.Id, ClassName = f.Name, X = jx, Y = jy, Width = jw, Height = jh,
                Area = isMask ? f.C.Area : Math.Max(0, jw) * Math.Max(0, jh),
                LongSide = isMask ? f.Long : Math.Max(jw, jh), ShortSide = isMask ? f.Short : Math.Min(jw, jh),
                CenterX = jx + (isMask ? (jw - 1) : jw) * 0.5, CenterY = jy + (isMask ? (jh - 1) : jh) * 0.5,
                Score = f.Score, PixelIndices = st.NeedStats && mapped != null ? mapped : new List<int>()
            });
        }
    }
}
