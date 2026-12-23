using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.ViewModels;

/// <summary>OCR 標注工作區。</summary>
public sealed class OcrViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly ImageLoaderService _loader = new();
    private readonly OcrAnnotationDocument _document;
    private OcrEditorState _editor;
    private BitmapSource? _bitmap;
    private LocationImageItem? _selectedImage;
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
        Bind();
        ReloadImages();
        if (Images.Count > 0) SelectedImage = Images[0];
    }

    public event Action? RequestRefresh, RequestFit, RequestClose, RequestOpenTraining;
    public event Action<string, string>? RequestNotice;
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
    public OcrTool CurrentTool { get; private set; } = OcrTool.FreeBox;
    public LocationImageItem? SelectedImage { get => _selectedImage; set { if (SetProperty(ref _selectedImage, value) && value is not null) LoadImage(value); } }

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

    public void NotifyCanvasEdited() => StatusText = $"字元框 {_editor.Boxes.Count}，快速待標 {_editor.PendingQuickBoxes.Count}";

    private void ReloadImages()
    {
        Images.Clear();
        foreach (var img in _session.ActiveProject!.Catalog.Images)
            Images.Add(new LocationImageItem { Id = img.Id, FileName = img.FileName });
    }

    private void LoadImage(LocationImageItem item)
    {
        var project = _session.ActiveProject!;
        _bitmap = _loader.LoadFullImage(ProjectService.ResolveImagePath(project.RootPath, project.Catalog.Images.First(i => i.Id == item.Id)));
        _editor = new OcrEditorState(_bitmap.PixelWidth, _bitmap.PixelHeight, _document.Palette);
        _editor.Load(_session.Ocrs.LoadBoxes(project.RootPath, _nodeId, item.Id, ViewClipBuilder.FullViewId), new byte[_bitmap.PixelWidth * _bitmap.PixelHeight]);
        RequestRefresh?.Invoke();
        RequestFit?.Invoke();
    }

    private void SaveCurrent()
    {
        if (SelectedImage is null)
        {
            RequestNotice?.Invoke("OCR 標注", "請先選取影像。");
            return;
        }
        _session.Ocrs.SaveView(_session.ActiveProject!.RootPath, _document, SelectedImage.Id, ViewClipBuilder.FullViewId, _editor.Width, _editor.Height, _editor.Boxes, _editor.Ignore);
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
