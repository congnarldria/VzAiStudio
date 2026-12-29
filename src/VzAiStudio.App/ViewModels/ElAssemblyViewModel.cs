using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.AssemblyCheck;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.ViewModels;

/// <summary>EL 裝配檢查：少樣本、同類同大、視圖數量規則、閾值 0 自動推薦。</summary>
public sealed class ElAssemblyViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly ImageLoaderService _loader = new();
    private readonly ElAssemblyDocument _document;
    private BitmapSource? _bitmap;
    private string _statusText = "就緒。無顯卡也可建模與推理。";
    private string _resultText = "";
    private string _nodeTitle = "EL 裝配檢查";

    public ElAssemblyViewModel(StudioSession session, string nodeId)
    {
        _session = session;
        _nodeId = nodeId;
        var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        _document = session.Assemblies.LoadOrCreateEl(project, nodeId);
        NodeTitle = (FlowGraph.FindNode(project.Flow, nodeId)?.DisplayName ?? "EL 裝配檢查") + " — 輕量裝配檢查";
        AddSampleBoxCommand = new RelayCommand(AddSampleBox);
        TrainCommand = new RelayCommand(() => _ = TrainAsync(), () => !_busy);
        InferCommand = new RelayCommand(() => _ = InferAsync(), () => !_busy);
        SaveCommand = new RelayCommand(Save);
        BackCommand = new RelayCommand(() => RequestClose?.Invoke());
        foreach (var img in project.Catalog.Images)
            Images.Add(new LocationImageItem { Id = img.Id, FileName = img.FileName });
        if (Images.Count > 0) SelectedImage = Images[0];
        if (_document.Rules.Count == 0)
            _document.Rules.Add(new ElAssemblyClassRule { ClassId = 1, Name = "零件", MinCount = 1, MaxCount = 1 });
    }

    public event Action? RequestClose;
    public event Action<string, string>? RequestNotice;
    public string NodeTitle { get => _nodeTitle; set => SetProperty(ref _nodeTitle, value); }
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string ResultText { get => _resultText; set => SetProperty(ref _resultText, value); }
    public BitmapSource? CurrentBitmap { get => _bitmap; set => SetProperty(ref _bitmap, value); }
    public ObservableCollection<LocationImageItem> Images { get; } = new();
    public LocationImageItem? SelectedImage { get; set; }
    public bool RotationAugment { get => _document.RotationAugment; set { _document.RotationAugment = value; OnPropertyChanged(); } }
    public double ScoreThreshold { get => _document.ScoreThreshold; set { _document.ScoreThreshold = value; OnPropertyChanged(); } }
    public double RecommendedThreshold { get => _document.RecommendedThreshold; set { _document.RecommendedThreshold = value; OnPropertyChanged(); } }
    public int MinCount { get => _document.Rules[0].MinCount; set { _document.Rules[0].MinCount = value; OnPropertyChanged(); } }
    public int MaxCount { get => _document.Rules[0].MaxCount; set { _document.Rules[0].MaxCount = value; OnPropertyChanged(); } }
    public ICommand AddSampleBoxCommand { get; }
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

    private void AddSampleBox()
    {
        if (CurrentBitmap is null || SelectedImage is null) return;
        if (!_document.Images.TryGetValue(SelectedImage.Id, out var rec))
            _document.Images[SelectedImage.Id] = rec = new ElAssemblyImageRecord { ImageId = SelectedImage.Id };
        rec.Boxes.Add(new ElAssemblyBox
        {
            ClassId = 1,
            X = CurrentBitmap.PixelWidth * 0.3,
            Y = CurrentBitmap.PixelHeight * 0.3,
            Width = CurrentBitmap.PixelWidth * 0.2,
            Height = CurrentBitmap.PixelHeight * 0.2
        });
        ElAssemblyEngine.UnifyClassSizes(rec.Boxes);
        StatusText = $"已加入樣本框，同類別已統一寬高。目前 {rec.Boxes.Count} 框。";
    }

    private bool _busy;

    private async Task TrainAsync()
    {
        var samples = new List<(byte[] Image, int Width, int Height, int Channels, IReadOnlyList<ElAssemblyBox> Boxes)>();
        var jobs = new List<(string Path, IReadOnlyList<ElAssemblyBox> Boxes)>();
        var project = _session.ActiveProject!;
        foreach (var img in project.Catalog.Images)
        {
            if (!_document.Images.TryGetValue(img.Id, out var rec) || rec.Boxes.Count == 0) continue;
            jobs.Add((ProjectService.ResolveImagePath(project.RootPath, img), rec.Boxes.ToList()));
        }

        if (jobs.Count == 0)
        {
            RequestNotice?.Invoke("EL 裝配檢查", "請先為約 5 張代表圖加入外接矩形。");
            return;
        }

        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin("EL 裝配檢查建模", "正在建模…", out var token))
        {
            StatusText = "已有長時間作業執行中，請等待完成或先按底部進度區塊旁的「停止」。";
            return;
        }
        _busy = true;
        string outcome = "完成";
        string finalStatus = "建模完成。";
        _session.Logs.Info("開始建模：EL 裝配檢查節點 " + _nodeId);
        try
        {
        // 讀取與解碼影像也放到背景執行緒。
        StatusText = "正在載入樣本影像…";
        hub.Report(StatusText, 0, jobs.Count, $"0/{jobs.Count}", force: true);
        await Task.Run(() =>
        {
            foreach (var job in jobs)
            {
                token.ThrowIfCancellationRequested();
                var bmp = _loader.LoadFullImage(job.Path);
                var rgb = RgbImageBufferConverter.FromBitmap(bmp);
                samples.Add((rgb.Rgb, rgb.Width, rgb.Height, 3, job.Boxes));
                hub.Report("正在載入樣本影像…", samples.Count, jobs.Count, $"{samples.Count}/{jobs.Count}");
            }
        }, token);
        token.ThrowIfCancellationRequested();
        StatusText = "正在建模（純 CPU）…";
        hub.Report("正在建模（純 CPU）…", 0, 0, "", force: true);
        var rotation = _document.RotationAugment;
        var model = await Task.Run(() => ElAssemblyEngine.Build(samples, rotation), token);
        token.ThrowIfCancellationRequested();
        token.ThrowIfCancellationRequested();
        _document.RecommendedThreshold = model.RecommendedThreshold;
        RecommendedThreshold = model.RecommendedThreshold;
        _session.Assemblies.SaveElModel(project.RootPath, _nodeId, model);
        StatusText = $"輕量建模完成。自動推薦得分閾值 {model.RecommendedThreshold:0.000}（閾值設 0 即使用此值）。";
        finalStatus = StatusText;
        }
        catch (OperationCanceledException)
        {
            StatusText = "EL 裝配檢查建模已停止。既有模型未被修改。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("EL 裝配檢查", "建模發生例外：" + ex.Message, ex);
            StatusText = "建模失敗：" + ex.Message;
            outcome = "失敗";
            finalStatus = StatusText;
        }
        finally
        {
            _busy = false;
            hub.Finish(outcome, finalStatus);
        }
        _session.Logs.Info("結束建模：EL 裝配檢查節點 " + _nodeId + "，狀態：" + StatusText);
    }

    private async Task InferAsync()
    {
        var project = _session.ActiveProject!;
        var model = _session.Assemblies.TryLoadElModel(project.RootPath, _nodeId);
        if (model is null || CurrentBitmap is null)
        {
            RequestNotice?.Invoke("EL 裝配檢查", "尚未建模。");
            return;
        }

        var rgb = RgbImageBufferConverter.FromBitmap(CurrentBitmap);
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin("EL 裝配檢查推理", "正在推理目前影像…", out var token))
        {
            StatusText = "已有長時間作業執行中，請等待完成或先按底部進度區塊旁的「停止」。";
            return;
        }
        _busy = true;
        string outcome = "完成";
        string finalStatus = "推理完成。";
        try
        {
        hub.Report("正在推理目前影像…", 0, 0, "", force: true);
        var document = _document;
        var result = await Task.Run(() => ElAssemblyEngine.Infer(model, document, rgb.Rgb, rgb.Width, rgb.Height, 3), token);
        ResultText = (result.Ok ? "OK" : "NG") + "  閾值=" + result.UsedThreshold.ToString("0.000") + Environment.NewLine + string.Join(Environment.NewLine, result.Details);
        StatusText = result.Ok ? "判定 OK" : "判定 NG";
        finalStatus = StatusText;
        }
        catch (OperationCanceledException)
        {
            StatusText = "EL 裝配檢查推理已停止。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("EL 裝配檢查", "推理發生例外：" + ex.Message, ex);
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

    private void Save()
    {
        _session.Assemblies.SaveEl(_session.ActiveProject!.RootPath, _document);
        StatusText = "已保存 EL 裝配檢查設定。";
    }
}
