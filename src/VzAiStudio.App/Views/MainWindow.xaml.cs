using System.IO;
using System.Diagnostics;
using System.Windows;
using Microsoft.Win32;
using VzAiStudio.App.Services;
using VzAiStudio.App.ViewModels;

namespace VzAiStudio.App.Views;

/// <summary>
/// VzAiStudio 主視窗（第 1 階段主殼）。
/// </summary>
public partial class MainWindow : Window
{
    private const string LocalAidiDocsDir = @"C:\Program Files (x86)\AIDI-3.1.0-stable-20231208\documents\usage_doc\aidi_zh_TW";
    private const string LocalDevelopDocsDir = @"C:\Program Files (x86)\AIDI-3.1.0-stable-20231208\documents\develop_doc";
    private const string HandoverPlanPath = @"D:\VzAiStudio\BOT交接計劃.md";

    private readonly MainViewModel _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;

        // 連結畫布事件與 ViewModel
        ImageCanvas.ZoomChanged += z => _vm.Zoom = z;
        ImageCanvas.CursorPixelChanged += (x, y, val) => _vm.UpdateCursorPixel(x, y, val);
        ImageCanvas.FilesDropped += files => _vm.AddImages(files, selectFirstNew: true);

        _vm.RequestFitToWindow += () => ImageCanvas.FitToWindow();
        _vm.RequestZoom100 += () => ImageCanvas.ZoomActualSize();
        _vm.RequestZoomIn += () => ImageCanvas.ZoomIn();
        _vm.RequestZoomOut += () => ImageCanvas.ZoomOut();

        _vm.RequestShowNotice += (title, msg) =>
        {
            var dlg = new NoticeDialog(title, msg, isError: false) { Owner = this };
            dlg.ShowDialog();
        };

        _vm.RequestShowError += (title, msg) =>
        {
            var dlg = new NoticeDialog(title, msg, isError: true) { Owner = this };
            dlg.ShowDialog();
        };

        _vm.RequestOpenSingleImageDialog += OnOpenSingleImage;
        _vm.RequestImportMultipleImagesDialog += OnImportMultipleImages;
        _vm.RequestImportFolderDialog += OnImportFolder;
        _vm.RequestOpenAboutDialog += () =>
        {
            var dlg = new AboutDialog { Owner = this };
            dlg.ShowDialog();
        };
        _vm.RequestOpenReferenceLinksDialog += () =>
        {
            var dlg = new ReferenceLinksDialog { Owner = this };
            dlg.ShowDialog();
        };
        _vm.RequestExitApp += Close;

        // 整個視窗皆支援拖曳影像檔匯入
        DragOver += OnWindowDragOver;
        Drop += OnWindowDrop;
    }

    private void OnOpenSingleImage()
    {
        var dlg = new OpenFileDialog
        {
            Title = "開啟影像（單張）",
            Filter = ImageLoaderService.OpenFileDialogFilter,
            Multiselect = false
        };
        if (dlg.ShowDialog(this) == true)
            _vm.AddImages(new[] { dlg.FileName }, selectFirstNew: true);
    }

    private void OnImportMultipleImages()
    {
        var dlg = new OpenFileDialog
        {
            Title = "匯入多張影像到圖庫",
            Filter = ImageLoaderService.OpenFileDialogFilter,
            Multiselect = true
        };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
            _vm.AddImages(dlg.FileNames, selectFirstNew: true);
    }

    private void OnImportFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "選擇包含影像的資料夾"
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            _vm.AddImages(new[] { dlg.FolderName }, selectFirstNew: true);
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            _vm.AddImages(files, selectFirstNew: true);
            e.Handled = true;
        }
    }

    private void OnOpenLocalAidiDocsClick(object sender, RoutedEventArgs e)
    {
        OpenLocalPath(LocalAidiDocsDir, "本機 AIDI 3.1.0 說明資料夾");
    }

    private void OnOpenLocalDevelopDocsClick(object sender, RoutedEventArgs e)
    {
        OpenLocalPath(LocalDevelopDocsDir, "本機開發文件資料夾");
    }

    private void OnOpenHandoverPlanClick(object sender, RoutedEventArgs e)
    {
        OpenLocalPath(HandoverPlanPath, "交接計劃 (BOT交接計劃.md)");
    }

    private void OpenLocalPath(string path, string label)
    {
        if (!Directory.Exists(path) && !File.Exists(path))
        {
            var dlg = new NoticeDialog(label, $"找不到本機路徑：\n{path}", isError: true) { Owner = this };
            dlg.ShowDialog();
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            var dlg = new NoticeDialog(label, $"開啟本機路徑失敗：\n{path}\n\n{ex.Message}", isError: true) { Owner = this };
            dlg.ShowDialog();
        }
    }
}
