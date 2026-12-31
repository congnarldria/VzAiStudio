# 2026-12-31 Windows 実機 WPF フローカード・スクリーンキーボード・2026 自動アノテーション統合テスト報告

- 言語：[繁體中文](2026-12-31-windows-wpf-flowcard-keyboard-autolabel-tests.md) | [English](2026-12-31-windows-wpf-flowcard-keyboard-autolabel-tests.en.md) | [日本語](2026-12-31-windows-wpf-flowcard-keyboard-autolabel-tests.ja.md)
- 目次へ戻る：[テスト報告一覧](README.ja.md)

## テスト概要

- **実施日時**：2026-12-31 07:58（UTC+8）
- **対象 Commit**：`7b496f4`（`origin/main`）
- **環境**：`DESKTOP-VBD690S`（Windows 10、RTX 2080 Ti、.NET 10 SDK、`net10.0-windows`）
- **ビルド結果**：`VzAiStudio.App.csproj` Debug ビルド **エラー 0 件**（既存のプラットフォーム警告 17 件、`VzAiStudio.App.exe` 生成）
- **テスト結果**：**83 件合格、0 件失敗、0 件スキップ**（所要時間 3 秒）

## 実行コマンド

```powershell
dotnet build src\VzAiStudio.App\VzAiStudio.App.csproj -c Debug --no-restore
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Debug --no-restore --filter "FlowCardInteraction|OnScreenKeyboardMode|OnScreenKeyboardEditing|AutoLabeling2026|Sam2BackendRouting"
```

## 検証範囲

1. **フローカード操作（`FlowCardInteraction`／`FlowCardInteractionWpfTests`）**：シングルクリックでの選択・ドラッグ（下部ワークスペースを切り替えず）、ダブルクリックでの埋め込みモジュール切り替え、ペアカードの左右個別オープンと一括ドラッグ／元に戻す、カード右上の学習・推論・停止アイコンのシングルクリック実行。
2. **スクリーンキーボードのモード保持と編集（`OnScreenKeyboardMode`／`OnScreenKeyboardEditing`）**：英語・記号モードでのドラッグ後（120 px 以内／超過）および同一入力欄へのフォーカス復帰時にモードと Shift 状態を保持し注音へ戻らないこと、1 段目右端の Backspace アイコン、注音候補選択バー（`選字 ↓`、`1–9`、`◀／▶`）、ブラシサイズや読み取り専用 ComboBox で自動表示しないこと、ダークテーマ `Expander` スタイル。
3. **2026 自動アノテーション統合（`AutoLabeling2026`／`Sam2BackendRouting`）**：SAM 2.1／HQ-SAM 2 の 3 出力 ONNX ルーティング、微小欠陥の局所クロップ拡大、ローカル Ollama Qwen3-VL の 0–1000 座標変換、2026 クラウド候補一覧、オープン語彙検出ブリッジ。

## 結論

Windows 実機での WPF およびコア単体テスト 83 件がすべて合格し、失敗・スキップはありませんでした。
