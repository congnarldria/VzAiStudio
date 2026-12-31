# 2026-12-31 main に既存だった 4 件のテスト失敗の修正

[繁體中文](2026-12-31-main-preexisting-test-fixes.md) · [English](2026-12-31-main-preexisting-test-fixes.en.md) · [日本語](2026-12-31-main-preexisting-test-fixes.ja.md)

[テスト報告一覧へ戻る](README.ja.md)

- 時刻：2026-12-31 15:10–17:20（台北時間 UTC+8）
- 基底：`origin/main` `d4ab2d8`
- 作業ブランチ：`test/fix-main-preexisting-failures`
- 製品修正コミット：`19880c3`
- 環境：クラウド Windows、CPU のみ、画面 1024×768（作業領域 1024×728）、.NET SDK 10.0.405、LibTorch CPU

## 範囲

`main` で再現する既存の失敗 4 件を修正した。テストのスキップや削除は行わず、ベンダー表記スキャンの範囲も狭めていない。ネイティブ C++ は変更していない。

## 4 件の原因と修正

### 1. `UiVendorStringScanTests.UiAndUserFacingFiles_DoNotContainVendorMarks`

基準実行で一致したのは、利用者向けテスト報告 3 件だけだった。

- `docs/test-reports/2026-12-31-old-branches-merge-and-name-cleanup.md`
- `docs/test-reports/2026-12-31-old-branches-merge-and-name-cleanup.en.md`
- `docs/test-reports/2026-12-31-old-branches-merge-and-name-cleanup.ja.md`

一致したのは、報告に書かれた内部ファイル名である。その名前にはスキャン一覧上の旧アノテーション表記が含まれる。これらの報告は `docs` 配下にあり、全文がスキャンされるため失敗した。UI 文字列、`README.md`、製品の文字列リテラルには一致しなかった。

修正：報告内の内部ファイル名を「旧アノテーション取り込みサービス」「Labelme と旧アノテーション取り込みテスト」のような中立な記述に置き換えた。禁止一覧とスキャン範囲は変えていない。あわせて `README.en.md` と `README.ja.md` に残っていた旧モデル拡張子の表記を削除し、`README.md` の書き方に揃えた。内部の型名と形式判定は残している。`.cs` は文字列リテラルだけをスキャンするためである。

### 2. `OnScreenKeyboardModeWpfTests.DraggingAndRefocusingSameInput_PreservesModeAndShift(ChineseZhuyin, detached: False)`

基準の失敗：`Expected: 24.11666666666656,87`、`Actual: 24,87`。注音のフルキーボードはこの VM の幅 1024 の作業領域をほぼ埋めるため、自動配置の Left が小数にクランプされる。WPF は `Window.Left` / `Top` をデバイスピクセルへ揃える。サービスは揃える前の計算座標を自動配置点として保存していた。短いドラッグのあと、吸着判定はすでに揃えられた実際のウィンドウ座標を読み、差は 1 DIP 未満だった。この断言時点で入力モード自体は失われていない。

修正：配置後とドラッグ終了後に、ウィンドウの実際の `Left` / `Top` を記録する。これは製品側の座標記録の不具合であり、テスト環境の誤判定ではない。

### 3. `OnScreenKeyboardTests.Keyboard_FitsAndDoesNotCoverField_OnTargetDisplays(1600, 900, 1.2)`

基準の失敗：`鍵盤覆蓋輸入欄：scale=1.2 field=(666.67,355) kb=(573.33,230,760,480)`。1600×900、120% では作業領域がおよそ 1333×710 になる。フルキーボードの見積もりは 760×480 である。中央の入力欄の左右には、そのキーボードを置く幅がない。高さを 480 のままにすると、キーボードは入力欄に重なる。

修正：中央の欄の横にキーボードを置けないときは、欄の上または下に収まる高さまで縮める。幅は大千配列の 1 行目が入る大きさを保つ。実際のキーボードウィンドウは、この見積もりサイズへ `ScaleTransform` を適用する。欄の近くに置けない場合、`PlaceNearField` は作業領域の隅と上下端も試す。これは製品の配置不具合である。

この VM の画面は 1024×768 だけで、1600×900 には切り替えられない。1600×900、120% は上記の単体テストで確認した。実画面では 1024×768 で新規プロジェクトを開き、注音キーボードが作業領域内に収まり、サイズ 558×356 で、プロジェクト名欄を覆わないことを確認した。

### 4. `PersistentFlowEmbeddedWorkspaceTests.EmbeddedWorkspaces_ConstructAndLayout_WithoutExceptionsOrBindingErrors`

基準の失敗は、`BindingExpression path error: 'IsChecked' property not found on 'object' ''Expander'` が 3 件だった。ダークテーマの Expander 見出しテンプレートは、矢印条件を `{Binding IsChecked, RelativeSource TemplatedParent}` にしていた。このテンプレートの TemplatedParent は内側の `ToggleButton` ではなく `Expander` なので、バインドが失敗する。影響するのは分割ワークスペースの学習タブにある 2 つの Expander と、判定ワークスペースの 1 つの Expander である。

修正：矢印条件を祖先 `Expander` の `IsExpanded` にバインドする。これは製品のバインド不具合である。実画面では分割の学習タブで Expander を開き、垂直反転や水平反転などの実際の項目が表示された。

## ビルドとテスト

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-windows.ps1 -Configuration Debug
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Debug --no-build
dotnet test tests\VzAiStudio.CoreHostTests\VzAiStudio.CoreHostTests.csproj -c Debug
```

| 項目 | 修正前（`d4ab2d8`） | 修正後（`19880c3`） |
| --- | --- | --- |
| `scripts/build-windows.ps1 -Configuration Debug` | 成功、エラー 0 | 成功、エラー 0 |
| `VzAiStudio.Tests` | 1160 成功、6 失敗、0 スキップ、合計 1166、54 分 38 秒 | 1166 成功、0 失敗、0 スキップ、合計 1166、56 分 52 秒 |
| `VzAiStudio.CoreHostTests` | 47 成功、0 失敗、0 スキップ | 47 成功、0 失敗、0 スキップ |

修正前の失敗 6 件：

1. 上記の既存失敗 4 件
2. `DefectSynthTests.PythonSmoke_MockTrainAndInfer_SmallImages`：当時の環境に Pillow がなく、`ModuleNotFoundError: No module named 'PIL'`。基準実行のあとで、現在のユーザーに Pillow 13.0.0 を入れた。修正後の全件実行でこのテストが通ったのは環境を補った結果であり、今回の製品修正の結果ではない。
3. `P0ProjectSwitchAndWindowRegressionTests.SwitchActiveProject_DoesNotOverwriteNewProjectFlowOrArchiveItsNodes`：全件実行で失敗し、メッセージは「工程 B 的判定檔被封存」。同じ基準で単独再実行すると成功した。修正後の全件実行でも成功した。今回指定された 4 件には含まれず、この製品コードも変更していない。

修正後、関連する指定テストは先に 17/17 成功し、そのあと上表の全件を実行した。

報告ファイルを書いたあと、`UiVendorStringScanTests.UiAndUserFacingFiles_DoNotContainVendorMarks` をもう一度実行し、1/1 成功した。

## 実画面

- フローバーは上部に固定され、分割ノードは埋め込みワークスペースで開き、「返回主流程」ボタンはない。
- 1024×768 では、新規プロジェクトの注音キーボードが全体表示され、名前欄を覆わない。
- 分割の学習タブにある「資料增強設定」は展開でき、実際のチェックボックスが見える。
- この VM では 1600×900 や 120% の実画面を出せない。そのサイズは単体テストで確認した。

## 未実施

- 実画面での 1600×900、1920×1080、120% 操作
- ネイティブ C++ の変更（今回は変更なし）
