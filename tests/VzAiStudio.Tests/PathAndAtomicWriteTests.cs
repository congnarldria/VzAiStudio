using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.IO;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

public sealed class PathAndAtomicWriteTests
{
    [Fact]
    public void ResolveInside_RejectsParentTraversal()
    {
        using var tmp = new TempWorkspace();
        var ex = Assert.Throws<StudioException>(() =>
            PathGuard.ResolveInside(tmp.Root, "../secret.txt", "測試路徑"));
        Assert.Contains("路徑穿越", ex.Message);
    }

    [Fact]
    public void ResolveInside_RejectsAbsolutePath()
    {
        using var tmp = new TempWorkspace();
        var absolute = Path.Combine(tmp.Root, "a.png");
        var ex = Assert.Throws<StudioException>(() =>
            PathGuard.ResolveInside(tmp.Root, absolute, "測試路徑"));
        Assert.Contains("絕對路徑", ex.Message);
    }

    [Fact]
    public void NameRules_RejectInvalidCharacters()
    {
        var ex = Assert.Throws<StudioException>(() => NameRules.ValidateDisplayName("專案<>名稱", "專案"));
        Assert.Contains("非法字元", ex.Message);
    }

    [Fact]
    public void NameRules_RejectReservedWindowsName()
    {
        var ex = Assert.Throws<StudioException>(() => NameRules.ValidateDisplayName("CON", "專案"));
        Assert.Contains("保留名稱", ex.Message);
    }

    [Fact]
    public void AtomicWrite_ReplacesExistingFileAndLeavesNoTemp()
    {
        using var tmp = new TempWorkspace();
        var path = Path.Combine(tmp.Root, "atomic.json");
        AtomicFileWriter.WriteAllText(path, "第一版");
        AtomicFileWriter.WriteAllText(path, "第二版");

        Assert.Equal("第二版", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(tmp.Root, "*.tmp"));
        Assert.DoesNotContain(Directory.GetFiles(tmp.Root), f => Path.GetFileName(f).StartsWith(".atomic.json.", StringComparison.Ordinal));
    }

    [Fact]
    public void JsonFileStore_CorruptJson_ThrowsTraditionalChineseError()
    {
        using var tmp = new TempWorkspace();
        var path = Path.Combine(tmp.Root, "broken.json");
        File.WriteAllText(path, "{ this is not json");

        var ex = Assert.Throws<StudioException>(() => JsonFileStore.Read<Dictionary<string, string>>(path, "測試描述檔"));
        Assert.Contains("損毀", ex.Message);
    }

    [Fact]
    public void JsonFileStore_MissingFile_ThrowsTraditionalChineseError()
    {
        using var tmp = new TempWorkspace();
        var path = Path.Combine(tmp.Root, "missing.json");
        var ex = Assert.Throws<StudioException>(() => JsonFileStore.Read<Dictionary<string, string>>(path, "測試描述檔"));
        Assert.Contains("找不到", ex.Message);
    }
}
