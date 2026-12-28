using System.Text.Json;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Tests;

/// <summary>
/// P1 收尾：標注篩選補上「類別屬性」，以及標注分佈位置細化為 3×3 九宮格與 X／Y 相對位置區間。
/// 全部資料由真實遮罩連通區域或明確座標的標注資料計算。
/// </summary>
public sealed class AnnotationAttributeFilterAndDistributionTests
{
    /// <summary>建立含兩個缺陷類別、重點學習區與不學習區的真實遮罩，並把類別 2 設為「OK／背景」。</summary>
    private static (List<AnnotationComponentInfo> Components, LabelPalette Palette) Sample()
    {
        var canvas = new MaskCanvas(90, 90);
        var clip = MaskClip.Full(90, 90);
        // 類別 1（預設 NG 缺陷）：左上與右下各一塊
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.Defect, 10, 10, 4, BrushShape.Square, 1, clip, false, null);
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.Defect, 75, 75, 6, BrushShape.Square, 1, clip, false, null);
        // 類別 2（OK／背景）：中央一塊
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.Defect, 45, 45, 5, BrushShape.Square, 2, clip, false, null);
        // 重點學習區與不學習區
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.FocusLearning, 70, 15, 4, BrushShape.Square, 1, clip, false, null);
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.Ignore, 15, 70, 4, BrushShape.Square, 1, clip, false, null);

        var palette = LabelPaletteService.CreateDefault();
        var second = LabelPaletteService.Add(palette, "背景類");
        LabelClassAttributes.SetClassAttribute(palette, second.Id, LabelClassAttributes.OkBackground);
        var components = ConnectedComponentEngine.Extract(canvas, "img", "full", palette);
        return (components, palette);
    }

    private static AnnotationComponentInfo At(double cx, double cy, string id = "")
        => new()
        {
            ComponentId = id,
            ImageId = "img",
            ViewId = "full",
            Layer = AnnotationLayerType.Defect,
            ClassId = 1,
            ClassName = "缺陷",
            X = cx,
            Y = cy,
            Width = 1,
            Height = 1,
            Area = 1,
            CenterX = cx,
            CenterY = cy
        };

    [Fact]
    public void ExtractedComponents_CarryRealClassAttributes()
    {
        var (all, palette) = Sample();
        Assert.Equal(5, all.Count);
        Assert.All(all.Where(c => c.Layer == AnnotationLayerType.Defect && c.ClassId == 1),
            c => Assert.Equal(LabelClassAttributes.NgDefect, c.ClassAttribute));
        var okClass = palette.Classes.Single(c => c.Name == "背景類");
        Assert.Equal(LabelClassAttributes.OkBackground,
            all.Single(c => c.Layer == AnnotationLayerType.Defect && c.ClassId == okClass.Id).ClassAttribute);
        Assert.Equal(LabelClassAttributes.FocusLearning, LabelClassAttributes.Resolve(all.Single(c => c.Layer == AnnotationLayerType.FocusLearning)));
        Assert.Equal(LabelClassAttributes.Ignore, LabelClassAttributes.Resolve(all.Single(c => c.Layer == AnnotationLayerType.Ignore)));
    }

    [Fact]
    public void AttributeFilter_All_KeepsEverything()
    {
        var (all, _) = Sample();
        foreach (var text in new string?[] { null, "", "  ", LabelClassAttributes.All })
        {
            var parsed = AnnotationFilterInputParser.Parse(new AnnotationFilterInput { ClassAttribute = text });
            Assert.True(parsed.Success, parsed.Message);
            Assert.Equal(0, parsed.ActiveConditionCount);
            Assert.Equal(all.Count, AnnotationQueryEngine.Filter(all, parsed.Criteria).Count);
        }
    }

    [Theory]
    [InlineData(LabelClassAttributes.NgDefect, 2)]
    [InlineData(LabelClassAttributes.OkBackground, 1)]
    [InlineData(LabelClassAttributes.FocusLearning, 1)]
    [InlineData(LabelClassAttributes.Ignore, 1)]
    public void AttributeFilter_SpecificAttribute_SelectsMatchingComponents(string attribute, int expected)
    {
        var (all, _) = Sample();
        var parsed = AnnotationFilterInputParser.Parse(new AnnotationFilterInput { ClassAttribute = attribute });
        Assert.True(parsed.Success, parsed.Message);
        Assert.Equal(1, parsed.ActiveConditionCount);
        var filtered = AnnotationQueryEngine.Filter(all, parsed.Criteria);
        Assert.Equal(expected, filtered.Count);
        Assert.All(filtered, c => Assert.Equal(attribute, LabelClassAttributes.Resolve(c)));
    }

    [Fact]
    public void AttributeFilter_CustomAttribute_IsSupported()
    {
        var (all, palette) = Sample();
        var okClass = palette.Classes.Single(c => c.Name == "背景類");
        Assert.Equal("刮傷待確認", LabelClassAttributes.SetClassAttribute(palette, okClass.Id, " 刮傷待確認 "));
        var canvas = new MaskCanvas(40, 40);
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.Defect, 20, 20, 4, BrushShape.Square, okClass.Id, MaskClip.Full(40, 40), false, null);
        var custom = ConnectedComponentEngine.Extract(canvas, "img2", "full", palette, includeFocus: false, includeIgnore: false);
        var combined = all.Where(c => c.ClassId != okClass.Id || c.Layer != AnnotationLayerType.Defect).Concat(custom).ToList();

        var choices = LabelClassAttributes.BuildFilterChoices(palette);
        Assert.Contains("刮傷待確認", choices);
        Assert.Equal(LabelClassAttributes.All, choices[0]);

        var filtered = AnnotationQueryEngine.Filter(combined, new AnnotationFilterCriteria { ClassAttribute = "刮傷待確認" });
        Assert.Single(filtered);
        Assert.Equal(okClass.Id, filtered[0].ClassId);
        Assert.DoesNotContain(AnnotationQueryEngine.Filter(combined, new AnnotationFilterCriteria { ClassAttribute = LabelClassAttributes.OkBackground }),
            c => c.ClassId == okClass.Id && c.Layer == AnnotationLayerType.Defect);
    }

    [Fact]
    public void AttributeFilter_CombinesWithClassCollectionAndRanges()
    {
        var (all, _) = Sample();
        var parsed = AnnotationFilterInputParser.Parse(new AnnotationFilterInput
        {
            ClassAttribute = LabelClassAttributes.NgDefect,
            ClassIdText = "1",
            MinX = "50",
            MinArea = "1"
        });
        Assert.True(parsed.Success, parsed.Message);
        Assert.Equal(4, parsed.ActiveConditionCount);
        var filtered = AnnotationQueryEngine.Filter(all, parsed.Criteria);
        Assert.Single(filtered);
        Assert.True(filtered[0].X >= 50);
        Assert.Equal(LabelClassAttributes.NgDefect, LabelClassAttributes.Resolve(filtered[0]));

        // 屬性與類別互相矛盾時結果為空，不會忽略其中一個條件。
        var conflict = AnnotationQueryEngine.Filter(all, new AnnotationFilterCriteria
        {
            ClassAttribute = LabelClassAttributes.OkBackground,
            MinX = 50
        });
        Assert.Empty(conflict);
    }

    [Fact]
    public void ClearFilter_RestoresAllComponents()
    {
        var (all, _) = Sample();
        var narrowed = AnnotationQueryEngine.Filter(all, new AnnotationFilterCriteria { ClassAttribute = LabelClassAttributes.Ignore });
        Assert.Single(narrowed);

        // 「清除篩選」等同回到預設條件：屬性為全部、集合為全部、沒有範圍限制。
        var cleared = AnnotationFilterInputParser.Parse(new AnnotationFilterInput());
        Assert.True(cleared.Success, cleared.Message);
        Assert.Null(cleared.Criteria.ClassAttribute);
        Assert.Equal(all.Count, AnnotationQueryEngine.Filter(all, cleared.Criteria).Count);
        Assert.Equal(all.Count, AnnotationQueryEngine.Filter(all, new AnnotationFilterCriteria { ClassAttribute = LabelClassAttributes.All }).Count);
    }

    [Fact]
    public void OldProjectJson_WithoutAttribute_DefaultsToNgDefect()
    {
        const string json = """
        {
          "format": "vzseg",
          "formatVersion": 1,
          "nodeId": "seg1",
          "palette": {
            "classes": [ { "id": 1, "name": "缺陷", "color": "#E74C3C", "visible": true } ],
            "drawingColor": "#FFFFFF",
            "useDefaultLabel": true,
            "defaultLabelId": 1,
            "selectedLabelId": 1
          },
          "images": {}
        }
        """;
        var document = JsonSerializer.Deserialize<SegmentationAnnotationDocument>(json, JsonFileStore.Options);
        Assert.NotNull(document);
        Assert.Equal(LabelClassAttributes.NgDefect, document!.Palette.Classes[0].Attribute);

        // 屬性明確為 null 的舊資料，正規化後也補上預設值。
        document.Palette.Classes[0].Attribute = null!;
        LabelPaletteService.Normalize(document.Palette);
        Assert.Equal(LabelClassAttributes.NgDefect, document.Palette.Classes[0].Attribute);

        var canvas = new MaskCanvas(30, 30);
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.Defect, 10, 10, 3, BrushShape.Square, 1, MaskClip.Full(30, 30), false, null);
        var components = ConnectedComponentEngine.Extract(canvas, "img", "full", document.Palette);
        var filtered = AnnotationQueryEngine.Filter(components, new AnnotationFilterCriteria { ClassAttribute = LabelClassAttributes.NgDefect });
        Assert.Equal(components.Count, filtered.Count);
        Assert.NotEmpty(filtered);
    }

    [Fact]
    public void ClassAttribute_RoundTripsThroughJson_AndClone()
    {
        var palette = LabelPaletteService.CreateDefault();
        LabelClassAttributes.SetClassAttribute(palette, 1, LabelClassAttributes.OkBackground);
        var json = JsonSerializer.Serialize(palette, JsonFileStore.Options);
        var restored = JsonSerializer.Deserialize<LabelPalette>(json, JsonFileStore.Options);
        Assert.Equal(LabelClassAttributes.OkBackground, restored!.Classes[0].Attribute);
        Assert.Equal(LabelClassAttributes.OkBackground, palette.Clone().Classes[0].Attribute);
    }

    [Theory]
    [InlineData(LabelClassAttributes.All)]
    [InlineData(LabelClassAttributes.FocusLearning)]
    [InlineData(LabelClassAttributes.Ignore)]
    public void ReservedAttributeNames_AreRejectedForDefectClasses(string reserved)
    {
        var palette = LabelPaletteService.CreateDefault();
        Assert.Throws<VzAiStudio.Core.Exceptions.StudioException>(() => LabelClassAttributes.SetClassAttribute(palette, 1, reserved));
        Assert.Equal(LabelClassAttributes.NgDefect, palette.Classes[0].Attribute);
    }

    [Fact]
    public void SegmentationWindow_ExposesAttributeFilterAndNineGrid()
    {
        var xaml = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml")));
        foreach (var name in new[]
                 {
                     "AttributeFilterNames", "FilterAttributeIndex", "SelectedLabelAttribute", "ApplyLabelAttributeCommand",
                     "NineGridCells", "PositionXBars", "PositionYBars", "PositionBasisText", "ResetAnnotationFilterCommand"
                 })
        {
            Assert.Contains(name, xaml);
        }

        var vm = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "ViewModels", "SegmentationViewModel.cs")));
        Assert.Contains("FilterAttributeIndex = 0;", vm);
        Assert.Contains("ClassAttribute = attributeFilter", vm);
    }

    [Fact]
    public void NineGrid_ClassifiesBoundariesAndCentersPrecisely()
    {
        // 影像 90×90，三等分邊界在 30 與 60。邊界上的座標歸入右側／下側格子。
        var points = new (double X, double Y, string Cell)[]
        {
            (0, 0, "左上"), (29.9, 29.9, "左上"),
            (30, 0, "中上"), (45, 15, "中上"),
            (60, 29.9, "右上"), (89, 5, "右上"),
            (10, 30, "左中"), (29.9, 59.9, "左中"),
            (45, 45, "中央"), (30, 30, "中央"), (59.9, 59.9, "中央"),
            (60, 45, "右中"), (90, 59.9, "右中"),
            (0, 60, "左下"), (29.9, 89, "左下"),
            (30, 60, "中下"), (45, 80, "中下"),
            (60, 60, "右下"), (89, 89, "右下")
        };
        var components = points.Select((p, i) => At(p.X, p.Y, i.ToString())).ToList();
        var report = AnnotationQueryEngine.BuildDistribution(components, 90, 90);

        Assert.Equal(9, report.NineGrid.Count);
        Assert.Equal(["左上", "中上", "右上", "左中", "中央", "右中", "左下", "中下", "右下"], report.NineGrid.Select(b => b.Label).ToArray());

        foreach (var group in points.GroupBy(p => p.Cell))
        {
            var bucket = report.NineGrid.Single(b => b.Label == group.Key);
            Assert.Equal(group.Count(), bucket.Count);
        }

        // 逐點單獨驗證歸類。
        foreach (var p in points)
        {
            var single = AnnotationQueryEngine.BuildDistribution([At(p.X, p.Y)], 90, 90);
            Assert.Equal(p.Cell, single.NineGrid.Single(b => b.Count == 1).Label);
        }
    }

    [Fact]
    public void NineGrid_TotalAndPercentagesAreCorrect()
    {
        var components = new List<AnnotationComponentInfo>
        {
            At(10, 10), At(12, 14), At(80, 80), At(45, 45)
        };
        var report = AnnotationQueryEngine.BuildDistribution(components, 90, 90);
        Assert.Equal(4, report.TotalComponents);
        Assert.Equal(4, AnnotationQueryEngine.HistogramTotal(report.NineGrid));
        Assert.Equal(2, report.NineGrid.Single(b => b.Label == "左上").Count);
        Assert.Equal(50, report.NineGrid.Single(b => b.Label == "左上").Percent);
        Assert.Equal(25, report.NineGrid.Single(b => b.Label == "中央").Percent);
        Assert.Equal(25, report.NineGrid.Single(b => b.Label == "右下").Percent);
        Assert.Equal(100, Math.Round(report.NineGrid.Sum(b => b.Percent), 6));
        Assert.False(report.PositionUsedAnnotationExtentX);
        Assert.Contains("原圖寬度", report.PositionBasisText);
    }

    [Fact]
    public void NineGrid_FromRealMaskComponents_MatchesCenters()
    {
        var (all, _) = Sample();
        var report = AnnotationQueryEngine.BuildDistribution(all, 90, 90);
        Assert.Equal(all.Count, AnnotationQueryEngine.HistogramTotal(report.NineGrid));
        foreach (var c in all)
        {
            int col = Math.Clamp((int)Math.Floor(c.CenterX / 90 * 3), 0, 2);
            int row = Math.Clamp((int)Math.Floor(c.CenterY / 90 * 3), 0, 2);
            Assert.True(report.NineGrid[row * 3 + col].Count > 0);
        }
    }

    [Fact]
    public void EmptyComponents_DoNotCrash_AndProduceZeroBuckets()
    {
        foreach (var (w, h) in new[] { (90, 90), (0, 0), (-5, 0) })
        {
            var report = AnnotationQueryEngine.BuildDistribution([], w, h);
            Assert.Equal(0, report.TotalComponents);
            Assert.Equal(9, report.NineGrid.Count);
            Assert.All(report.NineGrid, b => Assert.Equal(0, b.Count));
            Assert.All(report.NineGrid, b => Assert.Equal(0, b.Percent));
            Assert.Equal(10, report.PositionXBins.Count);
            Assert.Equal(10, report.PositionYBins.Count);
            Assert.Equal(0, AnnotationQueryEngine.HistogramTotal(report.PositionXBins));
            Assert.False(string.IsNullOrWhiteSpace(report.PositionBasisText));
        }
    }

    [Fact]
    public void AxisBins_SplitRelativeCoordinatesIntoTenPercentRanges()
    {
        var components = new List<AnnotationComponentInfo>
        {
            At(0, 5),     // X 0%、Y 5%
            At(9.9, 50),  // X 9.9%、Y 50%
            At(10, 95),   // X 10%、Y 95%
            At(55, 100),  // X 55%、Y 100%
            At(100, 0)    // X 100%、Y 0%
        };
        var report = AnnotationQueryEngine.BuildDistribution(components, 100, 100);
        Assert.Equal(10, report.PositionXBins.Count);
        Assert.Equal("X 0%～10%", report.PositionXBins[0].Label);
        Assert.Equal("Y 90%～100%", report.PositionYBins[9].Label);

        Assert.Equal(2, report.PositionXBins[0].Count);
        Assert.Equal(1, report.PositionXBins[1].Count);
        Assert.Equal(1, report.PositionXBins[5].Count);
        Assert.Equal(1, report.PositionXBins[9].Count);

        Assert.Equal(2, report.PositionYBins[0].Count);
        Assert.Equal(1, report.PositionYBins[5].Count);
        Assert.Equal(2, report.PositionYBins[9].Count);

        Assert.Equal(5, AnnotationQueryEngine.HistogramTotal(report.PositionXBins));
        Assert.Equal(5, AnnotationQueryEngine.HistogramTotal(report.PositionYBins));
        Assert.Equal(40, report.PositionXBins[0].Percent);
    }

    [Fact]
    public void UnknownImageSize_FallsBackToAnnotationCoordinateExtent()
    {
        // 原圖尺寸未知：以標注外接框右緣／下緣最大值作為 100%。
        var components = new List<AnnotationComponentInfo>
        {
            new() { X = 0, Y = 0, Width = 10, Height = 10, CenterX = 5, CenterY = 5, Area = 100, Layer = AnnotationLayerType.Defect },
            new() { X = 190, Y = 90, Width = 10, Height = 10, CenterX = 195, CenterY = 95, Area = 100, Layer = AnnotationLayerType.Defect }
        };
        var report = AnnotationQueryEngine.BuildDistribution(components, 0, 0);
        Assert.True(report.PositionUsedAnnotationExtentX);
        Assert.True(report.PositionUsedAnnotationExtentY);
        Assert.Equal(200, report.PositionReferenceWidth);
        Assert.Equal(100, report.PositionReferenceHeight);
        Assert.Contains("標注座標範圍", report.PositionBasisText);

        // 第一筆 X 相對 2.5% → 左欄；第二筆 X 相對 97.5% → 右欄，Y 95% → 下排。
        Assert.Equal(1, report.NineGrid.Single(b => b.Label == "左上").Count);
        Assert.Equal(1, report.NineGrid.Single(b => b.Label == "右下").Count);
        Assert.Equal(2, AnnotationQueryEngine.HistogramTotal(report.NineGrid));
        Assert.Equal(1, report.PositionXBins[0].Count);
        Assert.Equal(1, report.PositionXBins[9].Count);
    }

    [Fact]
    public void Distribution_KeepsExistingClassSizeAndQuadrantStatistics()
    {
        var (all, _) = Sample();
        var report = AnnotationQueryEngine.BuildDistribution(all, 90, 90);
        Assert.Equal(all.Count, AnnotationQueryEngine.HistogramTotal(report.ClassDistribution));
        Assert.Equal(all.Count, AnnotationQueryEngine.HistogramTotal(report.WidthHistogram));
        Assert.Equal(all.Count, AnnotationQueryEngine.HistogramTotal(report.HeightHistogram));
        Assert.Equal(all.Count, AnnotationQueryEngine.HistogramTotal(report.AngleHistogram));
        Assert.Equal(all.Count, AnnotationQueryEngine.HistogramTotal(report.AreaHistogram));
        Assert.Equal(all.Count, AnnotationQueryEngine.HistogramTotal(report.Quadrants));
        Assert.Equal(all.Count, AnnotationQueryEngine.HistogramTotal(report.PositionGrid));
    }

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException("找不到 " + relative);
    }
}
