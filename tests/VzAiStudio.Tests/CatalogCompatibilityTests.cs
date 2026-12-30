using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

public sealed class CatalogCompatibilityTests
{
    [Fact]
    public void LoadPhase2Catalog_WithoutTagFields_DoesNotLoseData()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("舊清單");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("keep.png", "keep-bytes"u8.ToArray()) });
        var original = tmp.Session.ActiveProject!.Catalog.Images[0];

        var phase2Json = $$"""
            {
              "format": "vzimg",
              "formatVersion": 1,
              "images": [
                {
                  "id": "{{original.Id}}",
                  "fileName": "keep.png",
                  "relativePath": "images/keep.png",
                  "contentHash": "{{original.ContentHash}}",
                  "originalSourcePath": {{JsonEscape(original.OriginalSourcePath)}},
                  "fileSizeBytes": {{original.FileSizeBytes}},
                  "importedUtc": "{{original.ImportedUtc:O}}",
                  "isMissing": false
                }
              ]
            }
            """;
        File.WriteAllText(Path.Combine(project.RootPath, "images", "catalog.json"), phase2Json);
        File.Copy(original.OriginalSourcePath!, Path.Combine(project.RootPath, "images", "keep.png"), overwrite: true);
        File.Delete(Path.Combine(project.RootPath, StudioFormat.TagCatalogFileName));

        tmp.Session.CloseCurrentProject();
        var reopened = tmp.Session.OpenProject(project.RootPath);
        Assert.Single(reopened.Catalog.Images);
        var image = reopened.Catalog.Images[0];
        Assert.Equal(original.Id, image.Id);
        Assert.Equal("keep.png", image.FileName);
        Assert.Equal(original.ContentHash, image.ContentHash);
        Assert.Equal(1, image.DisplayIndex);
        Assert.Empty(image.TagIds);
        Assert.Equal(JudgmentStatus.Unknown, image.JudgmentStatus);
        Assert.Equal("", image.Notes);
        Assert.Empty(reopened.Tags.Tags);
        Assert.True(File.Exists(Path.Combine(project.RootPath, "images", "keep.png")));
    }

    [Fact]
    public void ImageDimensionReader_ReadsMinimalPngHeader()
    {
        var png = MinimalPng(12, 7);
        using var stream = new MemoryStream(png);
        Assert.True(VzAiStudio.Core.Imaging.ImageDimensionReader.TryRead(stream, out int width, out int height));
        Assert.Equal(12, width);
        Assert.Equal(7, height);
    }

    private static string JsonEscape(string? value) =>
        value is null ? "null" : "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    internal static byte[] MinimalPng(int width, int height)
    {
        // 只寫簽章與 IHDR，足夠讓檔頭讀取器取得寬高。
        var bytes = new byte[24];
        bytes[0] = 0x89; bytes[1] = 0x50; bytes[2] = 0x4E; bytes[3] = 0x47;
        bytes[4] = 0x0D; bytes[5] = 0x0A; bytes[6] = 0x1A; bytes[7] = 0x0A;
        bytes[11] = 13;
        bytes[12] = (byte)'I'; bytes[13] = (byte)'H'; bytes[14] = (byte)'D'; bytes[15] = (byte)'R';
        bytes[16] = (byte)(width >> 24); bytes[17] = (byte)(width >> 16); bytes[18] = (byte)(width >> 8); bytes[19] = (byte)width;
        bytes[20] = (byte)(height >> 24); bytes[21] = (byte)(height >> 16); bytes[22] = (byte)(height >> 8); bytes[23] = (byte)height;
        return bytes;
    }
}
