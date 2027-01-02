# 2027-01-02 GPU 検収に関する修正

[繁體中文](2027-01-02-gpu-acceptance-fixes.md) · [English](2027-01-02-gpu-acceptance-fixes.en.md) · [日本語](2027-01-02-gpu-acceptance-fixes.ja.md)

[テスト報告一覧へ戻る](README.ja.md)

- 時刻：2027-01-02 09:41–13:48（台北時間 UTC+8。コミット時刻）
- 基底：その後 `main` に入り、現在の `main` は `fa07760`
- コミット：`7500244`、`44ab28d`、`c9e3951`、`fa07760`
- 環境：コミットメッセージに記された 2080 Ti 実機検証は `DESKTOP-VBD690S`（Windows 10、RTX 2080 Ti）
- 出典：GitHub 上のこれら 4 コミットの説明と diff。本報告はコミットの実際の内容に従う。
- プロジェクト：VzAiStudio は自社開発。

## 結論

4 つのコミットはそれぞれ、`verify_cuda` 終了時に PowerShell が `0xC0000409` で落ちる問題、CUDA 上での DETR 微調整の検出ヘッド初期化、Windows の分割学習が重錆を学べない問題、スクリーンキーボード WPF テストの相互干渉を扱う。各コミット当時の実機検証結果は下記。`fa07760` の完全スイート結果は [2027-01-02 fa07760 完全テスト](2027-01-02-fa07760-full-test.ja.md) を参照。

`44ab28d` のコミットメッセージは、分割クラス重みの短い学習テスト 2 件が 2080 Ti 上でまだ失敗しており、そのブランチは当時 `main` にマージできないと記している。クラス重みはその後 `c9e3951` で修正された。

## 1. `7500244`：verify_cuda 終了時に PowerShell が 0xC0000409 でクラッシュ

- コミット時刻：2027-01-02 09:41:56（UTC+8）
- 変更ファイル：`scripts/verify_cuda_2080ti.ps1`（+11／−2）

### 症状

`verify_cuda_2080ti.ps1` を実行する `powershell.exe` が、総表を書いたあと行程終了時にクラッシュした。外側は終了コード `-1073740791`（`0xC0000409`）だけを見て、本当のテスト結果が隠れた。コミットメッセージは 1/1 20:31、22:44 と 1/2 08:33 の 3 回とも同じだと記している。

### 原因

コミットメッセージは確認済みと記す。Windows アプリケーションイベントログ（1000／1001、BEX64）は、クラッシュした行程が当該スクリプトを実行する `powershell.exe` であり、障害モジュールは `ucrtbase.dll`、例外コードは `0xc0000409` だと示す。スクリプトは行程内で `Add-Type`／`DllImport` により `VzAiStudio.Native.dll` と LibTorch CUDA をロードしていた。総表を書いたあと行程が通常終了し、これらの DLL をアンロードするときに CRT が中止した。`2bd6e1f` で入れた CUDA 同期とキャッシュ解放では解消しなかった。WPF とテスト行程には、イベントログ上同じクラッシュはなかった。

diff は、以前のスクリプトが総表のあとに `vz_release_cuda_runtime()` を呼び、`exit 1` または `exit 0` で終わっていたことを示す。

### 修正

検収スクリプトだけを変更し、製品コードは変更していない。総表を書いたあと出力をフラッシュし、`kernel32` の `TerminateProcess` で本当の終了コード（すべて合格なら 0、失敗があれば 1）を返し、クラッシュする DLL アンロードを飛ばす。`TerminateProcess` が失敗した場合は、従来どおり `exit $exitCode` に戻る。

### 検証結果

コミットメッセージは 2080 Ti 実機検証（1/2、`-SkipBuild -SkipFullTests`、`f1e145e` でビルドした DLL）を記す。終了コードは 1 で、「失敗項数=1」（`DFineN_Color` CUDA がまだ不合格）と一致。実行後のイベントログに新しいクラッシュはなかった。この検証時点では、後続コミットによる DETR CUDA 合格はまだ得られていない。

### 影響範囲

`scripts/verify_cuda_2080ti.ps1` の終了経路のみ。製品コード、WPF、テスト行程は変更していない。後続の完全テスト（報告 3）では `verify_cuda_2080ti` が合格。

## 2. `44ab28d`：DETR 微調整は先に CPU でロードして検出ヘッドを初期化し、その後学習装置へ移す

- コミット時刻：2027-01-02 09:46:59（UTC+8）
- 変更ファイル：`src/VzAiStudio.Native/src/vz_detr_torch.cpp`（+3／−1）

### 症状

コミットメッセージは次を記す。2080 Ti 上で合成画像 2 枚、20 エポックの D-FINE セルフテストが収束しなかった。`f1e145e` の 3 回の `bestIoU` は 0.130／0.220／0.151（閾値 0.3）、CPU は 0.944681。最初の前向き loss は CUDA が 1608.18、CPU が 1816.63 で、重み更新の前から異なっていた。

2027-01-01 検収の手順 14–16 の log メッセージは「RtDetrR18_Gray 合成資料訓練後找不到框」（合成データ学習後に枠が見つからない）だった（報告 1 を参照）。本コミットの説明と検証数値は主に D-FINE／DETR の検出ヘッド初期化を書いており、修正後に RtDetrR18 Color／Gray と DFineN Color／Gray の IoU を列挙している。

### 原因

コミットメッセージは確認済みと記す。`train_detr` は以前 TorchScript を CUDA 上で直接ロードし、`adapt_loaded_module` が再構築する検出ヘッドは CUDA の乱数生成器で初期化されていた。`apply_training_seed` も CUDA シードを設定していたが、CUDA と CPU の乱数列は異なるため、同じ Seed でも CPU と CUDA で初期検出ヘッドが違った。D-FINE は初期値に敏感である。

diff は、以前の呼び出しが `load_module(load_path, choice.device)` であり、先に `torch::Device(torch::kCPU)` でロードするよう変わったことを示す。

### 修正

常に先に CPU でモジュールをロードして調整し、その後は従来の流れで `move_script_module_to_device` により学習装置へ移す。新しい検出ヘッドはシード済みの CPU 乱数で初期化し、CPU と CUDA の起点を揃える。閾値は 0.3 のまま。緩和もスキップもしていない。

### 検証結果

コミットメッセージは 2080 Ti 実機検証（1/2、CUDA 版ネイティブ DLL を再ビルド）を記す。

- 最初の前向き loss：CUDA 1817.112183、CPU 1816.625244（差は浮動小数点誤差のみ）
- 診断：`DFineN_Color` CUDA `bestIoU` 0.866261、CPU 0.944681。`RtDetrR18_Color` CUDA 0.905794
- `verify_cuda_2080ti`（`-SkipBuild -SkipFullTests`）：終了コード 0、失敗項数 0。`RtDetrR18` Color／Gray 0.905623／0.90563、`DFineN` Color／Gray 0.869566／0.869356

同じコミットメッセージは、分割クラス重みの短い学習テスト 2 件が 2080 Ti 上でまだ失敗しており、今回の変更とは無関係だとも記している。

### 影響範囲

`train_detr` のモジュールロード装置。DETR 微調整と、その経路を使うセルフテストに影響する。クラス重みは本コミットの範囲外。後続の完全テスト（報告 3）では DETR CUDA が合格。

## 3. `c9e3951`：分割学習をクロスプラットフォームで一致するシャッフルに変更

- コミット時刻：2027-01-02 09:52:47（UTC+8）
- 変更ファイル：`src/VzAiStudio.Native/src/vz_seg_torch.cpp`（+19／−1）

### 症状

`SegmentationClassWeightTests` の短い学習テスト 2 件が Windows（MSVC ビルド）で失敗し続けた。重み付け学習後の重錆クラス IoU は 0、`predCount=[8560,1680,0]`。同じコードは Linux（libstdc++）では合格し、重み付け後の重錆 IoU は約 0.72 だった。両者の第 1 エポックの数値は同じで、第 2 エポックから分かれた。2027-01-01 検収の手順 20–21 はクラス重み 8 件中 1 件失敗だった（報告 1 を参照）。

### 原因

コミットメッセージは根本原因と記す。`vz_seg_torch.cpp` は各エポックで `std::shuffle(order, std::mt19937)` によりサンプル順を並べ替えていた。C++ 標準が定めるのは `mt19937` の出力列だけで、`std::shuffle` が乱数を位置にどう対応させるかは各標準ライブラリの実装に任されている。そのため同じ Seed でも MSVC と libstdc++ でサンプル順が違った。テストは合成画像 10 枚、重錆 2 枚だけで、MSVC の順序では 16 エポック以内に重錆を学べなかった。

### 修正

`portable_bounded` と `portable_shuffle` を追加した。`mt19937` の生の 32 ビット出力だけを使い Fisher–Yates でシャッフルし、剰余の偏りを避けるため棄却サンプリングを使う。学習ループは `std::shuffle` の代わりに `portable_shuffle` を呼ぶ。同じ Seed なら Windows と Linux で同じシャッフル順になる。

### 検証結果

コミットメッセージは次を記す（`DESKTOP-VBD690S`、RTX 2080 Ti、CUDA 版ネイティブ DLL、学習は CPU 指定）。

- 短い学習の重錆 IoU：重みなし 0、重みあり 0.69697。Recall は重みなし 0、重みあり 0.766667
- 重みあり epoch 16 の `classIoU` `[0.999533,0.985401,0.612903]`、推論 `predCount=[8559,1629,52]`
- `VzAiStudio.ClassWeight.Tests` と `VzAiStudio.Tests` 内のクラス重みテストはいずれも合格

### 影響範囲

分割学習 `vz_seg_torch.cpp` のサンプル順シャッフルのみ。コミットメッセージは、`vz_cls`／`det`／`loc`／`ocr`／`yolo` など他の学習器にも `std::shuffle` と `std::*_distribution` があり、同様のクロスプラットフォーム不一致が残ると注記している。今回は分割だけを直し、残りは別件（未対応）。後続の完全テスト（報告 3）では、`ShortCpuTrain_WeightedMinorityClass_HasHigherIoUThanUnweighted` が `VzAiStudio.Tests` と `ClassWeight.Tests` の両方で合格。

## 4. `fa07760`：スクリーンキーボード WPF テストがシステム IME を切り替えない。DefectSynth スモークテストは正しい Python を使う

- コミット時刻：2027-01-02 13:48:30（UTC+8）
- 変更ファイル：キーボードサービスと IME バックエンド、関連テスト、DefectSynth スモークテスト（コミット統計 +95／−11）

### 症状

コミットメッセージは次を記す。2080 Ti 上の完全テストで、`DraggingAndRefocusingSameInput_PreservesModeAndShift(ChineseZhuyin, detached)` が何度も 60 秒タイムアウトまで止まり、その後共有 WPF Application を再構築できず、30 件超の WPF テストが連鎖して失敗した。このテストクラスだけを実行すると合格した。二つのテスト行程を同時に走らせると、「English を期待したが実際は ChineseZhuyin」などの失敗が再現した（8 回中 3 回）。

別件：`DefectSynthTests.PythonSmoke_MockTrainAndInfer_SmallImages` は PATH 上の `python` を固定で実行していた。2080 Ti 機では他ソフトウェア同梱で Pillow のない Python 3.10 に解決され、`smoke_test.py` の PIL インポートが失敗した。

### 原因

コミットメッセージは根本原因と記す。`OnScreenKeyboardService` は `WindowsBopomofoIme` を直接呼び、`ActivateKeyboardLayout` でキーボード配列を切り替え、前景ウィンドウへ `PostMessage` し、`ImmSetOpenStatus`／`ImmSetConversionStatus` と TSF とやり取りし、実際のキー入力を送ることもあった。そのためテストはマシン全体の IME と前景ウィンドウ状態に依存し、他プログラムや同時実行テストの影響を受けた。IMM／TSF 呼び出しがネイティブ層で IME サービスを待つと STA スレッドが止まり（Pump の 15 秒タイムアウトでも回復できない）、テスト実行が利用者マシンの現在の IME を変えていた。

DefectSynth については、PATH 上の `python` が欠陥画像生成用で Pillow を含む環境とは限らない。

### 修正

- `IZhuyinImeBackend` インターフェイスと本番実装 `WindowsZhuyinImeBackend` を追加（引き続き `WindowsBopomofoIme` を呼び、本番の挙動は変わらない）。
- `OnScreenKeyboardService` は `_ime` 経由で IME を操作する。従来の公開コンストラクタは残し、テスト注入用の `internal` コンストラクタを追加した。
- テストに `FakeZhuyinImeBackend` を追加（呼び出しを記録するだけで、システムには触れない）。`OnScreenKeyboardModeWpfTests` と `OnScreenKeyboardEditingWpfTests` はこれを使う。ソーススキャンテストは `_ime.IsAvailable()` を確認するよう変更した。
- 製品修正：英語へ戻すとき `WM_INPUTLANGCHANGEREQUEST` を入力欄のあるウィンドウへ送り、「現在の前景ウィンドウ」へは送らない。`ActivateEnglish` は対象ウィンドウハンドルを受け取れる。未指定時は従来どおり前景ウィンドウに戻る。
- DefectSynth スモークテストは製品本体（`DefectSynthPythonInpainter.FindSystemPython`）と同じく、欠陥画像生成専用 venv（`DefectSynthPaths.VenvPython()`、既定 `D:\Models\DefectSynth\venv`、Pillow 11.1 入り）を優先し、見つからないときだけ PATH 上の `python` に戻る。第三者の Python 環境は変更していない。

### 検証結果

コミットメッセージは次を記す（`DESKTOP-VBD690S`）。

- Release ソリューションのビルドエラー 0。
- 二つのテスト行程を同時実行、計 5 ラウンド（`OnScreenKeyboard*` と `DefectSynthTests`、毎回 84 件）：10 回すべて合格。修正前の同様の並行実行は 8 回中 3 回失敗。
- HeadlessTests の OnScreenKeyboard ソーススキャンテスト 45 件合格。

その後の `fa07760` 完全テストは失敗 0。報告 3 を参照。

### 影響範囲

スクリーンキーボードサービスの IME 呼び出し経路、英語切り替えメッセージの対象ウィンドウ、関連 WPF テストとソーススキャン、および DefectSynth スモークテストが使う Python。本番実行は引き続き `WindowsZhuyinImeBackend` を使う。他の学習器の `std::shuffle` は本コミットの範囲外。

## 未対応

- `c9e3951` のあと、分類、検出、位置決め、OCR、YOLO など他の学習器はまだ `std::shuffle` と `std::*_distribution` を使っており、クロスプラットフォームのシャッフルは `portable_shuffle` に変わっていない。

## 未実行

- 本報告の作成時に 2080 Ti を再実行していない。数値は上記 4 コミットの説明と diff、および報告 1・報告 3 が引用する実行記録から取った。
- 本報告は画像、重み、モデルファイルを添付しない。
