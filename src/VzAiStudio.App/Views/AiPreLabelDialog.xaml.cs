using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using VzAiStudio.Core.AutoLabeling;

namespace VzAiStudio.App.Views;

/// <summary>
/// AI 像素級不規則預標對話框：清楚說明每個 AI 來源用途，並提供三種批量選圖模式。
/// </summary>
public partial class AiPreLabelDialog : Window
{
    private readonly int _totalImages;

    public AutoLabelBatchSelectionRequest SelectionRequest { get; private set; } = new();
    public string SelectedProviderId { get; private set; } = AutoLabelProviderCatalog.LocalSegmentationModelId;

    public AiPreLabelDialog(int totalImages, string? defaultProviderId = null)
    {
        InitializeComponent();
        _totalImages = totalImages;
        TotalImagesHintText.Text = $"（目前圖庫共 {totalImages} 張影像）";
        RangeHintText.Text = $"格式範例：1-10, 15, 22（目前共 {totalImages} 張，合法範圍 1～{Math.Max(1, totalImages)}）";

        var providers = AutoLabelProviderCatalog.GetDefaultProviders();
        ProviderCombo.ItemsSource = providers;
        var initial = providers.FirstOrDefault(p => string.Equals(p.Id, defaultProviderId, StringComparison.OrdinalIgnoreCase))
            ?? providers[0];
        ProviderCombo.SelectedItem = initial;
        UpdateProviderInfo(initial);
    }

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
    }

    private void OnRangeBoxFocus(object sender, RoutedEventArgs e) => ModeRangeRadio.IsChecked = true;
    private void OnRandomBoxFocus(object sender, RoutedEventArgs e) => ModeRandomRadio.IsChecked = true;

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        ValidationErrorText.Text = "";
        if (ProviderCombo.SelectedItem is not AutoLabelProviderDescriptor provider)
        {
            ValidationErrorText.Text = "請先選擇一個 AI 來源。";
            return;
        }

        var req = new AutoLabelBatchSelectionRequest();
        if (ModeRangeRadio.IsChecked == true)
        {
            var check = AutoLabelBatchSelection.ParseOneBasedRanges(RangeInputBox.Text, _totalImages);
            if (!check.Success)
            {
                ValidationErrorText.Text = check.Message;
                return;
            }
            req.Mode = AutoLabelBatchMode.SpecificIndices;
            req.RangeExpression = RangeInputBox.Text.Trim();
        }
        else if (ModeRandomRadio.IsChecked == true)
        {
            if (!int.TryParse(RandomCountBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) || n <= 0)
            {
                ValidationErrorText.Text = "請輸入大於 0 的隨機抽取張數。";
                return;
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

        SelectionRequest = req;
        SelectedProviderId = provider.Id;
        DialogResult = true;
    }
}
