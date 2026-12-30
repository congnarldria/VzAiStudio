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

    public LabelPalette Palette => _document.Palette;

    /// <summary>色碼欄位旁色塊的顏色；輸入不合法時顯示透明。</summary>
    public Brush NewLabelColorBrush => LabelColorBrushes.From(NewLabelColor);

    private void BindClearCommands()
    {
        ClearCurrentCommand = new RelayCommand(ClearCurrent);
        ClearAllCommand = new RelayCommand(ClearAll);
    }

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
