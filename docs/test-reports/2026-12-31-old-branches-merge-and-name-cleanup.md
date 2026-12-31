# 2026-12-31 舊分支整併與第三方商用軟體名稱清除

- 日期：2026-12-31（台北時間 UTC+8）
- 基底：`origin/main` `74565f7`
- 工作分支：`merge/old-branches-vzu16`
- 環境：Linux 雲端環境，.NET SDK（`$HOME/.dotnet/dotnet`），建置參數 `-p:EnableWindowsTargeting=true`
- 未在 Windows 或 GPU 上執行，未操作仁杰的電腦 `DESKTOP-VBD690S`。

## 一、舊分支整併

以 `git rev-list --count origin/main..origin/<分支>` 檢查所有遠端分支，只有下列 5 條仍領先 `main`：

| 分支 | 分支提交 | 合併提交 | 衝突與處理 |
| --- | --- | --- | --- |
| `cursor/vzmodel-decision-pipeline-1011` | `11fca0c` | `6331949` | 9 個檔案 add/add 衝突（規則樹 JSON、原生階段推論後端、影像緩衝、`.vzmodel` 文件／JSON／封裝／執行期、裁切檢視模型、執行期測試）。分支內容是舊版，`main` 後來已重新實作並擴充同一批功能（例如 `CropPoint`／`MaskComponent` 已移到 `CropMaskModels.cs`，BMP 4-byte 對齊 stride 為 `main` 新增），全部保留 `main` 版本。合併後內容與 `main` 相同。 |
| `cursor/agpl-opensource-prep-070f` | `437235e` | `c34f3a7` | `.gitignore`、`LICENSE`、`README.md`、`THIRD_PARTY_NOTICES` 衝突。此提交內容已由 PR #2（`9da802b`）進入 `main`（`git cherry` 判定已套用）。分支版本較舊（`LICENSE` 含前言、`.gitignore` 缺少後來的忽略規則），全部保留 `main` 版本。 |
| `cursor/post-public-followups-070f` | `87a3235` | `9091b3d`，另以 `384b957` 還原一份文件 | `NOTICE`、`README.md` 保留 `main` 版本；`AboutDialog.xaml.cs` 合併兩邊 using；`VzAiStudio.App.csproj` 保留 `main` 既有文件複製項目並加入 `LICENSE`、`NOTICE` 複製到輸出目錄。納入分支仍有效的內容：「關於」對話框的「著作權與授權」AGPL-3.0 區塊與「檢視授權條款」按鈕、說明選單「授權條款 (AGPL-3.0)...」、真實圖測試樣本改由環境變數 `VZ_REAL_SCREW_SAMPLE` 指定、`Native/README.md` 一般化寫法。`BOT交接計劃.md` 自動合併時採用了分支刪減後的版本（少了 `main` 後來新增的實測紀錄），已在 `384b957` 還原為 `main` 版本。 |
| `cursor/agpl-license-exception-070f` | `63f5c49`、`fd81993`、`d609dec` | `30a2859` | `THIRD_PARTY_NOTICES` 衝突。連結例外內容已由 PR #4（`f6c9b7a`）進入 `main`；分支版本缺少 `main` 後來新增的第三方聲明，保留 `main` 版本。授權維持 AGPL-3.0 加連結例外，無矛盾敘述。 |
| `UItest` | `fb12dc4` | `a7e8b4d` | 無衝突。新增原始測試紀錄 `docs/uitest-2026-12-29.md`；同一輪實測已整理於 `docs/test-reports/2026-12-29-windows-cpu-gui-test.md`，原始紀錄保留為歷史資料。 |

合併後以 `git merge-base --is-ancestor` 確認上述 5 條分支都是 HEAD 的祖先。沒有刪除任何遠端分支，沒有改寫歷史。

## 二、清除第三方商用軟體名稱

提交 `dd11b8b`。修改的檔案：

- UI：`src/VzAiStudio.App/Views/AboutDialog.xaml`（三處聲明改為「獨立開發的軟體」「不能被其他軟體載入」）、`src/VzAiStudio.App/Views/ReferenceLinksDialog.xaml` 與 `.xaml.cs`（原本列出的 7 筆外部廠商連結改為 7 筆 VzAiStudio 公開文件連結：自動標註、SAM、外部標註工具、專案格式、CPU 執行、C# 二次開發、測試報告索引）、`src/VzAiStudio.App/Views/MainWindow.xaml.cs`（範例專案提示）。
- 註解：`MainViewModel.Flow.cs`、`VzInferenceRunner.cs`、`VzModelDocuments.cs`、`StudioFormat.cs`、`AutoTilingEngine.cs`、`AqlabelImportService.cs`、`AnnotationTransferDialogs.cs`。
- 文件：`src/VzAiStudio.Native/README.md`、`BOT交接計劃.md`（含外部連結與安裝路徑，改為「參考軟體」等中性描述）、`docs/uitest-2026-12-29.md`、`tools/acceptance/README_驗收.md`。
- 腳本：`tools/acceptance/accept_2080ti.ps1` 的禁止存取路徑，改以字元碼組合出同一個資料夾路徑；已用 PowerShell 驗證組合結果與原路徑完全相同（長度 23），腳本解析 0 錯誤，保護行為不變。
- 測試：`UiVendorStringScanTests.cs` 的禁用字樣改以 Unicode 逸出表示，並取消先前對「關於」對話框、參考資料視窗、`MainWindow.xaml.cs`、`docs/help/index.html` 的排除；`SdkPhase15Tests.cs`、`Phase14ToolsTests.cs` 的名稱檢查斷言改用逸出字串，檢查內容不變；`PackageRenderLabelmeAqlabelTests.cs` 註解。

相容性保留：舊版標註副檔名的格式偵測（略過專有二進位）、其他軟體模型封裝副檔名的拒絕載入判斷、相關型別名稱都沒有改，舊資料的讀取與拒絕行為不變。

最終檢查：以不分大小寫的方式搜尋指定的第三方商用軟體名稱（含中文名稱與英文名稱、含空白的寫法），整個工作樹為 0 筆。不分詞界搜尋其中一個英文名稱時，只會命中無關識別字 `OpenRouterPaidId`（該識別字內含相同字母片段）。

## 三、建置與測試

| 專案 | 結果 |
| --- | --- |
| `src/VzAiStudio.App/VzAiStudio.App.csproj` | 建置成功，0 錯誤，17 個警告（皆為既有的 CA1416 Windows 平台 API 與 CS9191 警告，位於未修改的 `AutoLabeling`、`Hardware` 檔案） |
| `tests/VzAiStudio.Tests/VzAiStudio.Tests.csproj` | 建置成功，0 錯誤，0 警告 |
| `tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj` | 建置成功，0 錯誤，0 警告 |
| `tests/VzAiStudio.CoreHostTests/VzAiStudio.CoreHostTests.csproj` | 建置成功，0 錯誤，0 警告 |

| 測試 | 結果 | 基準（`origin/main` `74565f7`） |
| --- | --- | --- |
| `VzAiStudio.CoreHostTests` 全部 | 38 通過、0 失敗、0 略過 | 38/38 通過 |
| `VzAiStudio.HeadlessTests` 全部 | 79 通過、11 失敗、1 略過（共 91） | 79 通過、11 失敗、1 略過 |

無頭測試的 11 項失敗全部是「找不到含 LibTorch 的 VzAiStudio.Native。請先建置原生引擎並複製到測試輸出目錄。」（`WorkstationSdkParityTests` 6 項、`LatencySizeAndCompareTests` 4 項、`MultiModelStressTests` 1 項）；略過的 1 項是 CUDA 版本的工作站與 SDK 一致性測試。與基準相同，沒有新增失敗。

`src/VzAiStudio.Native` 相對於 `74565f7` 只改了 `README.md`，沒有任何 C++ 原始檔變更。

## 四、限制

- Linux 環境無法執行 WPF 測試專案 `VzAiStudio.Tests`（缺少 Windows Desktop 執行環境），該專案只完成建置；其中的廠商字樣掃描測試需在 Windows 上執行確認。
- 未在 Windows 介面上實際開啟「關於」對話框與參考資料視窗確認外觀。
- 未建置原生 C++ DLL，未執行 GPU 測試。
