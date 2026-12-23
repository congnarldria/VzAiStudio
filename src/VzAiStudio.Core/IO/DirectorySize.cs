namespace VzAiStudio.Core.IO;

/// <summary>
/// 計算目錄體積。略過無法讀取的項目，避免單一權限錯誤中斷統計。
/// </summary>
public static class DirectorySize
{
    public static long ComputeBytes(string directory)
    {
        if (!Directory.Exists(directory))
            return 0;

        long total = 0;
        foreach (var file in EnumerateFilesSafe(directory))
        {
            try
            {
                total += new FileInfo(file).Length;
            }
            catch
            {
                // 略過暫時無法讀取的檔案。
            }
        }

        return total;
    }

    public static IEnumerable<string> EnumerateFilesSafe(string directory)
    {
        if (!Directory.Exists(directory))
            yield break;

        var pending = new Stack<string>();
        pending.Push(directory);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            string[] files;
            try
            {
                files = Directory.GetFiles(current);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
                yield return file;

            string[] children;
            try
            {
                children = Directory.GetDirectories(current);
            }
            catch
            {
                continue;
            }

            foreach (var child in children)
                pending.Push(child);
        }
    }
}
