using System.IO;
using System.Windows.Input;
using VzAiStudio.App.Services;
using VzAiStudio.Core.AutoLabeling;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.ViewModels;

/// <summary>
/// 分割標注工作區：AI 像素級不規則預標、三種批量選圖與草稿接受／放棄流程。
/// </summary>
public sealed partial class SegmentationViewModel
{
    private readonly Dictionary<string, SegmentationPreLabelDraft> _preLabelDrafts = new(StringComparer.OrdinalIgnoreCase);
    private readonly SegmentationPreLabelService _preLabelService = new(
        cloudMaskRefiner: new VzAiStudio.App.Services.SamCloudBoxMaskRefiner());
    private bool _hasPreLabelDraft;
    private string _preLabelDraftSummary = "";
    private bool _isPreLabelBusy;

    public event Action<AiPreLabelDialogOpenOptions>? RequestOpenAiPreLabelDialog;
    public event Action? RequestRestoreImageListSelection;

    public ICommand OpenAiPreLabelCommand { get; private set; } = null!;
    public ICommand OpenAiPreLabelFromListCommand { get; private set; } = null!;
    public ICommand AcceptPreLabelDraftCommand { get; private set; } = null!;
    public ICommand DiscardPreLabelDraftCommand { get; private set; } = null!;

    private readonly List<string> _listSelectedImageIds = [];

    /// <summary>左側清單目前已選影像的識別碼，依清單順序。</summary>
    public IReadOnlyList<string> ListSelectedImageIds => _listSelectedImageIds;

    public int ListSelectedCount => _listSelectedImageIds.Count;

    public bool HasPreLabelDraft
    {
        get => _hasPreLabelDraft;
        private set => SetProperty(ref _hasPreLabelDraft, value);
    }

    public string PreLabelDraftSummary
    {
        get => _preLabelDraftSummary;
        private set => SetProperty(ref _preLabelDraftSummary, value);
    }

    public bool IsPreLabelBusy
    {
        get => _isPreLabelBusy;
        private set => SetProperty(ref _isPreLabelBusy, value);
    }

    private void BindAiPreLabelCommands()
    {
        OpenAiPreLabelCommand = new RelayCommand(() => RequestOpenAiPreLabelDialog?.Invoke(BuildAiPreLabelDialogOpenOptions(fromImageListContextMenu: false)));
        OpenAiPreLabelFromListCommand = new RelayCommand(() => RequestOpenAiPreLabelDialog?.Invoke(BuildAiPreLabelDialogOpenOptions(fromImageListContextMenu: true)));
        AcceptPreLabelDraftCommand = new RelayCommand(AcceptCurrentPreLabelDraft);
        DiscardPreLabelDraftCommand = new RelayCommand(DiscardCurrentPreLabelDraft);
    }

    /// <summary>由清單 SelectionChanged 同步已選影像。畫布仍只顯示焦點那一張。</summary>
    public void SetListSelectedImages(IEnumerable<SegmentationImageItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in Images)
        {
            if (items.Any(i => string.Equals(i.ImageId, image.ImageId, StringComparison.OrdinalIgnoreCase)) &&
                seen.Add(image.ImageId))
            {
                ids.Add(image.ImageId);
            }
        }

        _listSelectedImageIds.Clear();
        _listSelectedImageIds.AddRange(ids);
        OnPropertyChanged(nameof(ListSelectedImageIds));
        OnPropertyChanged(nameof(ListSelectedCount));
    }

    /// <summary>
    /// 工具列開啟時：已選超過 1 張才預設「清單中已選」；右鍵選單開啟時一律預設該模式。
    /// </summary>
    public AiPreLabelDialogOpenOptions BuildAiPreLabelDialogOpenOptions(bool fromImageListContextMenu)
    {
        var ids = ListSelectedImageIds.Count > 0
            ? ListSelectedImageIds.ToList()
            : SelectedImage is null ? [] : new List<string> { SelectedImage.ImageId };
        bool preferList = fromImageListContextMenu || ids.Count > 1;
        return new AiPreLabelDialogOpenOptions
        {
            FromImageListContextMenu = fromImageListContextMenu,
            PreferListSelectedMode = preferList,
            SelectedImageIds = ids
        };
    }

    /// <summary>建立目前圖庫候選清單（含 1-based 編號、是否已標註與疑似缺陷分數），供三種批量選圖模式使用。</summary>
    public List<AutoLabelImageCandidate> BuildAutoLabelCandidates(bool computeDefectScores)
    {
        var project = _session.ActiveProject;
        var list = new List<AutoLabelImageCandidate>(Images.Count);
        for (int i = 0; i < Images.Count; i++)
        {
            var item = Images[i];
            bool isLabeled = !string.IsNullOrWhiteSpace(item.StatusText) &&
                             !item.StatusText.Contains("未標", StringComparison.Ordinal);

            double score = 0.0;
            if (computeDefectScores && project is not null)
            {
                score = _preLabelService.ComputeSuspectedDefectScore(project, _nodeId, item.ImageId);
                if (score <= 0.0)
                {
                    var imgRec = project.Catalog.Images.FirstOrDefault(x => string.Equals(x.Id, item.ImageId, StringComparison.OrdinalIgnoreCase));
                    var imgPath = imgRec is not null ? ProjectService.ResolveImagePath(project.RootPath, imgRec) : null;
                    if (!string.IsNullOrWhiteSpace(imgPath) && File.Exists(imgPath))
                    {
                        try
                        {
                            var bmp = _loader.LoadFullImage(imgPath);
                            var buf = RgbImageBufferConverter.FromBitmap(bmp);
                            score = _preLabelService.ComputeSuspectedDefectScore(project, _nodeId, item.ImageId, buf);
                        }
                        catch
                        {
                            score = 0.0;
                        }
                    }
                }
            }

            list.Add(new AutoLabelImageCandidate
            {
                ImageId = item.ImageId,
                FileName = item.FileName,
                OneBasedIndex = i + 1,
                IsLabeled = isLabeled,
                SuspectedDefectScore = score
            });
        }
        return list;
    }

    /// <summary>依所選批量模式與 AI 來源產生像素級不規則草稿（非同步執行不凍結介面）。</summary>
    public async Task<(bool Success, string Message)> RunAiPreLabelBatchAsync(
        AutoLabelBatchSelectionRequest selectionRequest,
        string providerId,
        CancellationToken ct = default)
    {
        var project = _session.ActiveProject;
        if (project is null)
            return (false, "尚未開啟專案，無法執行 AI 不規則預標。");

        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        bool ownsHub = false;
        if (ct == default)
        {
            if (!hub.TryBegin("AI 自動標註", "正在準備 AI 自動標註…", out ct))
                return (false, "已有長時間作業執行中，請等待完成或先按「停止」。");
            ownsHub = true;
        }
        IsPreLabelBusy = true;
        string hubOutcome = "完成";
        string hubFinal = "";
        try
        {
            bool needDefectScore = selectionRequest.Mode == AutoLabelBatchMode.RandomCount && selectionRequest.PrioritizeDefective;
            StatusText = needDefectScore
                ? "正在評估圖庫疑似缺陷分數並挑選影像..."
                : "正在挑選待預標影像...";

            var candidates = await Task.Run(() => BuildAutoLabelCandidates(needDefectScore), ct);
            selectionRequest.CurrentImageId = SelectedImage?.ImageId;
            var picked = AutoLabelBatchSelection.Select(candidates, selectionRequest);
            if (!picked.Success)
            {
                StatusText = picked.Message;
                return (false, picked.Message);
            }

            var gatewaySettings = AiGatewaySettingsStore.Load();
            int okCount = 0;
            int failCount = 0;
            string? firstError = null;
            string? firstDraftImageId = null;

            foreach (var target in picked.Selected)
            {
                ct.ThrowIfCancellationRequested();
                StatusText = $"AI 不規則預標進行中：第 {target.OneBasedIndex} 張（{target.FileName}）...";
                hub.Report($"正在自動標註 影像 {okCount + failCount + 1}/{picked.Selected.Count}：{target.FileName}", okCount + failCount, picked.Selected.Count, $"影像 {okCount + failCount + 1}/{picked.Selected.Count}");

                var imgRec = project.Catalog.Images.FirstOrDefault(x => string.Equals(x.Id, target.ImageId, StringComparison.OrdinalIgnoreCase));
                if (imgRec is null)
                {
                    failCount++;
                    firstError ??= $"找不到影像檔案紀錄：{target.FileName}";
                    continue;
                }

                var imgPath = ProjectService.ResolveImagePath(project.RootPath, imgRec);
                if (!File.Exists(imgPath))
                {
                    failCount++;
                    firstError ??= $"影像檔案不存在：{imgRec.FileName}";
                    continue;
                }

                RgbImageBuffer rgb;
                try
                {
                    // 讀圖放到背景執行緒，避免大圖解碼卡住 UI。
                    rgb = await Task.Run(() =>
                    {
                        var bmp = _loader.LoadFullImage(imgPath);
                        return RgbImageBufferConverter.FromBitmap(bmp);
                    }, ct);
                }
                catch (Exception ex)
                {
                    failCount++;
                    firstError ??= $"讀取影像失敗（{target.FileName}）：{ex.Message}";
                    continue;
                }

                var result = await _preLabelService.GenerateDraftAsync(
                    project,
                    _nodeId,
                    target.ImageId,
                    SelectedView?.ViewId ?? "default",
                    rgb,
                    providerId,
                    gatewaySettings,
                    ct);

                if (result.Success && result.Draft is not null)
                {
                    _preLabelDrafts[target.ImageId] = result.Draft;
                    okCount++;
                    firstDraftImageId ??= target.ImageId;
                }
                else
                {
                    failCount++;
                    firstError ??= result.Message;
                }
            }

            if (okCount == 0)
            {
                var err = firstError ?? "未能產生任何不規則預標草稿。";
                StatusText = err;
                return (false, err);
            }

            // 切到第一張成功產生草稿的影像，立即在畫布呈現像素級不規則草稿。
            if (!string.IsNullOrWhiteSpace(firstDraftImageId) &&
                !string.Equals(SelectedImage?.ImageId, firstDraftImageId, StringComparison.OrdinalIgnoreCase))
            {
                var match = Images.FirstOrDefault(x => string.Equals(x.ImageId, firstDraftImageId, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                    SelectedImage = match;
            }

            SyncCurrentImagePreLabelDraftToCanvas();

            string summary = failCount == 0
                ? $"已完成 {okCount} 張 AI 像素級不規則預標草稿。請在畫布檢視後按「接受草稿」即可用筆刷微調，或按「放棄草稿」。"
                : $"已完成 {okCount} 張草稿，另有 {failCount} 張失敗（{firstError}）。";
            StatusText = summary;
            return (true, summary);
        }
        catch (OperationCanceledException)
        {
            hubOutcome = "已停止";
            StatusText = "AI 自動標註已停止。已產生的草稿仍保留，可檢視後接受或放棄。";
            hubFinal = StatusText;
            return (false, StatusText);
        }
        finally
        {
            IsPreLabelBusy = false;
            if (ownsHub)
                hub.Finish(hubOutcome, string.IsNullOrEmpty(hubFinal) ? StatusText : hubFinal);
        }
    }

    /// <summary>切換影像後呼叫：若該影像有暫存的 AI 不規則草稿，立即顯示在畫布上供接受或放棄。</summary>
    private void SyncCurrentImagePreLabelDraftToCanvas()
    {
        var imageId = SelectedImage?.ImageId;
        if (!string.IsNullOrWhiteSpace(imageId) &&
            _preLabelDrafts.TryGetValue(imageId, out var draft) &&
            !draft.IsApplied &&
            draft.Width == _editor.Canvas.Width &&
            draft.Height == _editor.Canvas.Height)
        {
            _editor.SetExternalPreviewMask(draft.Mask);
            HasPreLabelDraft = true;
            PreLabelDraftSummary = $"{draft.Summary}（來源：{draft.ProviderDisplayName}）— 接受後可用筆刷繼續微調";
        }
        else
        {
            HasPreLabelDraft = false;
            PreLabelDraftSummary = "";
        }
        RequestRefresh?.Invoke();
    }

    private void AcceptCurrentPreLabelDraft()
    {
        var project = _session.ActiveProject;
        var imageId = SelectedImage?.ImageId;
        if (project is null || string.IsNullOrWhiteSpace(imageId) || !_preLabelDrafts.TryGetValue(imageId, out var draft))
        {
            HasPreLabelDraft = false;
            PreLabelDraftSummary = "";
            return;
        }

        if (_loadTracker.PersistTarget is null)
        {
            RequestNotice?.Invoke("AI 不規則預標", "畫布尚未載入或目前為保護舊遮罩的檢視狀態，未寫入標注。");
            return;
        }

        byte targetClassId = LabelPaletteService.ResolvePaintId(_document.Palette);
        var viewId = _loadTracker.PersistTarget.Value.ViewId;
        var res = SegmentationPreLabelService.ApplyDraftToCanvas(
            _editor,
            _session.Segmentations,
            project,
            _document,
            imageId,
            viewId,
            targetClassId,
            draft);

        _preLabelDrafts.Remove(imageId);
        HasPreLabelDraft = false;
        PreLabelDraftSummary = "";
        StatusText = res.Message;
        if (!res.Success)
            RequestNotice?.Invoke("AI 不規則預標", res.Message);
        else
        {
            _dirtySave.MarkClean();
            // 接受草稿已把狀態寫成 NG，左側清單徽章要立刻從「未標注」更新。
            ReloadImageList(keepSelection: true);
        }
        RequestRefresh?.Invoke();
    }

    private void DiscardCurrentPreLabelDraft()
    {
        var imageId = SelectedImage?.ImageId;
        if (!string.IsNullOrWhiteSpace(imageId))
            _preLabelDrafts.Remove(imageId);
        _editor.SetExternalPreviewMask(null);
        HasPreLabelDraft = false;
        PreLabelDraftSummary = "";
        StatusText = "已放棄本張 AI 不規則預標草稿，未更動原有標注。";
        RequestRefresh?.Invoke();
    }
}

/// <summary>開啟 AI 預標對話框時帶入的清單選取與預設模式。</summary>
public sealed class AiPreLabelDialogOpenOptions
{
    public bool FromImageListContextMenu { get; init; }
    public bool PreferListSelectedMode { get; init; }
    public IReadOnlyList<string> SelectedImageIds { get; init; } = Array.Empty<string>();
}
