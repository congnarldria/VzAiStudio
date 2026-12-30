using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using VzAiStudio.App.Views;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Imaging.Sources;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

public sealed class ImageSourceMemoryTrainTests
{
    [Fact]
    public void AddressParser_LocalUncHttpsAndMountedDrive()
    {
        Assert.True(ImageAddressParser.TryParse(@"C:\data\part.png", out var local, out _));
        Assert.Equal(ImageAddressKind.LocalPath, local.Kind);

        Assert.True(ImageAddressParser.TryParse(@"\\fileserver\share\lot\a.png", out var unc, out _));
        Assert.Equal(ImageAddressKind.Unc, unc.Kind);
        Assert.Equal("a.png", unc.FileName);

        Assert.True(ImageAddressParser.TryParse("https://cdn.example/img/part.png?X-Amz-Signature=abc", out var https, out _));
        Assert.Equal(ImageAddressKind.Https, https.Kind);
        Assert.Equal("part.png", https.FileName);

        Assert.False(ImageAddressParser.TryParse(@"\\bad", out _, out var err));
        Assert.Contains("UNC", err);
    }

    [Fact]
    public void FileImageSource_ReadsLocalBmpLease()
    {
        using var tmp = new TempWorkspace();
        var path = Path.Combine(tmp.Root, "gray.bmp");
        File.WriteAllBytes(path, MakeBmp(8, 6, gray: true));
        var source = new FileImageSource(path);
        using var lease = source.OpenPixels();
        Assert.True(lease.IsAlive);
        Assert.Equal(8, lease.Width);
        Assert.Equal(6, lease.Height);
        Assert.Equal(1, lease.Channels);
        Assert.NotEqual(IntPtr.Zero, lease.Pointer);
    }

    [Fact]
    public void HttpImageSource_200_403_Timeout()
    {
        using var tmp = new TempWorkspace();
        var cache = new CloudImageDiskCache(Path.Combine(tmp.Root, "cache"));
        var bmp = MakeBmp(4, 4, gray: false);

        using var ok = FakeHttp.Start(ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.OutputStream.Write(bmp);
        });
        var factory = new ImageSourceFactory(cache, new HttpImageDownloader(timeout: TimeSpan.FromSeconds(5), retryCount: 1));
        using (var lease = factory.Create(ok.Url + "/part.bmp").OpenPixels())
        {
            Assert.Equal(4, lease.Width);
            Assert.Equal(3, lease.Channels);
        }

        Assert.True(cache.TryGet(ok.Url + "/part.bmp", out var cached));
        Assert.True(File.Exists(cached));
        Assert.True(File.Exists(Path.Combine(cache.RootDirectory, CloudImageDiskCache.MarkerFileName)));

        using var forbidden = FakeHttp.Start(ctx => { ctx.Response.StatusCode = 403; });
        var expired = Assert.Throws<ImageSourceException>(() =>
            factory.Create(forbidden.Url + "/expired.bmp").OpenPixels());
        Assert.True(expired.IsExpiredUrl);
        Assert.StartsWith("⚠", expired.Message);
        Assert.Contains("預先簽名", expired.Message);

        using var slow = FakeHttp.Start(ctx => Thread.Sleep(4000));
        var timeoutFactory = new ImageSourceFactory(cache, new HttpImageDownloader(timeout: TimeSpan.FromMilliseconds(400), retryCount: 1));
        var timeout = Assert.Throws<ImageSourceException>(() =>
            timeoutFactory.Create(slow.Url + "/slow.bmp").OpenPixels());
        Assert.StartsWith("⚠", timeout.Message);
    }

    [Fact]
    public void Import_StoresAddressWithoutCopying()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("位址專案");
        var source = tmp.WriteDummyImage("keep.png", "keep-bytes"u8.ToArray());
        var result = tmp.Session.ImportImages([source]);
        Assert.Equal(1, result.ImportedCount);
        Assert.Equal(source, project.Catalog.Images[0].SourceAddress);
        Assert.False(File.Exists(Path.Combine(project.RootPath, "images", "keep.png")));
        Assert.Equal(source, ProjectService.ResolveImagePath(project.RootPath, project.Catalog.Images[0]));
    }

    [Fact]
    public void ChannelConvert_GrayToColorAndColorToGray_DoesNotMutateSource()
    {
        var gray = new byte[] { 10, 20, 30, 40 };
        var color = ChannelLayoutConverter.ConvertForModel(gray, 2, 2, 2, 1, 3);
        Assert.Equal(3, color.Channels);
        Assert.Equal(new byte[] { 10, 10, 10, 20, 20, 20, 30, 30, 30, 40, 40, 40 }, color.Data);
        Assert.Equal(new byte[] { 10, 20, 30, 40 }, gray);

        var rgb = new byte[] { 255, 0, 0, 0, 255, 0, 0, 0, 255, 255, 255, 255 };
        var mixed = ChannelLayoutConverter.ConvertForModel(rgb, 2, 2, 6, 3, 1);
        Assert.Equal(1, mixed.Channels);
        Assert.Equal(4, mixed.Data.Length);
        Assert.Equal(rgb, new byte[] { 255, 0, 0, 0, 255, 0, 0, 0, 255, 255, 255, 255 });
    }

    [Fact]
    public void GrayColorGuard_DefaultCancel_AndConfirmDialog()
    {
        Assert.True(GrayColorTrainGuard.DefaultIsCancel);
        Assert.True(GrayColorTrainGuard.NeedsConfirm(true, [1, 3, 3]));
        Assert.Equal(
            "⚠ 將丟棄 2 張彩圖的顏色資訊（例如紅鏽），不建議；建議同一料號用同一格式取像，或改訓練彩色模型。是否仍要繼續？",
            GrayColorTrainGuard.BuildMessage(2));

        Exception? failure = null;
        bool? isDefault = null;
        var thread = new Thread(() =>
        {
            try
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
                var dlg = new ConfirmDialog(GrayColorTrainGuard.DialogTitle, GrayColorTrainGuard.BuildMessage(2), null, defaultCancel: true);
                isDefault = dlg.CancelButtonControl.IsDefault && dlg.DefaultCancel;
                dlg.Close();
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
        Assert.Null(failure);
        Assert.True(isDefault);
    }

    [Fact]
    public void GpuPlanner_DefaultOff_AndFallbackWhenVramLow()
    {
        var off = GpuUint8DatasetPlanner.Evaluate(false, true, 100, 1_000_000_000);
        Assert.False(off.PlaceOnGpu);
        var low = GpuUint8DatasetPlanner.Evaluate(true, true, 800L * 1024 * 1024, 900L * 1024 * 1024);
        Assert.False(low.PlaceOnGpu);
        Assert.True(low.Warned);
        Assert.StartsWith("⚠", low.Message);
    }

    [Fact]
    public void NativeCloneFromBlob_Cpu_MatchesPackedPixels()
    {
        NativeSegmentationBridge.PreferredNativeDirectory = AppContext.BaseDirectory;
        var native = new NativeSegmentationBridge();
        var ready = native.EnsureReadyForCompute();
        if (!ready.Success)
            return;

        var src = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
        var handle = GCHandle.Alloc(src, GCHandleType.Pinned);
        try
        {
            var output = new byte[12];
            int rc = native.CloneFromBlob(handle.AddrOfPinnedObject(), 2, 2, 6, 3, output);
            Assert.Equal(0, rc);
            Assert.Equal(src, output);
        }
        finally
        {
            handle.Free();
        }
    }

    [Fact]
    public void CpuShortTrain_UsesMemoryBuffers_NoTempTrainFiles()
    {
        NativeSegmentationBridge.PreferredNativeDirectory = AppContext.BaseDirectory;
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("記憶體訓練");
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var nodeId = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;

        const int w = 16, h = 16;
        var samples = new List<SegmentationTrainSample>();
        for (int i = 0; i < 12; i++)
        {
            var img = new byte[w * h * 3];
            var label = new ushort[w * h];
            for (int p = 0; p < img.Length; p++)
                img[p] = (byte)(40 + (i * 7 + p) % 80);
            if (i % 2 == 0)
            {
                for (int y = 4; y < 10; y++)
                for (int x = 4; x < 10; x++)
                    label[y * w + x] = 1;
            }

            samples.Add(new SegmentationTrainSample
            {
                ImageId = "s" + i,
                Width = w,
                Height = h,
                Channels = 3,
                Image = img,
                Label = label,
                Focus = new byte[w * h],
                Ignore = new byte[w * h]
            });
        }

        var tempRoot = Path.Combine(project.RootPath, "temp");
        Directory.CreateDirectory(tempRoot);
        var swOld = Stopwatch.StartNew();
        var work = Path.Combine(tempRoot, "bench-old");
        Directory.CreateDirectory(work);
        foreach (var s in samples)
            File.WriteAllBytes(Path.Combine(work, s.ImageId + ".rgb"), s.Image);
        foreach (var s in samples)
            _ = File.ReadAllBytes(Path.Combine(work, s.ImageId + ".rgb"));
        swOld.Stop();

        var swNew = Stopwatch.StartNew();
        using (var pack = TrainBufferPack.PinSegmentation(samples))
        {
            Assert.Contains("imagePtr", pack.Json);
            Assert.DoesNotContain("imagePath", pack.Json);
        }
        swNew.Stop();

        var logPath = Path.Combine(tmp.Root, "epoch-read-measure.txt");
        File.WriteAllText(logPath,
            $"舊路徑寫檔再讀回：{swOld.Elapsed.TotalMilliseconds:0.###} ms{Environment.NewLine}" +
            $"新路徑釘選緩衝：{swNew.Elapsed.TotalMilliseconds:0.###} ms{Environment.NewLine}");

        var cfg = new SegmentationTrainConfig
        {
            Architecture = SegmentationArchitecture.SmallDefect,
            ChannelMode = ChannelMode.Color,
            Epochs = 1,
            BatchSize = 2,
            Seed = 7,
            PrecisionMode = PrecisionLevelMode.Manual,
            CustomInputWidth = w,
            CustomInputHeight = h,
            DeviceMode = ComputeDeviceMode.Cpu,
            PreferCuda = false,
            CpuThreads = 2
        };
        var train = new SegmentationTrainingService().Train(project, nodeId, cfg, samples);
        Assert.True(train.Success, train.Message);

        var leftover = Directory.Exists(tempRoot)
            ? Directory.GetFiles(tempRoot, "*.rgb", SearchOption.AllDirectories)
                .Where(f => f.Contains("train-", StringComparison.OrdinalIgnoreCase))
                .ToArray()
            : [];
        Assert.Empty(leftover);
        Assert.True(File.Exists(logPath));
    }

    private static byte[] MakeBmp(int width, int height, bool gray)
    {
        int bpp = gray ? 8 : 24;
        int stride = ((width * bpp + 31) / 32) * 4;
        int palette = gray ? 256 * 4 : 0;
        int offset = 54 + palette;
        int size = offset + stride * height;
        var bmp = new byte[size];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.GetBytes(size).CopyTo(bmp, 2);
        BitConverter.GetBytes(offset).CopyTo(bmp, 10);
        BitConverter.GetBytes(40).CopyTo(bmp, 14);
        BitConverter.GetBytes(width).CopyTo(bmp, 18);
        BitConverter.GetBytes(height).CopyTo(bmp, 22);
        BitConverter.GetBytes((short)1).CopyTo(bmp, 26);
        BitConverter.GetBytes((short)bpp).CopyTo(bmp, 28);
        if (gray)
        {
            for (int i = 0; i < 256; i++)
            {
                int p = 54 + i * 4;
                bmp[p] = bmp[p + 1] = bmp[p + 2] = (byte)i;
            }
        }

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int di = offset + y * stride + x * (gray ? 1 : 3);
                if (gray)
                    bmp[di] = (byte)(x * 20 + y);
                else
                {
                    bmp[di] = (byte)(x * 10);
                    bmp[di + 1] = (byte)(y * 10);
                    bmp[di + 2] = 80;
                }
            }
        }

        return bmp;
    }

    private sealed class FakeHttp : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly Thread _thread;
        public string Url { get; }

        private FakeHttp(HttpListener listener, Thread thread, string url)
        {
            _listener = listener;
            _thread = thread;
            Url = url;
        }

        public static FakeHttp Start(Action<HttpListenerContext> handler)
        {
            var port = GetFreePort();
            var prefix = $"http://127.0.0.1:{port}/";
            var listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            listener.Start();
            var thread = new Thread(() =>
            {
                try
                {
                    while (listener.IsListening)
                    {
                        var ctx = listener.GetContext();
                        try { handler(ctx); }
                        finally
                        {
                            try { ctx.Response.OutputStream.Close(); } catch { }
                        }
                    }
                }
                catch (HttpListenerException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            })
            { IsBackground = true };
            thread.Start();
            return new FakeHttp(listener, thread, prefix.TrimEnd('/'));
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            _thread.Join(1000);
        }

        private static int GetFreePort()
        {
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }
}
