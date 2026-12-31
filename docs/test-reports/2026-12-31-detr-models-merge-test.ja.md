# 2026-12-31 DETR モデルブランチ統合のビルドおよびテスト報告

- 言語：[繁體中文](2026-12-31-detr-models-merge-test.md) | [English](2026-12-31-detr-models-merge-test.en.md) | [日本語](2026-12-31-detr-models-merge-test.ja.md)
- 索引に戻る：[テスト報告の索引](README.ja.md)

## 統合範囲

- **テスト日時**：2026-12-31 08:20–08:23（UTC+8）
- **テスト対象 Commit**：`2036f98`
- **環境**：Linux、.NET SDK 10.0.405、Debug。独立した Git ワークツリーを使用し、ユーザーの Windows PC は使用していません。
- `origin/main`（`a77d47b`）を基準に、`origin/merge/detr-models-into-main`（`7975561`）を通常のマージで統合し、マージコミット `dfe5864` を作成しました。競合はなく、双方の内容を保持しています。
- `stage5-detrfix`（`9853d97`）、`feature/detr-models`（`88b076e`）、元の `main` がすべて結果の祖先であることを確認しました。`feature/detr-models` を直接マージすると 2 ファイルで競合するため、事前に統合されていたマージブランチを使用しました。
- **以前取り消された変更の復元**：`stage5-detrfix` は `1700ecb` で取り消されていました。統合直後の `VzAiStudio.Tests` のビルドでは、3 件のコンパイルエラー（`RunJitDeviceGraphSelfTest` が存在しない、`RunDetrSelfTest` の引数が一致しない）が発生しました。`2036f98` で残りの 16 ファイルに、デバイス修正、C# とネイティブ側の接続、タイムアウト処理、スクリプトを復元しました。`main` のメモリ上での学習機能と、新しいデバイス書き換えコードは保持しています。

## ビルド結果（修正後）

| プロジェクト | 警告 | エラー |
| --- | --- | --- |
| `VzAiStudio.App` | 17（既存のプラットフォーム警告および関連する解析警告） | 0 |
| `VzAiStudio.Tests` | 0 | 0 |
| `VzAiStudio.HeadlessTests` | 0 | 0 |

プロジェクトファイルの変更はありません。`EnableWindowsTargeting` はコマンドラインでのみ指定し、net11 は追加していません。元の `main` に対する変更に、禁止されているベンダー名は見つかりませんでした。

## テスト結果

| テスト | 合格 | 失敗 | スキップ | 合計 |
| --- | --- | --- | --- | --- |
| `VzAiStudio.HeadlessTests`、フィルター `CoreHostTests` | 0 | 0 | 0 | 0（該当するテストなし） |
| `VzAiStudio.HeadlessTests`、フィルター `Detr\|OnScreenKeyboard\|FlowCardInteraction\|AutoLabeling2026` | 63 | 0 | 0 | 63 |
| 独立した `VzAiStudio.CoreHostTests` プロジェクト、全テスト | 38 | 0 | 0 | 38 |
| `VzAiStudio.HeadlessTests`、追加の全テスト実行 | 79 | 11 | 1 | 91 |

- フィルターで実行した 63 件は、スクリーンキーボード 45 件とフローカード 18 件です。このヘッドレスプロジェクトには、名前が DETR または AutoLabeling2026 に一致するテストはありません。
- DETR と 2026 自動アノテーションは、独立した `VzAiStudio.CoreHostTests` で検証しました。DETR カタログ 4 件、DETR エクスポート 4 件、自動アノテーション 7 件、外部アノテーションの往復 7 件、学習キャッシュと混在形式 16 件が、すべて合格しました。
- 追加で実行したヘッドレスの全テストでは、11 件が失敗しました。いずれも LibTorch を含む `VzAiStudio.Native` が見つからないことが原因です。CUDA テスト 1 件は、ネイティブ DLL が読み込まれなかったためスキップされました。各テスト群には重複があるため、件数は合算していません。

## 実行コマンド

```bash
export PATH="/workspace/tools-pwsh:$PATH"
dotnet build src/VzAiStudio.App/VzAiStudio.App.csproj -c Debug -p:EnableWindowsTargeting=true
dotnet build tests/VzAiStudio.Tests/VzAiStudio.Tests.csproj -c Debug -p:EnableWindowsTargeting=true
dotnet build tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj -c Debug -p:EnableWindowsTargeting=true
dotnet test tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj -c Debug -p:EnableWindowsTargeting=true --no-build --filter CoreHostTests
dotnet test tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj -c Debug -p:EnableWindowsTargeting=true --no-build --filter "Detr|OnScreenKeyboard|FlowCardInteraction|AutoLabeling2026"
dotnet test tests/VzAiStudio.CoreHostTests/VzAiStudio.CoreHostTests.csproj -c Debug -p:EnableWindowsTargeting=true
dotnet test tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj -c Debug -p:EnableWindowsTargeting=true --no-build
```

## 制限と今後の確認

- この Linux 環境には CMake と C++ コンパイラーがないため、ネイティブ C++ DLL はビルドしていません。Windows WPF の UI テストと RTX 2080 Ti の実機テストも未実施です。`VzAiStudio.Tests` はビルドのみで、実行していません。
- Windows では、まずネイティブ DLL を再ビルドし、検出学習画面を開いて新しい DETR アーキテクチャを選択できることを確認してください。
- RTX 2080 Ti でのみ確認できる項目：RT-DETR／D-FINE の重みを読み込み、CUDA 推論と少数画像でのファインチューニングを行い、デバイス不一致や `invalid vector subscript` が発生しないことを確認します。CPU モードが引き続き使用できることも確認してください。
