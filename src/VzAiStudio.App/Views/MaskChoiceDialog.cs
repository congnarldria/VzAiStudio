using System.Windows;
using System.Windows.Controls;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.App.Views;

/// <summary>
/// 遮罩尺寸不符或上游視圖幾何改變時的三選一對話框（深色樣式）。
/// 直接關閉視窗或按 Esc 一律視為「僅先檢視」，絕不刪除舊遮罩。
/// </summary>
public sealed class MaskChoiceDialog : Window
{
    public MaskConflictChoice Choice { get; private set; } = MaskConflictChoice.ViewOnly;

    public MaskChoiceDialog(string title, string message, string keepText, string rebuildText, string viewOnlyText)
    {
        Title = title;
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "BgPanelBrush");
        SetResourceReference(ForegroundProperty, "TextPrimaryBrush");

        var border = new Border { Padding = new Thickness(20), BorderThickness = new Thickness(1) };
        border.SetResourceReference(Border.BorderBrushProperty, "BorderStrongBrush");
        var panel = new StackPanel();
        var titleText = new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
        var messageText = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 20, Margin = new Thickness(0, 0, 0, 14) };
        messageText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        panel.Children.Add(titleText);
        panel.Children.Add(messageText);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(MakeButton(keepText, MaskConflictChoice.KeepOld, "SubtleButtonStyle", false));
        buttons.Children.Add(MakeButton(rebuildText, MaskConflictChoice.Rebuild, "SubtleButtonStyle", false));
        buttons.Children.Add(MakeButton(viewOnlyText, MaskConflictChoice.ViewOnly, "PrimaryButtonStyle", true));
        panel.Children.Add(buttons);
        border.Child = panel;
        Content = border;
    }

    private Button MakeButton(string text, MaskConflictChoice choice, string styleKey, bool isDefault)
    {
        var button = new Button
        {
            Content = text,
            MinWidth = 110,
            Margin = new Thickness(0, 0, 8, 0),
            Padding = new Thickness(10, 4, 10, 4),
            IsDefault = isDefault,
            IsCancel = choice == MaskConflictChoice.ViewOnly
        };
        button.SetResourceReference(StyleProperty, styleKey);
        button.Click += (_, _) =>
        {
            Choice = choice;
            DialogResult = true;
            Close();
        };
        return button;
    }
}
