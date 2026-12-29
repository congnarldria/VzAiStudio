using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VzAiStudio.App.Views;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Templates;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>WPF 自動化：模板清單、套用後流程、存成模板，並輸出截圖。</summary>
public sealed class FlowTemplateUiTests
{
    [Fact]
    public void TemplateWorkspace_ListApplyAndSave_CanRender()
    {
        var root = Path.Combine(Path.GetTempPath(), "VzTplUi", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Exception? failure = null;
        var shots = new List<string>();

        var thread = new Thread(() =>
        {
            try
            {
                EnsureApplicationResources();
                var session = new StudioSession(Path.Combine(root, "_settings"));
                session.CreateWorkspace(Path.Combine(root, "ws"), "模板畫面");
                var project = session.CreateProject("畫面工程");

                var view = new TemplateWorkspaceView(session, () => { });
                view.Width = 1280;
                view.Height = 760;
                MeasureAndLayout(view, 1280, 760);
                Assert.True(view.ItemsList.Items.Count >= 6);
                shots.Add(SaveShot(view, "template_list.png"));

                var apply = session.FlowTemplates.Apply(project, BuiltInFlowTemplates.TwoStageColorRust(), backupExisting: false);
                Assert.True(apply.Success, apply.Message);
                project.Flow = session.Flows.LoadOrCreate(project.RootPath);
                Assert.Contains(project.Flow.Nodes, n => n.DisplayName == "紅鏽分割");

                var canvasHost = new System.Windows.Controls.Border
                {
                    Width = 1680,
                    Height = 320,
                    Background = Brushes.Black,
                    Child = new VzAiStudio.App.Controls.FlowCanvasControl()
                };
                var canvas = (VzAiStudio.App.Controls.FlowCanvasControl)canvasHost.Child;
                canvas.Bind(new VzAiStudio.Core.Flow.FlowEditorState(project.Flow), "套用後的流程");
                MeasureAndLayout(canvasHost, 1680, 320);
                shots.Add(SaveShot(canvasHost, "template_applied_flow.png"));

                var captured = session.FlowTemplates.Capture(project, "畫面存成模板", "自動化截圖用");
                var saved = session.Templates.SaveCustom(captured);
                view.ReloadList();
                view.SelectTemplate(saved.Id);
                MeasureAndLayout(view, 1280, 760);
                Assert.Contains(session.Templates.List(), i => i.Id == saved.Id);
                shots.Add(SaveShot(view, "template_saved.png"));
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        try { Directory.Delete(root, true); } catch { /* 暫存清不掉不影響判定 */ }
        if (failure is not null)
            throw new Xunit.Sdk.XunitException("模板畫面 STA 測試失敗：" + failure);
        Assert.Equal(3, shots.Count);
        foreach (var shot in shots)
            Assert.True(File.Exists(shot) && new FileInfo(shot).Length > 0, "缺少截圖：" + shot);
    }

    private static string SaveShot(FrameworkElement element, string fileName)
    {
        var dir = ArtifactDir();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, fileName);
        int w = Math.Max(1, (int)Math.Ceiling(element.ActualWidth > 0 ? element.ActualWidth : element.Width));
        int h = Math.Max(1, (int)Math.Ceiling(element.ActualHeight > 0 ? element.ActualHeight : element.Height));
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        encoder.Save(fs);
        return path;
    }

    private static string ArtifactDir()
    {
        var preferred = @"C:\opt\cursor\artifacts";
        try
        {
            Directory.CreateDirectory(preferred);
            return preferred;
        }
        catch
        {
            var fallback = Path.Combine(Path.GetTempPath(), "VzTplUiShots");
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    private static void MeasureAndLayout(FrameworkElement element, double width, double height)
    {
        element.ApplyTemplate();
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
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
