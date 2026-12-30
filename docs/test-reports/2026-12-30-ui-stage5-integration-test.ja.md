# 2026-12-30 全体 UI・Stage 5 統合テスト

[繁體中文](2026-12-30-ui-stage5-integration-test.md) · [English](2026-12-30-ui-stage5-integration-test.en.md) · **日本語**

[テスト報告一覧に戻る](README.ja.md)

**結論：** クラウド Windows での統合ビルドはエラー 0 件でした。自動テストは 1,128 件合格、失敗 0 件、スキップ 1 件です。ローカルの GPU 搭載 PC で CUDA ビルドを完了し、統合後の修正を確認しました。

## テスト情報と統合範囲

テスト対象は `18f80a5` で、コミット日時は 2026-12-30 14:53（UTC+8）です。8 つの UI 機能ブランチ、`stage5-nightly3`、`stage5-sdk-samples`、`stage5-cpustress`、`feature/detr-export`、およびドキュメントを統合しています。元の記録には、このテストの正確な開始・終了時刻は記載されていません。

| 分類 | ブランチ | マージコミット |
| --- | --- | --- |
| UI | `ui/flow-node-train-infer` | `71747c2` |
| UI | `ui/onscreen-keyboard` | `8b72362` |
| UI | `ui/rules-compliance` | `b7283f2` |
| UI | `ui/train-curve-metrics` | `751de76` |
| UI | `ui/statusbar-memory` | `1073541` |
| UI | `ui/gallery-thumbs-fastswitch` | `46d5751` |
| UI | `ui/annot-toolbar-splitter` | `e28dea3` |
| UI | `ui/image-source-memory-train` | `2d87b15`、`d54aeca` |
| Stage 5 | `stage5-nightly3` | `9a60fc3` |
| Stage 5 | `stage5-sdk-samples` | `ef2588e` |
| Stage 5 | `stage5-cpustress` | `4b1ed66` |
| DETR | `feature/detr-export` | `95e33a1` |
| ドキュメント | `main` (`74eb713`, `64ab35b`) | `b3aa8a0`, `18f80a5` |

Git の履歴では、`stage5-detrfix` が `54dc79d` でマージされ、その後 `1700ecb` でこのマージが取り消されています。

## ビルドとテストの結果

| 環境 | 項目 | 結果 |
| --- | --- | --- |
| クラウド Windows（CPU のみ） | Debug ビルド | エラー 0 件、ターゲット `net10.0-windows`。 |
| クラウド Windows（CPU のみ） | 自動テストスイート | **1,128 件合格、失敗 0 件、スキップ 1 件**。スキップしたのは CUDA 専用テストで、仮想マシンが CPU のみのためです。 |
| `DESKTOP-VBD690S`（Windows 10, RTX 2080 Ti） | CUDA ネイティブ DLL | VS 18 Insiders CMake と LibTorch（`D:\third_party\libtorch`）で `VzAiStudio.Native.dll` をビルドしました。サイズは 1,833,984 バイトです。 |
| `DESKTOP-VBD690S`（Windows 10, RTX 2080 Ti） | `VzAiStudio.App.exe` | ビルドエラー 0 件。 |

## 統合後の修正

以下の修正は統合コミットの後にコミットされ、`DESKTOP-VBD690S` で確認しました。これらの結果は `18f80a5` 自体のテストとは別です。

| コミット | コミット日時（UTC+8） | 修正内容 |
| --- | --- | --- |
| `a7a0b69` | 2026-12-30 16:23 | 起動時のクラッシュを修正：`ImageMemoryLoadPercent` のバインディングを `Mode=OneWay` に変更。 |
| `f9d2a59` | 2026-12-30 16:29 | 注音の `SendInput` を修正：x64 の `INPUT` 共用体を 40 バイトに補完。 |
| `665f623` | 2026-12-30 16:30 | 無効状態の Roboflow プレースホルダー項目を追加。 |
| `f1616cf` | 2026-12-30 16:32 | スクリーンキーボードを 120 DIP 超ドラッグすると吸着が解除されるようにし、閉じるボタンを追加。 |
| `04f53bf` | 2026-12-30 16:38 | 保存確認ダイアログが誤って表示される問題を修正。 |
| `ce40e2a` | 2026-12-30 16:46 | フロー領域とワークスペースの間にスプリッターを追加し、サムネイルを 56×56 のコンパクト表示に変更。 |
