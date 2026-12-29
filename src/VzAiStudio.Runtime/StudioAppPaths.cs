using System;
using System.IO;

namespace VzAiStudio.Runtime
{
    /// <summary>
    /// 使用者資料根目錄。預設是 %LOCALAPPDATA%\VzAiStudio。
    /// 測試可用環境變數 VZ_STUDIO_HOME 覆寫成獨立暫存目錄，避免碰到真實使用者資料。
    /// </summary>
    public static class StudioAppPaths
    {
        public const string HomeEnvVarName = "VZ_STUDIO_HOME";
        public const string FolderName = "VzAiStudio";

        /// <summary>真實使用者預設根目錄，不受 VZ_STUDIO_HOME 影響。用來證明測試沒有改寫這條路徑。</summary>
        public static string DefaultUserHome()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local ?? "", FolderName);
        }

        /// <summary>目前行程使用的資料根目錄。有 VZ_STUDIO_HOME 時用覆寫值。</summary>
        public static string UserHome()
        {
            string? env = Environment.GetEnvironmentVariable(HomeEnvVarName);
            if (!string.IsNullOrWhiteSpace(env))
                return Path.GetFullPath(env.Trim());
            return DefaultUserHome();
        }

        public static string ModelsRoot() => Path.Combine(UserHome(), "models");

        public static string LogsDirectory() => Path.Combine(UserHome(), "logs");

        public static string SamCudaRuntimeDirectory() => Path.Combine(UserHome(), "runtime", "sam-cuda");

        public static string Combine(params string[] parts)
        {
            string path = UserHome();
            if (parts == null)
                return path;
            for (int i = 0; i < parts.Length; i++)
            {
                if (!string.IsNullOrEmpty(parts[i]))
                    path = Path.Combine(path, parts[i]);
            }
            return path;
        }

        /// <summary>路徑是否落在真實的 %LOCALAPPDATA%\VzAiStudio 底下（含自身）。</summary>
        public static bool IsDefaultUserHomePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            try
            {
                string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string home = Path.GetFullPath(DefaultUserHome()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(full, home, StringComparison.OrdinalIgnoreCase))
                    return true;
                string prefix = home + Path.DirectorySeparatorChar;
                return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>路徑是否在系統暫存目錄內。</summary>
        public static bool IsUnderTemp(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            try
            {
                string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(full, temp, StringComparison.OrdinalIgnoreCase))
                    return true;
                return full.StartsWith(temp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 遞迴刪除前的防護。真實使用者資料根目錄與其 models 絕不可刪。
        /// 測試暫存目錄可以刪。專案目錄內的 models 仍允許（版本回退需要）。
        /// </summary>
        public static bool CanRecursivelyDelete(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            if (IsDefaultUserHomePath(path))
                return false;
            try
            {
                string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string models = Path.GetFullPath(Path.Combine(DefaultUserHome(), "models"))
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(full, models, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (full.StartsWith(models + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            catch
            {
                return false;
            }
            return true;
        }

        /// <summary>只在通過防護時遞迴刪除。拒絕刪除時回傳 false，不擲例外。</summary>
        public static bool TryDeleteDirectory(string? path, bool recursive)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                return false;
            if (recursive && !CanRecursivelyDelete(path))
                return false;
            try
            {
                Directory.Delete(path, recursive);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
