# 2027-01-02 GPU 驗收相關修正

[繁體中文](2027-01-02-gpu-acceptance-fixes.md) · [English](2027-01-02-gpu-acceptance-fixes.en.md) · [日本語](2027-01-02-gpu-acceptance-fixes.ja.md)

[返回測試報告總索引](README.md)

- 時間：2027-01-02 09:41–13:48（台北時間 UTC+8；提交時間）
- 基底：其後併入 `main`，目前 `main` 為 `fa07760`
- 提交：`7500244`、`44ab28d`、`c9e3951`、`fa07760`
- 環境：提交訊息所載的 2080 Ti 本機驗證在 `DESKTOP-VBD690S`（Windows 10，RTX 2080 Ti）
- 來源：GitHub 上這四個提交的說明與 diff。本報告依提交實際內容撰寫。
- 專案：VzAiStudio 自行開發。

## 結論

四個提交分別處理：`verify_cuda` 結束時 PowerShell 以 `0xC0000409` 崩潰、DETR 微調在 CUDA 上初始化檢測頭、Windows 分割訓練學不到重鏽、以及螢幕鍵盤 WPF 測試互相干擾。各提交當時的本機驗證結果如下。完整套件在 `fa07760` 的結果見 [2027-01-02 fa07760 完整測試](2027-01-02-fa07760-full-test.md)。

`44ab28d` 提交當時寫明：分割類別權重的兩項短訓練測試在 2080 Ti 上仍然失敗，該分支當時還不能合併進 `main`。類別權重其後由 `c9e3951` 修正。

## 1. `7500244`：verify_cuda 結束時 PowerShell 以 0xC0000409 崩潰

- 提交時間：2027-01-02 09:41:56（UTC+8）
- 變更檔案：`scripts/verify_cuda_2080ti.ps1`（+11／−2）

### 症狀

執行 `verify_cuda_2080ti.ps1` 的 `powershell.exe` 在總表寫完、行程結束時崩潰。外層只看到結束碼 `-1073740791`（`0xC0000409`），蓋掉真正的測試結果。提交說明記載 1/1 20:31、22:44 與 1/2 08:33 三次都一樣。

### 原因

提交說明寫為已證實：Windows 應用程式事件記錄（1000／1001，BEX64）顯示崩潰行程是執行該腳本的 `powershell.exe`，錯誤模組為 `ucrtbase.dll`，例外碼 `0xc0000409`。腳本在行程內用 `Add-Type`／`DllImport` 載入 `VzAiStudio.Native.dll` 與 LibTorch CUDA；總表寫完後行程正常結束、卸載這些 DLL 時被 CRT 中止。`2bd6e1f` 加入的 CUDA 同步與清快取沒有解決這個問題。WPF 與測試行程在事件記錄中沒有同樣的崩潰。

diff 顯示：腳本原本在寫完總表後呼叫 `vz_release_cuda_runtime()`，再以 `exit 1` 或 `exit 0` 結束。

### 修法

只改驗收腳本，沒有改產品程式。總表寫完後先清空輸出，再以 `kernel32` 的 `TerminateProcess` 直接傳回真正的結束碼（全部通過為 0，有失敗為 1），略過會崩潰的 DLL 卸載。若 `TerminateProcess` 失敗，仍走原本的 `exit $exitCode`。

### 驗證結果

提交說明記載 2080 Ti 本機驗證（1/2，`-SkipBuild -SkipFullTests`，使用 `f1e145e` 建置的 DLL）：結束碼為 1，與「失敗項數=1」（`DFineN_Color` CUDA 仍未通過）一致；執行後事件記錄沒有新的崩潰。這次驗證當時 DETR CUDA 尚未因後續提交而通過。

### 影響範圍

僅 `scripts/verify_cuda_2080ti.ps1` 的結束路徑。產品程式、WPF 與測試行程未改。後續完整測試見報告 3：`verify_cuda_2080ti` 通過。

## 2. `44ab28d`：DETR 微調先在 CPU 載入並初始化檢測頭，再移到訓練裝置

- 提交時間：2027-01-02 09:46:59（UTC+8）
- 變更檔案：`src/VzAiStudio.Native/src/vz_detr_torch.cpp`（+3／−1）

### 症狀

提交說明記載：D-FINE 在 2080 Ti 上只有 2 張合成圖、20 輪的自我測試一直收斂不了。`f1e145e` 三次 `bestIoU` 為 0.130／0.220／0.151（門檻 0.3），CPU 則是 0.944681。第一次前向的 loss，CUDA 是 1608.18、CPU 是 1816.63，在任何權重更新之前就不同。

2027-01-01 驗收步驟 14–16 的 log 訊息是「RtDetrR18_Gray 合成資料訓練後找不到框」（見報告 1）。本提交說明與驗證數字主要寫 D-FINE／DETR 檢測頭初始化，並在修正後列出 RtDetrR18 Color／Gray 與 DFineN Color／Gray 的 IoU。

### 原因

提交說明寫為已證實：`train_detr` 原本直接在 CUDA 上載入 TorchScript，`adapt_loaded_module` 重建的檢測頭會用 CUDA 亂數產生器初始化。`apply_training_seed` 雖然也設了 CUDA 種子，但 CUDA 與 CPU 的亂數序列不同，所以同一個 Seed 在 CPU 和 CUDA 上得到的初始檢測頭不一樣。D-FINE 對初始值很敏感。

diff 顯示：原本是 `load_module(load_path, choice.device)`，改為先以 `torch::Device(torch::kCPU)` 載入。

### 修法

一律先在 CPU 載入並調整模組，之後照原本流程用 `move_script_module_to_device` 移到訓練裝置。新檢測頭改用已設種子的 CPU 亂數初始化，使 CPU 和 CUDA 的起點一致。門檻維持 0.3，沒有放寬，也沒有跳過測試。

### 驗證結果

提交說明記載 2080 Ti 本機驗證（1/2，重新建置 CUDA 版原生 DLL）：

- 第一次前向的 loss：CUDA 1817.112183，CPU 1816.625244（差異只剩浮點誤差）
- 診斷：`DFineN_Color` CUDA `bestIoU` 0.866261，CPU 0.944681；`RtDetrR18_Color` CUDA 0.905794
- `verify_cuda_2080ti`（`-SkipBuild -SkipFullTests`）：結束碼 0、失敗項數 0；`RtDetrR18` Color／Gray 0.905623／0.90563，`DFineN` Color／Gray 0.869566／0.869356

同一提交說明也寫明：分割類別權重的兩項短訓練測試在 2080 Ti 上仍然失敗，跟這次修改無關。

### 影響範圍

`train_detr` 的模組載入裝置。影響 DETR 微調與依賴該路徑的自我測試。類別權重不在此提交範圍。後續完整測試見報告 3：DETR CUDA 通過。

## 3. `c9e3951`：分割訓練改用跨平台一致的洗牌

- 提交時間：2027-01-02 09:52:47（UTC+8）
- 變更檔案：`src/VzAiStudio.Native/src/vz_seg_torch.cpp`（+19／−1）

### 症狀

`SegmentationClassWeightTests` 的兩個短訓練測試在 Windows（MSVC 建置）一直失敗。加權訓練後重鏽類別 IoU 為 0、`predCount=[8560,1680,0]`。同一份程式在 Linux（libstdc++）卻能通過（加權後重鏽 IoU 約 0.72）。兩邊第 1 個 epoch 數字相同，從第 2 個 epoch 開始分歧。2027-01-01 驗收步驟 20–21 為類別權重 8 項中 1 項失敗（見報告 1）。

### 原因

提交說明寫為根本原因：`vz_seg_torch.cpp` 每個 epoch 用 `std::shuffle(order, std::mt19937)` 重新洗牌樣本順序。C++ 標準只規定 `mt19937` 的輸出序列，`std::shuffle` 怎麼把亂數換成位置是由各家標準函式庫自己實作，所以同一個 Seed 在 MSVC 與 libstdc++ 會得到不同的樣本順序。測試只有 10 張合成圖、2 張重鏽，MSVC 的順序剛好讓重鏽在 16 個 epoch 內學不起來。

### 修法

新增 `portable_bounded` 與 `portable_shuffle`：只使用 `mt19937` 的原始 32 位元輸出做 Fisher–Yates 洗牌，並用拒絕取樣避免取餘數偏差。訓練迴圈改呼叫 `portable_shuffle`，取代原本的 `std::shuffle`。同一個 Seed 在 Windows 與 Linux 會得到相同的洗牌順序。

### 驗證結果

提交說明記載（`DESKTOP-VBD690S`，RTX 2080 Ti，CUDA 版原生 DLL，訓練指定 CPU）：

- 短訓練重鏽 IoU：未加權 0，加權 0.69697；Recall 未加權 0，加權 0.766667
- 加權 epoch 16 `classIoU` `[0.999533,0.985401,0.612903]`，推論 `predCount=[8559,1629,52]`
- `VzAiStudio.ClassWeight.Tests` 與 `VzAiStudio.Tests` 內的類別權重測試皆通過

### 影響範圍

僅分割訓練 `vz_seg_torch.cpp` 的樣本順序洗牌。提交說明備註：`vz_cls`／`det`／`loc`／`ocr`／`yolo` 等其他訓練器也有 `std::shuffle` 與 `std::*_distribution`，同樣有跨平台不一致的情形，本次只修分割，其餘另案處理（待辦）。後續完整測試見報告 3：`ShortCpuTrain_WeightedMinorityClass_HasHigherIoUThanUnweighted` 在 `VzAiStudio.Tests` 與 `ClassWeight.Tests` 皆通過。

## 4. `fa07760`：螢幕鍵盤 WPF 測試不再切換系統輸入法；DefectSynth 冒煙測試改用正確的 Python

- 提交時間：2027-01-02 13:48:30（UTC+8）
- 變更檔案：鍵盤服務與輸入法後端、相關測試、DefectSynth 冒煙測試（提交統計 +95／−11）

### 症狀

提交說明記載：2080 Ti 上完整測試時，`DraggingAndRefocusingSameInput_PreservesModeAndShift(ChineseZhuyin, detached)` 多次卡住 60 秒逾時，之後共用的 WPF Application 無法重建，連帶三十多項 WPF 測試失敗；單獨跑這個測試類別卻會通過。同時跑兩個測試行程時，可重現「預期 English 實際 ChineseZhuyin」等失敗（8 次中 3 次）。

另一項：`DefectSynthTests.PythonSmoke_MockTrainAndInfer_SmallImages` 寫死執行 PATH 上的 `python`，在 2080 Ti 電腦上解析到其他軟體附帶、沒有 Pillow 的 Python 3.10，`smoke_test.py` 匯入 PIL 失敗。

### 原因

提交說明寫為根本原因：`OnScreenKeyboardService` 直接呼叫 `WindowsBopomofoIme`，會 `ActivateKeyboardLayout` 切換鍵盤配置、`PostMessage` 到前景視窗、以 `ImmSetOpenStatus`／`ImmSetConversionStatus` 與 TSF 互動，還可能送出真實按鍵。測試因此依賴整台電腦當下的輸入法與前景視窗狀態，會被其他程式或同時執行的測試影響。IMM／TSF 呼叫在原生層等待輸入法服務時會卡住 STA 執行緒（Pump 的 15 秒逾時也救不回來），而且跑測試會改到使用者電腦目前的輸入法。

DefectSynth 一項：PATH 上的 `python` 不一定是缺陷圖生成所用、內含 Pillow 的環境。

### 修法

- 新增 `IZhuyinImeBackend` 介面與正式實作 `WindowsZhuyinImeBackend`（仍呼叫 `WindowsBopomofoIme`，正式程式行為不變）。
- `OnScreenKeyboardService` 改透過 `_ime` 操作輸入法；保留原本的公開建構子，另加 `internal` 建構子供測試注入。
- 測試新增 `FakeZhuyinImeBackend`（只記錄呼叫，不碰系統）。`OnScreenKeyboardModeWpfTests` 與 `OnScreenKeyboardEditingWpfTests` 改用它。原始碼掃描測試改檢查 `_ime.IsAvailable()`。
- 產品修正：切回英文時 `WM_INPUTLANGCHANGEREQUEST` 改送到輸入欄所在視窗，不再送到「目前前景視窗」。`ActivateEnglish` 改為可接收目標視窗控制代碼；未指定時仍退回前景視窗。
- DefectSynth 冒煙測試改與程式本身（`DefectSynthPythonInpainter.FindSystemPython`）相同：優先使用缺陷圖生成專用 venv（`DefectSynthPaths.VenvPython()`，預設 `D:\Models\DefectSynth\venv`，內含 Pillow 11.1），找不到才退回 PATH 上的 `python`。未修改任何第三方 Python 環境。

### 驗證結果

提交說明記載（`DESKTOP-VBD690S`）：

- Release 方案建置 0 錯誤。
- 同時跑兩個測試行程、共 5 輪（`OnScreenKeyboard*` 與 `DefectSynthTests`，每次 84 項）：10 次全數通過。修正前同樣並行 8 次有 3 次失敗。
- HeadlessTests 的 OnScreenKeyboard 原始碼掃描測試 45 項通過。

其後 `fa07760` 完整測試 0 失敗，見報告 3。

### 影響範圍

螢幕鍵盤服務的輸入法呼叫路徑、英文切換訊息的目標視窗、相關 WPF 測試與原始碼掃描，以及 DefectSynth 冒煙測試所使用的 Python。正式執行仍走 `WindowsZhuyinImeBackend`。其他訓練器的 `std::shuffle` 不在此提交範圍。

## 待辦

- `c9e3951` 之後，分類、檢測、定位、OCR、YOLO 等其他訓練器仍使用 `std::shuffle` 與 `std::*_distribution`，跨平台洗牌尚未改為 `portable_shuffle`。

## 未執行

- 本報告撰寫時未重跑 2080 Ti。數字取自上述四個提交的說明與 diff，以及報告 1、報告 3 所引用的執行紀錄。
- 本報告不附影像、權重或模型檔。
