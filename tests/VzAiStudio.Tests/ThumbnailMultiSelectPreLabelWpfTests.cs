using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using VzAiStudio.App.ViewModels;
using VzAiStudio.App.Views;
using VzAiStudio.Core.AutoLabeling;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>
/// 分割工作區縮圖清單多選、AI 預標對話框帶入已選影像、工具列入口與單擊行為。
/// </summary>
public sealed class ThumbnailMultiSelectPreLabelWpfTests
{
    [Fact]
    public void SingleClick_StillSelectsImageAndShowsItOnCanvas()
    {
        using var env = WorkspaceEnv.Create(5);
        Exception? failure = null;
        string? selectedId = null;
        string? canvasFile = null;
        int selectedCount = -1;

        WpfTestHost.Run(() =>
        {
            Window? window = null;
            try
            {
                EnsureApplicationResources();
                var view = env.OpenView(out window);
                var vm = view.ViewModel;
                vm.LoadInitialImage();
                WaitUntilLoaded(vm);

                var list = (ListBox)view.FindName("ImageListBox")!;
                Assert.Equal(SelectionMode.Extended, list.SelectionMode);

                var second = vm.Images[1];
                list.SelectedItems.Clear();
                list.SelectedItem = second;
                WpfTestHost.Pump();

                selectedId = vm.SelectedImage?.ImageId;
                canvasFile = vm.CurrentImageFileName;
                selectedCount = list.SelectedItems.Count;
                Assert.Same(second, vm.SelectedImage);
                Assert.Equal(second.ImageId, vm.SelectedImage?.ImageId);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                try { window?.Close(); } catch { }
            }
        });

        if (failure is not null)
            throw new Xunit.Sdk.XunitException("單擊行為失敗：" + failure);
        Assert.Equal(env.ImageIds[1], selectedId);
        Assert.Equal(1, selectedCount);
        Assert.False(string.IsNullOrWhiteSpace(canvasFile));
    }

    [Fact]
    public void MultiSelect_KeepsFocusedImageOnCanvas_AndCollectsSelectedIds()
    {
        using var env = WorkspaceEnv.Create(5);
        Exception? failure = null;
        IReadOnlyList<string>? ids = null;
        string? focused = null;

        WpfTestHost.Run(() =>
        {
            Window? window = null;
            try
            {
                EnsureApplicationResources();
                var view = env.OpenView(out window);
                var vm = view.ViewModel;
                vm.LoadInitialImage();
                WaitUntilLoaded(vm);

                var list = (ListBox)view.FindName("ImageListBox")!;
                list.SelectedItems.Clear();
                list.SelectedItems.Add(vm.Images[0]);
                list.SelectedItems.Add(vm.Images[2]);
                list.SelectedItems.Add(vm.Images[4]);
                // WPF 設 SelectedItem 可能收成單選，再把其餘已選項目加回去，模擬多選後焦點在最後一張。
                var keep = new[] { vm.Images[0], vm.Images[2], vm.Images[4] };
                list.SelectedItem = vm.Images[4];
                foreach (var item in keep)
                {
                    if (!list.SelectedItems.Contains(item))
                        list.SelectedItems.Add(item);
                }
                WpfTestHost.Pump();

                ids = vm.ListSelectedImageIds.ToList();
                focused = vm.SelectedImage?.ImageId;
                Assert.Equal(3, list.SelectedItems.Count);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                try { window?.Close(); } catch { }
            }
        });

        if (failure is not null)
            throw new Xunit.Sdk.XunitException("多選同步失敗：" + failure);
        Assert.Equal(new[] { env.ImageIds[0], env.ImageIds[2], env.ImageIds[4] }, ids);
        Assert.Equal(env.ImageIds[4], focused);
    }

    [Fact]
    public void ContextMenuDialog_PrefillsListSelectedModeAndIds()
    {
        using var env = WorkspaceEnv.Create(4);
        Exception? failure = null;
        string? radioText = null;
        bool radioChecked = false;
        AutoLabelBatchMode mode = AutoLabelBatchMode.CurrentImage;
        IReadOnlyList<string>? requestIds = null;
        IReadOnlyList<string>? dialogIds = null;

        WpfTestHost.Run(() =>
        {
            Window? window = null;
            AiPreLabelDialog? dlg = null;
            try
            {
                EnsureApplicationResources();
                var view = env.OpenView(out window);
                var vm = view.ViewModel;
                vm.LoadInitialImage();
                WaitUntilLoaded(vm);

                var list = (ListBox)view.FindName("ImageListBox")!;
                list.SelectedItems.Clear();
                list.SelectedItems.Add(vm.Images[1]);
                list.SelectedItems.Add(vm.Images[3]);
                vm.SetListSelectedImages([vm.Images[1], vm.Images[3]]);

                var options = vm.BuildAiPreLabelDialogOpenOptions(fromImageListContextMenu: true);
                Assert.True(options.PreferListSelectedMode);
                dlg = new AiPreLabelDialog(vm.Images.Count, null, options.SelectedImageIds, options.PreferListSelectedMode);
                dlg.Show();
                WpfTestHost.Pump();

                var radio = (RadioButton)dlg.FindName("ModeListSelectedRadio")!;
                radioText = radio.Content?.ToString();
                radioChecked = radio.IsChecked == true;
                dialogIds = dlg.ListSelectedImageIds.ToList();
                Assert.True(dlg.TryAcceptSelection(), "對話框應接受清單已選模式。");
                mode = dlg.SelectionRequest.Mode;
                requestIds = dlg.SelectionRequest.SelectedImageIds.ToList();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                try { dlg?.Close(); } catch { }
                try { window?.Close(); } catch { }
            }
        });

        if (failure is not null)
            throw new Xunit.Sdk.XunitException("右鍵預標對話框失敗：" + failure);
        Assert.Equal("清單中已選的 2 張", radioText);
        Assert.True(radioChecked);
        Assert.Equal(new[] { env.ImageIds[1], env.ImageIds[3] }, dialogIds);
        Assert.Equal(AutoLabelBatchMode.SelectedImages, mode);
        Assert.Equal(new[] { env.ImageIds[1], env.ImageIds[3] }, requestIds);
    }

    [Fact]
    public void ToolbarEntry_StillOpensDialog_AndDefaultsToCurrentWhenOnlyOneSelected()
    {
        using var env = WorkspaceEnv.Create(4);
        Exception? failure = null;
        bool commandBound = false;
        bool currentChecked = false;
        bool listChecked = false;
        string? buttonText = null;
        string? tooltip = null;

        WpfTestHost.Run(() =>
        {
            Window? window = null;
            AiPreLabelDialog? dlg = null;
            try
            {
                EnsureApplicationResources();
                var view = env.OpenView(out window);
                var vm = view.ViewModel;
                vm.LoadInitialImage();
                WaitUntilLoaded(vm);

                var button = (Button)view.FindName("AiPreLabelIconButton")!;
                commandBound = ReferenceEquals(button.Command, vm.OpenAiPreLabelCommand);
                buttonText = ((TextBlock)view.FindName("AiPreLabelButtonText")!).Text;
                tooltip = button.ToolTip?.ToString();

                var options = vm.BuildAiPreLabelDialogOpenOptions(fromImageListContextMenu: false);
                Assert.False(options.PreferListSelectedMode);
                dlg = new AiPreLabelDialog(vm.Images.Count, null, options.SelectedImageIds, options.PreferListSelectedMode);
                dlg.Show();
                WpfTestHost.Pump();
                currentChecked = ((RadioButton)dlg.FindName("ModeCurrentRadio")!).IsChecked == true;
                listChecked = ((RadioButton)dlg.FindName("ModeListSelectedRadio")!).IsChecked == true;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                try { dlg?.Close(); } catch { }
                try { window?.Close(); } catch { }
            }
        });

        if (failure is not null)
            throw new Xunit.Sdk.XunitException("工具列入口失敗：" + failure);
        Assert.True(commandBound);
        Assert.Equal("AI 預標", buttonText);
        Assert.Contains("AI 不規則預標（支援批量選圖）", tooltip);
        Assert.True(currentChecked);
        Assert.False(listChecked);
    }

    [Fact]
    public void ToolbarEntry_WhenMoreThanOneSelected_DefaultsToListSelectedMode()
    {
        using var env = WorkspaceEnv.Create(4);
        Exception? failure = null;
        bool prefer = false;
        bool listChecked = false;

        WpfTestHost.Run(() =>
        {
            Window? window = null;
            AiPreLabelDialog? dlg = null;
            try
            {
                EnsureApplicationResources();
                var view = env.OpenView(out window);
                var vm = view.ViewModel;
                vm.LoadInitialImage();
                WaitUntilLoaded(vm);
                vm.SetListSelectedImages([vm.Images[0], vm.Images[2]]);
                var options = vm.BuildAiPreLabelDialogOpenOptions(fromImageListContextMenu: false);
                prefer = options.PreferListSelectedMode;
                dlg = new AiPreLabelDialog(vm.Images.Count, null, options.SelectedImageIds, options.PreferListSelectedMode);
                dlg.Show();
                WpfTestHost.Pump();
                listChecked = ((RadioButton)dlg.FindName("ModeListSelectedRadio")!).IsChecked == true;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                try { dlg?.Close(); } catch { }
                try { window?.Close(); } catch { }
            }
        });

        if (failure is not null)
            throw new Xunit.Sdk.XunitException("工具列多選預設模式失敗：" + failure);
        Assert.True(prefer);
        Assert.True(listChecked);
    }

    [Fact]
    public void ClearSelected_ConfirmTextCount_ClearsOnlySelected_BackupAndUndoRestore()
    {
        using var env = WorkspaceEnv.Create(3);
        Exception? failure = null;
        string? confirmTitle = null;
        string? confirmMessage = null;
        bool img0Cleared = false;
        bool img1Kept = false;
        bool img2Cleared = false;
        bool backupWritten = false;
        bool undoRestored = false;
        bool defaultCancelWired = false;

        WpfTestHost.Run(() =>
        {
            try
            {
                EnsureApplicationResources();
                // 不開工作區視窗：視窗會接上真正的確認對話框，測試無法按下按鈕。
                var vm = new SegmentationViewModel(env.Session, env.NodeId);
                vm.LoadInitialImage();
                WaitUntilLoaded(vm);

                var project = env.Session.ActiveProject!;
                var doc = env.Session.Segmentations.LoadOrCreate(project, env.NodeId);
                env.Session.Segmentations.SaveCanvas(project.RootPath, doc, env.ImageIds[0], "full", Painted(64, 48, 1));
                env.Session.Segmentations.SaveCanvas(project.RootPath, doc, env.ImageIds[1], "full", Painted(64, 48, 1));
                env.Session.Segmentations.SaveCanvas(project.RootPath, doc, env.ImageIds[2], "full", Painted(64, 48, 1));

                vm.SetListSelectedImages([vm.Images[0], vm.Images[2]]);
                vm.RequestConfirmDefaultCancel += (title, message) =>
                {
                    confirmTitle = title;
                    confirmMessage = message;
                    defaultCancelWired = true;
                    return true;
                };

                vm.ClearSelectedImagesCommand.Execute(null);
                WpfTestHost.Pump();

                img0Cleared = !env.Session.Segmentations.LoadCanvas(project.RootPath, env.NodeId, env.ImageIds[0], "full", 64, 48).HasAnyDefect();
                img1Kept = env.Session.Segmentations.LoadCanvas(project.RootPath, env.NodeId, env.ImageIds[1], "full", 64, 48).HasAnyDefect();
                img2Cleared = !env.Session.Segmentations.LoadCanvas(project.RootPath, env.NodeId, env.ImageIds[2], "full", 64, 48).HasAnyDefect();
                backupWritten = Directory.Exists(Path.Combine(project.RootPath, "backup")) &&
                                Directory.GetDirectories(Path.Combine(project.RootPath, "backup"), "labels-*").Length > 0;

                vm.UndoCommand.Execute(null);
                WpfTestHost.Pump();
                undoRestored = env.Session.Segmentations.LoadCanvas(project.RootPath, env.NodeId, env.ImageIds[0], "full", 64, 48).HasAnyDefect()
                    && env.Session.Segmentations.LoadCanvas(project.RootPath, env.NodeId, env.ImageIds[2], "full", 64, 48).HasAnyDefect()
                    && env.Session.Segmentations.LoadCanvas(project.RootPath, env.NodeId, env.ImageIds[1], "full", 64, 48).HasAnyDefect();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        if (failure is not null)
            throw new Xunit.Sdk.XunitException("清除選中圖片失敗：" + failure);
        Assert.Equal("清除選中圖片的標註", confirmTitle);
        Assert.Contains("將清除 2 張圖片的標註", confirmMessage);
        Assert.True(defaultCancelWired);
        Assert.True(img0Cleared);
        Assert.True(img1Kept);
        Assert.True(img2Cleared);
        Assert.True(backupWritten);
        Assert.True(undoRestored);
    }

    [Fact]
    public void ConfirmDialog_DefaultCancel_MakesCancelTheDefaultButton()
    {
        Exception? failure = null;
        bool cancelDefault = false;
        bool okDefault = true;

        WpfTestHost.Run(() =>
        {
            ConfirmDialog? dlg = null;
            try
            {
                EnsureApplicationResources();
                dlg = new ConfirmDialog("清除選中圖片的標註", SegmentationViewModel.BuildClearSelectedConfirmMessage(2), defaultCancel: true);
                dlg.Show();
                WpfTestHost.Pump();
                cancelDefault = dlg.CancelButtonControl.IsDefault;
                okDefault = ((Button)dlg.FindName("OkButton")!).IsDefault;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                try { dlg?.Close(); } catch { }
            }
        });

        if (failure is not null)
            throw new Xunit.Sdk.XunitException("確認框預設取消失敗：" + failure);
        Assert.True(cancelDefault);
        Assert.False(okDefault);
    }

    [Fact]
    public void AcceptDraft_RefreshesThumbnailBadgeFromUnlabeledToNg()
    {
        using var env = WorkspaceEnv.Create(2);
        Exception? failure = null;
        string? badgeBefore = null;
        string? badgeAfter = null;
        bool diskNg = false;

        WpfTestHost.Run(() =>
        {
            try
            {
                EnsureApplicationResources();
                var vm = new SegmentationViewModel(env.Session, env.NodeId);
                vm.LoadInitialImage();
                WaitUntilLoaded(vm);

                var imageId = vm.SelectedImage!.ImageId;
                badgeBefore = vm.Images.First(i => i.ImageId == imageId).AnnotationBadgeText;
                int width = vm.CurrentBitmap!.PixelWidth;
                int height = vm.CurrentBitmap.PixelHeight;
                var mask = new byte[width * height];
                for (int i = 20; i < 80; i++)
                    mask[i] = 1;

                var drafts = (Dictionary<string, SegmentationPreLabelDraft>)typeof(SegmentationViewModel)
                    .GetField("_preLabelDrafts", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(vm)!;
                drafts[imageId] = new SegmentationPreLabelDraft
                {
                    ImageId = imageId,
                    ViewId = "full",
                    Width = width,
                    Height = height,
                    Mask = mask,
                    ForegroundPixels = 60,
                    ConfidenceScore = 0.9,
                    ProviderId = AutoLabelProviderCatalog.LocalEdgeFeatureMaskId,
                    ProviderDisplayName = "自動像素標記（免訓練，CPU）",
                    Summary = "測試草稿"
                };

                vm.AcceptPreLabelDraftCommand.Execute(null);
                WpfTestHost.Pump();
                badgeAfter = vm.Images.First(i => i.ImageId == imageId).AnnotationBadgeText;
                var doc = env.Session.Segmentations.LoadOrCreate(env.Session.ActiveProject!, env.NodeId);
                diskNg = doc.Images.TryGetValue(imageId, out var record) && record.Status == SegmentationImageStatus.Ng;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        if (failure is not null)
            throw new Xunit.Sdk.XunitException("接受草稿後徽章未更新：" + failure);
        Assert.Equal("未標注", badgeBefore);
        Assert.True(diskNg);
        Assert.Equal("NG", badgeAfter);
    }

    [Fact]
    public void ImageListContextMenu_ContainsAiPreLabelAndClearSelected()
    {
        var xaml = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml")));
        Assert.Contains("Header=\"AI 預標\"", xaml);
        Assert.Contains("Header=\"清除選中圖片的標註\"", xaml);
        Assert.Contains("SelectionMode=\"Extended\"", xaml);
        Assert.Contains("Text=\"AI 預標\"", xaml);
        Assert.Contains("Command=\"{Binding OpenAiPreLabelCommand}\"", xaml);
    }

    private static MaskCanvas Painted(int w, int h, byte value)
    {
        var canvas = new MaskCanvas(w, h);
        for (int i = 10; i < 40; i++)
            canvas.Defect[i] = value;
        return canvas;
    }

    private static void WaitUntilLoaded(SegmentationViewModel vm)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            if ((vm.CurrentBitmap is { PixelWidth: > 1 } && vm.SelectedImage is not null) || DateTime.UtcNow >= deadline)
            {
                timer.Stop();
                frame.Continue = false;
            }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        if (vm.CurrentBitmap is not { PixelWidth: > 1 } || vm.SelectedImage is null)
            throw new TimeoutException("第一張圖未在時限內載入。狀態：" + vm.StatusText);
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

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException(relative);
    }

    private sealed class WorkspaceEnv : IDisposable
    {
        public string Root { get; }
        public StudioSession Session { get; }
        public string NodeId { get; }
        public IReadOnlyList<string> ImageIds { get; }

        private WorkspaceEnv(string root, StudioSession session, string nodeId, IReadOnlyList<string> imageIds)
        {
            Root = root;
            Session = session;
            NodeId = nodeId;
            ImageIds = imageIds;
        }

        public static WorkspaceEnv Create(int imageCount)
        {
            var root = Path.Combine(Path.GetTempPath(), "VzAiStudioThumbMulti_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var session = new StudioSession(Path.Combine(root, "_settings"));
            session.CreateWorkspace(Path.Combine(root, "工作區"), "縮圖多選");
            var project = session.CreateProject("多選專案");
            var sources = new List<string>();
            for (int i = 0; i < imageCount; i++)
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
            var ids = project.Catalog.Images.Select(i => i.Id).ToList();
            return new WorkspaceEnv(root, session, seg.NodeId!, ids);
        }

        public SegmentationWorkspaceView OpenView(out Window window)
        {
            var view = new SegmentationWorkspaceView(Session, NodeId);
            window = new Window
            {
                Content = view,
                Width = 1334,
                Height = 750,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 0,
                Top = 0,
                ShowInTaskbar = false
            };
            window.Show();
            window.UpdateLayout();
            return view;
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { }
        }
    }
}
