using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using VzAiStudio.Runtime;

namespace VzAiStudio.SdkFixVerify
{
    /// <summary>
    /// 模擬產線接法：用合成資料訓練小模型，再以新的 Open 多載指定 DLL 目錄後推論。
    /// 全程只用合成影像，不讀客戶圖。
    /// </summary>
    internal static class Program
    {
        private const int W = 32;
        private const int H = 32;

        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            string nativeDir = args.Length > 0 ? args[0] : "";
            string torchDir = args.Length > 1 ? args[1] : (Environment.GetEnvironmentVariable("VZ_LIBTORCH_DIR") ?? @"C:\third_party\libtorch-cpu");
            if (string.IsNullOrWhiteSpace(nativeDir) || !File.Exists(Path.Combine(nativeDir, "VzAiStudio.Native.dll")))
            {
                Console.Error.WriteLine("用法：VzAiStudio.SdkFixVerify <NativeDll目錄> [LibTorch目錄]");
                return 2;
            }

            string work = Path.Combine(Path.GetTempPath(), "vz-sdkfix-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                // 訓練前先指定 DLL 目錄，模擬產線把 Native／LibTorch 放在自訂位置。
                Native.ConfigureSearch(nativeDir, torchDir);
                string weights = TrainSynthetic(work);
                string v1 = Path.Combine(work, "v1.vzmodel");
                string v2 = Path.Combine(work, "v2.vzmodel");
                PackV1(v1, weights);
                PackV2(v2, weights);

                var image = MakeProbeImage();
                VerifyV1(v1, nativeDir, torchDir, image);
                VerifyV2(v2, nativeDir, torchDir, image);
                Console.WriteLine("SDKFIX_VERIFY_OK");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("SDKFIX_VERIFY_FAIL: " + ex.Message);
                Console.Error.WriteLine(ex);
                return 1;
            }
            finally
            {
                try { Directory.Delete(work, true); } catch { }
            }
        }

        /// <summary>用 32×32 合成色塊訓練 SmallDefect，權重只寫在暫存目錄。</summary>
        private static string TrainSynthetic(string work)
        {
            var samples = new StringBuilder();
            samples.Append("{\"samples\":[");
            for (int n = 0; n < 4; n++)
            {
                byte[] img = new byte[W * H * 3];
                byte[] lab = new byte[W * H * 2];
                byte[] foc = new byte[W * H];
                byte[] ign = new byte[W * H];
                for (int i = 0; i < img.Length; i++) img[i] = 30;
                int x0 = 8 + n, y0 = 8;
                for (int y = y0; y < y0 + 10; y++)
                for (int x = x0; x < x0 + 10; x++)
                {
                    int i = y * W + x;
                    img[i * 3] = 220; img[i * 3 + 1] = 40; img[i * 3 + 2] = 40;
                    lab[i * 2] = 1;
                }
                string ip = Path.Combine(work, "s" + n + ".rgb");
                string lp = Path.Combine(work, "s" + n + ".lbl");
                string fp = Path.Combine(work, "s" + n + ".foc");
                string gp = Path.Combine(work, "s" + n + ".ign");
                File.WriteAllBytes(ip, img);
                File.WriteAllBytes(lp, lab);
                File.WriteAllBytes(fp, foc);
                File.WriteAllBytes(gp, ign);
                if (n > 0) samples.Append(',');
                samples.Append("{\"width\":32,\"height\":32,\"channels\":3,");
                samples.Append("\"imagePath\":\"").Append(Esc(ip)).Append("\",");
                samples.Append("\"labelPath\":\"").Append(Esc(lp)).Append("\",");
                samples.Append("\"focusPath\":\"").Append(Esc(fp)).Append("\",");
                samples.Append("\"ignorePath\":\"").Append(Esc(gp)).Append("\"}");
            }
            samples.Append("]}");

            string weights = Path.Combine(work, "model.vzseg.pt");
            string cfg = "{"
                + "\"architecture\":\"SmallDefect\","
                + "\"trainMode\":\"Regular\","
                + "\"channelMode\":\"Color\","
                + "\"epochs\":6,"
                + "\"batchSize\":2,"
                + "\"inputWidth\":32,"
                + "\"inputHeight\":32,"
                + "\"numClasses\":2,"
                + "\"preferCuda\":false,"
                + "\"deviceMode\":\"cpu\","
                + "\"cpuThreads\":1,"
                + "\"weightsOut\":\"" + Esc(weights) + "\""
                + "}";
            int[] stop = new int[1];
            int rc = Native.vz_train_segmentation(cfg, samples.ToString(), work, stop, null, IntPtr.Zero, out IntPtr ptr);
            string json = Native.Take(ptr);
            if (rc != 0)
                throw new InvalidOperationException("合成訓練失敗：" + Native.LastError() + " " + json);
            if (!File.Exists(weights) || new FileInfo(weights).Length <= 0)
                throw new InvalidOperationException("訓練完成但找不到權重檔。");
            Console.WriteLine("訓練完成：" + json);
            return weights;
        }

        private static VzCameraImage MakeProbeImage()
        {
            byte[] img = new byte[W * H * 3];
            for (int i = 0; i < img.Length; i++) img[i] = 30;
            for (int y = 8; y < 18; y++)
            for (int x = 8; x < 18; x++)
            {
                int i = (y * W + x) * 3;
                img[i] = 220; img[i + 1] = 40; img[i + 2] = 40;
            }
            return new VzCameraImage(W, H, 3, img);
        }

        private static void VerifyV1(string model, string nativeDir, string torchDir, VzCameraImage image)
        {
            using (var session = VzModelSession.Open(model, new VzModelOpenOptions
            {
                DeviceMode = VzDeviceMode.Cpu,
                CpuIntraThreads = 1,
                NativeDllDirectory = nativeDir,
                LibTorchDirectory = torchDir
            }))
            {
                if (session.IsFlowPackage)
                    throw new InvalidOperationException("v1 封裝不應被當成流程包。");

                session.UpdateRuntimeConfig(cfg =>
                {
                    cfg.ScoreThreshold = 0.40;
                    cfg.MinDefectArea = 1;
                    cfg.LabelDecisionMode = VzLabelDecisionMode.ClassProbabilityThreshold;
                    cfg.KeepRawNativeJson = true;
                });
                var byThresh = session.Run(image);
                AssertHasScore(byThresh, "v1 類別機率門檻");
                AssertRaw(byThresh, "v1");

                session.UpdateRuntimeConfig(cfg => cfg.LabelDecisionMode = VzLabelDecisionMode.ArgMax);
                var byArgMax = session.Run(image);
                Console.WriteLine("v1 argmax 缺陷數=" + byArgMax.Defects.Count + " 門檻缺陷數=" + byThresh.Defects.Count);
                if (byThresh.Defects.Count == 0)
                    throw new InvalidOperationException("v1 類別機率門檻應至少找到一個缺陷。");
                if (byArgMax.Defects.Count > byThresh.Defects.Count)
                    throw new InvalidOperationException("argmax 不應比類別機率門檻找到更多缺陷。");
                if (byArgMax.Defects.Count > 0)
                    AssertHasScore(byArgMax, "v1 argmax");

                session.UpdateRuntimeConfig(cfg => cfg.KeepRawNativeJson = false);
                var noRaw = session.Run(image);
                if (!string.IsNullOrEmpty(noRaw.RawNativeJson))
                    throw new InvalidOperationException("關閉 KeepRawNativeJson 後 v1 RawNativeJson 應為空。");
            }
        }

        private static void VerifyV2(string model, string nativeDir, string torchDir, VzCameraImage image)
        {
            using (var session = VzModelSession.Open(model, new VzModelOpenOptions
            {
                DeviceMode = VzDeviceMode.Cpu,
                CpuIntraThreads = 1,
                NativeDllDirectory = nativeDir,
                LibTorchDirectory = torchDir
            }))
            {
                if (!session.IsFlowPackage)
                    throw new InvalidOperationException("v2 封裝應為流程包。");

                // 預設 argmax
                session.UpdateRuntimeConfig(cfg =>
                {
                    var st = cfg.GetStageConfig("分割");
                    st.PixelThreshold = 0.40;
                    st.RegionThreshold = 0;
                    st.MinArea = 0;
                    st.LabelDecisionMode = VzLabelDecisionMode.ArgMax;
                    cfg.KeepRawNativeJson = true;
                });
                var byArgMax = session.Run(image);
                AssertRaw(byArgMax, "v2");
                if (byArgMax.RawNativeJson.IndexOf("分割", StringComparison.Ordinal) < 0)
                    throw new InvalidOperationException("v2 RawNativeJson 應依階段名稱保存。");

                session.UpdateRuntimeConfig(cfg =>
                {
                    cfg.GetStageConfig("分割").LabelDecisionMode = VzLabelDecisionMode.ClassProbabilityThreshold;
                });
                var byThresh = session.Run(image);
                int argMaxArea = TotalArea(byArgMax);
                int threshArea = TotalArea(byThresh);
                Console.WriteLine("v2 argmax 區域數=" + CountRegions(byArgMax) + " 面積=" + argMaxArea
                    + " 門檻區域數=" + CountRegions(byThresh) + " 面積=" + threshArea);
                if (CountRegions(byThresh) == 0)
                    throw new InvalidOperationException("v2 類別機率門檻應至少找到一個缺陷。");
                // 類別機率門檻比 argmax 寬鬆，前景面積應大於或等於 argmax。區域數可能因連通而變少。
                if (threshArea < argMaxArea)
                    throw new InvalidOperationException("v2 類別機率門檻的前景面積不應小於 argmax。");
                if (CountRegions(byArgMax) == 0 && CountRegions(byThresh) == 0)
                    throw new InvalidOperationException("兩種判定方式都沒找到區域。");
                if (CountRegions(byArgMax) > 0)
                    AssertHasScore(byArgMax, "v2 argmax");
                AssertHasScore(byThresh, "v2 類別機率門檻");

                var noRaw = session.Run(image, new VzRunOptions { KeepRawNativeJson = false });
                if (!string.IsNullOrEmpty(noRaw.RawNativeJson))
                    throw new InvalidOperationException("Run 關閉 KeepRawNativeJson 後 v2 RawNativeJson 應為空。");
            }
        }

        private static int CountRegions(VzInspectionResult r) => r.Defects.Count + r.Instances.Count;

        private static int TotalArea(VzInspectionResult r)
        {
            int area = 0;
            foreach (var d in r.Defects) area += d.AreaPixels;
            foreach (var inst in r.Instances) area += inst.Area;
            return area;
        }

        private static void AssertHasScore(VzInspectionResult r, string title)
        {
            bool any = false;
            foreach (var d in r.Defects)
            {
                any = true;
                if (d.Score <= 0)
                    throw new InvalidOperationException(title + " 的 Score 仍是 0。");
                if (Math.Abs(d.Score - d.MeanProbability) > 1e-5)
                    throw new InvalidOperationException(title + " 的 Score 應等於 MeanProbability。");
            }
            foreach (var inst in r.Instances)
            {
                any = true;
                if (inst.Score <= 0)
                    throw new InvalidOperationException(title + " 的個體 Score 仍是 0。");
            }
            if (!any)
                throw new InvalidOperationException(title + " 沒有任何區域，無法確認 Score。");
            Console.WriteLine(title + " Score 檢查通過。");
        }

        private static void AssertRaw(VzInspectionResult r, string title)
        {
            if (string.IsNullOrWhiteSpace(r.RawNativeJson))
                throw new InvalidOperationException(title + " RawNativeJson 是空的。");
            Console.WriteLine(title + " RawNativeJson 長度=" + r.RawNativeJson.Length);
        }

        private static void PackV1(string path, string weights)
        {
            string manifest = "{"
                + "\"format\":\"vzmodel-pack\",\"formatVersion\":1,"
                + "\"backbone\":\"SmallDefect\",\"inputChannels\":3,\"classCount\":2,"
                + "\"trainInputWidth\":32,\"trainInputHeight\":32,"
                + "\"classes\":[{\"id\":0,\"name\":\"背景\"},{\"id\":1,\"name\":\"缺陷\"}],"
                + "\"stages\":[{\"id\":\"seg1\",\"kind\":\"Segmentation\",\"name\":\"分割\",\"weightsFile\":\"model.vzseg.pt\",\"backbone\":\"SmallDefect\",\"inputChannels\":3}]"
                + "}";
            string runtime = "{"
                + "\"deviceMode\":\"Cpu\",\"enableFp16\":false,\"inputWidth\":32,\"inputHeight\":32,"
                + "\"scoreThreshold\":0.4,\"minDefectArea\":1,"
                + "\"labelDecisionMode\":\"ClassProbabilityThreshold\",\"keepRawNativeJson\":true"
                + "}";
            WriteZip(path, manifest, runtime, "weights/model.vzseg.pt", weights);
        }

        private static void PackV2(string path, string weights)
        {
            string manifest = "{"
                + "\"format\":\"vzmodel-pack\",\"formatVersion\":2,"
                + "\"backbone\":\"SmallDefect\",\"inputChannels\":3,\"classCount\":2,"
                + "\"trainInputWidth\":32,\"trainInputHeight\":32,"
                + "\"classes\":[{\"id\":0,\"name\":\"背景\"},{\"id\":1,\"name\":\"缺陷\"}],"
                + "\"flow\":{\"projectName\":\"合成驗證\",\"inputNodeId\":\"input\",\"inputNodeName\":\"輸入\",\"endpoints\":[\"seg1\"],\"decisionMode\":\"AnyDefect\"},"
                + "\"stages\":[{"
                + "\"id\":\"seg1\",\"kind\":\"Segmentation\",\"name\":\"分割\",\"weightsFile\":\"stage1_model.vzseg.pt\",\"backbone\":\"SmallDefect\",\"inputChannels\":3,"
                + "\"classes\":[{\"id\":0,\"name\":\"背景\"},{\"id\":1,\"name\":\"缺陷\"}],"
                + "\"flow\":{\"typeId\":\"segment\",\"role\":\"Defect\",\"architecture\":\"SmallDefect\",\"classCount\":2,\"trainInputWidth\":32,\"trainInputHeight\":32,\"inferMode\":\"FastStart\",\"channelMode\":\"Color\",\"imageChannels\":3}"
                + "}]}";
            string runtime = "{"
                + "\"deviceMode\":\"Cpu\",\"enableFp16\":false,\"keepRawNativeJson\":true,"
                + "\"stageConfigs\":[{\"stageId\":\"seg1\",\"stageName\":\"分割\",\"inputWidth\":32,\"inputHeight\":32,\"pixelThreshold\":0.4,\"regionThreshold\":0,\"minArea\":0,\"labelDecisionMode\":\"ArgMax\"}]"
                + "}";
            WriteZip(path, manifest, runtime, "weights/stage1_model.vzseg.pt", weights);
        }

        private static void WriteZip(string path, string manifest, string runtime, string weightEntry, string weights)
        {
            if (File.Exists(path)) File.Delete(path);
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                WriteText(zip, "manifest.json", manifest);
                WriteText(zip, "runtime_config.json", runtime);
                zip.CreateEntryFromFile(weights, weightEntry);
            }
        }

        private static void WriteText(ZipArchive zip, string name, string text)
        {
            var entry = zip.CreateEntry(name);
            using (var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false)))
                writer.Write(text);
        }

        private static string Esc(string path) => path.Replace("\\", "\\\\");

        /// <summary>net472 以 ANSI 路徑呼叫原生訓練；工作目錄使用純 ASCII 暫存路徑。</summary>
        private static class Native
        {
            private const string DllName = "VzAiStudio.Native.dll";

            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            public delegate void ProgressCb(int epoch, int total, double loss, double recall, double precision, IntPtr json, IntPtr user);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern bool SetDllDirectoryW(string lpPathName);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern IntPtr LoadLibraryW(string lpLibFileName);

            [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern int vz_train_segmentation(
                string configJson,
                string samplesJson,
                string outputDir,
                int[] stopFlag,
                ProgressCb? progress,
                IntPtr user,
                out IntPtr outJson);

            [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
            private static extern IntPtr vz_get_last_error();

            [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
            private static extern void vz_free_string(IntPtr s);

            public static void ConfigureSearch(string nativeDir, string torchDir)
            {
                string torchLib = Directory.Exists(Path.Combine(torchDir, "lib")) ? Path.Combine(torchDir, "lib") : torchDir;
                SetDllDirectoryW(torchLib);
                string path = Environment.GetEnvironmentVariable("PATH") ?? "";
                Environment.SetEnvironmentVariable("PATH", nativeDir + ";" + torchLib + ";" + path);
                if (LoadLibraryW(Path.Combine(torchLib, "c10.dll")) == IntPtr.Zero)
                    throw new InvalidOperationException("無法載入 c10.dll。");
                if (LoadLibraryW(Path.Combine(torchLib, "torch_cpu.dll")) == IntPtr.Zero)
                    throw new InvalidOperationException("無法載入 torch_cpu.dll。");
                if (LoadLibraryW(Path.Combine(nativeDir, DllName)) == IntPtr.Zero)
                    throw new InvalidOperationException("無法載入 VzAiStudio.Native.dll。");
            }

            public static string LastError() => Utf8(vz_get_last_error());

            public static string Take(IntPtr p)
            {
                string s = Utf8(p);
                if (p != IntPtr.Zero) vz_free_string(p);
                return s;
            }

            private static string Utf8(IntPtr ptr)
            {
                if (ptr == IntPtr.Zero) return "";
                int len = 0;
                while (Marshal.ReadByte(ptr, len) != 0) len++;
                if (len == 0) return "";
                byte[] bytes = new byte[len];
                Marshal.Copy(ptr, bytes, 0, len);
                return Encoding.UTF8.GetString(bytes);
            }
        }
    }
}
