using System.Globalization;
using System.Windows;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.AutoLabeling;

namespace VzAiStudio.App.Views;

/// <summary>
/// 內網 AI 標註主機（Server）／產線連線（Client）與四大類 AI 來源用途說明設定視窗。
/// </summary>
public partial class AiGatewaySettingsDialog : Window
{
    private readonly MainViewModel _mainVm;

    public AiGatewaySettingsDialog(MainViewModel mainVm)
    {
        InitializeComponent();
        _mainVm = mainVm;
        LoadFromSettings();
        ProvidersList.ItemsSource = AutoLabelProviderCatalog.GetDefaultProviders();
        RefreshStatusAndLogs();
    }

    private void LoadFromSettings()
    {
        var s = _mainVm.AiGatewaySettings;
        AutoStartServerCheck.IsChecked = s.AutoStartServerOnLaunch;
        ServerPortBox.Text = s.ServerPort.ToString(CultureInfo.InvariantCulture);
        RequireGpuCheck.IsChecked = s.RequireGpuForServer;
        MinRamBox.Text = ((int)Math.Round(s.MinSystemAvailableRamMb)).ToString(CultureInfo.InvariantCulture);
        MinVramBox.Text = ((int)Math.Round(s.MinGpuFreeVramMb)).ToString(CultureInfo.InvariantCulture);
        EnableClientCheck.IsChecked = s.EnableClientMode;
        RemoteUrlBox.Text = s.RemoteServerUrl;
        OpenRouterKeyBox.Text = s.OpenRouterApiKey;
        OllamaEndpointBox.Text = s.OllamaEndpoint;
    }

    private AiGatewaySettingsDocument ReadSettingsFromUi()
    {
        var s = _mainVm.AiGatewaySettings.Clone();
        s.AutoStartServerOnLaunch = AutoStartServerCheck.IsChecked == true;
        if (int.TryParse(ServerPortBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port))
            s.ServerPort = port;
        s.RequireGpuForServer = RequireGpuCheck.IsChecked == true;
        if (double.TryParse(MinRamBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double minRam))
            s.MinSystemAvailableRamMb = minRam;
        if (double.TryParse(MinVramBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double minVram))
            s.MinGpuFreeVramMb = minVram;
        s.EnableClientMode = EnableClientCheck.IsChecked == true;
        s.RemoteServerUrl = RemoteUrlBox.Text.Trim();
        s.OpenRouterApiKey = OpenRouterKeyBox.Text.Trim();
        s.OllamaEndpoint = OllamaEndpointBox.Text.Trim();
        s.Clamp();
        return s;
    }

    private void RefreshStatusAndLogs()
    {
        CurrentRoleText.Text = _mainVm.AiGatewayBadgeText;
        CurrentDetailText.Text = _mainVm.AiGatewayServer.StatusDetail;
        var logs = _mainVm.AiGatewayHardwareGuard.RecentLogs;
        HardwareLogBox.Text = logs.Count > 0
            ? string.Join(Environment.NewLine, logs.Reverse())
            : "尚未有硬體防呆檢查紀錄。啟動 Server 時會自動記錄實機 GPU／VRAM／RAM 檢查結果。";
    }

    private void OnStartServerClick(object sender, RoutedEventArgs e)
    {
        var s = ReadSettingsFromUi();
        _mainVm.ApplyAiGatewaySettings(s, saveToDisk: true);
        if (!_mainVm.AiGatewayServer.IsRunning)
            _mainVm.StartAiGatewayServerNow();
        RefreshStatusAndLogs();
    }

    private void OnStopServerClick(object sender, RoutedEventArgs e)
    {
        _mainVm.StopAiGatewayServerNow();
        RefreshStatusAndLogs();
    }

    private async void OnTestClientClick(object sender, RoutedEventArgs e)
    {
        ClientTestResultText.Text = "正在測試連線至遠端主機...";
        var (ok, message) = await _mainVm.ProbeRemoteAiGatewayAsync(RemoteUrlBox.Text.Trim());
        ClientTestResultText.Text = ok ? $"✅ {message}" : $"⚠️ {message}";
        RefreshStatusAndLogs();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var s = ReadSettingsFromUi();
        _mainVm.ApplyAiGatewaySettings(s, saveToDisk: true);
        RefreshStatusAndLogs();
        DialogResult = true;
    }
}
