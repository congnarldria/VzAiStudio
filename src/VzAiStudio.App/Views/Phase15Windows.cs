using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using VzAiStudio.Core.Services;
using VzAiStudio.Sdk;

namespace VzAiStudio.App.Views;

/// <summary>第 15 階段：C# 二次開發推理測試與程式碼產生視窗。</summary>
public sealed class SecondaryDevWindow : Window
{
    private readonly StudioSession _session;
    private readonly RadioButton _useProject = new() { Content = "使用目前專案", IsChecked = true, Foreground = Phase14Ui.Text, Margin = new Thickness(0, 0, 12, 0) };
    private readonly RadioButton _usePackage = new() { Content = "使用模型封裝", Foreground = Phase14Ui.Text };
    private readonly TextBox _packagePath = new() { MinWidth = 360, IsReadOnly = true };
    private readonly TextBox _imagePath = new() { MinWidth = 360, IsReadOnly = true };
    private readonly ComboBox _deviceBox = new() { Width = 120 };
    private readonly ComboBox _maxGpuBox = new() { Width = 80 };
    private readonly TextBox _summary = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Height = 90, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBox _json = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Height = 180, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new System.Windows.Media.FontFamily("Consolas") };
    private readonly TextBox _code = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Height = 180, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new System.Windows.Media.FontFamily("Consolas") };
    private string? _packageFolder;
    private string? _imageFile;

    public SecondaryDevWindow(StudioSession session)
    {
        _session = session;
        Title = "C# 二次開發推理介面";
        Width = 860;
        Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        Foreground = Phase14Ui.Text;

        _deviceBox.Items.Add("Auto");
        _deviceBox.Items.Add("CUDA");
        _deviceBox.Items.Add("CPU");
        _deviceBox.SelectedIndex = 0;
        _maxGpuBox.Items.Add("1");
        _maxGpuBox.Items.Add("0");
        _maxGpuBox.SelectedIndex = 0;

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(Phase14Ui.Label("以 VzInferenceRunner 對目前專案或模型封裝做一次真實推理。無顯卡時 Auto 會改用 CPU；CUDA 無顯卡會誠實失敗。本 SDK 僅支援 VzAiStudio 自有格式，不能載入其他軟體的模型或推理執行庫。"));

        var sourceRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        sourceRow.Children.Add(_useProject);
        sourceRow.Children.Add(_usePackage);
        root.Children.Add(sourceRow);

        var packageRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var browsePackage = Phase14Ui.Btn("選擇模型封裝...", (_, _) => BrowsePackage());
        DockPanel.SetDock(browsePackage, Dock.Right);
        packageRow.Children.Add(browsePackage);
        packageRow.Children.Add(_packagePath);
        root.Children.Add(packageRow);

        var imageRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var browseImage = Phase14Ui.Btn("選擇測試影像...", (_, _) => BrowseImage());
        DockPanel.SetDock(browseImage, Dock.Right);
        imageRow.Children.Add(browseImage);
        imageRow.Children.Add(_imagePath);
        root.Children.Add(imageRow);

        var deviceRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        deviceRow.Children.Add(Phase14Ui.Label("裝置"));
        deviceRow.Children.Add(_deviceBox);
        deviceRow.Children.Add(new TextBlock { Text = "  最大 GPU 數", Foreground = Phase14Ui.Text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 8, 0) });
        deviceRow.Children.Add(_maxGpuBox);
        root.Children.Add(deviceRow);

        var buttons = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        buttons.Children.Add(Phase14Ui.Btn("執行 SDK 推理測試", async (_, _) => await RunInferAsync()));
        buttons.Children.Add(Phase14Ui.Btn("產生 C# 呼叫範例碼", (_, _) => GenerateCode()));
        buttons.Children.Add(Phase14Ui.Btn("複製程式碼", (_, _) => CopyCode()));
        buttons.Children.Add(Phase14Ui.Btn("開啟二次開發文件", (_, _) => OpenDocs()));
        root.Children.Add(buttons);

        root.Children.Add(Phase14Ui.Label("節點摘要／綜合判定／實際裝置"));
        root.Children.Add(_summary);
        root.Children.Add(Phase14Ui.Label("JSON 結果"));
        root.Children.Add(_json);
        root.Children.Add(Phase14Ui.Label("C# 呼叫範例碼"));
        root.Children.Add(_code);

        Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        GenerateCode();
    }

    private void BrowsePackage()
    {
        var dlg = new OpenFolderDialog { Title = "選擇 VzAiStudio 模型封裝資料夾" };
        if (dlg.ShowDialog(this) != true)
            return;
        _packageFolder = dlg.FolderName;
        _packagePath.Text = _packageFolder;
        _usePackage.IsChecked = true;
        GenerateCode();
    }

    private void BrowseImage()
    {
        var dlg = new OpenFileDialog
        {
            Title = "選擇測試影像",
            Filter = "影像|*.bmp;*.png;*.jpg;*.jpeg|所有檔案|*.*"
        };
        if (dlg.ShowDialog(this) != true)
            return;
        _imageFile = dlg.FileName;
        _imagePath.Text = _imageFile;
        GenerateCode();
    }

    private async Task RunInferAsync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_imageFile) || !File.Exists(_imageFile))
                throw new InvalidOperationException("請先選擇一張測試影像。");

            var options = BuildOptions();
            string? projectFolder = _session.ActiveProject?.RootPath;
            string? packageFolder = _packageFolder;
            bool usePackage = _usePackage.IsChecked == true;
            if (!usePackage && string.IsNullOrWhiteSpace(projectFolder))
                throw new InvalidOperationException("請先開啟專案，或改選模型封裝。");
            if (usePackage && string.IsNullOrWhiteSpace(packageFolder))
                throw new InvalidOperationException("請先選擇模型封裝資料夾。");

            _summary.Text = "正在執行 SDK 推理...";
            var imagePath = _imageFile;
            var result = await Task.Run(() =>
            {
                using var runner = new VzInferenceRunner(options);
                if (usePackage)
                    runner.LoadModelPackage(packageFolder!);
                else
                    runner.LoadProject(projectFolder!);
                var image = VzImageInput.FromFile(imagePath!);
                return runner.Infer(image);
            });

            var lines = new List<string>
            {
                $"成功：{result.Ok}",
                $"要求裝置：{result.RequestedDevice}；實際裝置：{result.ResolvedDevice}；FP16：{result.UsedFp16}",
                "裝置說明：" + result.DeviceMessage,
                $"綜合判定：{result.Judgment.Verdict}；原因：{result.Judgment.Reason}",
                $"耗時：{result.TotalElapsedMs:0.00} ms"
            };
            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
                lines.Add("錯誤：" + result.ErrorMessage);
            foreach (var node in result.Nodes)
                lines.Add($"- {node.NodeName} [{node.ToolType}] {node.Status} {node.ElapsedMs:0.00} ms {node.NodeJudgment} {node.ErrorOrNote}");
            _summary.Text = string.Join(Environment.NewLine, lines);
            _json.Text = result.ToJson(true);
        }
        catch (Exception ex)
        {
            _summary.Text = "推理測試失敗：" + ex.Message;
            _json.Text = "";
            Phase14Ui.Info(this, "C# 二次開發推理介面", ex.Message, error: true);
        }
    }

    private VzInferenceOptions BuildOptions()
    {
        var device = (_deviceBox.SelectedItem as string) switch
        {
            "CUDA" => VzDeviceMode.Cuda,
            "CPU" => VzDeviceMode.Cpu,
            _ => VzDeviceMode.Auto
        };
        int maxGpu = _maxGpuBox.SelectedItem as string == "0" ? 0 : 1;
        return new VzInferenceOptions
        {
            DeviceMode = device,
            MaxGpuCount = maxGpu,
            CpuThreads = 0,
            StrictVerifyWeights = true
        };
    }

    private void GenerateCode()
    {
        var options = BuildOptions();
        bool usePackage = _usePackage.IsChecked == true;
        string source = usePackage
            ? (_packageFolder ?? @"D:\模型封裝\模組")
            : (_session.ActiveProject?.RootPath ?? @"D:\產線專案\外觀檢查");
        string image = _imageFile ?? @"D:\產線影像\樣品.bmp";
        string load = usePackage
            ? $"runner.LoadModelPackage(@\"{Escape(source)}\");"
            : $"runner.LoadProject(@\"{Escape(source)}\");";
        _code.Text =
            "using VzAiStudio.Sdk;\r\n\r\n" +
            "var options = new VzInferenceOptions\r\n{\r\n" +
            $"    DeviceMode = VzDeviceMode.{options.DeviceMode},\r\n" +
            $"    MaxGpuCount = {options.MaxGpuCount},\r\n" +
            "    CpuThreads = 0\r\n};\r\n\r\n" +
            "using var runner = new VzInferenceRunner(options);\r\n" +
            "Console.WriteLine(runner.ProbeHardware().Message);\r\n" +
            load + "\r\n" +
            $"var image = VzImageInput.FromFile(@\"{Escape(image)}\");\r\n" +
            "var result = runner.Infer(image);\r\n" +
            "Console.WriteLine(result.Judgment.Verdict);\r\n" +
            "Console.WriteLine(result.ToJson());\r\n";
    }

    private void CopyCode()
    {
        try
        {
            Clipboard.SetText(_code.Text ?? "");
            Phase14Ui.Info(this, "複製程式碼", "已複製 C# 呼叫範例碼。");
        }
        catch (Exception ex)
        {
            Phase14Ui.Info(this, "複製程式碼", "無法寫入剪貼簿：" + ex.Message, error: true);
        }
    }

    private void OpenDocs()
    {
        var path = FindSecondaryDevelopmentDoc();
        if (path is null)
        {
            Phase14Ui.Info(this, "二次開發文件", "找不到 docs/SECONDARY_DEVELOPMENT.md。請確認文件已隨專案部署。", error: true);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Phase14Ui.Info(this, "二次開發文件", "開啟文件失敗：" + ex.Message, error: true);
        }
    }

    internal static string? FindSecondaryDevelopmentDoc()
    {
        var dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrWhiteSpace(dir); i++)
        {
            var candidate = Path.Combine(dir, "docs", "SECONDARY_DEVELOPMENT.md");
            if (File.Exists(candidate))
                return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }

        const string local = @"D:\VzAiStudio\docs\SECONDARY_DEVELOPMENT.md";
        return File.Exists(local) ? local : null;
    }

    private static string Escape(string path) => path.Replace("\"", "\"\"");
}

/// <summary>舊版外部標注誠實說明：VzAiStudio 不讀取其他軟體的專有格式。</summary>
public sealed class LegacyLabelHonestyDialog : Window
{
    public LegacyLabelHonestyDialog()
    {
        Title = "舊版標註目錄說明";
        Width = 560;
        Height = 280;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Phase14Ui.Bg;
        Foreground = Phase14Ui.Text;
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(Phase14Ui.Label(
            "VzAiStudio 不讀取、不轉換其他軟體的專有標註格式，也不能載入其他軟體的模型封裝。\n\n" +
            "請改用本程式自己的標注，或使用已完成的功能：\n" +
            "• 影像 → 標注互轉（分割／檢測／OCR／定位／裝配）\n" +
            "• 影像 → Labelme／LabelImg 標注匯入\n" +
            "• 影像 → 舊版標註目錄匯入"));
        panel.Children.Add(Phase14Ui.Btn("關閉", (_, _) => Close()));
        Content = panel;
    }
}
