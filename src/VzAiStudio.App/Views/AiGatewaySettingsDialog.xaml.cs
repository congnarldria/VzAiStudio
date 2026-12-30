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
        OpenRouterKeyBox.Password = "";
        CloudBaseUrlBox.Text = string.IsNullOrWhiteSpace(s.CloudBaseUrl) ? AiGatewaySettingsDocument.DefaultCloudBaseUrl : s.CloudBaseUrl;
        CloudFreeModelBox.Text = s.CloudFreeModel;
        CloudPaidModelBox.Text = s.CloudPaidModel;
        CloudTimeoutBox.Text = s.CloudTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        OllamaEndpointBox.Text = s.OllamaEndpoint;
        CloudModelHintText.Text =
            "免付費建議清單：" + AiGatewaySettingsDocument.SuggestedFreeModels +
            "。付費建議清單：" + AiGatewaySettingsDocument.SuggestedPaidModels +
            "。實際模型名稱請自行填寫。金鑰留空並儲存會保留原金鑰。";
        RefreshCloudKeyStatus();
    }

    private void RefreshCloudKeyStatus()
    {
        bool hasKey = CloudVisionKeyStore.HasKey();
        CloudKeyStatusText.Text = hasKey
            ? "已設定 API 金鑰（加密存放，畫面不顯示原文）。"
            : "尚未設定 API 金鑰。請填入後按「測試連線」。";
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
        s.CloudBaseUrl = CloudBaseUrlBox.Text.Trim();
        s.CloudFreeModel = CloudFreeModelBox.Text.Trim();
        s.CloudPaidModel = CloudPaidModelBox.Text.Trim();
        if (int.TryParse(CloudTimeoutBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int timeout))
            s.CloudTimeoutSeconds = timeout;
        s.OllamaEndpoint = OllamaEndpointBox.Text.Trim();
        if (ClearCloudKeyCheck.IsChecked == true)
        {
            CloudVisionKeyStore.Clear();
            s.OpenRouterApiKey = "";
        }
        else if (!string.IsNullOrWhiteSpace(OpenRouterKeyBox.Password))
        {
            s.OpenRouterApiKey = OpenRouterKeyBox.Password.Trim();
        }
        else
        {
            s.OpenRouterApiKey = CloudVisionKeyStore.TryLoad() ?? "";
        }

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

    private async void OnTestCloudClick(object sender, RoutedEventArgs e)
    {
        CloudTestResultText.Text = "正在測試雲端連線...";
        var s = ReadSettingsFromUi();
        if (string.IsNullOrWhiteSpace(s.OpenRouterApiKey))
        {
            CloudTestResultText.Text = "尚未設定 API 金鑰。請先填入金鑰再測試。";
            RefreshCloudKeyStatus();
            return;
        }

        var client = new CloudVisionPreLabelClient();
        var (ok, message) = await client.TestConnectionAsync(s);
        CloudTestResultText.Text = ok ? message : message;
        RefreshCloudKeyStatus();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var s = ReadSettingsFromUi();
        _mainVm.ApplyAiGatewaySettings(s, saveToDisk: true);
        OpenRouterKeyBox.Password = "";
        ClearCloudKeyCheck.IsChecked = false;
        RefreshCloudKeyStatus();
        RefreshStatusAndLogs();
        DialogResult = true;
    }
}
