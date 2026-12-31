using System.Windows.Input;

namespace VzAiStudio.App.ViewModels;

/// <summary>主視窗開啟「缺陷圖生成」獨立工具。</summary>
public sealed partial class MainViewModel
{
    public event Action? RequestOpenDefectSynth;
    public ICommand OpenDefectSynthCommand { get; private set; } = null!;

    private void InitializeDefectSynthCommands()
    {
        OpenDefectSynthCommand = new RelayCommand(() => RequestOpenDefectSynth?.Invoke());
    }
}
