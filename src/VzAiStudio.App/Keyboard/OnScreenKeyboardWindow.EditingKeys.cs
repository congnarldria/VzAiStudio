using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using VzAiStudio.Core.Keyboard;
using ShapesPath = System.Windows.Shapes.Path;

namespace VzAiStudio.App.ScreenKeyboard;

public partial class OnScreenKeyboardWindow
{
    private void AddFullBackspace(bool available)
    {
        var row = (StackPanel)KeysHost.Children[KeysHost.Children.Count - 1];
        row.Children.Add(MakeBackspaceKey(() =>
        {
            if (_mode == OnScreenKeyboardInputMode.ChineseZhuyin)
                SendZhuyinIfAvailable(available, OnScreenKeyboardEditingKeys.Backspace);
            else
                _service.BackspaceText();
        }, 64));
    }

    private Button MakeBackspaceKey(Action click, double minWidth)
    {
        var button = MakeKey("退格", click, minWidth);
        // 左向五邊形內含向左箭頭，不依賴字型。
        var canvas = new Canvas { Width = 30, Height = 20 };
        AddIconPath(button, canvas, "M 8,1 L 29,1 L 29,19 L 8,19 L 1,10 Z");
        AddIconPath(button, canvas, "M 23,10 L 11,10 M 15.5,5.5 L 11,10 L 15.5,14.5");
        canvas.IsHitTestVisible = false;
        button.Content = canvas;
        button.ToolTip = "退格 (Backspace)";
        AutomationProperties.SetName(button, "退格");
        return button;
    }

    private void SendZhuyinIfAvailable(bool available, ushort virtualKey)
    {
        if (!available)
        {
            SetHint(WindowsBopomofoIme.MissingImeMessage);
            return;
        }

        _service.SendZhuyinKey(virtualKey);
    }

    private void AddCandidateBar(bool available)
    {
        var row = NewRow();

        Button CandidateButton(ZhuyinCandidateKey key, double width)
        {
            var button = MakeKey(key.Label, () => SendZhuyinIfAvailable(available, key.VirtualKey), width);
            button.Width = width;
            button.MinHeight = 40;
            button.Padding = new Thickness(2);
            button.FontSize = 16;
            button.ToolTip = key.ToolTip;
            AutomationProperties.SetName(button, key.Label);
            return button;
        }

        var open = CandidateButton(OnScreenKeyboardEditingKeys.OpenCandidates, 100);
        var accent = (Brush)FindResource("AccentBlueBrush");
        var accentColor = accent is SolidColorBrush solid ? solid.Color : Colors.DodgerBlue;
        var accentBackground = new SolidColorBrush(Color.FromArgb(0x33, accentColor.R, accentColor.G, accentColor.B));
        accentBackground.Freeze();
        open.Background = accentBackground;
        open.BorderBrush = accent;
        open.FontSize = 15;
        var openContent = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        openContent.Children.Add(new TextBlock { Text = "選字", VerticalAlignment = VerticalAlignment.Center });
        var down = MakeVectorIcon(open, "M 5,0 L 5,11 M 0.5,6.5 L 5,11 L 9.5,6.5", 10, 12);
        down.Margin = new Thickness(7, 0, 0, 0);
        openContent.Children.Add(down);
        open.Content = openContent;
        open.Margin = new Thickness(3, 3, 10, 3);
        row.Children.Add(open);

        var previous = CandidateButton(OnScreenKeyboardEditingKeys.CandidatesPreviousPage, 44);
        previous.Content = MakeVectorIcon(previous, "M 6,0 L 0,6 L 6,12", 7, 13);
        AutomationProperties.SetName(previous, "候選字上一頁");
        row.Children.Add(previous);

        foreach (var key in OnScreenKeyboardEditingKeys.CandidateNumbers)
        {
            var number = CandidateButton(key, 44);
            AutomationProperties.SetName(number, "候選字 " + key.Label);
            row.Children.Add(number);
        }

        var next = CandidateButton(OnScreenKeyboardEditingKeys.CandidatesNextPage, 44);
        next.Content = MakeVectorIcon(next, "M 0,0 L 6,6 L 0,12", 7, 13);
        AutomationProperties.SetName(next, "候選字下一頁");
        row.Children.Add(next);

        KeysHost.Children.Add(row);
    }

    private static Canvas MakeVectorIcon(Button button, string data, double width, double height)
    {
        var canvas = new Canvas
        {
            Width = width,
            Height = height,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false
        };
        AddIconPath(button, canvas, data);
        return canvas;
    }

    private static void AddIconPath(Button button, Canvas canvas, string data)
    {
        var path = new ShapesPath
        {
            Data = Geometry.Parse(data),
            StrokeThickness = 1.7,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        path.SetBinding(System.Windows.Shapes.Shape.StrokeProperty,
            new Binding(nameof(Foreground)) { Source = button });
        canvas.Children.Add(path);
    }
}
