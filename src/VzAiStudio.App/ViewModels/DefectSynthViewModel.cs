using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media.Imaging;
using VzAiStudio.Core.DefectSynth;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.ViewModels;

/// <summary>缺陷圖生成與挑圖視窗的 ViewModel。生成全程本機，不送雲端。</summary>
public sealed class DefectSynthViewModel : ViewModelBase
{
    private readonly StudioSession? _session;
    private string _okFolder = "";
    private string _defectFolder = "";
    private string _outputFolder = "";
    private string _locateFolder = "";
    private string _ollamaEndpoint = DefectSynthPaths.DefaultOllamaEndpoint;
    private string _status = "請選擇 OK 圖資料夾與已標註缺陷樣本。";
    private string _kindText = "自動";
    private bool _useMock = true;
    private int _reviewIndex;
    private BitmapSource? _originalBitmap;
    private BitmapSource? _generatedBitmap;
    private BitmapSource? _overlayBitmap;
    private string _reviewCaption = "尚未載入生成結果";
    private DefectSynthReviewStore? _review;

    public DefectSynthViewModel(StudioSession? session)
    {
        _session = session;
        var root = Path.Combine(Path.GetTempPath(), "VzAiStudio", "defect-synth");
        _outputFolder = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        ExternalRoot = DefectSynthPaths.ResolveExternalRoot();
    }

    public ObservableCollection<string> KindOptions { get; } = ["自動", "牙傷", "紅鏽"];

    public string ExternalRoot { get; }

    public string OkFolder { get => _okFolder; set => SetProperty(ref _okFolder, value); }
    public string DefectFolder { get => _defectFolder; set => SetProperty(ref _defectFolder, value); }
    public string OutputFolder { get => _outputFolder; set => SetProperty(ref _outputFolder, value); }
    public string LocateFolder { get => _locateFolder; set => SetProperty(ref _locateFolder, value); }
    public string OllamaEndpoint { get => _ollamaEndpoint; set => SetProperty(ref _ollamaEndpoint, value); }
    public string Status { get => _status; set => SetProperty(ref _status, value); }
    public string KindText { get => _kindText; set => SetProperty(ref _kindText, value); }
    public bool UseMock { get => _useMock; set => SetProperty(ref _useMock, value); }
    public BitmapSource? OriginalBitmap { get => _originalBitmap; private set => SetProperty(ref _originalBitmap, value); }
    public BitmapSource? GeneratedBitmap { get => _generatedBitmap; private set => SetProperty(ref _generatedBitmap, value); }
    public BitmapSource? OverlayBitmap { get => _overlayBitmap; private set => SetProperty(ref _overlayBitmap, value); }
    public string ReviewCaption { get => _reviewCaption; private set => SetProperty(ref _reviewCaption, value); }

    public DefectSynthKind SelectedKind => KindText switch
    {
        "牙傷" => DefectSynthKind.ThreadDamage,
        "紅鏽" => DefectSynthKind.Rust,
        _ => DefectSynthKind.Auto
    };

    public async Task GenerateAsync()
    {
        var ok = DefectSynthPipeline.ScanOkImages(OkFolder);
        if (ok.Count == 0)
        {
            Status = "OK 圖資料夾沒有可用影像。";
            return;
        }

        Directory.CreateDirectory(OutputFolder);
        IDefectSynthInpainter inpainter = UseMock
            ? new DefectSynthMockInpainter()
            : new DefectSynthPythonInpainter(ExternalRoot);

        var pipeline = new DefectSynthPipeline(new DefectSynthOllamaClient(), inpainter);
        Status = "正在生成…";
        var result = await pipeline.GenerateAsync(
            ok, OutputFolder, SelectedKind,
            string.IsNullOrWhiteSpace(LocateFolder) ? null : LocateFolder,
            OllamaEndpoint).ConfigureAwait(true);
        Status = result.Message;
        if (result.Session is not null)
        {
            _review = new DefectSynthReviewStore(result.Session);
            _reviewIndex = 0;
            ShowCurrent();
        }
    }

    public void LoadExistingSession()
    {
        try
        {
            var session = DefectSynthPipeline.LoadSession(OutputFolder);
            _review = new DefectSynthReviewStore(session);
            _reviewIndex = 0;
            ShowCurrent();
            Status = $"已載入 {session.Samples.Count} 張生成結果。";
        }
        catch (Exception ex)
        {
            Status = "無法載入工作階段：" + ex.Message;
        }
    }

    public void KeepCurrent()
    {
        if (_review is null) return;
        _review.Keep(_reviewIndex);
        _review.Persist();
        ShowCurrent();
    }

    public void RejectCurrent()
    {
        if (_review is null) return;
        _review.Reject(_reviewIndex);
        _review.Persist();
        ShowCurrent();
    }

    public void Next()
    {
        if (_review is null || _review.Count == 0) return;
        _reviewIndex = Math.Min(_review.Count - 1, _reviewIndex + 1);
        ShowCurrent();
    }

    public void Previous()
    {
        if (_review is null || _review.Count == 0) return;
        _reviewIndex = Math.Max(0, _reviewIndex - 1);
        ShowCurrent();
    }

    public void ImportKept()
    {
        if (_session?.ActiveProject is null)
        {
            Status = "請先開啟專案，才能把保留的合成圖匯入。";
            return;
        }

        if (_review is null)
        {
            Status = "尚未載入生成結果。";
            return;
        }

        var node = _session.ActiveProject.Flow.Nodes.FirstOrDefault(n => n.TypeId == "segment");
        if (node is null)
        {
            Status = "流程中沒有分割節點，無法寫入分割標註。";
            return;
        }

        try
        {
            var result = DefectSynthImportExport.ImportKept(_session, _session.ActiveProject, node.Id, _review);
            Status = result.Message;
        }
        catch (Exception ex)
        {
            Status = ex.Message;
        }
    }

    public void ExportKept(string folder)
    {
        if (_review is null)
        {
            Status = "尚未載入生成結果。";
            return;
        }

        var result = DefectSynthImportExport.ExportKeptFolder(_review, folder);
        Status = result.Message;
    }

    public string TrainCommandHint()
    {
        var kind = SelectedKind == DefectSynthKind.Rust ? "rust" : "thread";
        return DefectSynthTrainer.BuildTrainCommand(DefectFolder, kind, ExternalRoot);
    }

    public void TryFillLocateFromProject()
    {
        if (_session?.ActiveProject is null)
            return;
        var dest = Path.Combine(OutputFolder, "_locate_masks");
        var filled = DefectSynthImportExport.TryExportLocateMasks(_session, _session.ActiveProject, dest);
        if (filled is not null)
        {
            LocateFolder = filled;
            Status = "已從專案定位節點匯出個體／端面遮罩，生成時會用來限制位置。";
        }
        else
        {
            Status = "目前專案沒有可用的定位遮罩，將改用前景亮度限制。";
        }
    }

    private void ShowCurrent()
    {
        var sample = _review?[_reviewIndex];
        if (sample is null)
        {
            ReviewCaption = "沒有生成結果";
            OriginalBitmap = GeneratedBitmap = OverlayBitmap = null;
            return;
        }

        OriginalBitmap = LoadBitmap(sample.SourceOkPath);
        GeneratedBitmap = LoadBitmap(sample.GeneratedImagePath);
        OverlayBitmap = LoadBitmap(sample.OverlayPath);
        ReviewCaption =
            $"{_reviewIndex + 1}／{_review!.Count}  {Path.GetFileName(sample.GeneratedImagePath)}  " +
            $"[{sample.ClassName}]  狀態：{DecisionText(sample.Decision)}  （合成圖）";
    }

    private static string DecisionText(DefectSynthReviewDecision d) => d switch
    {
        DefectSynthReviewDecision.Kept => "保留",
        DefectSynthReviewDecision.Rejected => "剔除",
        _ => "未決定"
    };

    private static BitmapSource? LoadBitmap(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.UriSource = new Uri(path);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
}
