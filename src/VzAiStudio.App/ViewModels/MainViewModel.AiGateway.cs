using System.Windows;
using System.Windows.Input;
using VzAiStudio.Core.AutoLabeling;

namespace VzAiStudio.App.ViewModels;

/// <summary>
/// 主視窗內網 AI 標註閘道（Server／Client）狀態管理、開機自動啟動與硬體防呆徽章。
/// </summary>
public sealed partial class MainViewModel
{
    private readonly AiGatewayHardwareGuard _aiGatewayHardwareGuard = new();
    private readonly AiLabelGatewayServer _aiGatewayServer;
    private readonly AiLabelGatewayClient _aiGatewayClient = new();
    private AiGatewaySettingsDocument _aiGatewaySettings = new();
    private AiGatewayRuntimeRole _aiGatewayRole = AiGatewayRuntimeRole.LocalOnly;
    private string _aiGatewayBadgeText = "⚪ AI 標註：僅本機模式（未啟用 Server）";
    private string _aiGatewayBadgeTooltip = "點一下設定內網 AI 標註主機（Server）或產線連線（Client）。";

    public event Action? RequestOpenAiGatewaySettings;

    public ICommand OpenAiGatewaySettingsCommand { get; private set; } = null!;

    public AiGatewaySettingsDocument AiGatewaySettings => _aiGatewaySettings;
    public AiLabelGatewayServer AiGatewayServer => _aiGatewayServer;
    public AiGatewayHardwareGuard AiGatewayHardwareGuard => _aiGatewayHardwareGuard;
    public AiGatewayRuntimeRole AiGatewayRole
    {
        get => _aiGatewayRole;
        private set => SetProperty(ref _aiGatewayRole, value);
    }

    public string AiGatewayBadgeText
    {
        get => _aiGatewayBadgeText;
        private set => SetProperty(ref _aiGatewayBadgeText, value);
    }

    public string AiGatewayBadgeTooltip
    {
        get => _aiGatewayBadgeTooltip;
        private set => SetProperty(ref _aiGatewayBadgeTooltip, value);
    }

    /// <summary>由 MainViewModel 建構式呼叫：載入設定、綁定指令並依設定自動啟動內網 Server 或測試 Client 連線。</summary>
    private void InitializeAiGateway()
    {
        OpenAiGatewaySettingsCommand = new RelayCommand(() => RequestOpenAiGatewaySettings?.Invoke());
        _aiGatewaySettings = AiGatewaySettingsStore.Load();
        ApplyAiGatewaySettings(_aiGatewaySettings, saveToDisk: false);
    }

    /// <summary>套用並儲存 AI 標註主機／連線設定（寫入 ai-gateway-settings.json，不動 recent-projects.json）。</summary>
    public void ApplyAiGatewaySettings(AiGatewaySettingsDocument settings, bool saveToDisk = true)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Clamp();
        _aiGatewaySettings = settings.Clone();
        if (saveToDisk)
            AiGatewaySettingsStore.Save(_aiGatewaySettings);

        if (_aiGatewaySettings.AutoStartServerOnLaunch)
        {
            if (!_aiGatewayServer.IsRunning || _aiGatewayServer.ListeningPort != _aiGatewaySettings.ServerPort)
            {
                _aiGatewayServer.Stop();
                _aiGatewayServer.Start(_aiGatewaySettings);
            }
            RefreshAiGatewayBadge();
            return;
        }

        if (_aiGatewayServer.IsRunning)
            _aiGatewayServer.Stop();

        if (_aiGatewaySettings.EnableClientMode && !string.IsNullOrWhiteSpace(_aiGatewaySettings.RemoteServerUrl))
        {
            _ = ProbeRemoteAiGatewayAsync(_aiGatewaySettings.RemoteServerUrl);
        }
        else
        {
            AiGatewayRole = AiGatewayRuntimeRole.LocalOnly;
            RefreshAiGatewayBadge();
        }
    }

    /// <summary>手動立即啟動內網 AI 標註主機（會先經過硬體防呆檢查）。</summary>
    public bool StartAiGatewayServerNow()
    {
        bool ok = _aiGatewayServer.Start(_aiGatewaySettings);
        RefreshAiGatewayBadge();
        return ok;
    }

    /// <summary>手動停止內網 AI 標註主機。</summary>
    public void StopAiGatewayServerNow()
    {
        _aiGatewayServer.Stop();
        AiGatewayRole = AiGatewayRuntimeRole.LocalOnly;
        RefreshAiGatewayBadge();
    }

    /// <summary>非同步測試產線端（Client）連線至遠端主機。</summary>
    public async Task<(bool Ok, string Message)> ProbeRemoteAiGatewayAsync(string remoteUrl)
    {
        var (ok, health, message) = await _aiGatewayClient.CheckHealthAsync(remoteUrl).ConfigureAwait(false);
        Application.Current?.Dispatcher.Invoke(() =>
        {
            if (ok && !_aiGatewayServer.IsRunning)
            {
                AiGatewayRole = AiGatewayRuntimeRole.ClientConnected;
                string? hostDisplay = health?.DisplayAddress;
                if (string.IsNullOrWhiteSpace(hostDisplay))
                    hostDisplay = AiLabelGatewayClient.NormalizeBaseUrl(remoteUrl).Replace("http://", "", StringComparison.OrdinalIgnoreCase);
                AiGatewayBadgeText = $"🔵 AI 標註連線（Client）：已連至 {hostDisplay}";
                AiGatewayBadgeTooltip = $"{message}\n點一下可開啟 AI 標註主機／連線設定與來源用途說明。";
            }
            else if (!_aiGatewayServer.IsRunning)
            {
                AiGatewayRole = AiGatewayRuntimeRole.LocalOnly;
                AiGatewayBadgeText = "⚪ AI 標註：僅本機模式（未啟用 Server）";
                AiGatewayBadgeTooltip = $"Client 連線狀態：{message}\n點一下可開啟 AI 標註主機／連線設定。";
            }
        });
        return (ok, message);
    }

    public void RefreshAiGatewayBadge()
    {
        if (_aiGatewayServer.IsRunning)
        {
            AiGatewayRole = AiGatewayRuntimeRole.ServerRunning;
            AiGatewayBadgeText = $"🟢 AI 標註主機（Server）：執行中（{_aiGatewayServer.DisplayAddress}）";
            AiGatewayBadgeTooltip = $"{_aiGatewayServer.StatusDetail}\n產線機台可填入 http://{_aiGatewayServer.DisplayAddress} 透過內網連線。點一下開啟設定。";
            return;
        }

        if (_aiGatewayServer.Role == AiGatewayRuntimeRole.LocalOnlyBlockedByHardware)
        {
            AiGatewayRole = AiGatewayRuntimeRole.LocalOnlyBlockedByHardware;
            AiGatewayBadgeText = "⚪ AI 標註：僅本機模式（未啟用 Server）";
            AiGatewayBadgeTooltip = $"{_aiGatewayServer.StatusDetail}\n（硬體防呆已記錄至 Log，主程式照常運作；點一下檢視詳細原因或改用 Client 連線）";
            return;
        }

        AiGatewayRole = AiGatewayRuntimeRole.LocalOnly;
        AiGatewayBadgeText = "⚪ AI 標註：僅本機模式（未啟用 Server）";
        AiGatewayBadgeTooltip = $"{_aiGatewayServer.StatusDetail}\n點一下可開啟 AI 標註主機（Server）或設定遠端主機連線（Client）。";
    }

    /// <summary>主視窗關閉時安全停止內網 AI 標註主機。</summary>
    public void ShutdownAiGateway()
    {
        try { _aiGatewayServer.Dispose(); } catch { }
        try { _aiGatewayClient.Dispose(); } catch { }
    }
}
