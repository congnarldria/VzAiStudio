namespace VzAiStudio.Core.Format;

/// <summary>
/// VzAiStudio 自有資料夾格式常數。刻意不使用任何第三方或阿丘 AIDI 專案格式。
/// </summary>
public static class StudioFormat
{
    public const int CurrentFormatVersion = 1;

    public const string WorkspaceFormatId = "vzws";
    public const string ProjectFormatId = "vzproj";
    public const string VersionFormatId = "vzver";
    public const string ImageCatalogFormatId = "vzimg";
    public const string TagCatalogFormatId = "vztag";
    public const string FlowFormatId = "vzflow";
    public const string ViewFormatId = "vzview";
    public const string SegmentationFormatId = "vzseg";
    public const string DetectionFormatId = "vzdet";
    public const string ClassificationFormatId = "vzcls";
    public const string LocationFormatId = "vzloc";
    public const string GeometricMatchFormatId = "vzgeo";
    public const string AssemblyFormatId = "vzasm";
    public const string ElAssemblyFormatId = "vzelasm";
    public const string OcrFormatId = "vzocr";
    public const string ElOcrFormatId = "vzelocr";
    public const string ResumeFormatId = "vzresume";
    public const string SplitFormatId = "vzsplit";
    public const string ModelFormatId = "vzmodel";
    public const string CurveFormatId = "vzcurve";
    public const string EvalFormatId = "vzeval";
    public const string PendingRollbackFormatId = "vzrollback";
    public const string RecentProjectsFormatId = "vzrecent";
    public const string WorkspaceSettingsFormatId = "vzwsset";

    public const string WorkspaceDescriptorFileName = "workspace.vzws.json";
    public const string WorkspaceSettingsFileName = "workspace-settings.json";
    public const string ProjectDescriptorFileName = "project.vzproj.json";
    public const string ImageCatalogFileName = "catalog.json";
    public const string TagCatalogFileName = "tags.json";
    public const string FlowFileName = "flow.vzflow.json";
    public const string VersionDescriptorFileName = "version.vzver.json";
    public const string VersionTagCatalogFileName = "tags.json";
    public const string VersionFlowFileName = "flow.vzflow.json";
    public const string ViewFileSuffix = ".vzview.json";
    public const string SegmentationDocumentFileName = "palette.vzseg.json";
    public const string DetectionDocumentFileName = "palette.vzdet.json";
    public const string ClassificationDocumentFileName = "palette.vzcls.json";
    public const string DetectionBoxSuffix = ".vzbox.json";
    public const string DetectionWeightsFileName = "model.vzdet.pt";
    public const string DetectionOptimizerFileName = "optim.vzdet.pt";
    public const string ClassificationWeightsFileName = "model.vzcls.pt";
    public const string ClassificationOptimizerFileName = "optim.vzcls.pt";
    public const string ResumeMetaFileName = "resume-meta.json";
    public const string DetectionPredictionSuffix = ".vzdetprd.json";
    public const string ClassificationPredictionSuffix = ".vzclsprd.json";
    public const string LocationDocumentFileName = "palette.vzloc.json";
    public const string LocationPointSuffix = ".vzpts.json";
    public const string LocationWeightsFileName = "model.vzloc.pt";
    public const string LocationOptimizerFileName = "optim.vzloc.pt";
    public const string GeometricMatchDocumentFileName = "geom.vzgeo.json";
    public const string AssemblyDocumentFileName = "palette.vzasm.json";
    public const string ElAssemblyDocumentFileName = "elasm.vzelasm.json";
    public const string OcrDocumentFileName = "palette.vzocr.json";
    public const string OcrBoxSuffix = ".vzocr.json";
    public const string OcrWeightsFileName = "model.vzocr.pt";
    public const string OcrOptimizerFileName = "optim.vzocr.pt";
    public const string ElOcrDocumentFileName = "elocr.vzelocr.json";
    public const string DefectMaskSuffix = ".defect.vzrle";
    public const string FocusMaskSuffix = ".focus.vzrle";
    public const string IgnoreMaskSuffix = ".ignore.vzrle";
    public const string ModelWeightsFileName = "model.vzseg.pt";
    public const string LegacyModelWeightsFileName = "model.pt";
    public const string ModelMetaFileName = "model-meta.json";
    public const string SplitFileName = "split.json";
    public const string ThresholdsFileName = "thresholds.json";
    public const string CurvesFileName = "curves.json";
    public const string EvalReportFileName = "eval-report.json";
    public const string PredictionCacheSuffix = ".vzprd";
    public const string PendingRollbackFileName = "pending-rollback.json";
    public const string ThumbnailFileName = "thumbnail.png";
    public const string RecentProjectsFileName = "recent-projects.json";

    public const string ImagesFolderName = "images";
    public const string LabelsFolderName = "labels";
    public const string ViewsFolderName = "views";
    public const string ModelsFolderName = "models";
    public const string PredictionsFolderName = "predictions";
    public const string DeletedViewsFolderName = "deleted-views";
    public const string DeletedLabelsFolderName = "deleted-labels";
    public const string DeletedModelsFolderName = "deleted-models";
    public const string VersionModelsFolderName = "models";
    public const string VersionsFolderName = "versions";
    public const string VersionBlobsFolderName = "blobs";
    public const string VersionLabelsFolderName = "labels";
    public const string CacheFolderName = "cache";
    public const string TempFolderName = "temp";

    public const int RecentProjectsLimit = 12;
    public const int MaxNameLength = 80;
    public const int MinTagHotkeySlot = 1;
    public const int MaxTagHotkeySlot = 9;
    public const int GalleryTagCapsuleLimit = 3;
}
