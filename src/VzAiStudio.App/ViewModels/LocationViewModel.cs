using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.AssemblyCheck;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.ViewModels;

/// <summary>定位／裝配檢查標注工作區。</summary>
public sealed class LocationViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly bool _assembly;
    private readonly ImageLoaderService _loader = new();
    private LocationAnnotationDocument? _locDoc;
    private AssemblyAnnotationDocument? _asmDoc;
    private LocationEditorState _editor;
    private BitmapSource? _currentBitmap;
    private LocationImageItem? _selectedImage;
    private string _statusText = "就緒";
    private string _nodeTitle = "定位標注";
    private string _newLabelName = "新類別";
    private string _newLabelColor = "#3B9EFF";
    private bool _useDefaultLabel = true;
    private string _layoutSummary = "尚未執行布局檢查。";

    public LocationViewModel(StudioSession session, string nodeId, bool assembly)
    {
        _session = session;
        _nodeId = nodeId;
        _assembly = assembly;
        var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        if (assembly)
        {
            _asmDoc = session.Assemblies.LoadOrCreate(project, nodeId);
            Palette = _asmDoc.Palette;
        }
        else
        {
            _locDoc = session.Locations.LoadOrCreate(project, nodeId);
            Palette = _locDoc.Palette;
        }

        _editor = new LocationEditorState(1, 1, Palette);
        _useDefaultLabel = Palette.UseDefaultLabel;
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        NodeTitle = (node?.DisplayName ?? (assembly ? "裝配檢查" : "定位")) + (assembly ? " — 裝配檢查工作區" : " — 定位標注工作區");
        BindCommands();
        ReloadLabels();
        ReloadImages();
        if (Images.Count > 0)
            SelectedImage = Images[0];
    }

    public event Action? RequestRefresh;
    public event Action? RequestFit;
    public event Action? RequestClose;
    public event Action<string, string>? RequestNotice;
    public event Action? RequestOpenTraining;
    public event Func<string, string?>? RequestText;

    public LocationPalette Palette { get; }
    public LocationEditorState Editor => _editor;
    public BitmapSource? CurrentBitmap => _currentBitmap;
    public string NodeTitle { get => _nodeTitle; set => SetProperty(ref _nodeTitle, value); }
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string NewLabelName { get => _newLabelName; set => SetProperty(ref _newLabelName, value); }
    public string NewLabelColor { get => _newLabelColor; set => SetProperty(ref _newLabelColor, value); }
    public bool UseDefaultLabel { get => _useDefaultLabel; set { if (SetProperty(ref _useDefaultLabel, value)) Palette.UseDefaultLabel = value; } }
    public string LayoutSummary { get => _layoutSummary; set => SetProperty(ref _layoutSummary, value); }
    public bool IsAssembly => _assembly;
    public ObservableCollection<LocationImageItem> Images { get; } = new();
    public ObservableCollection<LocationLabelItem> Labels { get; } = new();
    public LocationTool CurrentTool { get; private set; } = LocationTool.PrecisePoint;

    public LocationImageItem? SelectedImage
    {
        get => _selectedImage;
        set { if (SetProperty(ref _selectedImage, value) && value is not null) LoadImage(value); }
    }

    public ICommand ToolCommand { get; private set; } = null!;
    public ICommand SaveCommand { get; private set; } = null!;
    public ICommand SaveAndNextCommand { get; private set; } = null!;
    public ICommand SaveOkAndNextCommand { get; private set; } = null!;
    public ICommand SaveTestResultCommand { get; private set; } = null!;
    public ICommand UndoCommand { get; private set; } = null!;
    public ICommand RedoCommand { get; private set; } = null!;
    public ICommand AddLabelCommand { get; private set; } = null!;
    public ICommand ToggleVisibleCommand { get; private set; } = null!;
    public ICommand CopyCommand { get; private set; } = null!;
    public ICommand PasteCommand { get; private set; } = null!;
    public ICommand BuildNodeTemplateCommand { get; private set; } = null!;
    public ICommand MatchNodeTemplateCommand { get; private set; } = null!;
    public ICommand AddLayoutRegionCommand { get; private set; } = null!;
    public ICommand CheckLayoutCommand { get; private set; } = null!;
    public ICommand OpenTrainingCommand { get; private set; } = null!;
    public ICommand FitCommand { get; private set; } = null!;
    public ICommand BackCommand { get; private set; } = null!;

    private void BindCommands()
    {
        ToolCommand = new RelayCommand(p =>
        {
            if (Enum.TryParse<LocationTool>(p?.ToString(), out var tool))
            {
                CurrentTool = tool;
                StatusText = "目前工具：" + tool;
                RequestRefresh?.Invoke();
            }
        });
        SaveCommand = new RelayCommand(() => SaveCurrent(null));
        SaveAndNextCommand = new RelayCommand(() => { SaveCurrent(null); MoveNext(); });
        SaveOkAndNextCommand = new RelayCommand(() => { SaveCurrent(LocationImageStatus.Ok); MoveNext(); });
        SaveTestResultCommand = new RelayCommand(SaveTestResult);
        UndoCommand = new RelayCommand(() => { _editor.Undo(); RequestRefresh?.Invoke(); });
        RedoCommand = new RelayCommand(() => { _editor.Redo(); RequestRefresh?.Invoke(); });
        AddLabelCommand = new RelayCommand(() =>
        {
            try { LocationPaletteService.Add(Palette, NewLabelName, NewLabelColor); ReloadLabels(); }
            catch (Exception ex) { RequestNotice?.Invoke("標籤", ex.Message); }
        });
        ToggleVisibleCommand = new RelayCommand(p =>
        {
            if (p is LocationLabelItem item)
            {
                var cls = Palette.Classes.First(c => c.Id == item.Id);
                cls.Visible = !cls.Visible;
                ReloadLabels();
                RequestRefresh?.Invoke();
            }
        });
        CopyCommand = new RelayCommand(() => { _editor.CopySelected(); StatusText = "已複製關鍵點。"; });
        PasteCommand = new RelayCommand(() => { _editor.PasteClipboard(); RequestRefresh?.Invoke(); });
        BuildNodeTemplateCommand = new RelayCommand(BuildNodeTemplate);
        MatchNodeTemplateCommand = new RelayCommand(MatchNodeTemplate);
        AddLayoutRegionCommand = new RelayCommand(AddLayoutRegion);
        CheckLayoutCommand = new RelayCommand(CheckLayout);
        OpenTrainingCommand = new RelayCommand(() => RequestOpenTraining?.Invoke());
        FitCommand = new RelayCommand(() => RequestFit?.Invoke());
        BackCommand = new RelayCommand(() => RequestClose?.Invoke());
    }

    public void NotifyCanvasEdited() => StatusText = $"目前關鍵點：{_editor.Points.Count}";

    private void ReloadImages()
    {
        Images.Clear();
        var project = _session.ActiveProject;
        if (project is null) return;
        foreach (var img in project.Catalog.Images)
            Images.Add(new LocationImageItem { Id = img.Id, FileName = img.FileName });
    }

    private void ReloadLabels()
    {
        Labels.Clear();
        foreach (var cls in Palette.Classes)
            Labels.Add(new LocationLabelItem { Id = cls.Id, Name = cls.Name, Color = cls.Color, Visible = cls.Visible });
    }

    private void LoadImage(LocationImageItem item)
    {
        var project = _session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        var record = project.Catalog.Images.First(i => i.Id == item.Id);
        _currentBitmap = _loader.LoadFullImage(ProjectService.ResolveImagePath(project.RootPath, record));
        int w = _currentBitmap.PixelWidth, h = _currentBitmap.PixelHeight;
        _editor = new LocationEditorState(w, h, Palette);
        List<LocationPoint> points;
        byte[] ignore;
        if (_assembly)
        {
            points = _asmDoc!.Images.TryGetValue(item.Id, out var rec) && rec.Views.TryGetValue(ViewClipBuilder.FullViewId, out var view)
                ? view.Points : [];
            ignore = new byte[w * h];
        }
        else
        {
            points = _session.Locations.LoadPoints(project.RootPath, _nodeId, item.Id, ViewClipBuilder.FullViewId);
            ignore = _session.Locations.LoadIgnore(project.RootPath, _nodeId, item.Id, ViewClipBuilder.FullViewId, w, h);
        }

        _editor.Load(points, null, ignore);
        StatusText = $"已載入 {item.FileName}（{w}×{h}）";
        RequestRefresh?.Invoke();
        RequestFit?.Invoke();
    }

    private void SaveCurrent(LocationImageStatus? status)
    {
        var project = _session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        if (SelectedImage is null) return;
        if (_assembly)
        {
            if (!_asmDoc!.Images.TryGetValue(SelectedImage.Id, out var image))
                _asmDoc.Images[SelectedImage.Id] = image = new LocationImageRecord { ImageId = SelectedImage.Id };
            image.Views[ViewClipBuilder.FullViewId] = new LocationViewRecord
            {
                ViewId = ViewClipBuilder.FullViewId, Width = _editor.Width, Height = _editor.Height,
                Points = _editor.Points.Select(p => p.Clone()).ToList()
            };
            image.Status = status ?? (_editor.Points.Count > 0 ? LocationImageStatus.Ng : image.Status);
            _session.Assemblies.Save(project.RootPath, _asmDoc);
        }
        else
        {
            _session.Locations.SaveView(project.RootPath, _locDoc!, SelectedImage.Id, ViewClipBuilder.FullViewId,
                _editor.Width, _editor.Height, _editor.Points, _editor.Ignore, status);
        }

        StatusText = status == LocationImageStatus.Ok ? "已保存為 OK 圖。" : "已保存標注。";
    }

    private void MoveNext()
    {
        if (SelectedImage is null) return;
        int idx = Images.ToList().FindIndex(i => i.Id == SelectedImage.Id);
        if (idx >= 0 && idx + 1 < Images.Count)
            SelectedImage = Images[idx + 1];
    }

    private void SaveTestResult()
    {
        RequestNotice?.Invoke("保存測試結果為標注", "請先在訓練／測試視窗完成推理。若已有推理點，會寫回目前標注。");
    }

    private void BuildNodeTemplate()
    {
        if (_locDoc is null) return;
        var name = RequestText?.Invoke("節點模板名稱") ?? "節點模板";
        var templ = NodeTemplateMatcher.FromPoints(name, _editor.Points);
        templ.MaxMissing = 1;
        _locDoc.NodeTemplates.Add(templ);
        _session.Locations.SaveDocument(_session.ActiveProject!.RootPath, _locDoc);
        StatusText = $"已建立節點模板「{templ.Name}」，節點數 {templ.Nodes.Count}。";
    }

    private void MatchNodeTemplate()
    {
        if (_locDoc is null || _locDoc.NodeTemplates.Count == 0)
        {
            RequestNotice?.Invoke("節點模板", "尚未建立節點模板。");
            return;
        }

        var poses = NodeTemplateMatcher.Match(_locDoc.NodeTemplates[0], _editor.Points);
        StatusText = poses.Count == 0
            ? "沒有符合的 2D 姿態。"
            : $"姿態 x={poses[0].X:0.0} y={poses[0].Y:0.0} 角度={poses[0].AngleDeg:0.0} 縮放={poses[0].Scale:0.00} 誤差={poses[0].Error:0.00} 匹配={poses[0].MatchedNodes}";
    }

    private void AddLayoutRegion()
    {
        if (_asmDoc is null) return;
        if (_asmDoc.Layouts.Count == 0)
            _asmDoc.Layouts.Add(new LayoutTemplate { Name = "布局模板" });
        _asmDoc.Layouts[0].Regions.Add(new LayoutRegion
        {
            Name = "區域" + (_asmDoc.Layouts[0].Regions.Count + 1),
            Cx = _editor.Width / 2.0, Cy = _editor.Height / 2.0,
            Width = Math.Max(20, _editor.Width * 0.4), Height = Math.Max(20, _editor.Height * 0.4),
            Expectations = Palette.Classes.Select(c => new LayoutClassExpectation { ClassId = c.Id, ExpectedCount = 1 }).ToList()
        });
        _session.Assemblies.Save(_session.ActiveProject!.RootPath, _asmDoc);
        StatusText = "已新增布局矩形區。";
    }

    private void CheckLayout()
    {
        if (_asmDoc is null || _asmDoc.Layouts.Count == 0)
        {
            RequestNotice?.Invoke("布局檢查", "尚未建立布局模板。");
            return;
        }

        var result = LayoutTemplateEngine.Check(_asmDoc.Layouts[0], _editor.Points);
        LayoutSummary = result.Summary;
        StatusText = result.Summary;
    }
}

public sealed class LocationImageItem
{
    public string Id { get; set; } = "";
    public string FileName { get; set; } = "";
    public string DisplayText => FileName;
}

public sealed class LocationLabelItem
{
    public byte Id { get; set; }
    public string Name { get; set; } = "";
    public string Color { get; set; } = "";
    public bool Visible { get; set; } = true;
    public string DisplayText => $"{(Visible ? "☑" : "☐")} {Name}  {Color}";
}
