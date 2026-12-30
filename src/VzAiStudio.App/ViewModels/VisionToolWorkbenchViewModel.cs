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

    private bool _busy;
    private const string BusyMessage = "已有長時間作業執行中，請等待完成或先按底部進度區塊旁的「停止」。";

    private async void RunCurrent()
    {
        if (CurrentBitmap is null || SelectedImage is null) return;
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin("傳統視覺工具推理", "正在推理目前影像…", out var token))
        {
            StatusText = BusyMessage;
            return;
        }

        _busy = true;
        string outcome = "完成";
        string finalStatus = "推理完成。";
        try
        {
            ApplyUiToDocument();
            var rgb = RgbImageBufferConverter.FromBitmap(CurrentBitmap);
            var project = _session.ActiveProject!;
            var imageId = SelectedImage.Id;
            hub.Report("正在推理目前影像…", 0, 0, "", force: true);
            var result = await Task.Run(() => _session.VisionTools.Execute(project, _document, imageId, rgb), token);
            ResultText = FormatResult(result);
            StatusText = result.Message;
            finalStatus = result.Message;
            if (!result.Success)
            {
                outcome = "失敗";
                RequestNotice?.Invoke(NodeTitle, result.Message);
            }
            var cached = _session.VisionTools.TryLoadCache(project.RootPath, _nodeId, imageId);
            if (cached is not null)
                PreviewBitmap = ToBitmap(cached);
            PluginStatus = _session.VisionTools.InspectNativePlugin(_document.NativePluginPath).Message;
        }
        catch (OperationCanceledException)
        {
            StatusText = "傳統視覺工具推理已停止。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("傳統視覺工具", "推理發生例外：" + ex.Message, ex);
            StatusText = "推理失敗：" + ex.Message;
            outcome = "失敗";
            finalStatus = StatusText;
        }
        finally
        {
            _busy = false;
            hub.Finish(outcome, finalStatus);
        }
    }

    private async void RunBatch()
    {
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin("傳統視覺工具批次推理", "正在準備批次推理…", out var token))
        {
            StatusText = BusyMessage;
            return;
        }

        _busy = true;
        string outcome = "完成";
        string finalStatus = "批次完成。";
        _session.Logs.Info("開始批次推理：傳統視覺工具節點 " + _nodeId);
        try
        {
            ApplyUiToDocument();
            var project = _session.ActiveProject!;
            var catalog = project.Catalog.Images.ToList();
            int total = catalog.Count;
            var batch = await Task.Run(() =>
            {
                // 逐張執行，並在每張之間檢查停止；彙總方式與 VisionToolService.ExecuteBatch 相同。
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var result = new Core.Tooling.VisionToolBatchResult();
                int done = 0;
                foreach (var item in catalog)
                {
                    if (token.IsCancellationRequested)
                        break;
                    done++;
                    hub.Report($"正在推理 影像 {done}/{total}：{item.FileName}", done - 1, total, $"影像 {done}/{total}");
                    var bmp = _loader.LoadFullImage(ProjectService.ResolveImagePath(project.RootPath, item));
                    result.Images.Add(_session.VisionTools.Execute(project, _document, item.Id, RgbImageBufferConverter.FromBitmap(bmp)));
                    hub.Report($"正在推理 影像 {done}/{total}：{item.FileName}", done, total, $"影像 {done}/{total}");
                }
                sw.Stop();
                result.TotalElapsedMs = sw.Elapsed.TotalMilliseconds;
                result.RegionCount = result.Images.Sum(i => i.Regions.Count);
                result.TotalArea = result.Images.Sum(i => i.TotalArea);
                result.Message = $"批次完成 {result.Images.Count} 張，區域 {result.RegionCount}，總面積 {result.TotalArea:0}，耗時 {result.TotalElapsedMs:0.00} ms。";
                return result;
            }, token);

            if (token.IsCancellationRequested)
            {
                outcome = "已停止";
                StatusText = $"批次推理已停止：已完成 {batch.Images.Count}/{total} 張。已完成的結果都已保存。";
                finalStatus = StatusText;
                ResultText = StatusText + Environment.NewLine + string.Join(Environment.NewLine, batch.Images.Select(FormatResult));
                return;
            }

            ResultText = batch.Message + Environment.NewLine + string.Join(Environment.NewLine, batch.Images.Select(FormatResult));
            StatusText = batch.Message;
            finalStatus = batch.Message;
        }
        catch (OperationCanceledException)
        {
            StatusText = "批次推理已停止。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("傳統視覺工具", "批次推理發生例外：" + ex.Message, ex);
            StatusText = "批次推理失敗：" + ex.Message;
            outcome = "失敗";
            finalStatus = StatusText;
        }
        finally
        {
            _busy = false;
            hub.Finish(outcome, finalStatus);
        }
        _session.Logs.Info("結束批次推理：傳統視覺工具節點 " + _nodeId + "，狀態：" + StatusText);
    }

    private async void TrainCustom()
    {
        if (!IsCustom || CurrentBitmap is null) return;
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin("傳統視覺工具自訂訓練", "正在訓練…", out var token))
        {
            StatusText = BusyMessage;
            return;
        }

        _busy = true;
        string outcome = "完成";
        string finalStatus = "訓練完成。";
        try
        {
            ApplyUiToDocument();
            var rgb = RgbImageBufferConverter.FromBitmap(CurrentBitmap);
            hub.Report("正在訓練自訂工具…", 0, 0, "", force: true);
            var result = await Task.Run(() => _session.VisionTools.TrainCustom(_document, rgb), token);
            _session.VisionTools.Save(_session.ActiveProject!.RootPath, _document);
            StatusText = result.Message;
            finalStatus = result.Message;
            if (!result.Success)
                outcome = "失敗";
            ResultText = result.Success
                ? "Train 完成。狀態：" + string.Join("，", _document.CustomTrainState.Select(kv => kv.Key + "=" + kv.Value))
                : result.Message;
        }
        catch (OperationCanceledException)
        {
            StatusText = "自訂工具訓練已停止。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("傳統視覺工具", "訓練發生例外：" + ex.Message, ex);
            StatusText = "訓練失敗：" + ex.Message;
            outcome = "失敗";
            finalStatus = StatusText;
        }
        finally
        {
            _busy = false;
            hub.Finish(outcome, finalStatus);
        }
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
