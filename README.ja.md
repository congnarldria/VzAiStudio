# VzAiStudio

バージョン 0.1.0.0

言語： [繁體中文](README.md) · [English](README.en.md) · [日本語](README.ja.md)

自動アノテーション：現状と方向： [OVERVIEW.md](OVERVIEW.md) · [English](OVERVIEW.en.md) · [日本語](OVERVIEW.ja.md)

VzAiStudio は独自開発の Windows 産業用ビジョン作業端末です。ねじなどの部品について、欠陥検査、アノテーション、学習、推論を行います。構成は C# WPF（`net10.0-windows`）、C／C++ のネイティブ DLL、LibTorch C++ です。

本プログラムは独自開発の作業端末です。外部のライセンスロックは含まず、`.vfmodel` の読み書きもしません。モデル形式とプロジェクト形式は VzAiStudio 独自です。

## 開発方法

本プロジェクトのコードはすべて AI が書いたもので、人が書いたコードはありません。仁杰（congnarldria）が要件、意思決定、実機テストを担当しています。

- 開発ツール：Cursor の Grok Build クラウドエージェント、および Grok Bot。
- 使用モデル：主に Grok（grok-4.7 シリーズ）、少量の Claude（claude-opus-5-5）。作者の Cursor 請求書では、超過利用分のみモデル別に分かれており、その分で計算すると Grok が約 97%（US$122.23）、Claude が約 3%（US$3.38）です。プラン内の利用分はモデル別に分かれていません。
- 本プロジェクトは 2026-12-23 に開発を開始し、期間中は月額 US$200 の Cursor Ultra プランを使用しています。
- 作者の 2026 年 7 月から 12 月までの Cursor 請求額の累計は US$665.37 で、本プロジェクト以外のプロジェクトも含みます。

## ライセンス

Copyright (C) 2026 仁杰 盧 (congnarldria)

本プロジェクトは **GNU Affero General Public License v3.0（AGPL-3.0）** で公開しています。全文は [`LICENSE`](LICENSE)、著作権表示は [`NOTICE`](NOTICE) を参照してください。

AGPL-3.0 に従い、本プログラムを複製、改変、再配布できます。本プログラムを改変し、利用者がネットワーク経由で操作できるようにする場合、第13条に基づき、それらの利用者へ対応するソースコードを提供する必要があります。

NVIDIA CUDA Toolkit の再配布可能な実行時コンポーネント、cuDNN、TensorRT（使用する場合）、および LibTorch／PyTorch C++ バイナリ（CUDA ビルドを含む）とのリンク、結合、同時配布に関する追加許可は [`AGPL-LINKING-EXCEPTION.md`](AGPL-LINKING-EXCEPTION.md) を参照してください。この例外は著作権が 仁杰 盧 に属するコードにのみ適用されます。

第三者コンポーネントとライセンスは [`THIRD_PARTY_NOTICES`](THIRD_PARTY_NOTICES) を参照してください。LibTorch などの実行時依存は本リポジトリに含めません。ビルド時に各自で導入してください。

Windows のクラウド環境や GPU のないマシンでは、[`scripts/setup-windows.ps1`](scripts/setup-windows.ps1) で .NET 10 SDK、Visual Studio 2022 Build Tools（MSVC／Windows SDK）、CPU 版 LibTorch 2.9.1 を導入し、[`scripts/build-windows.ps1`](scripts/build-windows.ps1) でネイティブ DLL とソリューションをビルドできます。ターゲットフレームワークは `net10.0-windows` のままです。

現場の部品画像、データセット、モデル重み、`.env` のキーは git に入れないでください。該当する拡張子とディレクトリは [`.gitignore`](.gitignore) に書いてあります。

## 自動アノテーション

セグメンテーションのアノテーションでは、現在の画像、番号範囲、または無作為抽出に対して画素単位のマスク下書きを作れます。人が「接受草稿」（下書きを採用）を押したあとでのみ、正式ラベルへ書き込みます。接続済みのローカル提供元は、このプロジェクトで学習済みのセグメンテーションモデルと、「自動ピクセルラベル付け（学習不要・CPU）」です。ライン PC は画像を LAN の自動アノテーションゲートウェイへ送ることもできます。ホスト側は現状、「自動ピクセルラベル付け」だけを実行します。OpenRouter の無料／有料の下書きは提供済みです。既定のエンドポイントは OpenRouter で、別の OpenAI 互換 Base URL も指定できます。視覚モデルが返すのは欠陥枠だけで、マスクは SAM、または各枠内の「自動ピクセルラベル付け」から作ります。API キーが未設定のときは、画面に「尚未設定 API 金鑰」と出て設定画面へ案内します。各プロジェクトで最初に画像を送る前に同意を求めます。ローカル Ollama のセグメンテーション下書きは接続済みです（Ollama の起動とモデルのダウンロードは自分で行います。既定は `qwen3-vl:8b-instruct`）。MM-Grounding-DINO と YOLOE-26 はカタログとインターフェースのみで、現在は実行できません。視覚言語モデルの候補枠は、ローカルまたは利用者が入力した OpenAI 互換エンドポイントで出せます。候補枠はアノテーション枠へ自動では書き込みません。顧客画像は可能な限りローカル経路に留めてください。用途、設定、手順、制限の全文は [`docs/AUTO_LABELING.ja.md`](docs/AUTO_LABELING.ja.md) です。

## 文書

- ローカル説明ページ：[`docs/help/index.html`](docs/help/index.html)
- 自動アノテーション：現状と方向：[`OVERVIEW.ja.md`](OVERVIEW.ja.md)
- 自動アノテーションの説明：[`docs/AUTO_LABELING.ja.md`](docs/AUTO_LABELING.ja.md)
- SAM インタラクティブアノテーション：[`docs/SAM_ANNOTATION.md`](docs/SAM_ANNOTATION.md)
- 外部アノテーションツール（X-AnyLabeling／ISAT）：[`docs/EXTERNAL_LABELING.md`](docs/EXTERNAL_LABELING.md)
- プロジェクト形式：[`docs/project-format.md`](docs/project-format.md)
- GPU なし／CPU のみの実行：[`docs/CPU_ONLY_GUIDE.md`](docs/CPU_ONLY_GUIDE.md)
- 複数モデルの CPU スレッド：[`docs/CPU_ONLY_GUIDE.md`](docs/CPU_ONLY_GUIDE.md) と `samples/VzAiStudio.FlowCli`
- C# 二次開発：[`docs/SECONDARY_DEVELOPMENT.md`](docs/SECONDARY_DEVELOPMENT.md)
- ネイティブ DLL：[`src/VzAiStudio.Native/README.md`](src/VzAiStudio.Native/README.md)
- YOLO11 検出とインスタンスセグメンテーション：[`docs/YOLO11.md`](docs/YOLO11.md)
- RT-DETR／D-FINE 検出：[`docs/DETR_DETECTION.md`](docs/DETR_DETECTION.md)
- PatchCore：[`docs/PATCHCORE.md`](docs/PATCHCORE.md)
- EfficientAD：[`docs/EFFICIENTAD.md`](docs/EFFICIENTAD.md)
- 推論レイテンシ：[`docs/LATENCY.md`](docs/LATENCY.md)
- テスト報告：[`docs/test-reports/README.ja.md`](docs/test-reports/README.ja.md)
- 変更記録：[`CHANGELOG.ja.md`](CHANGELOG.ja.md)
- ライセンス制限付き資産の除去ガイド：[`docs/授權受限資源移除指南.md`](docs/授權受限資源移除指南.md)
