# 外部標註工具（X-AnyLabeling／ISAT）

VzAiStudio 可以把分割或檢測模組的影像與標註匯出成交換資料夾，交給外部程式修改後再匯入。

本功能**只做檔案交換**。不會內嵌、呼叫或複製 X-AnyLabeling、ISAT 的程式碼，也不會把它們的執行檔放進本倉庫或安裝包。

## 授權

| 工具 | 來源 | 授權 | 本程式如何使用 |
|---|---|---|---|
| X-AnyLabeling | https://github.com/CVHub520/X-AnyLabeling | GPL-3.0 | 使用者自行安裝。本程式讀寫其 LabelMe 相容 JSON。 |
| ISAT（ISAT_with_segment_anything） | https://github.com/yatengLG/ISAT_with_segment_anything | GPL-3.0 | 使用者自行安裝。本程式讀寫其官方 JSON。 |

GPL 工具必須由使用者自己取得與執行。VzAiStudio 與這些工具之間只透過資料夾裡的影像、JSON 與 `classes.txt` 溝通。

格式依據（公開文件，不是對方原始碼）：

- X-AnyLabeling 使用說明：https://xanylabeling.com/docs/x-anylabeling/user_guide  
  形狀含 `polygon`、`rectangle`、`rotation`、`point`、`linestrip`、`circle`；欄位含 `label`、`group_id`、`description`、`flags`、`difficult`、`attributes`、`imagePath`、`imageHeight`、`imageWidth`。`rectangle` 同時接受 LabelMe 的兩點對角與 X-AnyLabeling 2.2 之後的四點。
- ISAT JSON：https://isat-with-segment-anything.readthedocs.io/en/latest/export.html  
  根節點為 `info`（`description` 固定 `ISAT`、`folder`、`name`、`width`、`height`、`depth`、`note`）與 `objects`（`category`、`group`、`segmentation`、`area`、`layer`、`bbox`、`iscrowd`、`note`）。

## 操作步驟

1. （可選）開啟 **設定 → 偏好設定**，填入 X-AnyLabeling 或 ISAT 的執行檔路徑。空白時，匯出後只會開啟交換資料夾。
2. 在流程圖對分割或檢測節點按右鍵，選 **匯出到外部標註工具（X-AnyLabeling／ISAT）**。也可以用主選單 **影像** 裡的同一項目。
3. 工作區會出現在主視窗流程列下方。選擇模組、工具格式、是否以連結放置影像，再選交換資料夾。
4. 按 **匯出到外部標註工具**。程式會建立：
   - X-AnyLabeling：影像與同名 `.json`、 `classes.txt`、`vz-exchange.json`
   - ISAT：`images/`、`labels/`、`classes.txt`、`vz-exchange.json`
5. 若已設定執行檔，會嘗試啟動該外部程式並帶入交換資料夾；否則只開啟資料夾。請在外部工具裡開啟該資料夾並修改標註。
6. 回到 VzAiStudio，對同一節點選 **從外部標註工具匯入**，選擇剛才的交換資料夾。
7. 程式會比對影像檔名（含中文路徑與 Windows 反斜線），顯示 **新增／修改／刪除／未變更** 統計。
8. 寫入前會把該節點既有標註備份到工程的 `backup/external-labeling-節點-時間/`。
9. 若有修改或刪除，必須確認後才會覆寫。取消則標註不變。

工廠模式可以匯出，但不能匯入改標註。

## 分割與檢測

- 分割：遮罩依類別追蹤外輪廓成多邊形。內部孔洞會另存成形狀，並以 `flags.vz_hole`、說明 `vz_hole` 或類別名後綴 `（孔洞）` 標記。匯入時先填外輪廓再挖孔。
- 檢測：匯出為 `rectangle`。匯入時把矩形、旋轉框、多邊形、圓等轉成外接框與類別。
- 灰階 BMP 以原檔複製或連結，不重編碼，因此 8 位元 1 通道與列寬 4 位元組對齊（stride）維持不變。

## 來回要求

內部測試會檢查：遮罩 → JSON → 遮罩的 IoU ≥ 0.99（含孔洞）、檢測框與類別完全一致、各形狀與欄位讀寫後不遺失。
