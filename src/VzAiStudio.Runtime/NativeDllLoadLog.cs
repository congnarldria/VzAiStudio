using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VzAiStudio.Runtime
{
    /// <summary>啟動或載入原生庫後，把實際載入的 DLL 路徑、大小與版本寫入 studio.log。</summary>
    public static class NativeDllLoadLog
    {
        private static readonly object Gate = new object();
        private static bool _wroteStartup;

        public static void WriteLoadedNativeModules()
        {
            lock (Gate)
            {
                if (_wroteStartup)
                    return;
                _wroteStartup = true;
            }

            try
            {
                WriteOne("VzAiStudio.Native.dll");
                WriteOne("onnxruntime.dll");
                WriteOne("torch_cpu.dll");
                WriteOne("c10.dll");
                WriteOne("cudart64_12.dll");
                VzCpuShare.WriteStudioLog(
                    "CUBLAS_WORKSPACE_CONFIG Win32=" + LibTorchCudaPin.ReadCublasWorkspaceConfigWin32() +
                    " CRT=" + LibTorchCudaPin.ReadCublasWorkspaceConfigCrt());
            }
            catch
            {
            }
        }

        public static void WriteOne(string moduleFileName)
        {
            try
            {
                string path = "";
                if (LibTorchCudaPin.TryGetLoadedModulePath(moduleFileName, out string loaded))
                    path = loaded;
                else
                {
                    string candidate = Path.Combine(AppDomain.CurrentDomain.BaseDirectory ?? "", moduleFileName);
                    if (File.Exists(candidate))
                        path = candidate;
                }

                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    VzCpuShare.WriteStudioLog("原生 DLL 尚未載入：" + moduleFileName);
                    return;
                }

                var info = new FileInfo(path);
                string version = "";
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(path);
                    version = string.IsNullOrWhiteSpace(vi.FileVersion) ? (vi.ProductVersion ?? "") : vi.FileVersion;
                }
                catch
                {
                }

                VzCpuShare.WriteStudioLog(
                    "已載入原生 DLL：" + moduleFileName +
                    " 路徑=" + Path.GetFullPath(path) +
                    " 大小=" + info.Length +
                    " 版本=" + (string.IsNullOrWhiteSpace(version) ? "（無版本資源）" : version));
            }
            catch (Exception ex)
            {
                try { VzCpuShare.WriteStudioLog("記錄原生 DLL 失敗：" + moduleFileName + " " + ex.Message); } catch { }
            }
        }
    }
}
