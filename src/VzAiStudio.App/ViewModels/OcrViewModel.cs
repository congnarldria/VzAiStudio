using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.ViewModels;

/// <summary>OCR 標注工作區。</summary>
public sealed partial class OcrViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly ImageLoaderService _loader = new();
    private readonly OcrAnnotationDocument _document;
    private OcrEditorState _editor;
    private BitmapSource? _sourceBitmap;
    private RgbImageBuffer? _sourceRgb;
    private BitmapSource? _bitmap;
    private LocationImageItem? _selectedImage;
    private ModuleViewTarget? _selectedView;
    private bool _suppressViewSwitch;
    private string _upstreamNote = "";
    private string _statusText = "就緒";
    private string _nodeTitle = "字元識別";
    private string _quickText = "";
    private string _templateSummary = "";

    public OcrViewModel(StudioSession session, string nodeId)
    {
        _session = session;
        _nodeId = nodeId;
        var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        _document = session.Ocrs.LoadOrCreate(project, nodeId);
        _editor = new OcrEditorState(1, 1, _document.Palette);
        NodeTitle = (FlowGraph.FindNode(project.Flow, nodeId)?.DisplayName ?? "字元識別") + " — OCR 標注工作區";
        InitAutoSave();
        Bind();
        ReloadImages();
        if (Images.Count > 0) SelectedImage = Images[0];
    }

    public event Action? RequestRefresh, RequestFit, RequestClose, RequestOpenTraining;
    public event Action<string, string>? RequestNotice;

    /// <summary>「編輯」工具點到字元框時，請視窗詢問新的字元內容；回傳 null 表示取消。</summary>
    public event Func<string, string?>? RequestText;
    public OcrEditorState Editor => _editor;
    public BitmapSource? CurrentBitmap => _bitmap;
    public string NodeTitle { get => _nodeTitle; set => SetProperty(ref _nodeTitle, value); }
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string QuickText { get => _quickText; set => SetProperty(ref _quickText, value); }
    public string TemplateSummary { get => _templateSummary; set => SetProperty(ref _templateSummary, value); }
    public bool EnableUpper { get => _document.Palette.EnableUpper; set { OcrPaletteService.SetGroupEnabled(_document.Palette, value, EnableLower, EnableDigits); OnPropertyChanged(); } }
    public bool EnableLower { get => _document.Palette.EnableLower; set { OcrPaletteService.SetGroupEnabled(_document.Palette, EnableUpper, value, EnableDigits); OnPropertyChanged(); } }
    public bool EnableDigits { get => _document.Palette.EnableDigits; set { OcrPaletteService.SetGroupEnabled(_document.Palette, EnableUpper, EnableLower, value); OnPropertyChanged(); } }
    public int PolarityIndex { get => (int)_document.Polarity; set { _document.Polarity = (OcrPolarity)Math.Clamp(value, 0, 2); OnPropertyChanged(); } }
    public ObservableCollection<LocationImageItem> Images { get; } = new();
    public ObservableCollection<ModuleViewTarget> Views { get; } = new();
    public OcrTool CurrentTool { get; private set; } = OcrTool.FreeBox;
    public LocationImageItem? SelectedImage { get => _selectedImage; set { if (SetProperty(ref _selectedImage, value) && value is not null) LoadImage(value); } }
    public ModuleViewTarget? SelectedView { get => _selectedView; set { if (SetProperty(ref _selectedView, value) && !_suppressViewSwitch && value is not null) SwitchView(value); } }
    public string CurrentViewId => _selectedView?.ViewId ?? ViewClipBuilder.FullViewId;

    public ICommand ToolCommand { get; private set; } = null!;
    public ICommand SaveCommand { get; private set; } = null!;
    public ICommand SaveAndNextCommand { get; private set; } = null!;
    public ICommand CommitQuickCommand { get; private set; } = null!;
    public ICommand ApplyStringTemplateCommand { get; private set; } = null!;
    public ICommand OpenTrainingCommand { get; private set; } = null!;
    public ICommand FitCommand { get; private set; } = null!;
    public ICommand BackCommand { get; private set; } = null!;
    public ICommand UndoCommand { get; private set; } = null!;

    private void Bind()
    {
        ToolCommand = new RelayCommand(p => { if (Enum.TryParse<OcrTool>(p?.ToString(), out var t)) { CurrentTool = t; RequestRefresh?.Invoke(); } });
        SaveCommand = new RelayCommand(() => SaveCurrent());
        SaveAndNextCommand = new RelayCommand(() => { SaveCurrent(); MoveNext(); });
        CommitQuickCommand = new RelayCommand(() => { _editor.CommitQuickLabel(QuickText); RequestRefresh?.Invoke(); StatusText = "已依閱讀順序指派字元。"; });
        ApplyStringTemplateCommand = new RelayCommand(ApplyTemplate);
        OpenTrainingCommand = new RelayCommand(() => RequestOpenTraining?.Invoke());
        FitCommand = new RelayCommand(() => RequestFit?.Invoke());
        BackCommand = new RelayCommand(() => RequestClose?.Invoke());
        UndoCommand = new RelayCommand(() => { _editor.Undo(); RequestRefresh?.Invoke(); });
    }

    public void NotifyCanvasEdited() { AutoSave.CaptureIfChanged(); StatusText = $"字元框 {_editor.Boxes.Count}，快速待標 {_editor.PendingQuickBoxes.Count}"; }

    private void ReloadImages()
    {
        Images.Clear();
        foreach (var img in VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(_session.ActiveProject!, _nodeId))
            Images.Add(new LocationImageItem { Id = img.Id, FileName = img.FileName });
    }

    private void LoadImage(LocationImageItem item)
    {
        AutoSave.TryFlush();
        var project = _session.ActiveProject!;
        _sourceBitmap = _loader.LoadFullImage(ProjectService.ResolveImagePath(project.RootPath, project.Catalog.Images.First(i => i.Id == item.Id)));
        _sourceRgb = RgbImageBufferConverter.FromBitmap(_sourceBitmap);

        IEnumerable<string>? storedViews = _document.Images.TryGetValue(item.Id, out var imgRec)
            ? imgRec.Views.Values.Where(v => v.Boxes.Count > 0 || v.HasIgnore).Select(v => v.ViewId)
            : null;
        var (choices, preferred, resolution) = UpstreamViewResolver.BuildViewChoices(
            project.Flow, _nodeId, item.Id,
            vcId => _session.ViewConverters.PeekOrDefault(project.RootPath, vcId),
            storedViews);
        _upstreamNote = resolution.HasUpstream ? resolution.StatusNote : "";

        Views.Clear();
        foreach (var c in choices)
            Views.Add(c);
        _suppressViewSwitch = true;
        try { SelectedView = preferred; }
        finally { _suppressViewSwitch = false; }

        SwitchView(preferred);
    }

    private void SwitchView(ModuleViewTarget target)
    {
        AutoSave.TryFlush();
        var project = _session.ActiveProject!;
        if (_sourceBitmap is null || _sourceRgb is null || SelectedImage is null)
            return;

        _bitmap = target.View is null
            ? _sourceBitmap
            : RgbImageBufferConverter.ToBitmap(ViewImageCropper.Crop(_sourceRgb, target.View));
        OnPropertyChanged(nameof(CurrentBitmap));

        _editor = new OcrEditorState(_bitmap.PixelWidth, _bitmap.PixelHeight, _document.Palette);
        var ignore = _session.Ocrs.LoadIgnore(project.RootPath, _nodeId, SelectedImage.Id, target.ViewId, _bitmap.PixelWidth, _bitmap.PixelHeight);
        _editor.Load(_session.Ocrs.LoadBoxes(project.RootPath, _nodeId, SelectedImage.Id, target.ViewId), ignore);
        AttachAutoSave(project.RootPath, SelectedImage.Id, target.ViewId);
        StatusText = string.IsNullOrEmpty(_upstreamNote)
            ? $"已載入 {SelectedImage.FileName}｜{target.DisplayText}（{_bitmap.PixelWidth}×{_bitmap.PixelHeight}），字元框 {_editor.Boxes.Count}"
            : $"已載入 {SelectedImage.FileName}｜{target.DisplayText}（{_bitmap.PixelWidth}×{_bitmap.PixelHeight}），字元框 {_editor.Boxes.Count}　{_upstreamNote}";
        RequestRefresh?.Invoke();
        RequestFit?.Invoke();
    }

    /// <summary>「編輯」工具：修改指定字元框的文字，並同步對應的字元類別。</summary>
    public void EditBoxText(string boxId)
    {
        var box = _editor.Boxes.FirstOrDefault(b => b.Id == boxId);
        if (box is null)
            return;
        var input = RequestText?.Invoke(box.Text);
        if (input is null)
            return;
        var text = input.Trim();
        if (text.Length == 0)
        {
            RequestNotice?.Invoke("編輯字元", "字元內容不可空白，這次沒有修改。");
            return;
        }

        _editor.EditBox(box.Id, text: text);
        StatusText = $"已將字元框改為「{text}」，將自動儲存。";
        RequestRefresh?.Invoke();
    }

    private void SaveCurrent()
    {
        AutoSave.Flush();
        if (SelectedImage is null)
        {
            RequestNotice?.Invoke("OCR 標注", "請先選取影像。");
            return;
        }
        _session.Ocrs.SaveView(_session.ActiveProject!.RootPath, _document, SelectedImage.Id, CurrentViewId, _editor.Width, _editor.Height, _editor.Boxes, _editor.Ignore);
        AutoSave.MarkCurrentAsSaved();
        StatusText = "已保存 OCR 標注。";
    }

    private void MoveNext()
    {
        if (SelectedImage is null) return;
        int idx = Images.ToList().FindIndex(i => i.Id == SelectedImage.Id);
        if (idx >= 0 && idx + 1 < Images.Count) SelectedImage = Images[idx + 1];
    }

    private void ApplyTemplate()
    {
        if (_document.StringTemplates.Count == 0)
        {
            _document.StringTemplates.Add(new StringTemplate
            {
                Corrections = [new() { Kind = "Upper" }, new() { Kind = "Digit" }],
                FilterRegex = "^[A-Z][0-9]+$"
            });
        }

        var result = OcrTemplateEngine.ApplyStringTemplate(_editor.Boxes, _document.StringTemplates[0]);
        TemplateSummary = $"原文 {result.Raw} → 校正 {result.Corrected}；{result.FilterMessage}";
        StatusText = TemplateSummary;
    }
}
