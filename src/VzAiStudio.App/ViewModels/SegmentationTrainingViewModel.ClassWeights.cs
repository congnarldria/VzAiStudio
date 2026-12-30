using System.Collections.ObjectModel;
using System.Windows.Input;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.ViewModels;

public sealed partial class SegmentationTrainingViewModel
{
    public ObservableCollection<SegmentationClassWeightRow> ClassWeightRows { get; } = new();

    public IReadOnlyList<string> ClassWeightModeNames { get; } =
    [
        "舊版自動（相容舊工程）",
        "手動指定（預設全部 1.0）",
        "依像素頻率自動計算（中位頻率）",
        "依像素頻率自動計算（反平方根）"
    ];

    public IReadOnlyList<string> AutoWeightFormulaNames { get; } =
    [
        "中位頻率",
        "反平方根"
    ];

    private int _autoWeightFormulaIndex;
    public int AutoWeightFormulaIndex
    {
        get => _autoWeightFormulaIndex;
        set { _autoWeightFormulaIndex = Math.Clamp(value, 0, 1); OnPropertyChanged(); OnPropertyChanged(nameof(ClassWeightFormulaText)); }
    }

    public int ClassWeightModeIndex
    {
        get => _train.ClassWeightMode switch
        {
            SegmentationClassWeightMode.Manual => 1,
            SegmentationClassWeightMode.MedianFrequency => 2,
            SegmentationClassWeightMode.InverseSqrt => 3,
            _ => 0
        };
        set
        {
            _train.ClassWeightMode = value switch
            {
                1 => SegmentationClassWeightMode.Manual,
                2 => SegmentationClassWeightMode.MedianFrequency,
                3 => SegmentationClassWeightMode.InverseSqrt,
                _ => SegmentationClassWeightMode.Legacy
            };
            OnPropertyChanged();
            OnPropertyChanged(nameof(ClassWeightFormulaText));
            OnPropertyChanged(nameof(ManualClassWeightsEnabled));
            RefreshClassWeightPreview();
        }
    }

    public bool ManualClassWeightsEnabled => _train.ClassWeightMode == SegmentationClassWeightMode.Manual;

    public double ClassWeightCap
    {
        get => _train.ClassWeightCap;
        set { _train.ClassWeightCap = SegmentationClassWeightCalculator.ClampCap(value); OnPropertyChanged(); RefreshClassWeightPreview(); }
    }

    public double FocalGamma
    {
        get => _train.FocalGamma;
        set { _train.FocalGamma = double.IsFinite(value) ? Math.Clamp(value, 0, 8) : 2.0; OnPropertyChanged(); }
    }

    public double DiceMix
    {
        get => _train.DiceMix;
        set { _train.DiceMix = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0.5; OnPropertyChanged(); }
    }

    public bool FocalOptionsEnabled =>
        _train.LossMode is SegmentationLossMode.Focal or SegmentationLossMode.FocalDice or SegmentationLossMode.FocalTversky or SegmentationLossMode.FocalDiceMix;

    public bool DiceMixEnabled =>
        _train.LossMode is SegmentationLossMode.CrossEntropyDice or SegmentationLossMode.FocalDiceMix;

    public string ClassWeightFormulaText => _train.ClassWeightMode switch
    {
        SegmentationClassWeightMode.MedianFrequency => SegmentationClassWeightModeHelper.MedianFrequencyFormula,
        SegmentationClassWeightMode.InverseSqrt => SegmentationClassWeightModeHelper.InverseSqrtFormula,
        SegmentationClassWeightMode.Manual => "手動權重會直接乘上該類別的 CE／Focal／Dice 損失。背景也必須設定，預設 1.0。",
        _ => SegmentationClassWeightModeHelper.LegacyFormula + " 舊工程沒有類別權重欄位時維持此行為。"
    };

    public ICommand AutoComputeClassWeightsCommand { get; private set; } = null!;
    /// <summary>使用者是否已明確改過 Focal α。未改過時保持空清單，讓原生沿用類別權重。</summary>
    private bool _focalAlphasCustomized;
    /// <summary>程式正在回填權重表時，不要把預覽值當成使用者修改。</summary>
    private bool _syncingClassWeightRows;

    private void BindClassWeightCommands()
    {
        AutoComputeClassWeightsCommand = new RelayCommand(AutoComputeClassWeights);
        RefreshClassWeightRows();
    }

    /// <summary>依目前調色盤重建類別權重表，並填入像素佔比。</summary>
    public void RefreshClassWeightRows()
    {
        var names = BuildClassNameList();
        EnsureWeightListSize(names.Count);
        if (_train.FocalAlphas is { Count: > 0 })
            _focalAlphasCustomized = true;
        _syncingClassWeightRows = true;
        try
        {
            ClassWeightRows.Clear();
            var counts = CountCurrentPixels(names.Count);
            var ratios = SegmentationClassWeightCalculator.PixelRatios(counts);
            var preview = SegmentationClassWeightCalculator.Compute(_train.ClassWeightMode, counts, _train.ClassWeights, _train.ClassWeightCap);
            for (int i = 0; i < names.Count; i++)
            {
                double weight = _train.ClassWeightMode == SegmentationClassWeightMode.Manual
                    ? (_train.ClassWeights.Count > i ? _train.ClassWeights[i] : 1.0)
                    : preview[i];
                var row = new SegmentationClassWeightRow
                {
                    ClassId = i,
                    ClassName = names[i],
                    Weight = weight,
                    FocalAlpha = _focalAlphasCustomized && _train.FocalAlphas.Count > i ? _train.FocalAlphas[i] : weight,
                    PixelRatio = i < ratios.Length ? ratios[i] : 0
                };
                row.PropertyChanged += (_, e) =>
                {
                    if (_syncingClassWeightRows)
                        return;
                    if (e.PropertyName == nameof(SegmentationClassWeightRow.FocalAlpha))
                        _focalAlphasCustomized = true;
                    if (e.PropertyName is nameof(SegmentationClassWeightRow.Weight) or nameof(SegmentationClassWeightRow.FocalAlpha))
                        SyncClassWeightsFromRows();
                };
                ClassWeightRows.Add(row);
            }
        }
        finally
        {
            _syncingClassWeightRows = false;
        }
        _train.ClassNames = names;
        OnPropertyChanged(nameof(ClassWeightRows));
        OnPropertyChanged(nameof(ClassWeightFormulaText));
    }

    private void RefreshClassWeightPreview()
    {
        if (ClassWeightRows.Count == 0)
        {
            RefreshClassWeightRows();
            return;
        }
        var counts = CountCurrentPixels(ClassWeightRows.Count);
        var ratios = SegmentationClassWeightCalculator.PixelRatios(counts);
        var preview = SegmentationClassWeightCalculator.Compute(_train.ClassWeightMode, counts, _train.ClassWeights, _train.ClassWeightCap);
        _syncingClassWeightRows = true;
        try
        {
            for (int i = 0; i < ClassWeightRows.Count; i++)
            {
                ClassWeightRows[i].PixelRatio = i < ratios.Length ? ratios[i] : 0;
                if (_train.ClassWeightMode != SegmentationClassWeightMode.Manual)
                {
                    ClassWeightRows[i].Weight = preview[i];
                    if (!_focalAlphasCustomized)
                        ClassWeightRows[i].FocalAlpha = preview[i];
                }
            }
        }
        finally
        {
            _syncingClassWeightRows = false;
        }
    }

    private void AutoComputeClassWeights()
    {
        var mode = AutoWeightFormulaIndex == 1
            ? SegmentationClassWeightMode.InverseSqrt
            : SegmentationClassWeightMode.MedianFrequency;
        var counts = CountCurrentPixels(Math.Max(2, ClassWeightRows.Count));
        var weights = SegmentationClassWeightCalculator.Compute(mode, counts, null, _train.ClassWeightCap);
        _train.ClassWeightMode = SegmentationClassWeightMode.Manual;
        _train.ClassWeights = weights.ToList();
        // 自動計算只改類別權重；Focal α 仍沿用權重，除非使用者另外改過。
        if (!_focalAlphasCustomized)
            _train.FocalAlphas = new List<double>();
        RefreshClassWeightRows();
        OnPropertyChanged(nameof(ClassWeightModeIndex));
        OnPropertyChanged(nameof(ManualClassWeightsEnabled));
        OnPropertyChanged(nameof(ClassWeightFormulaText));
        StatusText = "已依像素頻率自動計算類別權重，可再手動調整少數類（例如重鏽）。";
    }

    private void SyncClassWeightsFromRows()
    {
        if (_train.ClassWeightMode == SegmentationClassWeightMode.Manual)
            _train.ClassWeights = ClassWeightRows.Select(r => r.Weight).ToList();
        if (_focalAlphasCustomized)
            _train.FocalAlphas = ClassWeightRows.Select(r => r.FocalAlpha).ToList();
        else
            _train.FocalAlphas = new List<double>();
    }

    /// <summary>開始訓練前把畫面上的權重與類別名寫回訓練設定。</summary>
    public void CommitClassWeightSettings()
    {
        SyncClassWeightsFromRows();
        _train.ClassNames = BuildClassNameList();
        _train.Clamp();
    }

    private List<string> BuildClassNameList()
    {
        var names = new List<string> { "背景" };
        foreach (var cls in _labels.Palette.Classes.OrderBy(c => c.Id))
        {
            while (names.Count < cls.Id)
                names.Add("類別" + names.Count);
            if (cls.Id == 0)
                names[0] = string.IsNullOrWhiteSpace(cls.Name) ? "背景" : cls.Name;
            else if (cls.Id < names.Count)
                names[cls.Id] = string.IsNullOrWhiteSpace(cls.Name) ? "類別" + cls.Id : cls.Name;
            else
                names.Add(string.IsNullOrWhiteSpace(cls.Name) ? "類別" + cls.Id : cls.Name);
        }
        if (names.Count < 2)
            names.Add("缺陷");
        return names;
    }

    private void EnsureWeightListSize(int numClasses)
    {
        _train.ClassWeights ??= new List<double>();
        _train.FocalAlphas ??= new List<double>();
        while (_train.ClassWeights.Count < numClasses)
            _train.ClassWeights.Add(1.0);
    }

    private long[] CountCurrentPixels(int numClasses)
    {
        var counts = new long[Math.Max(numClasses, 1)];
        try
        {
            var project = _session.ActiveProject;
            if (project is null)
                return counts;
            foreach (var img in VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId))
            {
                int w = img.Width > 0 ? img.Width : 1;
                int h = img.Height > 0 ? img.Height : 1;
                var canvas = LoadTrainingCanvas(project, img.Id, w, h);
                if (canvas.Defect is null)
                    continue;
                var ignore = canvas.Ignore;
                for (int i = 0; i < canvas.Defect.Length; i++)
                {
                    if (ignore is { Length: > 0 } && i < ignore.Length && ignore[i] != 0)
                        continue;
                    int c = canvas.Defect[i];
                    if (c >= 0 && c < counts.Length)
                        counts[c]++;
                }
            }
        }
        catch
        {
            // 像素佔比只供顯示；讀不到標注時維持 0，不影響訓練。
        }
        return counts;
    }
}
