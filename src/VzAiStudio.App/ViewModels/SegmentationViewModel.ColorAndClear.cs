using System.Windows.Input;
using System.Windows.Media;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.ViewModels;

/// <summary>分割標注工作區：標籤選色與清空標注。</summary>
public sealed partial class SegmentationViewModel
{
    public ICommand ClearCurrentCommand { get; private set; } = null!;
    public ICommand ClearAllCommand { get; private set; } = null!;
    public ICommand ClearSelectedImagesCommand { get; private set; } = null!;

    private string? _clearSelectedUndoBackup;
    private List<string> _clearSelectedUndoImageIds = [];

    public LabelPalette Palette => _document.Palette;

    /// <summary>色碼欄位旁色塊的顏色；輸入不合法時顯示透明。</summary>
    public Brush NewLabelColorBrush => LabelColorBrushes.From(NewLabelColor);

    private void BindClearCommands()
    {
        ClearCurrentCommand = new RelayCommand(ClearCurrent);
        ClearAllCommand = new RelayCommand(ClearAll);
        ClearSelectedImagesCommand = new RelayCommand(ClearSelectedImages);
    }

    /// <summary>確認框文字：寫明將清除的張數。</summary>
    public static string BuildClearSelectedConfirmMessage(int count) =>
        $"將清除 {count} 張圖片的標註，清除前會先備份到工程內的 backup 資料夾。可用 Ctrl+Z 復原。確定要清除嗎？";

    /// <summary>把顏色套用到指定類別並寫回工程；重複或不合法時擲出例外。</summary>
    public void SetLabelColor(byte classId, string color)
    {
        WaitForAutoSave();
        var project = _session.ActiveProject;
        if (project is null)
            LabelPaletteService.ChangeColor(_document.Palette, classId, color);
        else
            _session.Segmentations.ChangeLabelColor(project.RootPath, _document, classId, color);
        ReloadLabels();
        if (Components.Count > 0)
            ReloadComponents();
        RequestRefresh?.Invoke();
        var label = LabelPaletteService.Require(_document.Palette, classId);
        StatusText = $"已將類別「{label.Name}」顏色改為 {label.Color}。";
    }

    private void ClearCurrent()
    {
        if (!_loadTracker.IsLoaded || CurrentBitmap is null)
        {
            StatusText = "⚠ 畫布尚未載入，沒有可清空的標注。";
            return;
        }
        if (_loadTracker.PersistTarget is null)
        {
            RequestNotice?.Invoke("清空目前影像標注", "⚠ 目前為保護舊遮罩的檢視狀態，不能清空。");
            return;
        }
        if (RequestConfirm?.Invoke("清空目前影像標注", "⚠ 確定要清除目前影像、目前視圖、目前圖層的標注嗎？可用 Ctrl+Z 復原。") != true)
        {
            StatusText = "已取消清空，標注沒有變更。";
            return;
        }
        StatusText = _editor.ClearCurrentLayer().Message;
        RequestRefresh?.Invoke();
    }

    private void ClearAll()
    {
        const string title = "清空此節點全部標注";
        var project = _session.ActiveProject;
        if (project is null)
            return;
        if (IsPreLabelBusy || LongOperationHub.Shared.IsRunning)
        {
            RequestNotice?.Invoke(title, "目前有作業正在執行，請等作業結束後再清空。");
            return;
        }

        try
        {
            // 先把尚未寫入的編輯存檔，張數與備份才會完整。
            FlushPendingAnnotation();
            if (HasUnsavedAnnotation)
            {
                RequestNotice?.Invoke(title, "目前影像的編輯無法存檔，已取消清空。");
                return;
            }

            int count = _session.Segmentations.CountAnnotatedImages(project.RootPath, _document);
            if (count == 0)
            {
                StatusText = "此節點沒有任何標注可清空。";
                return;
            }

            var message = $"將清空此節點 {count} 張影像的全部標注（包含所有視圖、缺陷／重點學習／不學習圖層，以及已標為 OK 的狀態）。\n\n" +
                          "類別與顏色設定會保留。清空前會先把標注備份到工程內的 backup 資料夾。\n" +
                          "這個動作無法用 Ctrl+Z 復原，確定要清空嗎？";
            if (RequestConfirm?.Invoke(title, message) != true)
            {
                StatusText = "已取消清空，標注沒有變更。";
                return;
            }

            DiscardPendingAutoSave();
            ClearAllAnnotationsResult result;
            // 丟掉舊畫布，避免重新載入時把它寫回去。
            _loadTracker.BeginLoad();
            try
            {
                result = _session.Segmentations.ClearAllAnnotations(project.RootPath, _document, _session.Logs);
            }
            finally
            {
                ReloadImageList(keepSelection: true);
                if (!_loadTracker.IsLoaded && SelectedImage is not null && CurrentBitmap is not null)
                    LoadImage(SelectedImage);
                RequestRefresh?.Invoke();
            }
            StatusText = $"已清空 {result.ClearedImageCount} 張影像的標注。備份位置：{result.BackupDirectory}";
        }
        catch (Exception ex)
        {
            _session.Logs.Error(title, ex.Message, ex);
            StatusText = ex.Message;
            RequestNotice?.Invoke(title, ex.Message);
        }
        RequestRefresh?.Invoke();
    }

    private void ClearSelectedImages()
    {
        const string title = "清除選中圖片的標註";
        var project = _session.ActiveProject;
        if (project is null)
            return;
        if (IsPreLabelBusy || LongOperationHub.Shared.IsRunning)
        {
            RequestNotice?.Invoke(title, "目前有作業正在執行，請等作業結束後再清除。");
            return;
        }

        var ids = ListSelectedImageIds.Count > 0
            ? ListSelectedImageIds.ToList()
            : SelectedImage is null ? [] : new List<string> { SelectedImage.ImageId };
        if (ids.Count == 0)
        {
            StatusText = "請先在左側清單選取要清除標註的影像。";
            return;
        }

        try
        {
            FlushPendingAnnotation();
            if (HasUnsavedAnnotation)
            {
                RequestNotice?.Invoke(title, "目前影像的編輯無法存檔，已取消清除。");
                return;
            }

            var message = BuildClearSelectedConfirmMessage(ids.Count);
            bool? confirmed = RequestConfirmDefaultCancel?.Invoke(title, message)
                ?? RequestConfirm?.Invoke(title, message);
            if (confirmed != true)
            {
                StatusText = "已取消清除，標注沒有變更。";
                return;
            }

            DiscardPendingAutoSave();
            ClearAllAnnotationsResult result;
            _loadTracker.BeginLoad();
            try
            {
                result = _session.Segmentations.ClearSelectedAnnotations(project.RootPath, _document, ids, _session.Logs);
            }
            finally
            {
                ReloadImageList(keepSelection: true);
                if (!_loadTracker.IsLoaded && SelectedImage is not null && CurrentBitmap is not null)
                    LoadImage(SelectedImage);
                RequestRefresh?.Invoke();
            }

            _clearSelectedUndoBackup = result.BackupDirectory;
            _clearSelectedUndoImageIds = ids;
            StatusText = $"已清除 {result.ClearedImageCount} 張圖片的標註。備份位置：{result.BackupDirectory}。可按 Ctrl+Z 復原。";
        }
        catch (Exception ex)
        {
            _session.Logs.Error(title, ex.Message, ex);
            StatusText = ex.Message;
            RequestNotice?.Invoke(title, ex.Message);
        }
        RequestRefresh?.Invoke();
    }

    /// <summary>畫布沒有可復原步驟時，把最近一次「清除選中圖片的標註」從備份還原。</summary>
    public bool TryUndoClearSelectedAnnotations()
    {
        var project = _session.ActiveProject;
        if (project is null || string.IsNullOrWhiteSpace(_clearSelectedUndoBackup) || _clearSelectedUndoImageIds.Count == 0)
            return false;

        try
        {
            FlushPendingAnnotation();
            _session.Segmentations.RestoreSelectedAnnotationsFromBackup(
                project.RootPath,
                _document,
                _clearSelectedUndoBackup,
                _clearSelectedUndoImageIds,
                _session.Logs);
            int restored = _clearSelectedUndoImageIds.Count;
            _clearSelectedUndoBackup = null;
            _clearSelectedUndoImageIds = [];
            ReloadImageList(keepSelection: true);
            if (SelectedImage is not null && CurrentBitmap is not null)
                LoadImage(SelectedImage);
            StatusText = $"已復原 {restored} 張圖片的標註。";
            RequestRefresh?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("復原清除選中圖片標註", ex.Message, ex);
            StatusText = ex.Message;
            RequestNotice?.Invoke("復原清除選中圖片標註", ex.Message);
            return false;
        }
    }
}

/// <summary>把 #RRGGBB 轉成畫面用的筆刷。</summary>
internal static class LabelColorBrushes
{
    public static Brush From(string? hex)
    {
        try
        {
            var (r, g, b) = AnnotationOverlayComposer.ParseColor(LabelPaletteService.NormalizeColor(hex), (0, 0, 0));
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
        catch (VzAiStudio.Core.Exceptions.StudioException)
        {
            return Brushes.Transparent;
        }
    }
}
