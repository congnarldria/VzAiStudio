# 2026-12-31 欠陥画像生成ツールのビルドとテスト

## 範囲

欠陥画像生成ツールを追加した。ローカル Ollama の画像判断、SD 1.5 inpainting／LoRA スクリプト、選別ウィンドウ、保持した合成画像のインポート／エクスポートを含む。正式な LoRA 学習と RTX 2080 Ti での生成は実行していない。

## 環境

- クラウド Windows、CPU のみ、`nvidia-smi` なし
- .NET SDK 10.0.405
- Python 3.12.10
- 比較基準：`origin/main`（`f804cf4`）

## 結果

| 項目 | 結果 |
|---|---|
| `scripts/build-windows.ps1 -Configuration Release` | 成功、エラー 0 |
| 新規 `DefectSynthTests` | 9/9 成功 |
| `python tools/defect_synth/smoke_test.py` | 成功（mock） |
| `VzAiStudio.CoreHostTests` | 47/47 成功 |
| `VzAiStudio.HeadlessTests` | 90 成功、1 スキップ（CUDA） |
| `VzAiStudio.YoloTests` | 4/4 成功 |
| `VzAiStudio.CpuShare.Tests` | 9/9 成功 |
| `VzAiStudio.SdkSample.Tests` | 6/6 成功 |
| `VzAiStudio.ClassWeight.Tests` | 8/8 成功 |
| `VzAiStudio.Tests` 全体 | 1159 成功、4 失敗 |

`VzAiStudio.Tests` の 4 件の失敗は、同じ VM の `origin/main` でも再現し、本ブランチとは無関係。

## 未実施

- 正式な LoRA 学習
- 正式な SD 1.5 推論
- ユーザーの RTX 2080 Ti 実機評価
