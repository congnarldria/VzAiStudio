// 分類、檢測、OCR、定位與 VLM 工作區的標注自動儲存接線。
using VzAiStudio.Core.Services;
using VzAiStudio.Core.VlmDetection;

namespace VzAiStudio.App.ViewModels;

/// <summary>把自動儲存的結果顯示在模組狀態列，失敗時寫入 studio.log。</summary>
internal static class ModuleAutoSaveWiring
{
    public static ModuleAnnotationAutoSaver Create(StudioSession session, string description, Action<string> show)
    {
        var saver = new ModuleAnnotationAutoSaver(description);
        var ui = SynchronizationContext.Current;
        saver.Saved += () =>
        {
            string text = $"已自動儲存 {DateTime.Now:HH:mm:ss}";
            if (ui is not null) ui.Post(_ => show(text), null);
        };
        saver.Failed += ex =>
        {
            session.Logs.Error("自動儲存", description + "自動儲存失敗：" + ex.Message, ex);
            string text = "自動儲存失敗：" + ex.Message;
            if (ui is not null) ui.Post(_ => show(text), null);
        };
        return saver;
    }
}

public sealed partial class ClassificationViewModel : IAutoSaveWorkspace
{
    private string _autoSaveText = "";

    public ModuleAnnotationAutoSaver AutoSave { get; private set; } = null!;
    public string AutoSaveText { get => _autoSaveText; private set => SetProperty(ref _autoSaveText, value); }

    private void InitAutoSave()
    {
        AutoSave = ModuleAutoSaveWiring.Create(_session, "分類不學習區", t => AutoSaveText = t);
        // 復原、重做、貼上等編輯都會要求重繪畫布，統一在這裡檢查內容是否變動。
        RequestRefresh += () => AutoSave.CaptureIfChanged();
    }

    private void AttachAutoSave(string autoRoot, string autoImage, string autoView)
    {
            int aw = _currentBitmap!.PixelWidth, ah = _currentBitmap.PixelHeight;
        AutoSave.Attach(() => { return (null, _ignore); }, () =>
        {
            _session.Classifications.SaveIgnore(autoRoot, _document, autoImage, autoView, aw, ah, _ignore);
        });
    }
}

public sealed partial class DetectionViewModel : IAutoSaveWorkspace
{
    private string _autoSaveText = "";

    public ModuleAnnotationAutoSaver AutoSave { get; private set; } = null!;
    public string AutoSaveText { get => _autoSaveText; private set => SetProperty(ref _autoSaveText, value); }

    private void InitAutoSave()
    {
        AutoSave = ModuleAutoSaveWiring.Create(_session, "檢測標注", t => AutoSaveText = t);
        // 復原、重做、貼上等編輯都會要求重繪畫布，統一在這裡檢查內容是否變動。
        RequestRefresh += () => AutoSave.CaptureIfChanged();
    }

    private void AttachAutoSave(string autoRoot, string autoImage, string autoView)
    {
        var ed = _editor;
        AutoSave.Attach(() => { return (ed.Boxes, ed.Ignore); }, () =>
        {
            _session.Detections.SaveView(autoRoot, _document, autoImage, autoView, ed.Width, ed.Height, ed.Boxes, ed.Ignore);
            var item = Images.FirstOrDefault(i => i.Id == autoImage);
            if (item is not null && _document.Images.TryGetValue(autoImage, out var rec)) item.Status = rec.Status;
        });
    }
}

public sealed partial class OcrViewModel : IAutoSaveWorkspace
{
    private string _autoSaveText = "";

    public ModuleAnnotationAutoSaver AutoSave { get; private set; } = null!;
    public string AutoSaveText { get => _autoSaveText; private set => SetProperty(ref _autoSaveText, value); }

    private void InitAutoSave()
    {
        AutoSave = ModuleAutoSaveWiring.Create(_session, "OCR 標注", t => AutoSaveText = t);
        // 復原、重做、貼上等編輯都會要求重繪畫布，統一在這裡檢查內容是否變動。
        RequestRefresh += () => AutoSave.CaptureIfChanged();
    }

    private void AttachAutoSave(string autoRoot, string autoImage, string autoView)
    {
        var ed = _editor;
        AutoSave.Attach(() => { return (ed.Boxes, ed.Ignore); }, () =>
        {
            _session.Ocrs.SaveView(autoRoot, _document, autoImage, autoView, ed.Width, ed.Height, ed.Boxes, ed.Ignore);
        });
    }
}

public sealed partial class LocationViewModel : IAutoSaveWorkspace
{
    private string _autoSaveText = "";

    public ModuleAnnotationAutoSaver AutoSave { get; private set; } = null!;
    public string AutoSaveText { get => _autoSaveText; private set => SetProperty(ref _autoSaveText, value); }

    private void InitAutoSave()
    {
        AutoSave = ModuleAutoSaveWiring.Create(_session, _assembly ? "裝配檢查標注" : "定位標注", t => AutoSaveText = t);
        // 復原、重做、貼上等編輯都會要求重繪畫布，統一在這裡檢查內容是否變動。
        RequestRefresh += () => AutoSave.CaptureIfChanged();
    }

    private void AttachAutoSave(string autoRoot, string autoImage, string autoView)
    {
        var ed = _editor;
        AutoSave.Attach(() => { return (ed.Points, _assembly ? null : ed.Ignore); }, () =>
        {
            WriteView(autoRoot, autoImage, autoView, null);
        });
    }
}

public sealed partial class VlmDetectionViewModel : IAutoSaveWorkspace
{
    private string _autoSaveText = "";

    public ModuleAnnotationAutoSaver AutoSave { get; private set; } = null!;
    public string AutoSaveText { get => _autoSaveText; private set => SetProperty(ref _autoSaveText, value); }

    private void InitAutoSave()
    {
        AutoSave = ModuleAutoSaveWiring.Create(_session, "VLM 標注", t => AutoSaveText = t);
        // 復原、重做、貼上等編輯都會要求重繪畫布，統一在這裡檢查內容是否變動。
        RequestRefresh += () => AutoSave.CaptureIfChanged();
    }

    private void AttachAutoSave(string autoRoot, string autoImage, string autoView)
    {
        var ed = _editor;
        AutoSave.Attach(() => { return (ed.Boxes, ed.Ignore); }, () =>
        {
            _session.VlmDetections.SaveView(autoRoot, _document, autoImage, autoView, ed.Width, ed.Height, ed.Boxes, ed.Ignore);
            var item = Images.FirstOrDefault(i => i.Id == autoImage);
            if (item is not null) item.DisplayText = $"{item.FileName}  [{StatusName(_document.Images.TryGetValue(autoImage, out var rec) ? rec.Status : VlmImageStatus.Unlabeled)}]";
        });
    }
}
