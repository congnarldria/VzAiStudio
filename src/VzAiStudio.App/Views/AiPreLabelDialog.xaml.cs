using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using VzAiStudio.Core.AutoLabeling;

namespace VzAiStudio.App.Views;

/// <summary>
/// AI 像素級不規則預標對話框：清楚說明每個 AI 來源用途，並提供批量選圖模式。
/// </summary>
public partial class AiPreLabelDialog : Window
{
    private readonly int _totalImages;
    private readonly IReadOnlyList<string> _listSelectedImageIds;

    public AutoLabelBatchSelectionRequest SelectionRequest { get; private set; } = new();
    public string SelectedProviderId { get; private set; } = AutoLabelProviderCatalog.LocalSegmentationModelId;
    public bool OpenSettingsRequested { get; private set; }

    public AiPreLabelDialog(
        int totalImages,
        string? defaultProviderId = null,
        IReadOnlyList<string>? listSelectedImageIds = null,
        bool preferListSelectedMode = false)
    {
        InitializeComponent();
        _totalImages = totalImages;
        _listSelectedImageIds = (listSelectedImageIds ?? Array.Empty<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        TotalImagesHintText.Text = $"（目前圖庫共 {totalImages} 張影像）";
        RangeHintText.Text = $"格式範例：1-10, 15, 22（目前共 {totalImages} 張，合法範圍 1～{Math.Max(1, totalImages)}）";
        ModeListSelectedRadio.Content = $"清單中已選的 {_listSelectedImageIds.Count} 張";
        ModeListSelectedRadio.IsEnabled = _listSelectedImageIds.Count > 0;
        if (preferListSelectedMode && _listSelectedImageIds.Count > 0)
            ModeListSelectedRadio.IsChecked = true;

        var providers = AutoLabelProviderCatalog.GetDefaultProviders();
        ProviderCombo.ItemsSource = providers;
        var initial = providers.FirstOrDefault(p => string.Equals(p.Id, defaultProviderId, StringComparison.OrdinalIgnoreCase))
            ?? providers[0];
        ProviderCombo.SelectedItem = initial;
        UpdateProviderInfo(initial);
    }

    /// <summary>對話框目前帶入的清單已選影像識別碼，供測試核對。</summary>
    public IReadOnlyList<string> ListSelectedImageIds => _listSelectedImageIds;

    private void OnProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProviderCombo.SelectedItem is AutoLabelProviderDescriptor desc)
            UpdateProviderInfo(desc);
    }

    private void UpdateProviderInfo(AutoLabelProviderDescriptor desc)
    {
        ProviderCapabilityText.Text = desc.SupportsPixelIrregularMask
            ? $"✅ 支援像素級不規則遮罩（分類：{desc.CategoryDisplayName}）"
            : $"ℹ️ 僅供分類／初篩輔助，不直接輸出不規則遮罩（分類：{desc.CategoryDisplayName}）";
        ProviderPurposeText.Text = desc.PurposeDescription;
        RefreshCloudKeyStatus(desc);
    }

    private void RefreshCloudKeyStatus(AutoLabelProviderDescriptor desc)
    {
        bool cloud = desc.Id is AutoLabelProviderCatalog.OpenRouterFreeId or AutoLabelProviderCatalog.OpenRouterPaidId;
        if (!cloud)
        {
            CloudKeyStatusText.Visibility = Visibility.Collapsed;
            OpenCloudSettingsButton.Visibility = Visibility.Collapsed;
            return;
        }

        var settings = AiGatewaySettingsStore.Load();
        bool hasKey = CloudVisionKeyStore.HasKey() || !string.IsNullOrWhiteSpace(settings.OpenRouterApiKey);
        string model = settings.ResolveCloudModel(desc.Id);
        if (!hasKey)
        {
            CloudKeyStatusText.Text = "尚未設定 API 金鑰。請開啟設定頁填入金鑰，預設端點是 OpenRouter。";
            CloudKeyStatusText.Visibility = Visibility.Visible;
            OpenCloudSettingsButton.Visibility = Visibility.Visible;
            return;
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            CloudKeyStatusText.Text = "已設定 API 金鑰，但尚未填寫模型名稱。請到設定頁填入實際模型名稱。";
            CloudKeyStatusText.Visibility = Visibility.Visible;
            OpenCloudSettingsButton.Visibility = Visibility.Visible;
            return;
        }

        CloudKeyStatusText.Text = $"雲端端點：{settings.CloudBaseUrl}　模型：{model}";
        CloudKeyStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
        CloudKeyStatusText.Visibility = Visibility.Visible;
        OpenCloudSettingsButton.Visibility = Visibility.Visible;
    }

    private void OnOpenCloudSettingsClick(object sender, RoutedEventArgs e)
    {
        OpenSettingsRequested = true;
        DialogResult = false;
    }

    private void OnRangeBoxFocus(object sender, RoutedEventArgs e) => ModeRangeRadio.IsChecked = true;
    private void OnRandomBoxFocus(object sender, RoutedEventArgs e) => ModeRandomRadio.IsChecked = true;

    /// <summary>驗證目前選項並寫入 <see cref="SelectionRequest"/>。失敗時把原因寫在對話框上。</summary>
    public bool TryAcceptSelection()
    {
        ValidationErrorText.Text = "";
        if (ProviderCombo.SelectedItem is not AutoLabelProviderDescriptor provider)
        {
            ValidationErrorText.Text = "請先選擇一個 AI 來源。";
            return false;
        }

        var req = new AutoLabelBatchSelectionRequest();
        if (ModeListSelectedRadio.IsChecked == true)
        {
            if (_listSelectedImageIds.Count == 0)
            {
                ValidationErrorText.Text = "清單中沒有已選影像，請先在左側清單選取要預標的影像。";
                return false;
            }
            req.Mode = AutoLabelBatchMode.SelectedImages;
            req.SelectedImageIds = _listSelectedImageIds.ToList();
        }
        else if (ModeRangeRadio.IsChecked == true)
        {
            var check = AutoLabelBatchSelection.ParseOneBasedRanges(RangeInputBox.Text, _totalImages);
            if (!check.Success)
            {
                ValidationErrorText.Text = check.Message;
                return false;
            }
            req.Mode = AutoLabelBatchMode.SpecificIndices;
            req.RangeExpression = RangeInputBox.Text.Trim();
        }
        else if (ModeRandomRadio.IsChecked == true)
        {
            if (!int.TryParse(RandomCountBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) || n <= 0)
            {
                ValidationErrorText.Text = "請輸入大於 0 的隨機抽取張數。";
                return false;
            }
            req.Mode = AutoLabelBatchMode.RandomCount;
            req.RandomCount = n;
            req.UnlabeledOnly = UnlabeledOnlyCheck.IsChecked == true;
            req.PrioritizeDefective = PrioritizeDefectiveCheck.IsChecked == true;
        }
        else
        {
            req.Mode = AutoLabelBatchMode.CurrentImage;
        }

        if (provider.Id is AutoLabelProviderCatalog.OpenRouterFreeId or AutoLabelProviderCatalog.OpenRouterPaidId)
        {
            var settings = AiGatewaySettingsStore.Load();
            if (!CloudVisionKeyStore.HasKey() && string.IsNullOrWhiteSpace(settings.OpenRouterApiKey))
            {
                ValidationErrorText.Text = "尚未設定 API 金鑰。請按「開啟設定頁」填入後再產生草稿。";
                return false;
            }

            if (string.IsNullOrWhiteSpace(settings.ResolveCloudModel(provider.Id)))
            {
                ValidationErrorText.Text = "尚未填寫模型名稱。請按「開啟設定頁」填入實際模型名稱。";
                return false;
            }
        }

        SelectionRequest = req;
        SelectedProviderId = provider.Id;
        return true;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (TryAcceptSelection())
            DialogResult = true;
    }
}
