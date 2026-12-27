using ZXing;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.AssemblyCheck;
using VzAiStudio.Core.Factory;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.GeometricMatching;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Inference;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Tooling;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 驗證其餘 14 種模組（幾何匹配 1 + EL 工具 6 + 傳統視覺工具 7）在一鍵推理與工廠模式中的完整接線、
/// 上游視圖轉換座標映回、統計維度對應、缺少模型時的誠實失敗，以及未知類型絕不誤標成 OK。
/// 全程純 CPU-only 執行。
/// </summary>
public sealed class OneClickAndFactoryRemainingToolsTests
{
    [Fact]
    public void FactoryResultMapper_UnknownAndUnsupportedType_NeverMarksOk()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("未知類型防護");
        var imgPath = WriteSolidBmp(tmp.Root, "u.bmp", 32, 32, 40, 40, 40);
        tmp.Session.ImportImages([imgPath]);
        var regular = project.Catalog.Images[0];
        var factoryImg = tmp.Session.Factory.ImportFromRegularInput(project, [regular.Id])[0];

        foreach (var badType in new[] { "unknown-future-module", "integration", "" })
        {
            var fakeNode = new FlowNodeRecord { Id = "n_bad_" + badType.Length, TypeId = badType, DisplayName = "未知節點" };

            // 1. 直接呼叫 FactoryResultMapper，即使傳入 Success=true 也不可誤標 OK。
            var mapped = FactoryResultMapper.FromInference(
                tmp.Session, project, fakeNode, factoryImg.Id,
                new NativeCallResult { Success = true, Message = "外部模擬回傳" });
            Assert.False(mapped.Success);
            Assert.False(mapped.PredictedOk);
            Assert.NotEqual("OK", mapped.PredictedClass);
            Assert.Contains("尚未支援", mapped.Message);

            // 2. 一鍵推理與工廠模式推理同樣誠實回傳失敗。
            var oneClick = new OneClickInferenceService(tmp.Session).InferImage(project, fakeNode, regular);
            Assert.False(oneClick.Success);

            var factoryRes = new FactoryInferenceService(tmp.Session).InferOne(project, factoryImg, fakeNode);
            Assert.False(factoryRes.Success);
            Assert.False(factoryRes.PredictedOk);
        }
    }

    [Theory]
    [InlineData("geometry-match", "幾何匹配")]
    [InlineData("el-unsuper-segment", "EL 非監督分割")]
    [InlineData("el-classify", "EL 分類")]
    [InlineData("el-unsuper-classify", "EL 非監督分類")]
    [InlineData("el-anomaly-classify", "EL 異常分類")]
    [InlineData("el-ocr", "EL 字元識別")]
    [InlineData("el-assembly-check", "EL 裝配檢查")]
    public void MissingModelOrTemplate_ReturnsHonestFailure_NotFakeOk(string typeId, string displayName)
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("缺模型誠實回報");
        var imgPath = WriteSolidBmp(tmp.Root, "m.bmp", 32, 32, 60, 60, 60);
        tmp.Session.ImportImages([imgPath]);
        var regular = project.Catalog.Images[0];
        var factoryImg = tmp.Session.Factory.ImportFromRegularInput(project, [regular.Id])[0];
        var node = AddNodeWithViewConverter(project, typeId, displayName);

        var oneClick = new OneClickInferenceService(tmp.Session).InferImage(project, node, regular);
        Assert.False(oneClick.Success);
        Assert.False(string.IsNullOrWhiteSpace(oneClick.Message));

        var factoryRes = new FactoryInferenceService(tmp.Session).InferOne(project, factoryImg, node);
        Assert.False(factoryRes.Success);
        Assert.False(factoryRes.PredictedOk);
        Assert.NotEqual("OK", factoryRes.PredictedClass);
    }

    [Fact]
    public void GeometricMatch_OneClickAndFactory_FindsTemplate_AndMapsStats()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("幾何匹配接線");
        var img = MakeBlockImage(64, 64, 20, 20, 16, 16, (20, 20, 20), (240, 240, 240));
        var imgPath = SaveBmp(tmp.Root, "geo.bmp", img);
        tmp.Session.ImportImages([imgPath]);
        var regular = project.Catalog.Images[0];
        var factoryImg = tmp.Session.Factory.ImportFromRegularInput(project, [regular.Id])[0];
        var node = AddNodeWithViewConverter(project, "geometry-match", "幾何匹配");

        // 建立真實模板（裁切原圖中含亮塊與邊界的 20x20 區域）
        var doc = tmp.Session.GeometricMatches.LoadOrCreate(project, node.Id);
        var tplGray = ExtractGrayPatch(img, 18, 18, 20, 20);
        doc.Templates.Add(new GeometricMatchTemplate
        {
            ClassId = 1,
            Name = "方塊定位",
            Width = 20,
            Height = 20,
            Channels = 1,
            Image = tplGray,
            SourceX = 18,
            SourceY = 18,
            SourceWidth = 20,
            SourceHeight = 20
        });
        doc.Config.AngleMinDeg = 0;
        doc.Config.AngleMaxDeg = 0;
        doc.Config.ScaleMin = 1;
        doc.Config.ScaleMax = 1;
        doc.Config.MinScore = 0.5;
        tmp.Session.GeometricMatches.Save(project.RootPath, doc);

        var oneClick = new OneClickInferenceService(tmp.Session).InferImage(project, node, regular);
        Assert.True(oneClick.Success, oneClick.Message);
        Assert.True(BatchInferenceService.HasPrediction(project.RootPath, node.Id, regular.Id, "geometry-match"));

        var factoryRes = new FactoryInferenceService(tmp.Session).InferOne(project, factoryImg, node);
        Assert.True(factoryRes.Success, factoryRes.Message);
        Assert.True(factoryRes.PredictedOk);
        Assert.NotEmpty(factoryRes.Items);
        Assert.Equal("方塊定位", factoryRes.Items[0].ClassName);

        var stats = FactoryStatisticsEngine.Build("geometry-match", factoryRes.Items);
        Assert.Contains(stats, s => s.Dimension == "類別" && s.Key == "方塊定位");
        Assert.Contains(stats, s => s.Dimension == "寬度");
        Assert.Contains(stats, s => s.Dimension == "高度");
        Assert.Contains(stats, s => s.Dimension == "角度");
    }

    [Fact]
    public void ElLightweightSixTools_OneClickAndFactory_RealModelingAndInference()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("EL六工具接線");

        var okImg = MakeSolidImage(48, 48, 80, 120, 160);
        var ngImg = MakeBlockImage(48, 48, 16, 16, 14, 14, (80, 120, 160), (250, 20, 20));
        var classBImg = MakeSolidImage(48, 48, 220, 60, 40);
        var glyphImg = MakeLetterAImage(48, 48, 12, 12, 12, 16);

        var okPath = SaveBmp(tmp.Root, "ok.bmp", okImg);
        var ngPath = SaveBmp(tmp.Root, "ng.bmp", ngImg);
        var bPath = SaveBmp(tmp.Root, "clsB.bmp", classBImg);
        var glyphPath = SaveBmp(tmp.Root, "glyph.bmp", glyphImg);
        tmp.Session.ImportImages([okPath, ngPath, bPath, glyphPath]);

        var recOk = project.Catalog.Images.First(i => i.FileName == "ok.bmp");
        var recNg = project.Catalog.Images.First(i => i.FileName == "ng.bmp");
        var recB = project.Catalog.Images.First(i => i.FileName == "clsB.bmp");
        var recGlyph = project.Catalog.Images.First(i => i.FileName == "glyph.bmp");

        var facOk = tmp.Session.Factory.ImportFromRegularInput(project, [recOk.Id])[0];
        var facNg = tmp.Session.Factory.ImportFromRegularInput(project, [recNg.Id])[0];
        var facB = tmp.Session.Factory.ImportFromRegularInput(project, [recB.Id])[0];
        var facGlyph = tmp.Session.Factory.ImportFromRegularInput(project, [recGlyph.Id])[0];

        var oneClickSvc = new OneClickInferenceService(tmp.Session);
        var factorySvc = new FactoryInferenceService(tmp.Session);

        // 1) EL 非監督分割
        var nElUSeg = AddNodeWithViewConverter(project, "el-unsuper-segment", "EL 非監督分割");
        var usegDoc = tmp.Session.ElLightweight.LoadUnsuperSeg(project, nElUSeg.Id);
        usegDoc.Config.PixelScoreThreshold = 0.25;
        usegDoc.Config.RegionScoreThreshold = 0.25;
        tmp.Session.ElLightweight.SaveDocument(project.RootPath, nElUSeg.Id, "el-unsuper-seg.vzeluseg.json", usegDoc);
        var usegModel = ElUnsupervisedSegEngine.Build(
            [ToElSample("ok1", okImg), ToElSample("ok2", okImg)], usegDoc.Config);
        tmp.Session.ElLightweight.SaveModel(project.RootPath, nElUSeg.Id, "el-unsuper-seg-model.json", usegModel);

        Assert.True(oneClickSvc.InferImage(project, nElUSeg, recOk).Success);
        Assert.True(BatchInferenceService.HasPrediction(project.RootPath, nElUSeg.Id, recOk.Id, "el-unsuper-segment"));
        var fElUSegOk = factorySvc.InferOne(project, facOk, nElUSeg);
        var fElUSegNg = factorySvc.InferOne(project, facNg, nElUSeg);
        Assert.True(fElUSegOk.Success);
        Assert.True(fElUSegOk.PredictedOk);
        Assert.True(fElUSegNg.Success);
        Assert.False(fElUSegNg.PredictedOk);
        Assert.NotEmpty(fElUSegNg.Items);
        Assert.DoesNotContain("類別", FactoryStatDimensions.ForType("el-unsuper-segment"));

        // 2) EL 分類
        var nElCls = AddNodeWithViewConverter(project, "el-classify", "EL 分類");
        var clsModel = ElClassificationEngine.Build(
        [
            new ElClassifySample { ImageId = "a", ClassId = 0, ClassName = "OK", Width = okImg.Width, Height = okImg.Height, Channels = 3, Image = okImg.Rgb },
            new ElClassifySample { ImageId = "b", ClassId = 1, ClassName = "異色", Width = classBImg.Width, Height = classBImg.Height, Channels = 3, Image = classBImg.Rgb }
        ], rotationAugment: false);
        tmp.Session.ElLightweight.SaveModel(project.RootPath, nElCls.Id, "el-classify-model.json", clsModel);

        Assert.True(oneClickSvc.InferImage(project, nElCls, recB).Success);
        Assert.True(BatchInferenceService.HasPrediction(project.RootPath, nElCls.Id, recB.Id, "el-classify"));
        var fElCls = factorySvc.InferOne(project, facB, nElCls);
        Assert.True(fElCls.Success);
        Assert.Equal("異色", fElCls.PredictedClass);
        Assert.Equal(["類別"], FactoryStatDimensions.ForType("el-classify"));

        // 3) EL 非監督分類
        var nElUCls = AddNodeWithViewConverter(project, "el-unsuper-classify", "EL 非監督分類");
        var uclsModel = ElUnsupervisedClsEngine.Build([ToElSample("ok1", okImg), ToElSample("ok2", okImg)]);
        tmp.Session.ElLightweight.SaveModel(project.RootPath, nElUCls.Id, "el-unsuper-cls-model.json", uclsModel);

        Assert.True(oneClickSvc.InferImage(project, nElUCls, recOk).Success);
        Assert.True(BatchInferenceService.HasPrediction(project.RootPath, nElUCls.Id, recOk.Id, "el-unsuper-classify"));
        var fElUCls = factorySvc.InferOne(project, facOk, nElUCls);
        Assert.True(fElUCls.Success);
        Assert.True(fElUCls.PredictedOk);
        Assert.Equal("OK", fElUCls.PredictedClass);

        // 4) EL 異常分類
        var nElAnom = AddNodeWithViewConverter(project, "el-anomaly-classify", "EL 異常分類");
        var anomModel = ElAnomalyClsEngine.Build([ToElSample("ok1", okImg), ToElSample("ok2", okImg)]);
        tmp.Session.ElLightweight.SaveModel(project.RootPath, nElAnom.Id, "el-anomaly-cls-model.json", anomModel);

        Assert.True(oneClickSvc.InferImage(project, nElAnom, recOk).Success);
        Assert.True(BatchInferenceService.HasPrediction(project.RootPath, nElAnom.Id, recOk.Id, "el-anomaly-classify"));
        var fElAnom = factorySvc.InferOne(project, facOk, nElAnom);
        Assert.True(fElAnom.Success);
        Assert.Equal("OK", fElAnom.PredictedClass);
        Assert.Equal(["類別"], FactoryStatDimensions.ForType("el-anomaly-classify"));

        // 5) EL 字元識別
        var nElOcr = AddNodeWithViewConverter(project, "el-ocr", "EL 字元識別");
        var ocrDoc = tmp.Session.Ocrs.LoadOrCreateEl(project, nElOcr.Id);
        ocrDoc.ScoreThreshold = 0.5;
        tmp.Session.Ocrs.SaveEl(project.RootPath, ocrDoc);
        var ocrModel = ElOcrEngine.Build(
        [
            (glyphImg.Rgb, glyphImg.Width, glyphImg.Height, 3, new List<OcrCharBox>
            {
                new() { Text = "A", X = 12, Y = 12, Width = 12, Height = 16 }
            })
        ], OcrPolarity.None, rotationAugment: false);
        tmp.Session.Ocrs.SaveElModel(project.RootPath, nElOcr.Id, ocrModel);

        Assert.True(oneClickSvc.InferImage(project, nElOcr, recGlyph).Success);
        Assert.True(BatchInferenceService.HasPrediction(project.RootPath, nElOcr.Id, recGlyph.Id, "el-ocr"));
        var fElOcr = factorySvc.InferOne(project, facGlyph, nElOcr);
        Assert.True(fElOcr.Success);
        Assert.True(fElOcr.PredictedOk);
        Assert.Contains("A", fElOcr.PredictedClass);
        Assert.Equal(["類別", "位置"], FactoryStatDimensions.ForType("el-ocr"));

        // 6) EL 裝配檢查
        var nElAsm = AddNodeWithViewConverter(project, "el-assembly-check", "EL 裝配檢查");
        var asmDoc = tmp.Session.Assemblies.LoadOrCreateEl(project, nElAsm.Id);
        asmDoc.ScoreThreshold = 0.85;
        asmDoc.Rules = [new ElAssemblyClassRule { ClassId = 1, Name = "螺絲", MinCount = 1, MaxCount = 2 }];
        tmp.Session.Assemblies.SaveEl(project.RootPath, asmDoc);
        var asmModel = ElAssemblyEngine.Build(
        [
            (glyphImg.Rgb, glyphImg.Width, glyphImg.Height, 3, new List<ElAssemblyBox>
            {
                new() { ClassId = 1, X = 12, Y = 12, Width = 12, Height = 16 }
            })
        ], rotationAugment: false);
        tmp.Session.Assemblies.SaveElModel(project.RootPath, nElAsm.Id, asmModel);

        Assert.True(oneClickSvc.InferImage(project, nElAsm, recGlyph).Success);
        Assert.True(BatchInferenceService.HasPrediction(project.RootPath, nElAsm.Id, recGlyph.Id, "el-assembly-check"));
        var fElAsm = factorySvc.InferOne(project, facGlyph, nElAsm);
        Assert.True(fElAsm.Success);
        Assert.True(fElAsm.PredictedOk);
        Assert.NotEmpty(fElAsm.Items);
        Assert.Contains("角度", FactoryStatDimensions.ForType("el-assembly-check"));
    }

    [Fact]
    public void TraditionalVisionSevenTools_OneClickAndFactory_AllSevenDispatchAndMap()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("七傳統視覺工具接線");

        var blobImg = MakeBlockImage(64, 64, 20, 20, 18, 18, (15, 15, 15), (245, 245, 245));
        var imgPath = SaveBmp(tmp.Root, "blob.bmp", blobImg);
        tmp.Session.ImportImages([imgPath]);
        var regular = project.Catalog.Images[0];
        var facImg = tmp.Session.Factory.ImportFromRegularInput(project, [regular.Id])[0];

        var oneClickSvc = new OneClickInferenceService(tmp.Session);
        var factorySvc = new FactoryInferenceService(tmp.Session);

        // 1) 影像預處理
        var nPre = AddNodeWithViewConverter(project, ToolRegistry.ImagePreprocessTypeId, "影像預處理");
        Assert.True(oneClickSvc.InferImage(project, nPre, regular).Success);
        Assert.True(BatchInferenceService.HasPrediction(project.RootPath, nPre.Id, regular.Id, ToolRegistry.ImagePreprocessTypeId));
        var fPre = factorySvc.InferOne(project, facImg, nPre);
        Assert.True(fPre.Success);
        Assert.True(fPre.PredictedOk);
        Assert.Equal("OK", fPre.PredictedClass);

        // 2) 斑點分析
        var nBlob = AddNodeWithViewConverter(project, ToolRegistry.BlobAnalysisTypeId, "斑點分析");
        var blobDoc = tmp.Session.VisionTools.LoadOrCreate(project, nBlob.Id);
        blobDoc.BlobThresholdMode = BlobThresholdMode.Manual;
        blobDoc.BlobThreshold = 150;
        tmp.Session.VisionTools.Save(project.RootPath, blobDoc);
        Assert.True(oneClickSvc.InferImage(project, nBlob, regular).Success);
        var fBlob = factorySvc.InferOne(project, facImg, nBlob);
        Assert.True(fBlob.Success);
        Assert.NotEmpty(fBlob.Items);
        Assert.True(fBlob.Items.Sum(i => i.Area) > 100);
        var blobStats = FactoryStatisticsEngine.Build("blob-analysis", fBlob.Items);
        Assert.Contains(blobStats, s => s.Dimension == "面積" && s.Count > 0);
        Assert.Contains(blobStats, s => s.Dimension == "長邊");

        // 3) 測量
        var nMeas = AddNodeWithViewConverter(project, ToolRegistry.MeasurementTypeId, "測量");
        var measDoc = tmp.Session.VisionTools.LoadOrCreate(project, nMeas.Id);
        Assert.True(oneClickSvc.InferImage(project, nMeas, regular).Success);
        var fMeas = factorySvc.InferOne(project, facImg, nMeas);
        Assert.True(fMeas.Success);
        Assert.Contains("面積", FactoryStatDimensions.ForType("measurement"));

        // 4) 讀碼（無條碼圖誠實回報未讀到；真實 Code128 條碼圖應成功讀出並映射至工廠結果）
        var nBar = AddNodeWithViewConverter(project, ToolRegistry.BarcodeTypeId, "讀碼");
        var noBarOneClick = oneClickSvc.InferImage(project, nBar, regular);
        Assert.False(noBarOneClick.Success);
        var noBarFactory = factorySvc.InferOne(project, facImg, nBar);
        Assert.False(noBarFactory.Success);
        Assert.False(noBarFactory.PredictedOk);

        var code128Path = SaveBmp(tmp.Root, "code128.bmp", BarcodeEngine.Render("VZ128TEST", BarcodeFormat.CODE_128, 320, 80));
        tmp.Session.ImportImages([code128Path]);
        var recBar = project.Catalog.Images.First(i => i.FileName == "code128.bmp");
        var facBar = tmp.Session.Factory.ImportFromRegularInput(project, [recBar.Id])[0];
        Assert.True(oneClickSvc.InferImage(project, nBar, recBar).Success);
        var fBarOk = factorySvc.InferOne(project, facBar, nBar);
        Assert.True(fBarOk.Success, fBarOk.Message);
        Assert.True(fBarOk.PredictedOk);
        Assert.Contains("VZ128TEST", fBarOk.PredictedClass);
        Assert.NotEmpty(fBarOk.Items);
        Assert.Equal(["類別", "位置"], FactoryStatDimensions.ForType("barcode"));

        // 5) 區域計算
        var nReg = AddNodeWithViewConverter(project, ToolRegistry.RegionCalcTypeId, "區域計算");
        var regDoc = tmp.Session.VisionTools.LoadOrCreate(project, nReg.Id);
        regDoc.ManualRegions = [VisionGeometry.RectRegion(10, 10, 12, 12, "手繪區")];
        tmp.Session.VisionTools.Save(project.RootPath, regDoc);
        Assert.True(oneClickSvc.InferImage(project, nReg, regular).Success);
        var fReg = factorySvc.InferOne(project, facImg, nReg);
        Assert.True(fReg.Success);
        Assert.NotEmpty(fReg.Items);

        // 6) 相機標定（設定 4 組手動對應點執行真實單應性標定並映射工廠結果）
        var nCal = AddNodeWithViewConverter(project, ToolRegistry.CameraCalibrationTypeId, "相機標定");
        var calDoc = tmp.Session.VisionTools.LoadOrCreate(project, nCal.Id);
        calDoc.UseManualCorrespondences = true;
        calDoc.ManualCorrespondences =
        [
            new CalibrationCorrespondence { PixelX = 0, PixelY = 0, WorldX = 0, WorldY = 0 },
            new CalibrationCorrespondence { PixelX = 40, PixelY = 0, WorldX = 20, WorldY = 0 },
            new CalibrationCorrespondence { PixelX = 40, PixelY = 40, WorldX = 20, WorldY = 20 },
            new CalibrationCorrespondence { PixelX = 0, PixelY = 40, WorldX = 0, WorldY = 20 }
        ];
        tmp.Session.VisionTools.Save(project.RootPath, calDoc);
        Assert.True(oneClickSvc.InferImage(project, nCal, regular).Success);
        var fCalOk = factorySvc.InferOne(project, facImg, nCal);
        Assert.True(fCalOk.Success);
        Assert.True(fCalOk.PredictedOk);

        // 7) 自訂區域（預設腳本成功；語法錯誤腳本誠實失敗）
        var nCus = AddNodeWithViewConverter(project, ToolRegistry.CustomRegionTypeId, "自訂區域");
        Assert.True(oneClickSvc.InferImage(project, nCus, regular).Success);
        var fCus = factorySvc.InferOne(project, facImg, nCus);
        Assert.True(fCus.Success);

        var cusDoc = tmp.Session.VisionTools.LoadOrCreate(project, nCus.Id);
        cusDoc.CustomInferScript = "這不是合法的 C# 腳本 {{{";
        tmp.Session.VisionTools.Save(project.RootPath, cusDoc);
        var fCusFail = factorySvc.InferOne(project, facImg, nCus);
        Assert.False(fCusFail.Success);
        Assert.False(fCusFail.PredictedOk);
    }

    [Fact]
    public void UpstreamViewConverter_MapsCoordinatesBackToOriginal_ForRemainingTools()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("上游視圖座標映回");

        // 原圖 80x80，在 (36, 30) 處放一個 12x12 白塊
        var img = MakeBlockImage(80, 80, 36, 30, 12, 12, (10, 10, 10), (245, 245, 245));
        var imgPath = SaveBmp(tmp.Root, "view.bmp", img);
        tmp.Session.ImportImages([imgPath]);
        var regular = project.Catalog.Images[0];
        var facImg = tmp.Session.Factory.ImportFromRegularInput(project, [regular.Id])[0];

        var input = project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.InputTypeId);
        var vc = new FlowNodeRecord { Id = "vc_crop", TypeId = ToolRegistry.ViewConverterTypeId, DisplayName = "視圖轉換" };
        var blobNode = new FlowNodeRecord { Id = "blob_after_vc", TypeId = ToolRegistry.BlobAnalysisTypeId, DisplayName = "斑點分析" };
        project.Flow.Nodes.Add(vc);
        project.Flow.Nodes.Add(blobNode);
        project.Flow.Edges.Add(new FlowEdgeRecord { Id = "e_vc1", FromNodeId = input.Id, ToNodeId = vc.Id });
        project.Flow.Edges.Add(new FlowEdgeRecord { Id = "e_vc2", FromNodeId = vc.Id, ToNodeId = blobNode.Id });
        tmp.Session.Flows.Save(project.RootPath, project.Flow);

        // 套用偏移視圖：裁切原圖 [20..68) x [16..64)（中心 44, 40，寬 48 高 48）
        var vcDoc = tmp.Session.ViewConverters.LoadOrCreate(project, vc.Id);
        vcDoc.Applied = true;
        vcDoc.LastApplied =
        [
            new AppliedViewSnapshot
            {
                ImageId = regular.Id,
                                Views =
                [
                    new ViewItem
                    {
                        ViewId = "v1",
                        Cx = 44,
                        Cy = 40,
                        Width = 48,
                        Height = 48,
                        AngleDeg = 0
                    }
                ]
            }
        ];
        tmp.Session.ViewConverters.Save(project.RootPath, vcDoc);

        var blobDoc = tmp.Session.VisionTools.LoadOrCreate(project, blobNode.Id);
        blobDoc.BlobThresholdMode = BlobThresholdMode.Manual;
        blobDoc.BlobThreshold = 150;
        tmp.Session.VisionTools.Save(project.RootPath, blobDoc);

        var fRes = new FactoryInferenceService(tmp.Session).InferOne(project, facImg, blobNode);
        Assert.True(fRes.Success, fRes.Message);
        Assert.NotEmpty(fRes.Items);
        // 若未映回原圖，裁切內座標會是 (16, 14)；映回原圖後應在 (36, 30) 附近。
        Assert.InRange(fRes.Items[0].X, 33, 39);
        Assert.InRange(fRes.Items[0].Y, 27, 33);
    }

    private static FlowNodeRecord AddNodeWithViewConverter(OpenProjectState project, string typeId, string displayName)
    {
        var input = project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.InputTypeId);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var vc = new FlowNodeRecord { Id = "vc_" + suffix, TypeId = ToolRegistry.ViewConverterTypeId, DisplayName = "視圖轉換" };
        var node = new FlowNodeRecord { Id = "n_" + suffix, TypeId = typeId, DisplayName = displayName };
        project.Flow.Nodes.Add(vc);
        project.Flow.Nodes.Add(node);
        project.Flow.Edges.Add(new FlowEdgeRecord { Id = "e1_" + suffix, FromNodeId = input.Id, ToNodeId = vc.Id });
        project.Flow.Edges.Add(new FlowEdgeRecord { Id = "e2_" + suffix, FromNodeId = vc.Id, ToNodeId = node.Id });
        return node;
    }

    private static ElImageSample ToElSample(string id, RgbImageBuffer img) => new()
    {
        ImageId = id,
        Width = img.Width,
        Height = img.Height,
        Channels = 3,
        Image = img.Rgb
    };

    private static RgbImageBuffer MakeSolidImage(int w, int h, byte r, byte g, byte b)
    {
        var rgb = new byte[w * h * 3];
        for (int i = 0; i < w * h; i++)
        {
            rgb[i * 3] = r;
            rgb[i * 3 + 1] = g;
            rgb[i * 3 + 2] = b;
        }
        return new RgbImageBuffer(w, h, rgb);
    }

    private static RgbImageBuffer MakeBlockImage(
        int w, int h, int bx, int by, int bw, int bh,
        (byte R, byte G, byte B) bg, (byte R, byte G, byte B) fg)
    {
        var rgb = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                bool inside = x >= bx && x < bx + bw && y >= by && y < by + bh;
                var c = inside ? fg : bg;
                int idx = (y * w + x) * 3;
                rgb[idx] = c.R;
                rgb[idx + 1] = c.G;
                rgb[idx + 2] = c.B;
            }
        }
        return new RgbImageBuffer(w, h, rgb);
    }

    private static byte[] ExtractGrayPatch(RgbImageBuffer img, int sx, int sy, int pw, int ph)
    {
        var gray = new byte[pw * ph];
        for (int y = 0; y < ph; y++)
        {
            for (int x = 0; x < pw; x++)
            {
                int idx = ((sy + y) * img.Width + (sx + x)) * 3;
                gray[y * pw + x] = (byte)((img.Rgb[idx] + img.Rgb[idx + 1] + img.Rgb[idx + 2]) / 3);
            }
        }
        return gray;
    }

    private static string SaveBmp(string dir, string name, RgbImageBuffer img)
    {
        var path = Path.Combine(dir, name);
        VisionBmpCodec.Write(path, img);
        return path;
    }

    private static string WriteSolidBmp(string dir, string name, int w, int h, byte r, byte g, byte b) =>
        SaveBmp(dir, name, MakeSolidImage(w, h, r, g, b));

    private static RgbImageBuffer MakeLetterAImage(int w, int h, int bx, int by, int bw, int bh)
    {
        var rgb = new byte[w * h * 3];
        for (int i = 0; i < w * h; i++)
        {
            rgb[i * 3] = 20;
            rgb[i * 3 + 1] = 20;
            rgb[i * 3 + 2] = 20;
        }
        for (int y = by; y < by + bh && y < h; y++)
        {
            for (int x = bx; x < bx + bw && x < w; x++)
            {
                int lx = x - bx, ly = y - by;
                bool stroke = lx <= 2 || lx >= bw - 3 || ly <= 2 || (ly >= bh / 2 - 1 && ly <= bh / 2 + 1);
                if (!stroke) continue;
                int idx = (y * w + x) * 3;
                rgb[idx] = 245;
                rgb[idx + 1] = 245;
                rgb[idx + 2] = 245;
            }
        }
        return new RgbImageBuffer(w, h, rgb);
    }
}
