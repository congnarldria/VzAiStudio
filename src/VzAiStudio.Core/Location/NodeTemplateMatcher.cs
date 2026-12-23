namespace VzAiStudio.Core.Location;

/// <summary>節點模板匹配：漏檢少者優先、不重複匹配，輸出 2D 姿態。</summary>
public static class NodeTemplateMatcher
{
    public const int AbsoluteMaxMissing = 3;

    public static List<Pose2D> Match(NodeTemplate template, IReadOnlyList<LocationPoint> detected)
    {
        ArgumentNullException.ThrowIfNull(template);
        detected ??= [];
        int maxMissing = Math.Clamp(template.MaxMissing, 0, AbsoluteMaxMissing);
        int keep = Math.Max(1, template.KeepCount);
        var nodes = template.Nodes ?? [];
        if (nodes.Count < 2)
            return [];

        var candidates = new List<Pose2D>();
        var usedGlobal = new bool[detected.Count];
        Search(template, nodes, detected, usedGlobal, maxMissing, candidates);

        return candidates
            .OrderBy(p => p.MissingNodes)
            .ThenBy(p => p.Error)
            .Take(keep)
            .ToList();
    }

    public static NodeTemplate FromPoints(string name, IReadOnlyList<LocationPoint> points)
    {
        var template = new NodeTemplate { Name = string.IsNullOrWhiteSpace(name) ? "節點模板" : name.Trim() };
        int i = 1;
        foreach (var p in points)
        {
            template.Nodes.Add(new NodeTemplateNode
            {
                NodeIndex = i++,
                ClassId = p.ClassId,
                Cx = p.X,
                Cy = p.Y
            });
        }

        if (points.Count >= 2)
        {
            double dx = points[1].X - points[0].X;
            double dy = points[1].Y - points[0].Y;
            template.AngleDeg = Math.Atan2(dy, dx) * 180.0 / Math.PI;
        }

        return template;
    }

    private static void Search(
        NodeTemplate template,
        IReadOnlyList<NodeTemplateNode> nodes,
        IReadOnlyList<LocationPoint> detected,
        bool[] used,
        int maxMissing,
        List<Pose2D> output)
    {
        // 以漏檢數由少到多搜尋，找到足夠候選即停止擴張。
        for (int missing = 0; missing <= maxMissing; missing++)
        {
            int need = nodes.Count - missing;
            if (need < 2)
                continue;
            foreach (var subset in Combinations(nodes.Count, need))
            {
                TryAssign(template, nodes, detected, used, subset, missing, output);
            }

            if (output.Count >= Math.Max(1, template.KeepCount) * 4)
                break;
        }
    }

    private static void TryAssign(
        NodeTemplate template,
        IReadOnlyList<NodeTemplateNode> nodes,
        IReadOnlyList<LocationPoint> detected,
        bool[] used,
        IReadOnlyList<int> subset,
        int missing,
        List<Pose2D> output)
    {
        var classBuckets = subset
            .Select(i => nodes[i])
            .GroupBy(n => n.ClassId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var detectedByClass = new Dictionary<byte, List<int>>();
        for (int i = 0; i < detected.Count; i++)
        {
            if (used[i])
                continue;
            if (!detectedByClass.TryGetValue(detected[i].ClassId, out var list))
            {
                list = [];
                detectedByClass[detected[i].ClassId] = list;
            }

            list.Add(i);
        }

        foreach (var pair in classBuckets)
        {
            if (!detectedByClass.TryGetValue(pair.Key, out var pool) || pool.Count < pair.Value.Count)
                return;
        }

        // 以第一個節點類別的候選點當錨，其餘同類依最近鄰貪婪對應，避免組合爆炸。
        var first = nodes[subset[0]];
        if (!detectedByClass.TryGetValue(first.ClassId, out var anchors))
            return;

        foreach (var anchor in anchors)
        {
            var assignment = new int[subset.Count];
            Array.Fill(assignment, -1);
            var localUsed = (bool[])used.Clone();
            assignment[0] = anchor;
            localUsed[anchor] = true;
            bool ok = true;
            for (int s = 1; s < subset.Count; s++)
            {
                var node = nodes[subset[s]];
                if (!detectedByClass.TryGetValue(node.ClassId, out var pool))
                {
                    ok = false;
                    break;
                }

                int best = -1;
                double bestD = double.MaxValue;
                double expectX = detected[anchor].X + (node.Cx - first.Cx);
                double expectY = detected[anchor].Y + (node.Cy - first.Cy);
                foreach (var idx in pool)
                {
                    if (localUsed[idx])
                        continue;
                    double dx = detected[idx].X - expectX, dy = detected[idx].Y - expectY;
                    double d = dx * dx + dy * dy;
                    if (d < bestD)
                    {
                        bestD = d;
                        best = idx;
                    }
                }

                if (best < 0)
                {
                    ok = false;
                    break;
                }

                assignment[s] = best;
                localUsed[best] = true;
            }

            if (!ok)
                continue;

            var src = new List<(double X, double Y)>();
            var dst = new List<(double X, double Y)>();
            for (int s = 0; s < subset.Count; s++)
            {
                src.Add((nodes[subset[s]].Cx, nodes[subset[s]].Cy));
                dst.Add((detected[assignment[s]].X, detected[assignment[s]].Y));
            }

            SimilarityTransform2D.Result tf;
            try
            {
                tf = SimilarityTransform2D.Estimate(src, dst);
            }
            catch
            {
                continue;
            }

            if (tf.Scale < template.ScaleMin - 1e-6 || tf.Scale > template.ScaleMax + 1e-6)
                continue;
            double angle = NormalizeAngle(tf.AngleDeg - template.AngleDeg);
            if (angle < template.RotateMinDeg - 1e-6 || angle > template.RotateMaxDeg + 1e-6)
                continue;
            if (tf.Rmse > template.MaxDeviation)
                continue;

            var pose = new Pose2D
            {
                TemplateId = template.Id,
                TemplateName = template.Name,
                X = tf.Tx,
                Y = tf.Ty,
                AngleDeg = tf.AngleDeg,
                Scale = tf.Scale,
                Error = tf.Rmse,
                MatchedNodes = subset.Count,
                MissingNodes = missing,
                MatchedPointIndices = assignment.ToList()
            };

            if (output.Any(p => Overlaps(p, pose)))
                continue;
            output.Add(pose);
            for (int s = 0; s < assignment.Length; s++)
                used[assignment[s]] = true;
        }
    }

    private static bool Overlaps(Pose2D a, Pose2D b) =>
        a.MatchedPointIndices.Intersect(b.MatchedPointIndices).Any();

    private static double NormalizeAngle(double deg)
    {
        while (deg > 180) deg -= 360;
        while (deg < -180) deg += 360;
        return deg;
    }

    private static IEnumerable<List<int>> Combinations(int n, int k)
    {
        var idx = Enumerable.Range(0, k).ToArray();
        while (true)
        {
            yield return idx.ToList();
            int i = k - 1;
            while (i >= 0 && idx[i] == n - k + i)
                i--;
            if (i < 0)
                yield break;
            idx[i]++;
            for (int j = i + 1; j < k; j++)
                idx[j] = idx[j - 1] + 1;
        }
    }
}
