using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.App.Views;

/// <summary>標籤顏色的內嵌調色盤 Popup。</summary>
public partial class SegmentationWorkspaceView
{
    private Popup? _colorPopup;
    private object? _colorPopupOwner;
    private DateTime _colorPopupClosedAt;

    private Brush PickerBrush(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    private void OnLabelSwatchClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button swatch)
            return;
        e.Handled = true;
        // 再點一次同一個色塊時，按下滑鼠已把 Popup 關掉，這次就不再打開。
        if (ReferenceEquals(_colorPopupOwner, swatch) && (DateTime.UtcNow - _colorPopupClosedAt).TotalMilliseconds < 300)
            return;
        if (_colorPopup is not null)
            _colorPopup.IsOpen = false;

        bool fromField = swatch.Tag is not LabelClassItem;
        if (swatch.Tag is LabelClassItem clicked)
            _vm.SelectedLabel = clicked;
        var target = _vm.SelectedLabel;
        var (r0, g0, b0) = AnnotationOverlayComposer.ParseColor(fromField ? _vm.NewLabelColor : target?.Color, AnnotationOverlayComposer.DefaultDefectRgb);

        var fg = PickerBrush("TextPrimaryBrush", Brushes.White);
        var sub = PickerBrush("TextSecondaryBrush", Brushes.Silver);
        TextBlock Caption(string text, double top = 0) => new() { Text = text, Foreground = sub, FontSize = 11.5, Margin = new Thickness(0, top, 0, 4) };

        var panel = new StackPanel { Width = 232 };
        panel.Children.Add(new TextBlock
        {
            Text = target is null ? "選擇顏色" : $"「{target.Name}」的顏色",
            Foreground = fg, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8), TextTrimming = TextTrimming.CharacterEllipsis
        });
        CheckBox? fillOnly = null;
        if (fromField && target is not null)
        {
            fillOnly = new CheckBox { Content = "只填入色碼（給新增類別用）", Foreground = fg, Margin = new Thickness(0, 0, 0, 8) };
            panel.Children.Add(fillOnly);
        }

        var error = new TextBlock { Foreground = PickerBrush("StatusNgBrush", Brushes.OrangeRed), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
        var popup = new Popup { PlacementTarget = swatch, Placement = PlacementMode.Bottom, StaysOpen = false, AllowsTransparency = true, VerticalOffset = 4 };
        void Commit(string hex)
        {
            try
            {
                if (target is null || fillOnly?.IsChecked == true)
                {
                    _vm.NewLabelColor = LabelPaletteService.NormalizeColor(hex);
                    _vm.StatusText = $"已填入顏色 {_vm.NewLabelColor}，輸入名稱後按「新增類別」。";
                }
                else
                    _vm.SetLabelColor(target.Id, hex);
                popup.IsOpen = false;
            }
            catch (Exception ex)
            {
                // 顏色重複等原因直接顯示在調色盤裡。
                error.Text = ex.Message;
                error.Visibility = Visibility.Visible;
            }
        }

        panel.Children.Add(Caption("常用色"));
        var grid = new UniformGrid { Columns = 6 };
        var swatchStyle = TryFindResource("SegSwatchButtonStyle") as Style;
        foreach (var hex in LabelPaletteService.CommonColors)
        {
            var owner = _vm.Palette.Classes.FirstOrDefault(c => string.Equals(c.Color, hex, StringComparison.OrdinalIgnoreCase) && c.Id != target?.Id);
            var button = new Button
            {
                Style = swatchStyle, Width = 32, Height = 26, Margin = new Thickness(2),
                Background = LabelColorBrushes.From(hex),
                Opacity = owner is null ? 1 : 0.3,
                ToolTip = owner is null ? hex : $"{hex}（已被「{owner.Name}」使用）"
            };
            string value = hex;
            button.Click += (_, _) => Commit(value);
            grid.Children.Add(button);
        }
        panel.Children.Add(grid);

        panel.Children.Add(Caption("自訂顏色（RGB）", 10));
        var previewBrush = new SolidColorBrush();
        var hexText = new TextBlock { Foreground = fg, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        var values = new int[] { r0, g0, b0 };
        string Current() => $"#{values[0]:X2}{values[1]:X2}{values[2]:X2}";
        void Refresh() { previewBrush.Color = Color.FromRgb((byte)values[0], (byte)values[1], (byte)values[2]); hexText.Text = Current(); }

        for (int i = 0; i < 3; i++)
        {
            int ch = i;
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            row.Children.Add(new TextBlock { Text = "RGB"[i].ToString(), Width = 16, Foreground = fg, VerticalAlignment = VerticalAlignment.Center });
            var box = new TextBox { Width = 52, Text = values[i].ToString(), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(box, Dock.Right);
            row.Children.Add(box);
            var slider = new Slider { Minimum = 0, Maximum = 255, Value = values[i], IsSnapToTickEnabled = true, TickFrequency = 1, VerticalAlignment = VerticalAlignment.Center };
            slider.ValueChanged += (_, args) =>
            {
                values[ch] = (int)Math.Round(args.NewValue);
                if (!int.TryParse(box.Text, out int typed) || Math.Clamp(typed, 0, 255) != values[ch])
                    box.Text = values[ch].ToString();
                Refresh();
            };
            box.TextChanged += (_, _) => { if (int.TryParse(box.Text, out int typed)) slider.Value = Math.Clamp(typed, 0, 255); };
            box.LostKeyboardFocus += (_, _) => box.Text = values[ch].ToString();
            box.KeyDown += (_, args) => { if (args.Key == Key.Enter) { Commit(Current()); args.Handled = true; } };
            row.Children.Add(slider);
            panel.Children.Add(row);
        }
        Refresh();

        var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var apply = new Button { Content = "套用", Style = TryFindResource("PrimaryButtonStyle") as Style, Padding = new Thickness(14, 0, 14, 0), Height = 28 };
        apply.Click += (_, _) => Commit(Current());
        DockPanel.SetDock(apply, Dock.Right);
        bottom.Children.Add(apply);
        bottom.Children.Add(new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(3), Background = previewBrush, BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1) });
        bottom.Children.Add(hexText);
        panel.Children.Add(bottom);
        panel.Children.Add(error);

        var frame = new Border
        {
            Child = panel, Padding = new Thickness(12), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
            Background = PickerBrush("BgElevatedBrush", Brushes.Black),
            BorderBrush = PickerBrush("BorderStrongBrush", Brushes.Gray)
        };
        frame.PreviewKeyDown += (_, args) => { if (args.Key == Key.Escape) { popup.IsOpen = false; args.Handled = true; } };
        popup.Child = frame;

        popup.Closed += (_, _) => _colorPopupClosedAt = DateTime.UtcNow;
        _colorPopup = popup;
        _colorPopupOwner = swatch;
        popup.IsOpen = true;
    }
}
