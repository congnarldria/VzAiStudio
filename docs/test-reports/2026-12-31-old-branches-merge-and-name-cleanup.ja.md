# 2026-12-31 旧ブランチの統合と第三者商用ソフトウェア名の削除

- 日付：2026-12-31（台北時間 UTC+8）
- ベース：`origin/main` `74565f7`
- 作業ブランチ：`merge/old-branches-vzu16`
- 環境：Linux クラウド環境、.NET SDK（`$HOME/.dotnet/dotnet`）、ビルドオプション `-p:EnableWindowsTargeting=true`
- Windows および GPU では実行していません。所有者の PC `DESKTOP-VBD690S` には触れていません。

## 1. 旧ブランチの統合

すべてのリモートブランチを `git rev-list --count origin/main..origin/<ブランチ>` で確認し、`main` より先行しているのは次の 5 本だけでした。

| ブランチ | ブランチのコミット | マージコミット | 競合と解決 |
| --- | --- | --- | --- |
| `cursor/vzmodel-decision-pipeline-1011` | `11fca0c` | `6331949` | 9 ファイルの add/add 競合（ルールツリー JSON、ネイティブ段階推論バックエンド、画像バッファ、`.vzmodel` のドキュメント／JSON／パッケージ／ランタイム、切り抜きビューモデル、ランタイムテスト）。ブランチ側は旧版で、`main` はその後同じ機能を再実装し拡張しています（例：`CropPoint`／`MaskComponent` は `CropMaskModels.cs` へ移動、BMP の 4 バイト整列 stride は `main` で追加）。すべて `main` を採用しました。マージ後の内容は `main` と同じです。 |
| `cursor/agpl-opensource-prep-070f` | `437235e` | `c34f3a7` | `.gitignore`、`LICENSE`、`README.md`、`THIRD_PARTY_NOTICES` が競合。この変更は PR #2（`9da802b`）で既に `main` に入っていました（`git cherry` で適用済みと判定）。ブランチ側は古い（`LICENSE` に前文あり、`.gitignore` に後から追加された無視ルールがない）ため、すべて `main` を採用しました。 |
| `cursor/post-public-followups-070f` | `87a3235` | `9091b3d`、および 1 ファイルを戻す `384b957` | `NOTICE` と `README.md` は `main` を採用。`AboutDialog.xaml.cs` は両側の using を統合。`VzAiStudio.App.csproj` は `main` の既存のドキュメントコピー項目を残し、出力先へコピーする `LICENSE` と `NOTICE` を追加しました。ブランチ側で今も有効な内容は取り込みました：「バージョン情報」ダイアログの AGPL-3.0「著作権とライセンス」欄と「ライセンス条項を表示」ボタン、ヘルプメニューの「ライセンス条項 (AGPL-3.0)...」、実画像テストのサンプルを環境変数 `VZ_REAL_SCREW_SAMPLE` で指定する変更、`Native/README.md` の一般化した記述。`BOT交接計劃.md` は自動マージでブランチ側の削減版（`main` で後から追加された実測記録が欠けている）になったため、`384b957` で `main` 版に戻しました。 |
| `cursor/agpl-license-exception-070f` | `63f5c49`、`fd81993`、`d609dec` | `30a2859` | `THIRD_PARTY_NOTICES` が競合。リンク例外は PR #4（`f6c9b7a`）で既に `main` に入っており、ブランチ側には `main` で後から追加された第三者表記がないため `main` を採用しました。ライセンスは AGPL-3.0 とリンク例外のままで、矛盾する記述はありません。 |
| `UItest` | `fb12dc4` | `a7e8b4d` | 競合なし。元のテスト記録 `docs/uitest-2026-12-29.md` を追加します。同じテストは `docs/test-reports/2026-12-29-windows-cpu-gui-test.md` にまとめられており、元の記録は履歴資料として残します。 |

マージ後、`git merge-base --is-ancestor` で上記 5 本すべてが HEAD の祖先であることを確認しました。リモートブランチは削除しておらず、履歴も書き換えていません。

## 2. 第三者商用ソフトウェア名の削除

コミット `dd11b8b`。変更したファイル：

- UI：`src/VzAiStudio.App/Views/AboutDialog.xaml`（3 か所の記述を「独自開発のソフトウェア」「他のソフトウェアでは読み込めない」に変更）、`src/VzAiStudio.App/Views/ReferenceLinksDialog.xaml` と `.xaml.cs`（外部ベンダーのリンク 7 件を、VzAiStudio の公開ドキュメントへのリンク 7 件に置き換え：自動ラベリング、SAM、外部ラベリングツール、プロジェクト形式、CPU 実行、C# 二次開発、テストレポート索引）、`src/VzAiStudio.App/Views/MainWindow.xaml.cs`（サンプルプロジェクトのメッセージ）。
- コメント：`MainViewModel.Flow.cs`、`VzInferenceRunner.cs`、`VzModelDocuments.cs`、`StudioFormat.cs`、`AutoTilingEngine.cs`、`AqlabelImportService.cs`、`AnnotationTransferDialogs.cs`。
- ドキュメント：`src/VzAiStudio.Native/README.md`、`BOT交接計劃.md`（外部リンクとインストールパスを含み、「参考ソフトウェア」などの中立的な表現に変更）、`docs/uitest-2026-12-29.md`、`tools/acceptance/README_驗收.md`。
- スクリプト：`tools/acceptance/accept_2080ti.ps1` のアクセス禁止パスを、同じフォルダーパスを文字コードから組み立てる方式に変更しました。PowerShell で組み立て結果が元のパスと完全に一致すること（長さ 23）を確認し、スクリプトの解析エラーは 0 件で、保護動作は変わりません。
- テスト：`UiVendorStringScanTests.cs` の禁止語を Unicode エスケープで記述し、「バージョン情報」ダイアログ、参考資料ウィンドウ、`MainWindow.xaml.cs`、`docs/help/index.html` の除外を解除しました。`SdkPhase15Tests.cs` と `Phase14ToolsTests.cs` の名称チェックのアサーションもエスケープ文字列に変更し、チェック内容は同じです。`PackageRenderLabelmeAqlabelTests.cs` のコメントも変更しました。

互換性の維持：旧版アノテーション拡張子の形式検出（独自バイナリのスキップ）、他ソフトウェアのモデルパッケージ拡張子の読み込み拒否、関連する型名は変更していないため、旧データの読み込みと拒否の動作は従来どおりです。

最終確認：指定された第三者商用ソフトウェア名（中国語名、英語名、空白を含む表記）を大文字小文字を区別せず作業ツリー全体で検索した結果は 0 件です。単語境界なしで英語名の 1 つを検索した場合のみ、無関係な識別子 `OpenRouterPaidId`（同じ文字列を含む）が一致します。

## 3. ビルドとテスト

| プロジェクト | 結果 |
| --- | --- |
| `src/VzAiStudio.App/VzAiStudio.App.csproj` | ビルド成功、エラー 0、警告 17（変更していない `AutoLabeling`、`Hardware` ファイルにある既存の CA1416 Windows プラットフォーム API 警告と CS9191 警告） |
| `tests/VzAiStudio.Tests/VzAiStudio.Tests.csproj` | ビルド成功、エラー 0、警告 0 |
| `tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj` | ビルド成功、エラー 0、警告 0 |
| `tests/VzAiStudio.CoreHostTests/VzAiStudio.CoreHostTests.csproj` | ビルド成功、エラー 0、警告 0 |

| テスト | 結果 | ベースライン（`origin/main` `74565f7`） |
| --- | --- | --- |
| `VzAiStudio.CoreHostTests` 全体 | 38 成功、0 失敗、0 スキップ | 38/38 成功 |
| `VzAiStudio.HeadlessTests` 全体 | 79 成功、11 失敗、1 スキップ（合計 91） | 79 成功、11 失敗、1 スキップ |

ヘッドレステストの 11 件の失敗はすべて「找不到含 LibTorch 的 VzAiStudio.Native。請先建置原生引擎並複製到測試輸出目錄。」（LibTorch を含むネイティブライブラリが見つからない）です（`WorkstationSdkParityTests` 6 件、`LatencySizeAndCompareTests` 4 件、`MultiModelStressTests` 1 件）。スキップ 1 件は CUDA 版のワークステーションと SDK の一致テストです。ベースラインと同じで、新たな失敗はありません。

`src/VzAiStudio.Native` では `74565f7` と比べて `README.md` のみが変更され、C++ ソースファイルの変更はありません。

## 4. 制限

- WPF テストプロジェクト `VzAiStudio.Tests` は Linux では実行できません（Windows Desktop ランタイムがないため）。ビルドのみ行いました。ベンダー名スキャンのテストは Windows で実行して確認する必要があります。
- Windows の画面で「バージョン情報」ダイアログと参考資料ウィンドウを開いて外観を確認することはしていません。
- ネイティブ C++ DLL のビルドと GPU テストは行っていません。
