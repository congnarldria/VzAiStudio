using System.Windows;
using System.Windows.Threading;
using VzAiStudio.App.Views;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Services;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>
/// 保存為 OK 並下一張時，圖像清單不可因 Tag 下拉重載而整份重複，Tag 也不可變成空白。
/// 同時確認分割工作區在 1600×900、120% 縮放後的可用尺寸下可以完成佈局。
/// </summary>
public sealed class SegmentationGalleryReloadTests
{
    [Fact]
    public void SaveOkAndNext_DoesNotDuplicateImageList_OrClearTagFilter()
    {
        var root = Path.Combine(Path.GetTempPath(), "VzAiStudioSegReload_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Exception? failure = null;
        int imageCount = -1;
        string? tagId = null;
        string? selectedName = null;
        string? status = null;

        var thread = new Thread(() =>
        {
            Window? window = null;
            try
            {
                EnsureApplicationResources();
                var session = new StudioSession(Path.Combine(root, "_settings"));
                session.CreateWorkspace(Path.Combine(root, "工作區"), "清單重載");
                var project = session.CreateProject("九張圖");
                var sources = new List<string>();
                for (int i = 0; i < 9; i++)
                {
                    var path = Path.Combine(root, "_sources", $"img_{i:00}.bmp");
                    GrayBmpCodec.Write(path, 64, 48, GrayBmpCodec.CreatePattern(64, 48, i));
                    sources.Add(path);
                }
                session.ImportImages(sources);

                var flow = new FlowEditorState(project.Flow);
                var input = FlowGraph.FindInputNode(flow.Document)!.Id;
                var seg = flow.AddNode("segment", input);
                Assert.True(seg.Success, seg.Message);
                project.Flow = FlowGraph.Clone(flow.Document);
                session.SaveActiveProjectFlow();

                var view = new SegmentationWorkspaceView(session, seg.NodeId!);
                // 1600×900 在 120% 縮放下，可用寬高約 1333×750。
                window = new Window
                {
                    Content = view,
                    Width = 1333,
                    Height = 710,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 0,
                    Top = 0,
                    ShowInTaskbar = false
                };
                window.Show();
                window.UpdateLayout();

                var vm = view.ViewModel;
                vm.LoadInitialImage();
                WaitUntilLoaded(vm);

                Assert.Equal(9, vm.Images.Count);
                vm.SaveOkAndNextCommand.Execute(null);
                Pump();

                imageCount = vm.Images.Count;
                tagId = vm.SelectedImageTagId;
                selectedName = vm.SelectedImage?.FileName;
                status = vm.StatusText;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                try { window?.Close(); } catch { /* 關閉失敗不影響判定 */ }
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        try { Directory.Delete(root, recursive: true); } catch { /* 清理失敗不影響判定 */ }

        if (failure is not null)
            throw new Xunit.Sdk.XunitException("保存為 OK 並下一張失敗：" + failure);

        Assert.Equal(9, imageCount);
        Assert.Equal("", tagId);
        Assert.Equal("img_01.bmp", selectedName);
        Assert.True(
            (status ?? "").Contains("OK", StringComparison.Ordinal) || (status ?? "").Contains("目前檢視", StringComparison.Ordinal),
            "保存後狀態異常：" + status);
    }

    private static void WaitUntilLoaded(VzAiStudio.App.ViewModels.SegmentationViewModel vm)
    {
        // 大圖載入完成後會用 Dispatcher.Invoke 回到 UI 執行緒，等待期間必須持續泵送訊息，否則會卡住。
        var deadline = DateTime.UtcNow.AddSeconds(15);
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            // stage5 開啟工作區後會把狀態列改成 SAM 權重說明，不能再用「目前檢視」判斷載入完成。
            if ((vm.CurrentBitmap is { PixelWidth: > 1 } && vm.SelectedImage is not null) || DateTime.UtcNow >= deadline)
            {
                timer.Stop();
                frame.Continue = false;
            }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);

        if (vm.CurrentBitmap is not { PixelWidth: > 1 } || vm.SelectedImage is null)
            throw new TimeoutException("第一張圖未在時限內載入。狀態：" + vm.StatusText + "，清單 " + vm.Images.Count + " 張。");
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void EnsureApplicationResources()
    {
        if (Application.Current is null)
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        if (!Application.Current!.Resources.MergedDictionaries.Any(d =>
                d.Source is not null && d.Source.OriginalString.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase)))
        {
            Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/VzAiStudio.App;component/Themes/DarkTheme.xaml", UriKind.Absolute)
            });
        }
    }
}
