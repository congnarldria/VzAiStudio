# VzAiStudio テスト報告

[繁體中文](README.md) · [English](README.en.md) · **日本語**

すべてのテスト完了後、このディレクトリに繁体字中国語（`.md`）、英語（`.en.md`）、日本語（`.ja.md`）の報告をコミットします。ファイル名は `YYYY-MM-DD-短いテーマ` とし、3 つの索引を更新します。報告には確認できる結果のみを記録し、スキップ、実行待ち、環境上の制約を明記します。

以下は新しい順です。日付と時刻はすべて台北時間（UTC+8）です。

| 日付（UTC+8） | 報告 | コミット | 範囲 | 環境 | 結果の概要 |
| --- | --- | --- | --- | --- | --- |
| 2026-12-31 07:58 | [2026-12-31 Windows 実機 WPF フローカード・キーボード・2026 自動アノテーション統合テスト](2026-12-31-windows-wpf-flowcard-keyboard-autolabel-tests.ja.md) · [繁體中文](2026-12-31-windows-wpf-flowcard-keyboard-autolabel-tests.md) · [EN](2026-12-31-windows-wpf-flowcard-keyboard-autolabel-tests.en.md) | `7b496f4` | フローカード操作、キーボードのドラッグ後モード保持、2026 自動アノテーション | Windows 10 `DESKTOP-VBD690S`（RTX 2080 Ti） | 83/83 件合格（失敗 0、スキップ 0、3 秒） |
| 2026-12-30 20:30–20:52 | [2026-12-30 クラウド Windows UI テスト](2026-12-30-cloud-windows-ui-test.ja.md) · [繁體中文](2026-12-30-cloud-windows-ui-test.md) · [EN](2026-12-30-cloud-windows-ui-test.en.md) | `ba01ed9` | プロジェクト、フロー、手動アノテーション、ステータスバー、スクリーンキーボード | クラウド Windows、CPU のみ。1920×1080、1600×900 | 主要操作は合格。英語キーボードのドラッグ後に注音へ戻る問題（2 回再現）。注音の実際の入力は未テスト |
| 2026-12-30 | [2026-12-30 スクリーンキーボード、ダークテーマの Expander、フローカード操作テスト](2026-12-30-keyboard-expander-flowcard-tests.ja.md) · [繁體中文](2026-12-30-keyboard-expander-flowcard-tests.md) · [EN](2026-12-30-keyboard-expander-flowcard-tests.en.md) | `e831036`, `9f00d13`, `42ef52f` | スクリーンキーボード、ダークテーマの Expander、フローカード操作 | Windows 10 `DESKTOP-VBD690S`、ヘッドレステスト | Windows 28/28 件合格。フローカードのヘッドレス 18/18 件、合計 51/51 件合格。フローカードの WPF テスト 9 件は実行待ち |
| 2026-12-30 | [2026-12-30 全体 UI・Stage 5 統合テスト](2026-12-30-ui-stage5-integration-test.ja.md) · [繁體中文](2026-12-30-ui-stage5-integration-test.md) · [EN](2026-12-30-ui-stage5-integration-test.en.md) | `18f80a5`; `a7a0b69`, `f9d2a59`, `665f623`, `f1616cf`, `04f53bf`, `ce40e2a` | 8 つの UI ブランチと Stage 5 の統合、およびその後の修正 | クラウド Windows（CPU のみ）、`DESKTOP-VBD690S`（RTX 2080 Ti） | 1,128 件合格、失敗 0 件、スキップ 1 件。ローカルの CUDA ビルド完了 |
| 2026-12-23 – 2026-12-30 | [2026-12-23～2026-12-30 の開発中テストと CPU 負荷テスト](2026-12-30-cpu-stress-and-development-tests.ja.md) · [繁體中文](2026-12-30-cpu-stress-and-development-tests.md) · [EN](2026-12-30-cpu-stress-and-development-tests.en.md) | `3b9d257` … `484274c` | CPU 負荷テスト、DETR、各開発段階の回帰テスト。未マージの DETR ブランチは別記 | Linux、クラウド Windows、RTX 2080 Ti など | CPU の合成負荷テストで 1000 ms 超は 0 件。その他はコミットごとに、当時の失敗と制約を含めて記載 |
| 2026-12-29 – 2026-12-30 | [Stage 5 夜間統合テスト（2026-12-29～2026-12-30）](2026-12-29-stage5-nightly-tests.ja.md) · [繁體中文](2026-12-29-stage5-nightly-tests.md) · [EN](2026-12-29-stage5-nightly-tests.en.md) | `b05a7bf`, `fdcd157`, `427adc6`, `9846967`, `ef6de34`, `3dfaf74` | Stage 5 夜間統合、DETR セルフテスト、CPU 学習 | クラウド Windows、GPU なし | `nightly3`：`VzAiStudio.Tests` 972 件合格。`cudafix2` と `nightly2` はそれぞれ性能テスト 1 件が初回に失敗し、再実行で合格 |
| 2026-12-29 | [2026-12-29 Windows CPU GUI 実機テスト](2026-12-29-windows-cpu-gui-test.ja.md) · [繁體中文](2026-12-29-windows-cpu-gui-test.md) · [EN](2026-12-29-windows-cpu-gui-test.en.md) | `0c675a4` / `fb12dc4` | GUI 全体の操作と CPU 学習 | Windows Server 2022、CPU のみ、1024×768 | ビルドと起動は成功。当時、複数の UI と評価の問題を発見 |
| 2026-12-28 | [2026-12-28 実際のねじ画像によるエンドツーエンド比較テスト](2026-12-28-real-screw-end-to-end-benchmark.ja.md) · [繁體中文](2026-12-28-real-screw-end-to-end-benchmark.md) · [EN](2026-12-28-real-screw-end-to-end-benchmark.en.md) | `3b9d257` + `83b1d71` | 実際の錆ねじとねじ山損傷ねじの学習、CPU／CUDA 推論の比較 | CPU のみと RTX 2080 Ti | 回帰テストは 2 回連続で 553/553 件合格。CPU と CUDA の出力は一致。サンプルが少なく、ねじ山のアノテーションに制約あり |
