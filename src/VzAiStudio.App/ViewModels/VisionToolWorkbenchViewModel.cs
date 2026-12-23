using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Tooling;

namespace VzAiStudio.App.ViewModels;

/// <summary>第 12 階段七個傳統視覺工具共用工作視窗。不套用深度學習訓練曲線。</summary>
public sealed class VisionToolWorkbenchViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly ImageLoaderService _loader = new();
    private readonly VisionToolDocument _document;
    private BitmapSource? _bitmap;
    private BitmapSource? _previewBitmap;
    private string _statusText = "就緒。傳統視覺工具以 CPU 執行，不使用訓練曲線。";
    private string _nodeTitle = "傳統視覺工具";
    private string _resultText = "";
    private string _scriptText = "";
    private string _pluginPath = "";
    private string _pluginStatus = "";
    private LocationImageItem? _selectedImage;

    public VisionToolWorkbenchViewModel(StudioSession session, string nodeId)
    {
        _session = session;
        _nodeId = nodeId;
        var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        _document = session.VisionTools.LoadOrCreate(project, nodeId);
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        var descriptor = ToolRegistry.GetRequired(_document.TypeId);
        NodeTitle = (node?.DisplayName ?? descriptor.DisplayName) + " — " + descriptor.DisplayName;
        ScriptText = ResolveScript();
        PluginPath = _document.NativePluginPath;
        PluginStatus = session.VisionTools.InspectNativePlugin(PluginPath).Message;
        RunCommand = new RelayCommand(RunCurrent);
        RunBatchCommand = new RelayCommand(RunBatch);
        SaveCommand = new RelayCommand(Save);
        TrainCommand = new RelayCommand(TrainCustom);
        BackCommand = new RelayCommand(() => RequestClose?.Invoke());
        ReloadImages();
        if (Images.Count > 0)
            SelectedImage = Images[0];
    }

    public event Action? RequestClose;
    public event Action<string, string>? RequestNotice;
    public string NodeTitle { get => _nodeTitle; set => SetProperty(ref _nodeTitle, value); }
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string ResultText { get => _resultText; set => SetProperty(ref _resultText, value); }
    public string ScriptText { get => _scriptText; set => SetProperty(ref _scriptText, value); }
    public string PluginPath { get => _pluginPath; set => SetProperty(ref _pluginPath, value); }
    public string PluginStatus { get => _pluginStatus; set => SetProperty(ref _pluginStatus, value); }
    public BitmapSource? CurrentBitmap { get => _bitmap; set => SetProperty(ref _bitmap, value); }
    public BitmapSource? PreviewBitmap { get => _previewBitmap; set => SetProperty(ref _previewBitmap, value); }
    public ObservableCollection<LocationImageItem> Images { get; } = new();
    public LocationImageItem? SelectedImage
    {
        get => _selectedImage;
        set
        {
            if (SetProperty(ref _selectedImage, value))
                LoadSelected();
        }
    }

    public string TypeId => _document.TypeId;
    public bool IsRegionCalc => TypeId == ToolRegistry.RegionCalcTypeId;
    public bool IsPreprocess => TypeId == ToolRegistry.ImagePreprocessTypeId;
    public bool IsBlob => TypeId == ToolRegistry.BlobAnalysisTypeId;
    public bool IsMeasurement => TypeId == ToolRegistry.MeasurementTypeId;
    public bool IsBarcode => TypeId == ToolRegistry.BarcodeTypeId;
    public bool IsCalibration => TypeId == ToolRegistry.CameraCalibrationTypeId;
    public bool IsCustom => TypeId == ToolRegistry.CustomRegionTypeId;
    public bool ShowScript => IsBlob || IsMeasurement || IsCustom;

    public int BooleanOpIndex
    {
        get => (int)_document.BooleanOp;
        set { _document.BooleanOp = (RegionBooleanOp)Math.Clamp(value, 0, 3); OnPropertyChanged(); }
    }

    public string ManualRoiText
    {
        get => string.Join(";", _document.ManualRegions.Select(r => $"{r.MinX},{r.MinY},{r.Width},{r.Height}"));
        set
        {
            _document.ManualRegions = ParseRects(value);
            OnPropertyChanged();
        }
    }

    public bool FilterAreaEnabled
    {
        get => _document.FilterArea.Enabled;
        set { _document.FilterArea.Enabled = value; OnPropertyChanged(); }
    }

    public double FilterAreaMin
    {
        get => _document.FilterArea.Min;
        set { _document.FilterArea.Min = value; OnPropertyChanged(); }
    }

    public string PreprocessSummary =>
        string.Join(" → ", _document.PreprocessSteps.Where(s => s.Enabled).Select(s => PreprocessStep.DisplayName(s.Kind)));

    public int BlobThreshold
    {
        get => _document.BlobThreshold;
        set { _document.BlobThreshold = value; OnPropertyChanged(); }
    }

    public bool BlobUseScript
    {
        get => _document.BlobUseScript;
        set { _document.BlobUseScript = value; OnPropertyChanged(); }
    }

    public bool SuppressFailures
    {
        get => _document.SuppressMeasurementFailures;
        set { _document.SuppressMeasurementFailures = value; OnPropertyChanged(); }
    }

    public bool EnableQr
    {
        get => _document.EnableQr;
        set { _document.EnableQr = value; OnPropertyChanged(); }
    }

    public bool EnableDataMatrix
    {
        get => _document.EnableDataMatrix;
        set { _document.EnableDataMatrix = value; OnPropertyChanged(); }
    }

    public bool EnableCode128
    {
        get => _document.EnableCode128;
        set { _document.EnableCode128 = value; OnPropertyChanged(); }
    }

    public int ChessCols
    {
        get => _document.ChessboardInnerCols;
        set { _document.ChessboardInnerCols = value; OnPropertyChanged(); }
    }

    public int ChessRows
    {
        get => _document.ChessboardInnerRows;
        set { _document.ChessboardInnerRows = value; OnPropertyChanged(); }
    }

    public double SquareMm
    {
        get => _document.ChessboardSquareMm;
        set { _document.ChessboardSquareMm = value; OnPropertyChanged(); }
    }

    public ICommand RunCommand { get; }
    public ICommand RunBatchCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand TrainCommand { get; }
    public ICommand BackCommand { get; }

    public void LoadSelected()
    {
        if (SelectedImage is null) return;
        var project = _session.ActiveProject!;
        var record = project.Catalog.Images.First(i => i.Id == SelectedImage.Id);
        CurrentBitmap = _loader.LoadFullImage(ProjectService.ResolveImagePath(project.RootPath, record));
        var cached = _session.VisionTools.TryLoadCache(project.RootPath, _nodeId, SelectedImage.Id);
        PreviewBitmap = cached is null ? CurrentBitmap : ToBitmap(cached);
        StatusText = $"已載入 {SelectedImage.FileName}。";
    }

    private void ReloadImages()
    {
        Images.Clear();
        foreach (var img in _session.ActiveProject!.Catalog.Images)
            Images.Add(new LocationImageItem { Id = img.Id, FileName = img.FileName });
    }

    private void RunCurrent()
    {
        if (CurrentBitmap is null || SelectedImage is null) return;
        ApplyUiToDocument();
        var rgb = RgbImageBufferConverter.FromBitmap(CurrentBitmap);
        var result = _session.VisionTools.Execute(_session.ActiveProject!, _document, SelectedImage.Id, rgb);
        ResultText = FormatResult(result);
        StatusText = result.Message;
        if (!result.Success)
            RequestNotice?.Invoke(NodeTitle, result.Message);
        var cached = _session.VisionTools.TryLoadCache(_session.ActiveProject!.RootPath, _nodeId, SelectedImage.Id);
        if (cached is not null)
            PreviewBitmap = ToBitmap(cached);
        PluginStatus = _session.VisionTools.InspectNativePlugin(_document.NativePluginPath).Message;
    }

    private void RunBatch()
    {
        ApplyUiToDocument();
        var project = _session.ActiveProject!;
        var images = new List<(string, Core.Segmentation.RgbImageBuffer)>();
        foreach (var item in project.Catalog.Images)
        {
            var bmp = _loader.LoadFullImage(ProjectService.ResolveImagePath(project.RootPath, item));
            images.Add((item.Id, RgbImageBufferConverter.FromBitmap(bmp)));
        }

        var batch = _session.VisionTools.ExecuteBatch(project, _document, images);
        ResultText = batch.Message + Environment.NewLine + string.Join(Environment.NewLine, batch.Images.Select(FormatResult));
        StatusText = batch.Message;
    }

    private void TrainCustom()
    {
        if (!IsCustom || CurrentBitmap is null) return;
        ApplyUiToDocument();
        var rgb = RgbImageBufferConverter.FromBitmap(CurrentBitmap);
        var result = _session.VisionTools.TrainCustom(_document, rgb);
        _session.VisionTools.Save(_session.ActiveProject!.RootPath, _document);
        StatusText = result.Message;
        ResultText = result.Success
            ? "Train 完成。狀態：" + string.Join("，", _document.CustomTrainState.Select(kv => kv.Key + "=" + kv.Value))
            : result.Message;
    }

    private void Save()
    {
        ApplyUiToDocument();
        _session.VisionTools.Save(_session.ActiveProject!.RootPath, _document);
        StatusText = "已保存傳統視覺設定。";
    }

    private void ApplyUiToDocument()
    {
        _document.NativePluginPath = PluginPath ?? "";
        if (IsBlob)
            _document.BlobScriptSource = ScriptText;
        else if (IsMeasurement)
            _document.MeasurementScriptSource = ScriptText;
        else if (IsCustom)
            _document.CustomInferScript = ScriptText;
        if (IsMeasurement && _document.MeasurementItems.Count == 0)
            _document.MeasurementItems.Add(new MeasurementItem { Name = "找線1", Kind = MeasurementKind.FindLine, Roi = DefaultRoi() });
        if (IsMeasurement)
        {
            foreach (var item in _document.MeasurementItems)
            {
                if (item.Roi.Width < 4)
                    item.Roi = DefaultRoi();
            }
        }
    }

    private VisionRect DefaultRoi()
    {
        int w = CurrentBitmap?.PixelWidth ?? 64;
        int h = CurrentBitmap?.PixelHeight ?? 64;
        return new VisionRect { X = w * 0.1, Y = h * 0.1, Width = w * 0.8, Height = h * 0.8 };
    }

    private string ResolveScript() => TypeId switch
    {
        ToolRegistry.BlobAnalysisTypeId => _document.BlobScriptSource,
        ToolRegistry.MeasurementTypeId => _document.MeasurementScriptSource,
        ToolRegistry.CustomRegionTypeId => _document.CustomInferScript,
        _ => ""
    };

    private static string FormatResult(VisionToolImageResult result)
    {
        var lines = new List<string> { result.Message };
        foreach (var region in result.Regions)
            lines.Add($"區域 {region.ClassName} 面積={region.Area:0} 長邊={region.LongSide:0.0} 圓度={region.Roundness:0.00}");
        foreach (var m in result.Measurements)
            lines.Add($"{m.Name} 成功={m.Success} 值={m.Value:0.00} {m.Message}");
        foreach (var b in result.Barcodes)
            lines.Add($"{b.Format} {b.Text} 角度={b.AngleDeg:0.0}");
        if (!string.IsNullOrWhiteSpace(result.Judgment))
            lines.Add("判定：" + result.Judgment);
        return string.Join(Environment.NewLine, lines);
    }

    private static List<VisionRegion> ParseRects(string text)
    {
        var list = new List<VisionRegion>();
        if (string.IsNullOrWhiteSpace(text))
            return list;
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var nums = part.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (nums.Length < 4)
                continue;
            if (double.TryParse(nums[0], out var x) && double.TryParse(nums[1], out var y) &&
                double.TryParse(nums[2], out var w) && double.TryParse(nums[3], out var h))
                list.Add(VisionGeometry.RectRegion(x, y, w, h, "手動ROI"));
        }

        return list;
    }

    private static BitmapSource ToBitmap(Core.Segmentation.RgbImageBuffer image)
    {
        var bmp = new WriteableBitmap(image.Width, image.Height, 96, 96, PixelFormats.Bgra32, null);
        var pixels = new byte[image.Width * image.Height * 4];
        for (int i = 0; i < image.Width * image.Height; i++)
        {
            pixels[i * 4] = image.Rgb[i * 3 + 2];
            pixels[i * 4 + 1] = image.Rgb[i * 3 + 1];
            pixels[i * 4 + 2] = image.Rgb[i * 3];
            pixels[i * 4 + 3] = 255;
        }

        bmp.WritePixels(new System.Windows.Int32Rect(0, 0, image.Width, image.Height), pixels, image.Width * 4, 0);
        bmp.Freeze();
        return bmp;
    }
}
