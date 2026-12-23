using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.ViewModels;

/// <summary>EL OCR：少樣本原型庫，無顯卡秒跑。</summary>
public sealed class ElOcrViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly ImageLoaderService _loader = new();
    private readonly ElOcrDocument _document;
    private BitmapSource? _bitmap;
    private string _statusText = "就緒。無顯卡也可建模與推理。";
    private string _resultText = "";
    private string _nodeTitle = "EL 字元識別";
    private string _sampleText = "A";

    public ElOcrViewModel(StudioSession session, string nodeId)
    {
        _session = session;
        _nodeId = nodeId;
        var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        _document = session.Ocrs.LoadOrCreateEl(project, nodeId);
        NodeTitle = (FlowGraph.FindNode(project.Flow, nodeId)?.DisplayName ?? "EL 字元識別") + " — 輕量字元識別";
        AddSampleCommand = new RelayCommand(AddSample);
        TrainCommand = new RelayCommand(Train);
        InferCommand = new RelayCommand(Infer);
        SaveCommand = new RelayCommand(() => { _session.Ocrs.SaveEl(project.RootPath, _document); StatusText = "已保存。"; });
        BackCommand = new RelayCommand(() => RequestClose?.Invoke());
        foreach (var img in project.Catalog.Images)
            Images.Add(new LocationImageItem { Id = img.Id, FileName = img.FileName });
        if (Images.Count > 0) SelectedImage = Images[0];
    }

    public event Action? RequestClose;
    public event Action<string, string>? RequestNotice;
    public string NodeTitle { get => _nodeTitle; set => SetProperty(ref _nodeTitle, value); }
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string ResultText { get => _resultText; set => SetProperty(ref _resultText, value); }
    public string SampleText { get => _sampleText; set => SetProperty(ref _sampleText, value); }
    public BitmapSource? CurrentBitmap { get => _bitmap; set => SetProperty(ref _bitmap, value); }
    public ObservableCollection<LocationImageItem> Images { get; } = new();
    public LocationImageItem? SelectedImage { get; set; }
    public bool RotationAugment { get => _document.RotationAugment; set { _document.RotationAugment = value; OnPropertyChanged(); } }
    public double ScoreThreshold { get => _document.ScoreThreshold; set { _document.ScoreThreshold = value; OnPropertyChanged(); } }
    public double RecommendedThreshold { get => _document.RecommendedThreshold; set { _document.RecommendedThreshold = value; OnPropertyChanged(); } }
    public int PolarityIndex { get => (int)_document.Polarity; set { _document.Polarity = (OcrPolarity)Math.Clamp(value, 0, 2); OnPropertyChanged(); } }
    public ICommand AddSampleCommand { get; }
    public ICommand TrainCommand { get; }
    public ICommand InferCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand BackCommand { get; }

    public void LoadSelected()
    {
        if (SelectedImage is null) return;
        var project = _session.ActiveProject!;
        CurrentBitmap = _loader.LoadFullImage(ProjectService.ResolveImagePath(project.RootPath, project.Catalog.Images.First(i => i.Id == SelectedImage.Id)));
    }

    private void AddSample()
    {
        if (CurrentBitmap is null || SelectedImage is null) return;
        if (!_document.Images.TryGetValue(SelectedImage.Id, out var rec))
            _document.Images[SelectedImage.Id] = rec = new OcrImageRecord { ImageId = SelectedImage.Id };
        if (!rec.Views.TryGetValue(ViewClipBuilder.FullViewId, out var view))
            rec.Views[ViewClipBuilder.FullViewId] = view = new OcrViewRecord();
        var cls = OcrPaletteService.FindByChar(_document.Palette, SampleText) ?? _document.Palette.Classes[0];
        view.Boxes.Add(new OcrCharBox
        {
            ClassId = cls.Id, Text = SampleText,
            X = CurrentBitmap.PixelWidth * 0.35, Y = CurrentBitmap.PixelHeight * 0.3,
            Width = Math.Max(8, CurrentBitmap.PixelWidth * 0.12), Height = Math.Max(12, CurrentBitmap.PixelHeight * 0.2)
        });
        StatusText = $"已加入樣本字元 {SampleText}。";
    }

    private void Train()
    {
        var samples = new List<(byte[] Image, int Width, int Height, int Channels, IReadOnlyList<OcrCharBox> Boxes)>();
        var project = _session.ActiveProject!;
        foreach (var img in project.Catalog.Images)
        {
            if (!_document.Images.TryGetValue(img.Id, out var rec) || !rec.Views.TryGetValue(ViewClipBuilder.FullViewId, out var view) || view.Boxes.Count == 0)
                continue;
            var bmp = _loader.LoadFullImage(ProjectService.ResolveImagePath(project.RootPath, img));
            var rgb = RgbImageBufferConverter.FromBitmap(bmp);
            samples.Add((rgb.Rgb, rgb.Width, rgb.Height, 3, view.Boxes));
        }

        if (samples.Count == 0)
        {
            RequestNotice?.Invoke("EL OCR", "請先加入少量字元樣本框。");
            return;
        }

        var model = ElOcrEngine.Build(samples, _document.Polarity, _document.RotationAugment);
        _document.RecommendedThreshold = model.RecommendedThreshold;
        RecommendedThreshold = model.RecommendedThreshold;
        _session.Ocrs.SaveElModel(project.RootPath, _nodeId, model);
        StatusText = $"輕量建模完成。自動推薦閾值 {model.RecommendedThreshold:0.000}。";
    }

    private void Infer()
    {
        var model = _session.Ocrs.TryLoadElModel(_session.ActiveProject!.RootPath, _nodeId);
        if (model is null || CurrentBitmap is null)
        {
            RequestNotice?.Invoke("EL OCR", "尚未建模。");
            return;
        }

        var rgb = RgbImageBufferConverter.FromBitmap(CurrentBitmap);
        var hits = ElOcrEngine.Infer(model, _document, rgb.Rgb, rgb.Width, rgb.Height, 3);
        var text = OcrTemplateEngine.BuildString(hits);
        if (_document.StringTemplates.Count > 0)
        {
            var applied = OcrTemplateEngine.ApplyStringTemplate(hits, _document.StringTemplates[0]);
            text = applied.Corrected + "  " + applied.FilterMessage;
        }

        ResultText = $"檢出 {hits.Count} 字：{text}";
        StatusText = ResultText;
    }
}
