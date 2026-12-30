using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.GeometricMatching;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.ViewModels;

/// <summary>幾何匹配：傳統邊緣模板，無深度學習訓練曲線。</summary>
public sealed class GeometricMatchViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly ImageLoaderService _loader = new();
    private readonly GeometricMatchDocument _document;
    private BitmapSource? _bitmap;
    private string _statusText = "就緒。幾何匹配是傳統工具，不套用 epochs 或訓練曲線。";
    private string _nodeTitle = "幾何匹配";
    private string _resultText = "";

    public GeometricMatchViewModel(StudioSession session, string nodeId)
    {
        _session = session;
        _nodeId = nodeId;
        var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        _document = session.GeometricMatches.LoadOrCreate(project, nodeId);
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        NodeTitle = (node?.DisplayName ?? "幾何匹配") + " — 傳統邊緣匹配";
        CreateTemplateCommand = new RelayCommand(CreateTemplate);
        FindCommand = new RelayCommand(() => _ = FindAsync(), () => !_finding);
        SaveCommand = new RelayCommand(Save);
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
    public BitmapSource? CurrentBitmap { get => _bitmap; set => SetProperty(ref _bitmap, value); }
    public ObservableCollection<LocationImageItem> Images { get; } = new();
    public LocationImageItem? SelectedImage { get; set; }
    public double AngleMin { get => _document.Config.AngleMinDeg; set { _document.Config.AngleMinDeg = value; OnPropertyChanged(); } }
    public double AngleMax { get => _document.Config.AngleMaxDeg; set { _document.Config.AngleMaxDeg = value; OnPropertyChanged(); } }
    public double AngleStep { get => _document.Config.AngleStepDeg; set { _document.Config.AngleStepDeg = value; OnPropertyChanged(); } }
    public double ScaleMin { get => _document.Config.ScaleMin; set { _document.Config.ScaleMin = value; OnPropertyChanged(); } }
    public double ScaleMax { get => _document.Config.ScaleMax; set { _document.Config.ScaleMax = value; OnPropertyChanged(); } }
    public double ScaleStep { get => _document.Config.ScaleStep; set { _document.Config.ScaleStep = value; OnPropertyChanged(); } }
    public double MinScore { get => _document.Config.MinScore; set { _document.Config.MinScore = value; OnPropertyChanged(); } }
    public int MaxOutputs { get => _document.Config.MaxOutputs; set { _document.Config.MaxOutputs = value; OnPropertyChanged(); } }
    public ICommand CreateTemplateCommand { get; }
    public ICommand FindCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand BackCommand { get; }

    public void LoadSelected()
    {
        if (SelectedImage is null) return;
        var project = _session.ActiveProject!;
        var record = project.Catalog.Images.First(i => i.Id == SelectedImage.Id);
        CurrentBitmap = _loader.LoadFullImage(ProjectService.ResolveImagePath(project.RootPath, record));
        StatusText = $"已載入 {SelectedImage.FileName}。請框貼緊目標後建立模板。";
    }

    private void ReloadImages()
    {
        Images.Clear();
        foreach (var img in _session.ActiveProject!.Catalog.Images)
            Images.Add(new LocationImageItem { Id = img.Id, FileName = img.FileName });
    }

    private void CreateTemplate()
    {
        if (CurrentBitmap is null) return;
        var rgb = RgbImageBufferConverter.FromBitmap(CurrentBitmap);
        int w = Math.Max(8, rgb.Width / 3), h = Math.Max(8, rgb.Height / 3);
        int x = (rgb.Width - w) / 2, y = (rgb.Height - h) / 2;
        var templ = GeometricMatchEngine.CropTemplate(rgb.Rgb, rgb.Width, rgb.Height, 3, 1, "模板1", "#3B9EFF", x, y, w, h);
        _document.Templates.RemoveAll(t => t.ClassId == 1);
        _document.Templates.Add(templ);
        StatusText = $"已建立類別 1 模板 {templ.Width}×{templ.Height}。每類一張模板。";
    }

    private bool _finding;

    private async Task FindAsync()
    {
        if (CurrentBitmap is null) return;
        if (_document.Templates.Count == 0)
        {
            RequestNotice?.Invoke("幾何匹配", "請先建立模板。");
            return;
        }


        var hub = LongOperationHub.Shared;
        if (!hub.TryBegin("幾何匹配", "正在搜尋匹配…", out var token))
        {
            StatusText = "已有長時間作業執行中，請等待完成或先按「停止」。";
            return;
        }
        _finding = true;
        CommandManager.InvalidateRequerySuggested();
        string outcome = "完成";
        var bitmap = CurrentBitmap;
        try
        {
            StatusText = "正在背景搜尋匹配…";
            // 複製一份設定交給背景，使用者中途改參數不會互相干擾。
            _document.Config.Clamp();
            var copy = System.Text.Json.JsonSerializer.Deserialize<GeometricMatchDocument>(System.Text.Json.JsonSerializer.Serialize(_document))!;
            var hits = await Task.Run(() =>
            {
                var rgb = RgbImageBufferConverter.FromBitmap(bitmap);
                return _session.GeometricMatches.Find(copy, rgb.Rgb, rgb.Width, rgb.Height, 3, _session.LocationTraining.Native, token);
            }, token);
            token.ThrowIfCancellationRequested();
            ResultText = hits.Count == 0
                ? "沒有超過分數閾值的匹配。"
                : string.Join(Environment.NewLine, hits.Select(h => $"類別{h.ClassId}  x={h.X:0.0} y={h.Y:0.0} 角度={h.AngleDeg:0.0} 縮放={h.Scale:0.00} 分數={h.Score:0.000}"));
            StatusText = $"找到 {hits.Count} 筆匹配。無 LibTorch、無顯卡也可執行。";
        }
        catch (OperationCanceledException) { outcome = "已停止"; StatusText = "幾何匹配已停止，保留先前的結果。"; }
        catch (Exception ex)
        {
            outcome = "失敗";
            StatusText = "幾何匹配失敗：" + ex.Message;
            _session.Logs.Error("幾何匹配", StatusText, ex);
        }
        finally
        {
            _finding = false;
            CommandManager.InvalidateRequerySuggested();
            hub.Finish(outcome, StatusText);
        }
        if (outcome == "失敗") RequestNotice?.Invoke("幾何匹配", StatusText);
    }

    private void Save()
    {
        _session.GeometricMatches.Save(_session.ActiveProject!.RootPath, _document);
        StatusText = "已保存幾何匹配設定。";
    }
}
