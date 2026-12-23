using System.IO;
using System.Windows.Media.Imaging;
using VzAiStudio.Core.Abstractions;

namespace VzAiStudio.App.Services;

/// <summary>
/// 以 WPF 解碼影像並寫入專案 thumbnail.png。Core 只依賴此介面，本身不解碼。
/// </summary>
public sealed class WpfProjectThumbnailWriter : IProjectThumbnailWriter
{
    public Task WriteThumbnailAsync(string sourceImagePath, string destinationPngPath, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(sourceImagePath))
                throw new FileNotFoundException("找不到縮圖來源影像。", sourceImagePath);

            using var stream = new FileStream(sourceImagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.DecodePixelWidth = 256;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();

            var directory = Path.GetDirectoryName(destinationPngPath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));

            var tempPath = destinationPngPath + ".tmp";
            using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                encoder.Save(output);
            }

            if (File.Exists(destinationPngPath))
                File.Replace(tempPath, destinationPngPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else
                File.Move(tempPath, destinationPngPath);
        }, cancellationToken);
    }
}
