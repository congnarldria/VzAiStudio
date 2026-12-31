using System.IO;
using System.Threading;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Tooling;

namespace VzAiStudio.Tests;

/// <summary>背景執行緒載入的 BMP 必須能在另一條執行緒轉成 RGB，綜合判定才不會因執行緒擁有權失敗。</summary>
public sealed class ImageLoaderCrossThreadTests
{
    [Fact]
    public void LoadFullImage_BackgroundLoad_CanConvertOnAnotherThread()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vz-img-xthread-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "synthetic_ok.bmp");
        try
        {
            VisionBmpCodec.Write(path, RgbImageBuffer.CreateSolid(32, 24, 240, 240, 240));

            BitmapSource? loaded = null;
            Exception? loadError = null;
            var loaderThread = new Thread(() =>
            {
                try { loaded = new ImageLoaderService().LoadFullImage(path); }
                catch (Exception ex) { loadError = ex; }
            });
            loaderThread.IsBackground = true;
            loaderThread.SetApartmentState(ApartmentState.STA);
            loaderThread.Start();
            if (!loaderThread.Join(TimeSpan.FromSeconds(60)))
                throw new TimeoutException("影像跨執行緒測試逾時：STA 載入執行緒 60 秒內未完成。");
            Assert.Null(loadError);
            Assert.NotNull(loaded);
            Assert.True(loaded!.IsFrozen);

            Exception? convertError = null;
            int width = 0, height = 0;
            var convertThread = new Thread(() =>
            {
                try
                {
                    var rgb = RgbImageBufferConverter.FromBitmap(loaded);
                    width = rgb.Width;
                    height = rgb.Height;
                }
                catch (Exception ex) { convertError = ex; }
            });
            convertThread.IsBackground = true;
            convertThread.SetApartmentState(ApartmentState.STA);
            convertThread.Start();
            if (!convertThread.Join(TimeSpan.FromSeconds(60)))
                throw new TimeoutException("影像跨執行緒測試逾時：STA 轉換執行緒 60 秒內未完成。");

            Assert.Null(convertError);
            Assert.Equal(32, width);
            Assert.Equal(24, height);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* 暫存清不掉不影響結論 */ }
        }
    }
}
