using VzAiStudio.Core.Abstractions;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

public sealed class ImageImportAndCleanupTests
{
    [Fact]
    public void Import_CopiesIntoImagesAndRecordsMetadata()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("匯入專案");
        var source = tmp.WriteDummyImage("part.png", "part-bytes"u8.ToArray());

        var result = tmp.Session.ImportImages(new[] { source });
        Assert.Equal(1, result.ImportedCount);
        Assert.False(File.Exists(Path.Combine(project.RootPath, "images", "part.png")));
        Assert.Equal(source, tmp.Session.ActiveProject!.Catalog.Images[0].SourceAddress);
        Assert.Equal(source, tmp.Session.ActiveProject!.Catalog.Images[0].OriginalSourcePath);
        Assert.False(string.IsNullOrWhiteSpace(tmp.Session.ActiveProject.Catalog.Images[0].ContentHash));
    }

    [Fact]
    public void Import_SkipsSameSourceAndSameContent()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("去重專案");
        var source = tmp.WriteDummyImage("dup.png", "same"u8.ToArray());
        tmp.Session.ImportImages(new[] { source });

        var again = tmp.Session.ImportImages(new[] { source });
        Assert.Equal(0, again.ImportedCount);
        Assert.Equal(1, again.SkippedDuplicateCount);

        var copy = tmp.WriteDummyImage("dup-copy.png", "same"u8.ToArray());
        var contentDup = tmp.Session.ImportImages(new[] { copy });
        Assert.Equal(1, contentDup.SkippedDuplicateCount);
        Assert.Single(tmp.Session.ActiveProject!.Catalog.Images);
    }

    [Fact]
    public void Import_NameConflict_RenameSkipReplaceFail()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("衝突專案");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("same.png", "first"u8.ToArray()) });

        var renameSource = Path.Combine(tmp.Root, "_sources", "rename", "same.png");
        Directory.CreateDirectory(Path.GetDirectoryName(renameSource)!);
        File.WriteAllBytes(renameSource, "second"u8.ToArray());
        var renamed = tmp.Session.ImportImages(new[] { renameSource }, ImportConflictPolicy.Rename);
        Assert.Equal(1, renamed.RenamedCount);
        Assert.Contains(tmp.Session.ActiveProject!.Catalog.Images, i => i.FileName == "same_2.png");

        var skipSource = Path.Combine(tmp.Root, "_sources", "skip", "same.png");
        Directory.CreateDirectory(Path.GetDirectoryName(skipSource)!);
        File.WriteAllBytes(skipSource, "third"u8.ToArray());
        var skipped = tmp.Session.ImportImages(new[] { skipSource }, ImportConflictPolicy.Skip);
        Assert.Equal(1, skipped.SkippedConflictCount);

        var failSource = Path.Combine(tmp.Root, "_sources", "fail", "same.png");
        Directory.CreateDirectory(Path.GetDirectoryName(failSource)!);
        File.WriteAllBytes(failSource, "fourth"u8.ToArray());
        var fail = Assert.Throws<StudioException>(() => tmp.Session.ImportImages(new[] { failSource }, ImportConflictPolicy.Fail));
        Assert.Contains("同名", fail.Message);

        var replaceSource = Path.Combine(tmp.Root, "_sources", "replace", "same.png");
        Directory.CreateDirectory(Path.GetDirectoryName(replaceSource)!);
        File.WriteAllBytes(replaceSource, "fifth"u8.ToArray());
        var replaced = tmp.Session.ImportImages(new[] { replaceSource }, ImportConflictPolicy.Replace);
        Assert.Equal(1, replaced.ReplacedCount);
        Assert.Equal(replaceSource, tmp.Session.ActiveProject.Catalog.Images.Single(i => i.FileName == "same.png").SourceAddress);
        Assert.Equal("fifth", File.ReadAllText(replaceSource));
    }

    [Fact]
    public void Import_MissingSource_ReportsWithoutThrowingWholeBatch()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("缺來源");
        var missing = Path.Combine(tmp.Root, "no-such.png");
        var ok = tmp.WriteDummyImage("ok.png", "ok"u8.ToArray());

        var result = tmp.Session.ImportImages(new[] { missing, ok });
        Assert.Equal(1, result.MissingSourceCount);
        Assert.Equal(1, result.ImportedCount);
    }

    [Fact]
    public void Import_UnsupportedFile_IsSkipped()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("不支援");
        var txt = Path.Combine(tmp.Root, "note.txt");
        File.WriteAllText(txt, "hello");
        var result = tmp.Session.ImportImages(new[] { txt });
        Assert.Equal(1, result.SkippedUnsupportedCount);
        Assert.Empty(tmp.Session.ActiveProject!.Catalog.Images);
    }

    [Fact]
    public void ImportFolder_ImportsSupportedImagesOnly()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("資料夾匯入");
        var folder = Path.Combine(tmp.Root, "batch");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "a.png"), "a"u8.ToArray());
        File.WriteAllBytes(Path.Combine(folder, "b.jpg"), "b"u8.ToArray());
        File.WriteAllText(Path.Combine(folder, "readme.txt"), "x");

        var result = tmp.Session.ImportFolder(folder);
        Assert.Equal(2, result.ImportedCount);
        Assert.Equal(2, tmp.Session.ActiveProject!.Catalog.Images.Count);
    }

    [Fact]
    public void Cleanup_DeletesOnlyCacheAndTemp()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("清理專案");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("keep.png", "keep-image"u8.ToArray()) });
        tmp.Session.SaveActiveProjectVersion("保留版本");

        var label = Path.Combine(project.RootPath, StudioFormat.LabelsFolderName, "keep.json");
        File.WriteAllText(label, "{\"ok\":true}");

        var cacheFile = Path.Combine(project.RootPath, StudioFormat.CacheFolderName, "thumb.bin");
        var tempFile = Path.Combine(project.RootPath, StudioFormat.TempFolderName, "scratch.tmp");
        File.WriteAllBytes(cacheFile, new byte[128]);
        File.WriteAllBytes(tempFile, new byte[64]);

        var imagePath = tmp.Session.ActiveProject!.Catalog.Images[0].SourceAddress!;
        var versionDir = Directory.GetDirectories(Path.Combine(project.RootPath, "versions"))
            .First(d => !Path.GetFileName(d).Equals("blobs", StringComparison.OrdinalIgnoreCase));

        var result = tmp.Session.CleanupActiveProject();
        Assert.Equal(2, result.DeletedFileCount);
        Assert.Equal(192, result.FreedBytes);
        Assert.False(File.Exists(cacheFile));
        Assert.False(File.Exists(tempFile));
        Assert.True(File.Exists(imagePath));
        Assert.True(File.Exists(label));
        Assert.True(Directory.Exists(versionDir));
        Assert.True(File.Exists(Path.Combine(project.RootPath, StudioFormat.ProjectDescriptorFileName)));
        Assert.True(Directory.Exists(Path.Combine(project.RootPath, StudioFormat.ImagesFolderName)));
        Assert.True(Directory.Exists(Path.Combine(project.RootPath, StudioFormat.LabelsFolderName)));
        Assert.True(Directory.Exists(Path.Combine(project.RootPath, StudioFormat.VersionsFolderName)));
    }

    [Fact]
    public async Task Thumbnail_UsesWriterInterface()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("縮圖專案");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("thumb.png", "thumb"u8.ToArray()) });

        var writer = new FakeThumbnailWriter();
        var path = await tmp.Session.UpdateActiveProjectThumbnailAsync(writer);
        Assert.NotNull(path);
        Assert.True(File.Exists(path));
        Assert.Equal("THUMB", File.ReadAllText(path!));
    }

    private sealed class FakeThumbnailWriter : IProjectThumbnailWriter
    {
        public Task WriteThumbnailAsync(string sourceImagePath, string destinationPngPath, CancellationToken cancellationToken = default)
        {
            File.WriteAllText(destinationPngPath, "THUMB");
            return Task.CompletedTask;
        }
    }
}
