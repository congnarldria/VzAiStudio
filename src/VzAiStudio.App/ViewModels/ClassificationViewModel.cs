using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.ViewModels;

/// <summary>分類標注與樣本分佈。點標籤即可，不做像素標注。</summary>
public sealed class ClassificationViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly ImageLoaderService _loader = new();
    private readonly ClassificationAnnotationDocument _document;
    private BitmapSource? _currentBitmap;
    private ClassificationImageItem? _selectedImage;
    private ClassificationLabelItem? _selectedLabel;
    private string _statusText = "就緒";
    private string _nodeTitle = "分類標注";
    private string _newLabelName = "新類別";
    private string _newLabelColor = "#3B9EFF";
    private bool _paintIgnore;
    private int _brushSize = 8;
    private byte[] _ignore = [];
    private float[]? _heatmap;
    private string _distributionSummary = "";

    public ClassificationViewModel(StudioSession session, string nodeId)
    {
        _session = session;
        _nodeId = nodeId;
        var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        _document = session.Classifications.LoadOrCreate(project, nodeId);
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        NodeTitle = (node?.DisplayName ?? "分類") + " — 分類標注與樣本分佈";
        BindCommands();
        ReloadLabels();
        ReloadImages();
        RefreshDistribution();
        if (Images.Count > 0)
            SelectedImage = Images[0];
    }

    public event Action? RequestRefresh;
    public event Action? RequestFit;
    public event Action? RequestClose;
    public event Action<string, string>? RequestNotice;
    public event Action? RequestOpenTraining;

    public BitmapSource? CurrentBitmap => _currentBitmap;
    public byte[] IgnoreMask => _ignore;
    public float[]? Heatmap => _heatmap;
    public string NodeTitle { get => _nodeTitle; set => SetProperty(ref _nodeTitle, value); }
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string NewLabelName { get => _newLabelName; set => SetProperty(ref _newLabelName, value); }
    public string NewLabelColor { get => _newLabelColor; set => SetProperty(ref _newLabelColor, value); }
    public bool PaintIgnore { get => _paintIgnore; set => SetProperty(ref _paintIgnore, value); }
    public int BrushSize { get => _brushSize; set => SetProperty(ref _brushSize, value); }
    public string DistributionSummary { get => _distributionSummary; set => SetProperty(ref _distributionSummary, value); }
    public string TrainBarColor => ClassificationDistributionEngine.TrainBarColor;
    public string TestBarColor => ClassificationDistributionEngine.TestBarColor;

    public ObservableCollection<ClassificationImageItem> Images { get; } = new();
    public ObservableCollection<ClassificationLabelItem> Labels { get; } = new();
    public ObservableCollection<ClassificationDistributionBar> DistributionRows { get; } = new();

    public ClassificationImageItem? SelectedImage
    {
        get => _selectedImage;
        set
        {
            if (SetProperty(ref _selectedImage, value) && value is not null)
                LoadImage(value);
        }
    }

    public ClassificationLabelItem? SelectedLabel
    {
        get => _selectedLabel;
        set
        {
            if (SetProperty(ref _selectedLabel, value) && value is not null)
                AssignLabel(value.Id);
        }
    }

    public ICommand SaveCommand { get; private set; } = null!;
    public ICommand SaveAndNextCommand { get; private set; } = null!;
    public ICommand AddLabelCommand { get; private set; } = null!;
    public ICommand ToggleIgnoreCommand { get; private set; } = null!;
    public ICommand OpenTrainingCommand { get; private set; } = null!;
    public ICommand FitCommand { get; private set; } = null!;
    public ICommand BackCommand { get; private set; } = null!;
    public ICommand RefreshDistributionCommand { get; private set; } = null!;

    private void BindCommands()
    {
        SaveCommand = new RelayCommand(SaveCurrent);
        SaveAndNextCommand = new RelayCommand(() => { SaveCurrent(); MoveNext(); });
        AddLabelCommand = new RelayCommand(AddLabel);
        ToggleIgnoreCommand = new RelayCommand(() =>
        {
            PaintIgnore = !PaintIgnore;
            StatusText = PaintIgnore ? "不學習區畫筆已開啟。" : "不學習區畫筆已關閉。";
            RequestRefresh?.Invoke();
        });
        OpenTrainingCommand = new RelayCommand(() => RequestOpenTraining?.Invoke());
        FitCommand = new RelayCommand(() => RequestFit?.Invoke());
        BackCommand = new RelayCommand(() => RequestClose?.Invoke());
        RefreshDistributionCommand = new RelayCommand(RefreshDistribution);
    }

    public void NotifyIgnoreEdited(byte[] ignore)
    {
        _ignore = ignore;
        StatusText = "已更新不學習區。";
    }

    private void ReloadImages()
    {
        Images.Clear();
        var project = _session.ActiveProject;
        if (project is null)
            return;
        foreach (var img in project.Catalog.Images)
        {
            _document.Images.TryGetValue(img.Id, out var rec);
            Images.Add(new ClassificationImageItem
            {
                Id = img.Id,
                FileName = img.FileName,
                ClassId = rec?.ClassId ?? 0,
                Status = rec?.Status ?? ClassificationImageStatus.Unlabeled
            });
        }
    }

    private void ReloadLabels()
    {
        Labels.Clear();
        foreach (var cls in _document.Palette.Classes)
        {
            Labels.Add(new ClassificationLabelItem
            {
                Id = cls.Id,
                Name = cls.Name,
                Color = cls.Color,
                Visible = cls.Visible
            });
        }
    }

    private void LoadImage(ClassificationImageItem item)
    {
        var project = _session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        var record = project.Catalog.Images.First(i => i.Id == item.Id);
        var path = ProjectService.ResolveImagePath(project.RootPath, record);
        _currentBitmap = _loader.LoadFullImage(path);
        _ignore = _session.Classifications.LoadIgnore(
            project.RootPath, _nodeId, item.Id, ViewClipBuilder.FullViewId,
            _currentBitmap.PixelWidth, _currentBitmap.PixelHeight);
        var pred = _session.ClassificationTraining.TryLoadPrediction(project.RootPath, _nodeId, item.Id);
        _heatmap = pred?.Heatmap;
        StatusText = item.Status == ClassificationImageStatus.Labeled
            ? $"已載入 {item.FileName}，目前類別 {item.ClassId}。點右側標籤即可改類。"
            : $"已載入 {item.FileName}。請點右側標籤完成分類。";
        RequestRefresh?.Invoke();
        RequestFit?.Invoke();
    }

    private void AssignLabel(byte classId)
    {
        var project = _session.ActiveProject;
        if (project is null || SelectedImage is null)
            return;
        _session.Classifications.AssignLabel(project.RootPath, _document, SelectedImage.Id, classId);
        SelectedImage.ClassId = classId;
        SelectedImage.Status = ClassificationImageStatus.Labeled;
        ReloadImages();
        RefreshDistribution();
        StatusText = $"已將目前影像標為類別 {classId}。";
    }

    private void SaveCurrent()
    {
        var project = _session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        if (SelectedImage is null || _currentBitmap is null)
            return;
        _session.Classifications.SaveIgnore(
            project.RootPath, _document, SelectedImage.Id, ViewClipBuilder.FullViewId,
            _currentBitmap.PixelWidth, _currentBitmap.PixelHeight, _ignore);
        StatusText = "已保存分類標注與不學習區。";
        RefreshDistribution();
    }

    private void MoveNext()
    {
        if (SelectedImage is null)
            return;
        int idx = Images.ToList().FindIndex(i => i.Id == SelectedImage.Id);
        if (idx >= 0 && idx + 1 < Images.Count)
            SelectedImage = Images[idx + 1];
    }

    private void AddLabel()
    {
        try
        {
            ClassificationPaletteService.Add(_document.Palette, NewLabelName, NewLabelColor);
            ReloadLabels();
        }
        catch (Exception ex)
        {
            RequestNotice?.Invoke("分類標籤", ex.Message);
        }
    }

    private void RefreshDistribution()
    {
        var project = _session.ActiveProject;
        if (project is null)
            return;
        var split = _session.ClassificationTraining.LoadSplitOrDefault(project.RootPath, _nodeId);
        var rows = ClassificationDistributionEngine.Build(_document, split);
        DistributionRows.Clear();
        int max = Math.Max(1, rows.Select(r => Math.Max(r.TrainCount, r.TestCount)).DefaultIfEmpty(1).Max());
        foreach (var row in rows)
        {
            DistributionRows.Add(new ClassificationDistributionBar
            {
                ClassName = row.ClassName,
                TrainCount = row.TrainCount,
                TestCount = row.TestCount,
                TrainWidth = 8 + 140.0 * row.TrainCount / max,
                TestWidth = 8 + 140.0 * row.TestCount / max
            });
        }

        DistributionSummary = "訓練集綠色、測試集紅色。請檢查各類樣本是否不均衡。";
    }
}

public sealed class ClassificationImageItem
{
    public string Id { get; set; } = "";
    public string FileName { get; set; } = "";
    public byte ClassId { get; set; }
    public ClassificationImageStatus Status { get; set; }
    public string DisplayText => Status == ClassificationImageStatus.Labeled
        ? $"{FileName}  [類別 {ClassId}]"
        : $"{FileName}  [未標注]";
}

public sealed class ClassificationLabelItem
{
    public byte Id { get; set; }
    public string Name { get; set; } = "";
    public string Color { get; set; } = "";
    public bool Visible { get; set; } = true;
    public string DisplayText => $"{Id}  {Name}  {Color}";
}

public sealed class ClassificationDistributionBar
{
    public string ClassName { get; set; } = "";
    public int TrainCount { get; set; }
    public int TestCount { get; set; }
    public double TrainWidth { get; set; }
    public double TestWidth { get; set; }
    public string Caption => $"{ClassName}  訓 {TrainCount}／測 {TestCount}";
}
