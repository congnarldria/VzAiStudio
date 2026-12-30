# Stage 5 夜間統合テスト（2026-12-29～2026-12-30）

[繁體中文](2026-12-29-stage5-nightly-tests.md) · [English](2026-12-29-stage5-nightly-tests.en.md) · **日本語**

[テスト報告一覧に戻る](README.ja.md)

出典：[docs/NIGHTLY_進度.md](../NIGHTLY_進度.md)。環境は GPU と `nvcuda.dll` のないクラウド Windows です。当時の記録では、CUDA の修正は RTX 2080 Ti で再確認が必要とされていました。サブセットは全体テストと重複する場合があるため、件数は合算していません。元のメモの一部は 2026-12-29 付けですが、以下の日時は記録したコミットを UTC+8 に変換したものです。記載のコミットは**結果を記録したコミット**です。

## 主要テストスイート

| ラウンド | 記録コミットと日時（UTC+8） | `VzAiStudio.Tests` |
| --- | --- | --- |
| `stage5-nightly3` | `3dfaf74` — 2026-12-30 11:24 | 972 件合格。失敗件数の記載なし |
| `stage5-nightly2` | `ef6de34` — 2026-12-30 09:49 | 932 件合格、1 件失敗、合計 933 件。54 分 12 秒 |
| `stage5-cudafix2` | `9846967` — 2026-12-30 08:29 | 初回：921 件合格、1 件失敗、合計 922 件 |
| `stage5-nightly`：cudafix と testfix のマージ後 | `427adc6` — 2026-12-30 06:46 | Release：921 件合格、失敗 0 件、スキップ 0 件。42 分 6 秒 |
| `stage5-nightly`：compare-fix と latency のマージ後 | `fdcd157` — 2026-12-30 02:25 | Release：916 件合格、失敗 0 件、スキップ 0 件。59 分 56 秒。Debug：916 件合格、失敗 0 件、スキップ 0 件。58 分 25 秒 |
| `stage5-nightly`：埋め込み YOLO ヒントの修正後 | `b05a7bf` — 2026-12-29 17:26 | Release：880 件合格、失敗 0 件、スキップ 0 件。55 分 42 秒。新規ヒントテストと ImageLoader 関連テストを単独で再実行し、2 件合格、失敗 0 件 |
| `stage5-nightly`：sdkfix 後、YOLO ヒント修正前 | `b05a7bf` — 2026-12-29 17:26 | Release：875 件合格、失敗 0 件、スキップ 0 件。約 1 時間 2 分。SdkFix、CPU スレッド、DETR ドキュメント、SAM のサブセットは 26 件合格、失敗 0 件 |

## 失敗と再実行

| ラウンド | 内容 |
| --- | --- |
| `stage5-nightly2` | 既存テスト `RustLabChroma_Performance_Release_Cpu_Under5Ms` が失敗しました。782×582 の中央値は 5.37 ms で、上限は 5 ms でした。同じテストの再実行は 3 回とも合格しました。 |
| `stage5-cudafix2` | 既存テスト `RepVgg_CpuInferenceSpeed_BeforeAndAfterReparam_AndVsStandardUNet` が失敗しました。元の記録では、クラウドのスケジューリングのばらつきが 256×256 の速度比較に影響したとされています。再実行は 2 回とも合格しました。 |
| それ以前の `stage5-nightly` | 初回のネイティブビルドは、変数 `far` が Windows のマクロと競合して失敗し、`farDist` に変更されました。以前失敗した `VzNativeBridge_SetAndGetCpuThreads_Works` は `c9cc978` で修正され、以降の全体テストでは失敗していません。 |

## その他のテストスイート

| ラウンド | `ClassWeight` | `YoloTests` | `HeadlessTests` | `CoreHostTests` | `CpuShare.Tests` | その他の合格項目 |
| --- | --- | --- | --- | --- | --- | --- |
| `nightly3` | 8 | 4 | 21、スキップ 1（CUDA） | 7 | 8 | 分離テスト 5、SAM／worker 26、フローテンプレート 14 |
| `nightly2` | 8 | 4 | 20、スキップ 1（CUDA） | 7 | 8 | 分離テスト 5、SAM／worker 26 |
| `cudafix2` | 8 | 4 | 20 | 7 | 8 | — |
| `nightly`: cudafix + testfix | 8 | 4 | 20 | 7 | 8 | 分離テスト 5 |
| `nightly`：compare-fix + latency（Debug、Release それぞれ） | 8 | 4 | 20 | 7 | 8 | — |
| `nightly`: sdkfix | 8 | 4 | 9 | 7 | 8 | — |

特記がない数値は合格件数です。CUDA 比較テストは CPU 版 LibTorch を使用したためスキップされました。

## ビルド、CPU フォールバック、その他の確認

| ラウンド | 結果 |
| --- | --- |
| `nightly3` | ネイティブ CPU Release の再ビルドに成功し、ネイティブ DLL のバージョンは `0.1.0.0`。C# ソリューションと ClassWeight.Tests の Release はエラー 0 件。`nvcuda.dll` なしでも FlowCli `--help` は正常終了し、引数なしの SamWorker はクラッシュせず使用方法を表示しました。nightly3 と nightly2 の検証スクリプトを `-SkipBuild -SkipFullTests` 付きで実行し、cuda と tests は合格、samworker は nvcuda がないためスキップ、終了コード 0 でした。 |
| `nightly2` | ネイティブ CPU Release の再ビルドに成功し、DLL は 1,790,464 バイト。C# ソリューションと ClassWeight.Tests の Release はエラー 0 件、警告 0 件。`cudaAvailable=false`。検証スクリプト（`-SkipBuild -SkipFullTests`）：cuda と tests は合格、samworker はスキップ、終了コード 0。 |
| `cudafix2` | ネイティブ CPU Release のビルドに成功。C# Release はエラー 0 件、警告 0 件。`nvcuda.dll` なしでもデバイス検出は終了コード 0 で、プロセスはクラッシュしませんでした。テスト前後とも実際のユーザーデータディレクトリは存在せず、models の作成や削除もありませんでした。 |
| `nightly`: cudafix + testfix | ネイティブ CPU Release DLL：1,773,056 バイト。C# と追加テストプロジェクトの Release はエラー 0 件、警告 0 件。`SdkFixVerify` net472：終了コード 0、CPU で 6 エポック学習、`lastLoss=0.820939`。 |
| `nightly`: compare-fix + latency | ネイティブと C# の Debug、Release はすべてエラー 0 件。`IncrementalReplay_StratifiedDeterministic_AndPreventsForgettingOnCpu` は 3 回連続で合格。`SdkFixVerify` net472 は終了コード 0、CPU で 6 エポック学習、`lastLoss=0.799115`。 |
| `nightly`: sdkfix | `SdkFixVerify` net472 は終了コード 0、CPU で 6 エポック学習、`lastLoss=0.886868`。 |

## DETR ネイティブ CPU セルフテスト

Windows の CPU で合成データを使用して実行し、終了コードは 0 でした。学習は 20 エポック、バッチサイズ 4 です。4 ケースすべて勾配チェックに合格し、損失が減少、bestIoU ≥ 0.3、logitDiff < 1e-3、`running_mean` は変化しませんでした。

| アーキテクチャ | チャネル | firstLoss | lastLoss | bestIoU | logitDiff |
| --- | --- | --- | --- | --- | --- |
| RtDetrR18 | カラー | 1207.3 | 379.986 | 0.855222 | 2.38419e-07 |
| RtDetrR18 | グレースケール | 1187.54 | 589.509 | 0.774674 | 4.76837e-06 |
| DFineN | カラー | 1767.66 | 1242.01 | 0.92408 | 0.000124931 |
| DFineN | グレースケール | 2138.1 | 1218.28 | 0.932645 | 8.84533e-05 |

## CPU セグメンテーション学習と WPF の確認

合成デモプロジェクトで、ビュー変換 → セグメンテーション → 総合判定のフローを使い、CPU で SmallDefect を 4 エポック学習しました。CUDA が検出されず自動的に CPU へ切り替わり、損失は 1.0503 から 0.9282 に減少しました。`FlowCli export-flow` と `FlowCli compare --device cpu` はどちらも終了コード 0 です。2 枚の画像を比較して不一致は 0 枚、個体と欠陥の矩形の最大差はいずれも 0 px、マスク IoU の最小値は 1 でした。

同時期に UI Automation で WPF を操作し、メイン画面、ギャラリー、リアルタイムログ、学習設定、重み不足の通知をキャプチャしました。埋め込みセグメンテーション学習に YOLO の重み不足の通知がなかったため、`ceb371e` で追加しました。バックグラウンドで BMP を読み込んだ後の総合判定はスレッド所有権の問題で失敗したことがあり、`166f201` で修正しました。
