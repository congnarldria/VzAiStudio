# 2026-12-31 分割サムネイル一覧の複数選択、AI プレラベル、選択画像のアノテーション消去

[繁體中文](2026-12-31-thumbnail-multiselect-ai-prelabel.md) · [English](2026-12-31-thumbnail-multiselect-ai-prelabel.en.md) · [日本語](2026-12-31-thumbnail-multiselect-ai-prelabel.ja.md)

[テスト報告索引へ戻る](README.ja.md)

- 時刻：2026-12-31 12:22–12:40（台北時間 UTC+8）
- 基底：`origin/main` `a8f23b0`
- 作業ブランチ：`ui/thumbnail-multiselect-prelabel`（このブランチのみ push。PR なし。`main` は未変更）
- 検証コミット：`ae5c04c`、`e8f0b6f`
- 環境：クラウド Windows Server、CPU のみ、画面 1024×768。.NET SDK 10.0.405。`net10.0-windows`。CPU LibTorch

## 変更範囲

- 分割ワークスペース左側のサムネイル一覧を `SelectionMode=Extended` にした。Ctrl で切り替え、Shift で連続範囲、通常クリックは従来どおり 1 枚だけ選択してキャンバスに表示する。
- 一覧の右クリックメニューに「AI 預標」と「清除選中圖片的標註」を追加した。未選択項目を右クリックした場合は、先にその 1 枚だけを選択する。
- 「AI 像素級不規則預標（支援批量選圖）」に「清單中已選的 N 張」を追加した。右クリックから開いたときはこの項目が既定。ツールバーから開いたときは、選択が 2 枚以上のときだけ既定になる。
- ツールバーの「AI 預標」をアイコンと文字にした。コマンドとツールチップは従来どおり。
- 選択画像のアノテーション消去は、確認文に枚数を出し、既定ボタンはキャンセル。先にプロジェクト内の `backup` フォルダーへノードのラベルをバックアップし（「清空此節點全部標注」と同じ場所）、その後選択画像だけを消す。ワークスペースの Ctrl+Z でそのバックアップから復元できる。
- AI プレラベル草稿を受け入れたあとサムネイル一覧を再読み込みし、バッジを「未標注」から「NG」へ更新する。
- ネイティブ C++ は変更していない。

## ビルド

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-windows.ps1 -Configuration Debug
```

| 結果 | エラー | 警告 |
| --- | --- | --- |
| ネイティブ DLL と `VzAiStudio.sln` Debug | 0 | 1（既存の `NU1702`。`VzAiStudio.SdkSample.Tests` のプロジェクト参照） |

## 自動テスト

```powershell
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Debug --no-build --filter "FullyQualifiedName~ThumbnailMultiSelectPreLabelWpfTests|FullyQualifiedName~ClearSelectedAnnotationsTests|FullyQualifiedName~ImageListSelectionLogicTests"
dotnet test tests\VzAiStudio.CoreHostTests\VzAiStudio.CoreHostTests.csproj -c Debug --no-build
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Debug --no-build --filter "FullyQualifiedName~OnScreenKeyboard|FullyQualifiedName~FlowCardInteraction|FullyQualifiedName~Segmentation|FullyQualifiedName~ThumbnailMultiSelect|FullyQualifiedName~ClearSelected|FullyQualifiedName~ImageListSelection|FullyQualifiedName~AutoLabeling|FullyQualifiedName~PersistentFlowEmbeddedWorkspace|FullyQualifiedName~WpfTestHost"
```

| テスト | 成功 | 失敗 | スキップ | 合計 |
| --- | --- | --- | --- | --- |
| 新規の複数選択／消去／バッジテスト | 19 | 0 | 0 | 19 |
| `VzAiStudio.CoreHostTests` | 41 | 0 | 0 | 41 |
| 指定の WPF／分割／キーボード／フローカード絞り込み | 318 | 3 | 0 | 321 |

新規テストは、Ctrl／Shift／通常クリックの選択規則、ダイアログ新モードへの選択画像 ID 受け渡し、ツールバー入口、通常クリック動作の維持、確認文の枚数、選択画像だけを消すこと、backup の書き込み、バックアップからの復元、草稿受け入れ後にバッジが「未標注」から「NG」へ変わること、ツールバーボタンがアイコンのみより広いこと、および 1920×1080／1600×900 と 100%／120% に対応する論理サイズで「AI 預標」ボタンが見えることを含む。

3 件の失敗はこの VM の `main` でも再現し、本ブランチとは無関係である。

- `PersistentFlowEmbeddedWorkspaceTests.EmbeddedWorkspaces_ConstructAndLayout_WithoutExceptionsOrBindingErrors`：Expander `HeaderSite` の `IsChecked` バインドエラー。
- `OnScreenKeyboardTests.Keyboard_FitsAndDoesNotCoverField_OnTargetDisplays(1600, 900, 1.2)`：キーボードが入力欄を覆う。
- `OnScreenKeyboardModeWpfTests.DraggingAndRefocusingSameInput_PreservesModeAndShift(ChineseZhuyin, detached: False)`：24.116 対 24。

## GUI 確認

プロジェクト「縮圖多選實測」、分割ノードにサンプル画像 3 枚。ウィンドウは最大化。

| 手順 | 結果 |
| --- | --- |
| ツールバー「AI 預標」 | アイコンと文字「AI 預標」を表示 |
| Ctrl で 001／002／003 を複数選択 | 3 枚とも選択 |
| 右クリックメニュー | 「AI 預標」と「清除選中圖片的標註」を含む |
| 右クリックからダイアログを開く | 既定は「清單中已選的 3 張」 |
| 「自動像素標記（免訓練，CPU）」 | 3 枚とも草稿を生成。キャンバスに緑のマスク |
| 草稿を受け入れる | ディスク上の状態は `Ng`、マスクも保存された。修正前は左側バッジが「未標注」のままだった。原因は受け入れ後に一覧を再読み込みしていなかったことで、書き込み失敗ではない |
| 修正後にプロジェクトを開き直す | 3 枚ともバッジが「NG」 |
| 修正後に 001 を消して再プレラベルし受け入れる | 受け入れ前は 001 が「未標注」。受け入れ直後に「NG」になり、002／003 は「NG」のまま |
| 消去確認 | 2 枚選択時の文面は「將清除 2 張圖片的標註，清除前會先備份到工程內的 backup 資料夾。可用 Ctrl+Z 復原。確定要清除嗎？」。Enter で閉じ、3 枚とも `Ng` のまま |
| 001／002 の消去を確定 | 001／002 が「未標注」、003 は「NG」。バックアップ先 `backup\labels-877ba561ca9b4e0c9df37587eef308ed-20261230-202505` |
| Ctrl+Z | ステータス「已復原 2 張圖片的標註。」。3 枚ともバッジが「NG」に戻り、緑のマスクも戻った |

復元の範囲：キャンバスの筆画は従来の画像単位の取り消しスタックを使う。選択画像の消去後は、ワークスペースの Ctrl+Z がそのバックアップから対象画像を戻す。backup フォルダーはディスクに残り、手動でも取り出せる。

## スクリーンショット

- 複数選択一覧：`/opt/cursor/artifacts/02-thumbnail-multiselect.png`
- 右クリックメニュー：`/opt/cursor/artifacts/03-context-menu-clear-and-prelabel.png`
- ダイアログ既定「清單中已選的 3 張」：`/opt/cursor/artifacts/04-dialog-list-selected-3.png`
- プレラベル草稿：`/opt/cursor/artifacts/05-prelabel-result.png`
- 修正前、受け入れ後もバッジが「未標注」：`/opt/cursor/artifacts/05b-after-accept-drafts.png`
- 消去確認：`/opt/cursor/artifacts/06-clear-selected-confirm.png`
- 消去後：`/opt/cursor/artifacts/07-after-clear.png`
- Ctrl+Z 後：`/opt/cursor/artifacts/08-after-undo.png`
- 開き直し後バッジ NG、ツールバー「AI 預標」：`/opt/cursor/artifacts/11-badges-after-reload-ng.png`
- 受け入れ前、001 が「未標注」：`/opt/cursor/artifacts/13-draft-before-accept.png`
- 受け入れ後、001 が直ちに「NG」：`/opt/cursor/artifacts/14-badge-ng-after-accept.png`
- 操作録画：`/opt/cursor/artifacts/thumbnail-multiselect-clear-and-badge-refresh.mp4`

## 制限

- この VM の実画面は 1024×768。GUI 確認は最大化ウィンドウで行った。1920×1080、1600×900、120% 拡大は WPF レイアウトテストで確認し、その物理解像度では操作していない。
- UI 文言は繁体字中国語。英語／日本語の UI リソースはないため、ツールバーは「AI 預標」のまま。
- インポートできたサンプルは 3 枚で、複数選択の GUI 確認はその 3 枚で行った。
- ネイティブ C++ は変更していない。
