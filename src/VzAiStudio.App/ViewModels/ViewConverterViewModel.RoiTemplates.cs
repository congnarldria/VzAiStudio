using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using Microsoft.Win32;
using VzAiStudio.Core.Inference;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.ViewModels;

/// <summary>P2-4：視圖轉換器「ROI 模板庫」分頁的畫面狀態與命令。</summary>
public sealed partial class ViewConverterViewModel
{
    private RoiTemplateLibraryService? _roiTemplateLibrary;
    private string _roiTemplateName = "";
    private string _roiTemplateModelSeries = "";
    private string _roiTemplateDescription = "";
    private string _roiTemplateFilter = "";
    private int _roiTemplateApplyModeIndex;
    private bool _roiTemplateOverwrite;
    private bool _roiTemplateReuseAlignment = true;
    private RoiTemplateSummary? _selectedRoiTemplate;
    private string _roiTemplateStatusText = "尚未操作 ROI 模板庫。";
    private string _roiTemplateSummaryText = "";

    /// <summary>模板庫清單。</summary>
    public ObservableCollection<RoiTemplateSummary> RoiTemplates { get; } = new();

    public IReadOnlyList<string> RoiTemplateApplyModeNames { get; } =
        ["依影像比例縮放", "維持原像素尺寸", "依定位對齊自動貼合"];

    public ICommand SaveRoiTemplateCommand { get; private set; } = null!;
    public ICommand RefreshRoiTemplatesCommand { get; private set; } = null!;
    public ICommand DeleteRoiTemplateCommand { get; private set; } = null!;
    public ICommand ApplyRoiTemplateCommand { get; private set; } = null!;
    public ICommand PreviewRoiTemplateCommand { get; private set; } = null!;
    public ICommand ExportRoiTemplateCommand { get; private set; } = null!;
    public ICommand ImportRoiTemplateCommand { get; private set; } = null!;

    public string RoiTemplateName { get => _roiTemplateName; set => SetProperty(ref _roiTemplateName, value); }
    public string RoiTemplateModelSeries { get => _roiTemplateModelSeries; set => SetProperty(ref _roiTemplateModelSeries, value); }
    public string RoiTemplateDescription { get => _roiTemplateDescription; set => SetProperty(ref _roiTemplateDescription, value); }
    public int RoiTemplateApplyModeIndex { get => _roiTemplateApplyModeIndex; set => SetProperty(ref _roiTemplateApplyModeIndex, value); }

    /// <summary>同名模板已存在時是否允許覆蓋。</summary>
    public bool RoiTemplateOverwrite { get => _roiTemplateOverwrite; set => SetProperty(ref _roiTemplateOverwrite, value); }

    /// <summary>套用時是否沿用模板保存的定位對齊規則。</summary>
    public bool RoiTemplateReuseAlignment { get => _roiTemplateReuseAlignment; set => SetProperty(ref _roiTemplateReuseAlignment, value); }

    public string RoiTemplateFilter
    {
        get => _roiTemplateFilter;
        set
        {
            if (SetProperty(ref _roiTemplateFilter, value))
                RefreshRoiTemplates();
        }
    }

    public RoiTemplateSummary? SelectedRoiTemplate { get => _selectedRoiTemplate; set => SetProperty(ref _selectedRoiTemplate, value); }
    public string RoiTemplateStatusText { get => _roiTemplateStatusText; private set => SetProperty(ref _roiTemplateStatusText, value); }
    public string RoiTemplateSummaryText { get => _roiTemplateSummaryText; private set => SetProperty(ref _roiTemplateSummaryText, value); }

    public string RoiTemplateLibraryPathText => "模板庫資料夾：" + RoiLibrary.LibraryDirectory;

    private RoiTemplateLibraryService RoiLibrary => _roiTemplateLibrary ??= new RoiTemplateLibraryService();

    private void BindRoiTemplateCommands()
    {
        SaveRoiTemplateCommand = new RelayCommand(SaveCurrentViewAsRoiTemplate);
        RefreshRoiTemplatesCommand = new RelayCommand(RefreshRoiTemplates);
        DeleteRoiTemplateCommand = new RelayCommand(DeleteSelectedRoiTemplate);
        ApplyRoiTemplateCommand = new RelayCommand(() => ApplySelectedRoiTemplate(writeToView: true));
        PreviewRoiTemplateCommand = new RelayCommand(() => ApplySelectedRoiTemplate(writeToView: false));
        ExportRoiTemplateCommand = new RelayCommand(ExportSelectedRoiTemplate);
        ImportRoiTemplateCommand = new RelayCommand(ImportRoiTemplate);
        RefreshRoiTemplates();
    }

    private RoiTemplateApplyMode CurrentRoiApplyMode() => RoiTemplateApplyModeIndex switch
    {
        1 => RoiTemplateApplyMode.PixelPreserve,
        2 => RoiTemplateApplyMode.LocationAligned,
        _ => RoiTemplateApplyMode.ProportionalScale
    };

    private void RefreshRoiTemplates()
    {
        try
        {
            var selectedId = SelectedRoiTemplate?.TemplateId;
            RoiTemplates.Clear();
            foreach (var item in RoiLibrary.ListTemplates(RoiTemplateFilter))
                RoiTemplates.Add(item);
            SelectedRoiTemplate = selectedId is null
                ? RoiTemplates.FirstOrDefault()
                : RoiTemplates.FirstOrDefault(t => t.TemplateId == selectedId) ?? RoiTemplates.FirstOrDefault();
            RoiTemplateStatusText = RoiTemplates.Count == 0
                ? (string.IsNullOrWhiteSpace(RoiTemplateFilter) ? "模板庫目前沒有任何 ROI 模板。" : $"模板庫中沒有符合「{RoiTemplateFilter.Trim()}」的模板。")
                : $"模板庫共有 {RoiTemplates.Count} 個模板。";
        }
        catch (Exception ex)
        {
            RoiTemplateStatusText = "讀取 ROI 模板庫失敗：" + ex.Message;
        }
    }

    /// <summary>嘗試解析指定影像的上游定位／幾何匹配姿態；沒有上游或未命中時回傳空清單。</summary>
    private List<AlignedTargetPose> TryResolvePoses(string imageId, out string note)
    {
        note = "";
        var project = _session.ActiveProject;
        if (project is null)
            return [];
        var record = project.Catalog.Images.FirstOrDefault(i => string.Equals(i.Id, imageId, StringComparison.OrdinalIgnoreCase));
        if (record is null)
            return [];
        var path = ProjectService.ResolveImagePath(project.RootPath, record);
        if (!File.Exists(path))
        {
            note = "影像檔不存在：" + record.FileName;
            return [];
        }

        try
        {
            var decoded = OneClickInferenceService.DecodeImageFile(path);
            var resolution = _session.ViewConverters.GenerateAlignedViewsForImage(
                project, _nodeId, _editor.Document, record.Id, decoded,
                _session.GeometricMatches, _session.LocationTraining, new NativeSegmentationBridge());
            note = resolution.StatusNote;
            return resolution.Active ? resolution.Poses : [];
        }
        catch (Exception ex)
        {
            note = "解析定位對齊結果失敗：" + ex.Message;
            return [];
        }
    }

    private (int Width, int Height)? CurrentImageSize()
    {
        if (SelectedImage is null)
            return null;
        if (CurrentBitmap is not null)
            return (CurrentBitmap.PixelWidth, CurrentBitmap.PixelHeight);
        var size = _editor.GetImageSize(SelectedImage.ImageId);
        return ((int)Math.Round(size.Width), (int)Math.Round(size.Height));
    }

    private Dictionary<string, string> ViewTagNameMap()
    {
        var project = _session.ActiveProject;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (project is null)
            return map;
        foreach (var tag in project.Tags.Tags.Where(t => t.Kind == TagKind.View))
            map[tag.Id] = tag.Name;
        return map;
    }

    private void SaveCurrentViewAsRoiTemplate()
    {
        if (SelectedImage is null || CurrentImageSize() is not { } size)
        {
            RoiTemplateStatusText = "請先選取一張影像。";
            return;
        }

        try
        {
            SyncAlignSettingsToDocument();
            var poses = TryResolvePoses(SelectedImage.ImageId, out var poseNote);
            var template = RoiLibrary.CreateFromView(
                _editor.Document,
                SelectedImage.ImageId,
                size.Width,
                size.Height,
                RoiTemplateName,
                RoiTemplateModelSeries,
                RoiTemplateDescription,
                ViewTagNameMap(),
                sourcePose: poses.Count > 0 ? RoiTemplatePose.FromAlignedTarget(poses[0]) : null);
            string path = RoiLibrary.SaveTemplate(template, RoiTemplateOverwrite);
            RefreshRoiTemplates();
            SelectedRoiTemplate = RoiTemplates.FirstOrDefault(t => t.TemplateId == template.TemplateId) ?? SelectedRoiTemplate;
            string poseText = template.SourcePose is { } p
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"已保存來源工件姿態（中心 ({p.Cx:0.##}, {p.Cy:0.##})、角度 {p.AngleDeg:0.##}°）。")
                : "未取得來源工件姿態" + (string.IsNullOrWhiteSpace(poseNote) ? "" : $"（{poseNote}）") + "；之後以「依定位對齊自動貼合」套用時需要來源姿態。";
            RoiTemplateStatusText = $"已將目前視圖存為模板「{template.Name}」，共 {template.Regions.Count} 個區域。";
            RoiTemplateSummaryText = "區域：" + string.Join("、", template.Regions.Select(r => r.Label)) + "\n" + poseText + "\n檔案：" + path;
            StatusText = RoiTemplateStatusText;
        }
        catch (Exception ex)
        {
            RoiTemplateStatusText = "儲存 ROI 模板失敗：" + ex.Message;
            RoiTemplateSummaryText = RoiTemplateStatusText;
            StatusText = RoiTemplateStatusText;
        }
    }

    private void DeleteSelectedRoiTemplate()
    {
        if (SelectedRoiTemplate is null)
        {
            RoiTemplateStatusText = "請先在模板庫清單選擇要刪除的模板。";
            return;
        }

        var item = SelectedRoiTemplate;
        if (RequestConfirm?.Invoke("刪除 ROI 模板", $"確定要刪除模板「{item.Name}」嗎？此動作無法復原。") != true)
        {
            RoiTemplateStatusText = "已取消刪除。";
            return;
        }

        try
        {
            RoiLibrary.DeleteTemplate(item.TemplateId);
            SelectedRoiTemplate = null;
            RefreshRoiTemplates();
            RoiTemplateStatusText = $"已刪除模板「{item.Name}」。";
        }
        catch (Exception ex)
        {
            RoiTemplateStatusText = "刪除 ROI 模板失敗：" + ex.Message;
        }
    }

    private void ApplySelectedRoiTemplate(bool writeToView)
    {
        if (SelectedRoiTemplate is null)
        {
            RoiTemplateStatusText = "請先在模板庫清單選擇要套用的模板。";
            return;
        }
        if (SelectedImage is null || CurrentImageSize() is not { } size)
        {
            RoiTemplateStatusText = "請先選取一張目標影像。";
            return;
        }

        try
        {
            var template = RoiLibrary.GetTemplate(SelectedRoiTemplate.TemplateId);
            var mode = CurrentRoiApplyMode();
            var options = new RoiTemplateApplyOptions { ReuseAlignmentConfig = RoiTemplateReuseAlignment };
            string poseNote = "";
            if (mode == RoiTemplateApplyMode.LocationAligned || mode == RoiTemplateApplyMode.PixelPreserve)
            {
                var poses = TryResolvePoses(SelectedImage.ImageId, out poseNote);
                if (poses.Count > 0)
                    options.TargetPoses = poses;
            }

            RoiTemplateApplyResult result;
            if (writeToView)
            {
                result = RoiLibrary.ApplyToView(template, _editor.Document, SelectedImage.ImageId, size.Width, size.Height, mode, options);
            }
            else
            {
                result = RoiLibrary.PreviewApply(template, size.Width, size.Height, mode, options, SelectedImage.ImageId);
            }

            var lines = new List<string> { result.Summary };
            if (!result.Success && !string.IsNullOrWhiteSpace(poseNote))
                lines.Add("定位對齊狀態：" + poseNote);
            lines.AddRange(result.Regions.Select(r => r.Describe()));
            if (result.WasClamped)
                lines.Add("注意：有區域超出目標影像邊界，已安全夾限，請確認下方警告。");
            lines.AddRange(result.Warnings.Select(w => "警告：" + w));
            RoiTemplateSummaryText = string.Join("\n", lines);
            RoiTemplateStatusText = result.Success
                ? (writeToView ? $"已套用模板「{template.Name}」到目前視圖。" : $"已預覽模板「{template.Name}」的套用結果（尚未寫入）。")
                : "套用 ROI 模板失敗：" + result.Message;
            StatusText = RoiTemplateStatusText;

            if (result.Success && writeToView)
            {
                Persist();
                LoadAlignSettingsFromDocument();
                RefreshParamPanel();
                ReloadImageList(keepSelection: true);
                RefreshMasks();
                RequestRefresh?.Invoke();
            }
        }
        catch (Exception ex)
        {
            RoiTemplateStatusText = "套用 ROI 模板失敗：" + ex.Message;
            RoiTemplateSummaryText = RoiTemplateStatusText;
            StatusText = RoiTemplateStatusText;
        }
    }

    private void ExportSelectedRoiTemplate()
    {
        if (SelectedRoiTemplate is null)
        {
            RoiTemplateStatusText = "請先在模板庫清單選擇要匯出的模板。";
            return;
        }

        try
        {
            var template = RoiLibrary.GetTemplate(SelectedRoiTemplate.TemplateId);
            var dlg = new SaveFileDialog
            {
                Title = "匯出 ROI 模板",
                Filter = "VzAiStudio ROI 模板 (*.vzroi.json)|*.vzroi.json|JSON 檔 (*.json)|*.json",
                FileName = MakeSafeFileName(template.Name) + RoiTemplateLibraryService.FileExtension,
                DefaultExt = RoiTemplateLibraryService.FileExtension
            };
            if (dlg.ShowDialog() != true)
            {
                RoiTemplateStatusText = "已取消匯出。";
                return;
            }

            RoiLibrary.ExportTemplateFile(template, dlg.FileName);
            RoiTemplateStatusText = $"已匯出模板「{template.Name}」：" + dlg.FileName;
        }
        catch (Exception ex)
        {
            RoiTemplateStatusText = "匯出 ROI 模板失敗：" + ex.Message;
        }
    }

    private void ImportRoiTemplate()
    {
        try
        {
            var dlg = new OpenFileDialog
            {
                Title = "匯入 ROI 模板",
                Filter = "VzAiStudio ROI 模板 (*.vzroi.json)|*.vzroi.json|JSON 檔 (*.json)|*.json",
                CheckFileExists = true
            };
            if (dlg.ShowDialog() != true)
            {
                RoiTemplateStatusText = "已取消匯入。";
                return;
            }

            var template = RoiLibrary.ImportTemplateFile(dlg.FileName);
            bool overwrite = RoiTemplateOverwrite;
            try
            {
                RoiLibrary.SaveTemplate(template, overwrite, preserveTimestamps: true);
            }
            catch (Exception ex) when (!overwrite)
            {
                if (RequestConfirm?.Invoke("匯入 ROI 模板", ex.Message + "\n\n是否覆蓋既有模板？") != true)
                {
                    RoiTemplateStatusText = "已取消匯入：" + ex.Message;
                    return;
                }
                RoiLibrary.SaveTemplate(template, overwrite: true, preserveTimestamps: true);
            }

            RefreshRoiTemplates();
            SelectedRoiTemplate = RoiTemplates.FirstOrDefault(t => t.TemplateId == template.TemplateId) ?? SelectedRoiTemplate;
            RoiTemplateStatusText = $"已匯入模板「{template.Name}」，共 {template.Regions.Count} 個區域。";
        }
        catch (Exception ex)
        {
            RoiTemplateStatusText = "匯入 ROI 模板失敗：" + ex.Message;
        }
    }

    private static string MakeSafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string((name ?? "").Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return safe.Length == 0 ? "roi-template" : safe;
    }
}
