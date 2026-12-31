# 2026-12-31 自動ピクセルラベル付けへの名称変更と自動アノテーション文書の更新

[繁體中文](2026-12-31-auto-pixel-label-rename.md) · [English](2026-12-31-auto-pixel-label-rename.en.md) · [日本語](2026-12-31-auto-pixel-label-rename.ja.md)

- 日時：2026-12-31 10:36–10:38（台北時間 UTC+8）
- ベース：`origin/main` `d6cd112`
- ブランチ：`ui/rename-anomaly-prelabel`
- テスト対象コミット：`6f884c9`
- 環境：Linux、.NET SDK 10.0.405、ビルドオプション `-p:EnableWindowsTargeting=true`

## 変更内容

- 「本機特徵貼邊預標（免訓練草稿）」を「自動像素標記（免訓練，CPU）」（自動ピクセルラベル付け（学習不要・CPU））に変更し、ステータスメッセージ、ツールチップ、組み込みヘルプ、3 言語の README、その他の文書を更新しました。
- コンボ表示を `[本地可用] 本機特徵貼邊預標（免訓練草稿）（不規則遮罩）` から `[本地可用] 自動像素標記（免訓練，CPU）（不規則遮罩）` に変更しました。
- 内部の提供元 ID `local-edge-feature-mask`、クラス、設定キーは変更していません。
- `docs/AUTO_LABELING.md` と英語版・日本語版を現在のコードに合わせて更新しました。SAM 2.1／HQ-SAM 2 と局所切り抜き、ローカル Ollama のセグメンテーション下書き、クラウド推奨一覧は統合済みです。MM-Grounding-DINO と YOLOE-26 はカタログとインターフェースのみで、アプリでは実行できません。3 言語すべてに、コード、重み、クラウドサービスのライセンスと公式情報の表を追加し、確認できないものは未確認としました。README、OVERVIEW、組み込みヘルプにある同じ古い記述も修正しました。

## ビルド

| プロジェクト | エラー | 警告 |
| --- | --- | --- |
| `VzAiStudio.App` | 0 | 17 |
| `VzAiStudio.Tests` | 0 | 0 |
| `VzAiStudio.HeadlessTests` | 0 | 0 |
| `VzAiStudio.CoreHostTests` | 0 | 0 |

ビルド警告は変更前と同じで、`VzAiStudio.App` の 17 件は既存の警告です。

## テスト

| テスト | 変更後 | 変更前（`d6cd112`） |
| --- | --- | --- |
| `VzAiStudio.CoreHostTests` | 39 成功、0 失敗、0 スキップ | 38 成功、0 失敗、0 スキップ |
| `VzAiStudio.HeadlessTests` | 79 成功、11 失敗、1 スキップ（計 91） | 79 成功、11 失敗、1 スキップ（計 91） |

新しいテスト `AutoPixelLabelDisplayNameTests.LocalEdgeFeatureMask_ShowsNewDisplayName_AndKeepsProviderId` は成功しました。新しい表示名、コンボ表示、変更されていない提供元 ID を確認しています。

ヘッドレステストの 11 件の失敗はすべて、LibTorch を含む `VzAiStudio.Native` がないことが原因です。内訳は `WorkstationSdkParityTests` 6 件、`LatencySizeAndCompareTests` 4 件、`MultiModelStressTests` 1 件です。スキップされた 1 件は CUDA テストです。失敗とスキップの項目は変更前と完全に同じで、新しい失敗はありません。

文字列検索：対象の変更を確認した時点で、バージョン管理されている作業ツリーには、古い中国語名と採用されなかった中間名称は 0 件でした。本報告では名称変更を説明するためにのみ旧名称を引用しています。別機能の「貼邊框選」「貼邊點選」ツールの名称は変更していません。

## ライセンス記録

`THIRD_PARTY_NOTICES` には SAM／MobileSAM／EfficientSAM が記載されていますが、SAM 2.1、HQ-SAM 2、Ollama と Qwen、MM-Grounding-DINO、YOLOE-26、クラウドサービスはまだ記載されていません。今回の変更でこれらのモデルは追加しておらず、アプリが自動でダウンロードすることもありません。`THIRD_PARTY_NOTICES` は変更しておらず、重みも追加していません。

## 制限

- Windows で `VzAiStudio.Tests` を実行しておらず、WPF 画面も操作していません。
- ライセンスは公式の公開情報で確認しました。LocateAnything-3B など確認できなかった項目は、文書内で未確認としています。
- Ollama、クラウド、SAM モデルの推論は実行していません。
