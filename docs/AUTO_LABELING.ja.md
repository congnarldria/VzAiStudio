# 自動アノテーション

言語： [繁體中文](AUTO_LABELING.md) · [English](AUTO_LABELING.en.md) · [日本語](AUTO_LABELING.ja.md)

> 注記（2026-12-31）：SAM 2.1／HQ-SAM 2、ローカル Ollama のセグメンテーション下書き、更新されたクラウド推奨一覧は統合済みです。オープン語彙検出はカタログとインターフェースのみです。詳しいモデル調査は[繁体字中国語版](AUTO_LABELING.md#2026-12-自動標註模型選型與升級規劃)の **2026-12 自動標註模型選型與升級規劃** を参照してください。ライセンスは[モデル、重み、サービスのライセンス](#model-licenses)にまとめています。

この文書は、現行の VzAiStudio が実際に提供する自動／半自動アノテーションを説明します。2026-12-31 のコード（`d6cd112`）で確認しました。接続済みの機能、カタログまたはインターフェースのみの項目、未提供の機能を区別しています。使用前に[ライセンス](#model-licenses)を確認してください。

自動アノテーションの出力は**下書き**です。セグメンテーションの下書きは正式ラベルを直接上書きしません。人が確認し、「接受草稿」（下書きを採用）を押したあとでのみ書き込みます。未確認の下書きを学習ラベルにしてはいけません。

関連文書：

- SAM インタラクティブアノテーション：[`SAM_ANNOTATION.md`](SAM_ANNOTATION.md)
- 外部アノテーションツール（X-AnyLabeling／ISAT）：[`EXTERNAL_LABELING.md`](EXTERNAL_LABELING.md)
- GPU なし／CPU のみ：[`CPU_ONLY_GUIDE.md`](CPU_ONLY_GUIDE.md)

## 概要

本プログラムの「自動アノテーション」は、互いに独立した複数の経路です。1つの提供元一覧として混ぜないでください。

| 経路 | 入口 | 出力 | 正式ラベルへ書くか |
|---|---|---|---|
| セグメンテーションの AI 不定形下書き | セグメンテーション作業画面上部の「AI 預標」ボタン（アイコン＋文字）、または左一覧の右クリック「AI 預標」 | 画素単位のマスク下書き | 「接受草稿」のあとだけ |
| SAM インタラクティブアノテーション | セグメンテーション作業画面左側の SAM ボタン | 正点、負点、または枠からのマスク下書き | 「接受草稿」のあとだけ |
| ストロークプレビュー／エッジ吸着 | 左側の対応ツール | プレビューマスク | プレビューを適用するか Enter のあとだけ |
| 視覚言語モデルの候補枠 | その作業画面の「推理」 | キャンバスと「推理與過濾」一覧の候補枠 | アノテーション枠へは**自動では書かない**。「自由框」で正式枠を描く |
| 外部アノテーションの往復 | フローノードの右クリック書き出し／読み込み | 交換フォルダ内の JSON | 読み込み確認のあとだけ上書き |
| 総合判定ルールの下書き | 総合判定作業画面 | 判定ルールの下書き | 画像ラベルとは無関係 |

### セグメンテーション下書きの提供元（`AutoLabelProviderCatalog`）

コンボの表示は `[分類] 表示名（不規則遮罩）` または `[分類] 表示名（輔助／分類）` です。

| 提供元 | ローカルかクラウドか | 有料か | 向いている作業 | ハードウェア | ネットワーク | 画像が端末外へ出るか | 下書きは接続済みか |
|---|---|---|---|---|---|---|---|
| 本機分割模型預標（VzAiStudio） | ローカル | いいえ（このプロジェクトの学習済み重み） | セグメンテーション下書き | セグメンテーション推論と同じ。CUDA がなければ CPU | 不要 | 出ない | はい。ノードに学習済みセグメンテーションモデルが必要 |
| 自動像素標記（免訓練，CPU）（自動ピクセルラベル付け（学習不要・CPU）） | ローカル | いいえ | セグメンテーション下書き（色差／濃淡異常の下書き） | CPU のみ | 不要 | 出ない | はい |
| 本機 Ollama 視覺模型（Qwen3-VL／Qwen3.5） | ローカル（Ollama は別途導入） | クラウド API 料金なし。ライセンスは下記参照 | セグメンテーション下書き：欠陥枠を返し、SAM または自動ピクセルラベル付けでマスクに変換 | 選択した Ollama モデルを実行できること | 既定ではインターネット不要 | 既定ではローカルの `127.0.0.1:11434` のみ | **接続済み。** Ollama を起動し、事前にモデルをダウンロードする |
| 本機開放詞彙檢測：MM-Grounding-DINO | ローカル | Apache-2.0（コード／重み） | テキストによる検出（カタログのみ） | 未接続 | — | アプリは送信しない | **カタログとインターフェースのみ。** アプリで実行すると失敗 |
| 本機開放詞彙／視覺提示檢測：YOLOE-26 | ローカル | AGPL-3.0（コード／重み） | テキストによる検出（カタログのみ） | 未接続 | — | アプリは送信しない | **カタログとインターフェースのみ。** アプリで実行すると失敗 |
| 遠端我的主機（內網 AI 標註閘道） | LAN の遠隔 | いいえ | セグメンテーション下書き（ホストは現状、「自動ピクセルラベル付け」のみ） | Client 側はほぼ GPU 不要。Server は既定で GPU 必須ではない。空き RAM の既定は 1536 MB 以上 | LAN が必要。インターネットは不要 | 出る。ホストのメモリへ送り、ホストはディスクへ書かない | はい。ホストは実際には「自動ピクセルラベル付け」だけを実行し、セグメンテーションモデルもクラウド中継もしない |
| OpenRouter（免費視覺／輔助模型） | クラウド | 無料枠（API キーは必要） | セグメンテーション下書き。モデルは欠陥枠を返し、その後マスク下書きにする | 端末側の特別な GPU 要件なし | 必要 | 設定した Base URL（既定は OpenRouter）へ送る | **提供済み。** キー未設定のときは画面に「尚未設定 API 金鑰」と出る |
| OpenRouter（付費進階模型） | クラウド | はい | 同じ経路。呼び出しで費用が発生し得る | 端末側の特別な GPU 要件なし | 必要 | 上と同じ | **提供済み。** 無料と有料の違いは推奨モデル一覧だけで、実際のモデル名は利用者が入力する |

SAM、VLM エンドポイント、ローカル VLM 微調整モデルはこのカタログに含まれません。後の節を参照してください。

「枠／分類／OCR」について：

- **セグメンテーション下書き：** ローカルのセグメンテーションモデル、「自動ピクセルラベル付け」、ローカル Ollama、LAN ゲートウェイ、OpenRouter の無料／有料項目がマスク下書きを出せます。ローカル Ollama とクラウドの視覚モデルは枠だけを返し、マスクは SAM、または各枠内の「自動ピクセルラベル付け」から作ります。オープン語彙検出の 2 項目は現在実行できません。
- **枠：** 視覚言語モデルの候補枠は候補枠を出せますが、アノテーション枠へは自動では書き込みません。ローカル Ollama のセグメンテーション下書きとクラウド下書きの枠は、マスク下書きを作る途中結果です。
- **分類：** 自動アノテーションのカタログに、分類結果を分類モジュールのラベルへ書き戻す経路はありません。
- **OCR：** 自動アノテーションのカタログに OCR 下書きはありません。OCR モジュールは、人が文字をラベルしたあとでローカルモデルを学習します。

## 共通原則：下書きは人が確認してから学習する

1. 下書き作成後、キャンバスはプレビューだけを表示します。正式な欠陥レイヤーは変わりません。
2. 1枚ずつ、漏れ、はみ出し、背景を欠陥にした箇所、欠陥を背景にした箇所を確認します。
3. 「接受草稿」で現在のクラスへ書き込むか、使えなければ「放棄草稿」を押します。
4. 採用後もブラシ／消しゴムで直し、「保存」します。
5. 学習には、保存済みで確認済みのラベルだけを使います。未採用の下書きや、直していない粗い下書きは使わないでください。

工場モードではアノテーションできません。通常モードで操作してください。

---

## ローカルのセグメンテーションモデル下書き（VzAiStudio）

**識別子：** `local-segmentation-model`  
**コンボ表示：** `[本地可用] 本機分割模型預標（VzAiStudio）（不規則遮罩）`

### 用途

**現在のセグメンテーションノードで学習済み**の専用モデルを呼び、推論マスクを同じサイズの二値下書きにします（0 以外を前景）。初代モデルがあり、後続ロットを半自動で下書きしたいライン向けです。

### 使うとき／使わないとき

- 使う：ノードフォルダにモデル重みと学習メタデータがあり、クラス定義が現在のラベルと一致するとき。
- 使わない：まだ学習していないとき。その場合は「自動像素標記（免訓練，CPU）」へ切り替えるよう案内されます。
- 使わない：学習データと欠陥の種類が大きく違うとき。「自動」だからといって、見たことのない欠陥が正しくなるわけではありません。

### 設定

API キーもネットワークも不要です。そのノードのセグメンテーション重みとしきい値（`LoadThresholdsOrDefault`）を使います。装置は「設定 → 硬體選擇」に従います。

その画像に推論キャッシュがあれば、現在のしきい値で再計算し、モデルは再実行しません。

### UI 手順

1. セグメンテーションノードがあるプロジェクトを開き、フロー列でそのノードを選び、**工具 → 開啟分割標注工作區** を実行します。
2. そのノードが学習済みであることを確認します。
3. 上部の「AI 不規則預標（支援批量選圖）」アイコンを押します。
4. 「一、選擇 AI 來源」で `[本地可用] 本機分割模型預標（VzAiStudio）（不規則遮罩）` を選びます。
5. 「二、選擇要預標的影像」で範囲を選び、「開始產生不規則草稿」を押します。
6. キャンバス上に下書きの要約と「接受草稿」「放棄草稿」が出ます。

### 仕組み

1. 予測キャッシュがなければ、重みを読み、モデルのチャネルモードに従って RGB またはグレースケールを送り、`SegmentationTrainingService.InferImage` を呼び、確率キャッシュを書きます。
2. `RecalcFromCache` が現在のしきい値でマスクを作ります。
3. マスクサイズは現在の画像の幅×高さと同じでなければならず、違う場合は適用を拒否します。
4. 0 より大きい画素を下書き値 1 にします。信頼度は各領域の最高スコアを 0～1 に収めます。
5. 下書きは外部プレビューマスクとして表示します。「接受草稿」で `ApplyExternalPreviewMask` が欠陥レイヤーの現在クラスへ書き、保存します。Ctrl+Z で戻せます。

### よくある質問

- **モデルが未学習：** 先に学習するか、「自動ピクセルラベル付け」を使います。
- **推論は終わったが 0 画素：** 現在のしきい値では欠陥画素がありません。しきい値、モデル、画像を確認してください。ラベル済み OK とは見なさないでください。
- **マスクサイズ不一致：** 適用を拒否します。現在のビューサイズが推論時と一致するか確認してください。

---

## 自動ピクセルラベル付け（学習不要・CPU）

**識別子：** `local-edge-feature-mask`  
**コンボ表示：** `[本地可用] 自動像素標記（免訓練，CPU）（不規則遮罩）`

### 用途

事前にモデルを学習する必要はなく、CPU のみで周囲と色や濃淡が異なる領域を見つけ、その縁に沿って不定形の緑色マスク下書きを作ります。濃淡の局所残差と暖色（赤／橙寄り）の異常を使います。まだモデルがない最初のロットや、疑わしい欠陥を先に列挙するときに使えます。結果は人が確認し、「接受草稿」（下書きを採用）を押すとラベルに書き込まれます。その後もブラシで修正できます。

### 使うとき／使わないとき

- 使う：金属面の錆、はっきりした傷、背景との差が大きい領域。
- 使わない：コントラストの低い欠陥、模様の多い良品面、正確なクラス境界が必要な最終ラベル。この手法は学習済みセグメンテーション網ではありません。
- グレースケール画像には暖色特徴がなく、輝度残差だけを使います。

### 設定

エンドポイントもキーもありません。LAN ゲートウェイ Server の `/api/prelabel` も同じアルゴリズムです。

前節と同じで、提供元を「自動ピクセルラベル付け」にします。別のモデルをインストールしたくない場合に最も手軽なローカルの方法です。Ollama をインストール済みなら、ローカル Ollama 視覚モデルも選べます。

前節と同じで、提供元を「自動ピクセルラベル付け」にします。モデルがないとき、ローカルで安定してマスク下書きを出せるカタログ項目は、現状これだけです。

### 仕組み

1. 画素ごとに輝度と暖色値を計算します。
2. スコアは「全体輝度のずれ＋局所残差」と「暖色」の大きい方です。
3. しきい値は `max(2.2, 平均スコア + 2.1 × 標準偏差)` です。
4. 3×3 近傍で前景が 2 画素以上あるときだけ残し、孤立ノイズを除きます。
5. 「疑わしさ」は最高スコアとしきい値の差から見積もります。ニューラルネットの確率ではありません。

無作為抽出で「優先挑疑似有缺陷的圖」がオンで、モデルキャッシュがないときは、この特徴スコアで並べます。

### よくある質問

- **0 画素：** 画面が平坦か、異常が弱いです。手でラベルするか、コントラストを上げて再実行してください。
- **画面全体のノイズ：** 確認を丁寧にし、必要なら破棄して付け直してください。
- **ハイライトを欠陥にする：** この手法ではよくあります。採用前に画像を見てください。

---

## ローカル Ollama 視覚モデル

**識別子：** `local-ollama-vision`  
**コンボ表示：** `[本地可用] 本機 Ollama 視覺模型（Qwen3-VL／Qwen3.5）（不規則遮罩）`  
**状態：セグメンテーション下書きに接続済み**（Ollama を自分でインストールして起動し、モデルをダウンロードする必要があります）

### 用途

このプロジェクトのセグメンテーションモデルを事前に学習する必要はありません。画像と現在のセグメンテーションノードのクラス名を Ollama に送ります。Ollama は欠陥枠だけを返し、SAM がそれをマスク下書きに変換します。SAM の重みがない場合や SAM が失敗した場合は、枠内で「自動ピクセルラベル付け」を実行します。「接受草稿」を押すまでラベルには書き込みません。

- 既定モデル：`qwen3-vl:8b-instruct`（コードと重みは Apache-2.0）。
- 変更可能：`qwen3.5:9b`（同じく 0～1000 の相対座標）、または `qwen2.5vl:7b`（絶対ピクセル座標）。詳細は[ライセンス](#model-licenses)を参照してください。
- Qwen3-VL と Qwen3.5 の 0～1000 座標は元画像のピクセルに変換されます。これらのモデルへの要求には `think: false` が含まれます。
- この提供元は分類や OCR のラベルを書き込みません。

### 設定

1. ローカルの Ollama を起動し、例えば `ollama pull qwen3-vl:8b-instruct` で事前にモデルをダウンロードします。VzAiStudio は Ollama のモデルをダウンロードしません。
2. ステータスバーの「AI 標註」を押し、「本機 Ollama 端點：」を確認します。既定は `http://127.0.0.1:11434` です。「儲存並套用」で次のファイルに保存します。

```
%LOCALAPPDATA%\VzAiStudio\ai-gateway-settings.json
```

このファイルはユーザーディレクトリにあり、プロジェクトには含まれず、git にコミットしてはいけません。設定画面に Ollama のモデル名の入力欄はありません。モデルを変更するには、アプリを閉じ、このファイルの `OllamaModel` を編集してからアプリを再起動します。空欄の場合は既定モデルを使います。

### UI 操作手順

1. セグメンテーション作業画面を開き、「AI 不規則預標」を押します。
2. `[本地可用] 本機 Ollama 視覺模型（Qwen3-VL／Qwen3.5）（不規則遮罩）` を選びます。
3. 画像の範囲を選び、「開始產生不規則草稿」を押します。
4. 画像ごとに「接受草稿」または「放棄草稿」を押します。

### 制限とよくある質問

- モデルは指定されたクラス名で欠陥を探します。クラスがない場合は「缺陷」を使います。既定のタイムアウトは 90 秒で、Ollama の下書き要求が失敗しても自動では再試行しません。
- 下書き作成時に、Ollama に必要な VRAM／RAM は確認しません。ハードウェアガードには `forLocalLlm` パラメーターがありますが、下書き経路では使いません。メモリ不足やタイムアウトの場合は、小さいモデルを使うかタイムアウトを延ばしてください。
- 接続できない場合は、Ollama が起動していること、エンドポイントが正しいこと、モデルがダウンロード済みであることを確認してください。
- 既定のローカルエンドポイントでは画像は端末に残り、API キーは不要で、クラウド同意ダイアログも表示されません。エンドポイントを別のコンピューターに変更すると、クラウド同意ダイアログなしで画像がそのコンピューターへ送られます。
- **検出候補枠**だけが必要な場合は、別の視覚言語モデル候補枠の作業画面を使います。両者の設定は別です。

---

## オープン語彙検出（MM-Grounding-DINO、YOLOE-26）

**状態：カタログとブリッジインターフェースのみ。アプリでは現在実行できません。**

| コンボ表示 | 識別子 | カタログに記載された重みのディレクトリ | ライセンス（コード／重み） |
|---|---|---|---|
| `[本地可用] 本機開放詞彙檢測：MM-Grounding-DINO（不規則遮罩）` | `local-mm-grounding-dino` | `D:\Models\AutoLabel\MM-Grounding-DINO` | Apache-2.0／Apache-2.0 |
| `[本地可用] 本機開放詞彙／視覺提示檢測：YOLOE-26（不規則遮罩）` | `local-yoloe-26` | `D:\Models\AutoLabel\YOLOE-26` | AGPL-3.0／AGPL-3.0（Ultralytics は Enterprise ライセンスも提供） |

公式情報は[ライセンス](#model-licenses)を参照してください。

- 2 項目ともコンボに表示されますが、アプリは `IOpenVocabDetector` を付けずに `SegmentationPreLabelService` を作成します。プログラム内に動作するオープン語彙検出のバックエンドはありません。
- どちらかを選ぶと、外部のオープン語彙検出ブリッジが未接続であるというエラーになり失敗します。重みを置くだけ、または外部 Python 環境を用意するだけでは有効になりません。
- 将来コードで実装を追加した場合、下書き処理は現在のクラス名を検出器に渡し、返された枠を SAM でマスクにするか、枠内で「自動ピクセルラベル付け」を実行します。
- YOLOE-26 のカタログ説明には視覚例によるプロンプトが記載されていますが、画面には視覚例を指定する操作がなく、YOLOE 自体が出力するマスクも直接は使いません。

---


## 自分の遠隔ホスト（LAN 自動アノテーションゲートウェイ）

**識別子：** `remote-lan-gateway`  
**コンボ表示：** `[遠端我的主機] 遠端我的主機（內網 AI 標註閘道）（不規則遮罩）`

### 用途

ライン PC が、LAN 上で Server として動いている別の VzAiStudio へ画像を送り、マスク下書きを受け取ります。ライン PC で下書きしたくないとき、または計算力が足りないときに使います。

### 使うとき／使わないとき

- 使う：LAN が通じ、ホストで「立即啟動 Server」を押し、Client にホストアドレスを入れたとき。
- 使わない：「ホストの計算力を借りる」を「ホストがセグメンテーションモデルを動かす、または OpenRouter を中継する」と読むこと。**`/api/prelabel` は常に「自動ピクセルラベル付け」を実行します。** 要求内の `ProviderId` はアルゴリズムを変えません。
- 使わない：ホストとラインの間の網が信頼できないとき。ゲートウェイは HTTP で、パスワードもトークンもありません。

### 設定

メインウィンドウ下部の状態バッジ（既定の文言は `⚪ AI 標註：僅本機模式（未啟用 Server）` に近い）を押し、「AI 標註主機（Server）／連線（Client）與來源用途說明」を開きます。

**ホスト（Server）：**

1. 任意で「啟動 VzAiStudio 時自動開啟內網 AI Server」をオンにします。
2. 「監聽埠號」の既定は `5890` です。
3. 任意で「強制要求可用 CUDA GPU 才啟動 Server」。既定はオフなので、メモリが足りれば CPU のみでも起動できます。
4. 「最低系統可用 RAM (MB)」の既定は 1536。「最低 GPU 剩餘 VRAM (MB)」の既定は 2048（GPU 必須のときだけ検査）。
5. 「立即啟動 Server」または「停止 Server」を押します。
6. 他機向けに `0.0.0.0` を待ち受けるとき、まず `http://+:ポート/` を試し、権限不足なら `127.0.0.1` だけに落ち、状態文が管理者による HTTP URLACL 登録を求めます。

**ライン側（Client）：**

1. 「啟用產線 Client 模式」をオンにします。
2. 「遠端主機位址」。例：`http://192.168.1.100:5890`。
3. 「測試連線」を押します。成功するとアドレスとマシン名が出ます。
4. 「儲存並套用」を押します。

設定は同じく `%LOCALAPPDATA%\VzAiStudio\ai-gateway-settings.json` に書きます。ハードウェア検査は `%LOCALAPPDATA%\VzAiStudio\logs\ai-gateway-hardware.log` に書きます。

下書き時、Client は**常に** `ProviderId = local-edge-feature-mask` を送り、画像画素を Base64 で JSON に入れます。タイムアウトは 15 秒です。

### UI 手順

1. ホストで Server を起動し、バッジが `🟢 AI 標註主機（Server）：執行中（アドレス）` になることを確認します。
2. ライン PC で遠隔アドレスを入れ、接続を試します。
3. セグメンテーションのアノテーションを開き、「AI 不規則預標」で遠隔ホストを選びます。
4. 下書きが出たら、やはり「接受草稿」または「放棄草稿」を押します。

遠隔アドレスが空なら、先に状態列で LAN ホスト IP を設定するよう案内されます。

### 仕組み

Server が提供するもの：

- `GET /api/health`
- `GET /api/providers`（「遠端我的主機」以外のカタログ項目。**Client の下書き UI はこの一覧でコンボを書き換えない**）
- `POST /api/prelabel`

要求は待ち行列に入り、一度に1枚だけ計算します。画像はメモリ上で復号し、計算後に解放します。ホストのディスクへは書きません。マスクは GZip + Base64 で返します。

Client モードの UI は「ホストがクラウド API を中継する」と書きますが、Server に OpenRouter や Ollama を呼ぶコードは**ありません**。

### よくある質問

- **接続試験が失敗する：** IP、ポート、ファイアウォール、Server が動いているか、ループバックだけに bind していないかを確認します。
- **ハードウェアガードが起動を飛ばした：** バッジはローカルのみのままです。ダイアログの「硬體防呆檢查紀錄」とログに繁体字の理由があります。本体は落ちません。
- **ホストのセグメンテーションモデルを使うと思った：** 使いません。結果は「自動ピクセルラベル付け」と同じです。

---

## OpenRouter（無料の視覚／補助モデル）

**識別子：** `openrouter-free`  
**コンボ表示：** `[上網免付費] OpenRouter（免費視覺／輔助模型）（不規則遮罩）`  
**状態：提供済み**

### 用途

画像付きの OpenAI 互換 `chat/completions` を呼び、視覚モデルにセグメンテーションのクラス名に沿った欠陥枠を返させます。既定のエンドポイントは OpenRouter の `https://openrouter.ai/api/v1` です。xAI、OpenAI、自前サービスなど、別の Base URL も指定できます。無料と有料の違いは推奨モデル一覧だけで、実際のモデル名は設定画面で入力します。

モデルが返すのは枠だけです。SAM の重みがあるときは、各枠を SAM の枠プロンプトにします。SAM がないときは、枠の内側で「自動ピクセルラベル付け」を実行します。結果は緑の下書きで、「接受草稿」を押すまでラベルには書き込みません。Qwen3-VL、Qwen3.5、Gemini、Gemma 4 には 0～1000 の相対座標を、その他のモデルには既定でピクセル座標を要求し、いずれも元画像の座標に戻します。クラウド下書きは枠だけを使い、クラウドモデルが出力し得るセグメンテーション多角形は直接使いません。各サービスの規約は[ライセンス](#model-licenses)を参照してください。

SAM が失敗した場合も、下書き全体が同じ代替方法になります。代替方法は画像全体で色や濃淡の異常を計算し、欠陥枠内のピクセルだけを残します。

### 設定

1. ステータスバーの「AI 標註」から設定を開きます。
2. API キーを入力します。キーは Windows DPAPI（CurrentUser）で暗号化し、`%LOCALAPPDATA%\VzAiStudio\cloud-vision-api-key.dpapi` に保存します。プロジェクト、`ai-gateway-settings.json`、`studio.log` には書きません。
3. Base URL を確認します。既定は OpenRouter です。
4. 無料モデル名を入力します。推奨一覧は参考です。
5. 「測試連線」を押します。キーが無いときは、設定画面と下書きダイアログの両方に「尚未設定 API 金鑰」と出て、設定画面を開けます。
6. 「儲存並套用」を押します。

### 画面の手順

1. セグメンテーションのラベル作業画面を開き、「AI 不規則預標」を押します。
2. この提供元を選びます。キーが無いときは「尚未設定 API 金鑰」と「開啟設定頁」が出ます。
3. 現在の画像、番号範囲、または無作為抽出を選び、「開始產生不規則草稿」を押します。
4. そのプロジェクトで初めて画像を送る前に、送信先エンドポイントと、提供元の枠制限があり得ることを示す同意ダイアログが出ます。同意は `project.vzproj.json` に記録します。エンドポイントを変えると再度確認します。
5. 一括処理は停止でき、進捗と残り時間の目安を表示します。タイムアウトは再試行します。HTTP 401 と 429 は繁体字中国語のエラーを出します。応答に token 使用量があれば、結果メッセージに出します。
6. 画像ごとに「接受草稿」または「放棄草稿」を押します。

### 制限

- 視覚モデルは画素マスクを直接出しません。
- 解析できない枠、または元画像の外にある枠は無視し、ログに残します。
- 幅が 4 の倍数でない画像も、BMP の stride を使わず実幅で PNG にします。グレースケールは 1 チャンネル PNG です。大きい画像は縮小して送り、枠座標を元の大きさへ戻します。
- ネットワークが無い、またはキーが無いときはメッセージを出し、アプリは落ちません。
- LAN ゲートウェイはこのクラウド要求を中継しません。

---

## OpenRouter（有料の上位モデル）

**識別子：** `openrouter-paid`  
**コンボ表示：** `[上網付費] OpenRouter（付費進階模型）（不規則遮罩）`  
**状態：提供済み**

流れは無料項目と同じです。設定画面では有料モデル名を入力します。同意ダイアログには、呼び出しで費用が発生し得ること、金額は提供元と選択モデルに従うことも書きます。本プログラムに使用量上限や予算スイッチはありません。

---

## 一括自動アノテーションの流れ

セグメンテーションの「AI 不規則預標」だけが対象です。

1. セグメンテーション作業画面を開きます。
2. 上部の「AI 預標」ボタンを押すか、左一覧で複数選択して右クリックから「AI 預標」を選び、「AI 像素級不規則預標（支援批量選圖）」を開きます。一覧は Ctrl で単枚の切り替え、Shift で連続範囲の選択ができます。通常のクリックは従来どおり 1 枚だけを選び、キャンバスにその画像を表示します。右クリックメニューには「清除選中圖片的標註」もあります。確認ダイアログは消す枚数を示し、既定ボタンはキャンセルです。確認後、このノードの標注を工程内の `backup` フォルダ（「清空此節點全部標注」と同じ場所）へ先に退避し、選択した画像だけを消します。Ctrl+Z でその回のバックアップから戻せます。
3. AI 提供元を選びます。ダイアログは、画素単位の不定形マスクに対応するかと、用途説明を表示します。
4. 画像範囲を選びます。
   - **1. 目前這張影像（單張即時產生不規則草稿）**
   - **清單中已選的 N 張**（N は一覧で選択中の枚数）。右クリックから開いたときはこの項目が既定です。ツールバーから開いたときは、2 枚以上選択しているときだけ既定になります。
   - **2. 指定哪幾張（1-based 編號或範圍）**  
     例：`1-10, 15, 22`。中国語の読点、中黒、波ダッシュも使えます。番号は 1 始まりで、ギャラリー順と一致します。範囲外や形式誤りは赤字になり、開始しません。
   - **3. 隨機抽 N 張**  
     「抽取張數」は 0 より大きくします。既定では「只從『未標註』影像中抽取」と「優先挑疑似有缺陷的圖（避免把時間浪費在良品圖上）」がオンです。
5. 「開始產生不規則草稿」を押します。長時間作業バーに「AI 自動標註」が出て、停止できます。すでに作った下書きは残ります。
6. 最初に成功した画像へ切り替わり、プレビューを表示します。
7. 左の一覧で1枚ずつ確認します。下書きが残っている画像へ戻ると、プレビューが再表示されます。
8. 各画像で「接受草稿」または「放棄草稿」を押します。「すべて採用」はありません。
9. 採用後にブラシで直し、「保存」または「保存並下一張」を押します。

「未標註」は、ギャラリー項目の状態文に「未標」が含まれるかで判定します。

長時間作業は同時に1件だけです。別の作業が動いていれば、待つか「停止」を押すよう案内されます。

ダイアログ確定後、選んだ提供元は `ai-gateway-settings.json` の `SelectedProviderId` に書き戻され、次回の既定になります。

---

## 確認／採用／破棄

下書きが出ると、キャンバス上の青いバーに、提供元名、画素数、疑わしさなどの要約が出ます。

| 操作 | ボタン | 結果 |
|---|---|---|
| 採用 | 「接受草稿」 | 欠陥レイヤーの現在クラスへ書き、保存します。その後ブラシ修正または Ctrl+Z |
| 破棄 | 「放棄草稿」 | プレビューを消します。状態文は正式ラベルを変えていないと表示します |
| 保留 | 別画像へ移って戻る | 未採用・未破棄の下書きは、採用、破棄、または作業画面を閉じるまでメモリに残ります |

キャンバス未読込、または古いマスクを保護する閲覧状態では、採用時にラベルを書いていないと表示します。

SAM のボタンは「接受草稿」「捨棄草稿」（Esc）です。AI 下書きは「放棄草稿」です。列を取り違えないでください。

---

## SAM インタラクティブアノテーション（関連。自動アノテーションのカタログ外）

インタラクティブ SAM は、利用者が指定した正点、負点、または枠からマスク下書きを作ります。ギャラリー全体にモデルを実行するものではありません。SAM は、ローカル Ollama とクラウドの下書きが作った欠陥枠をマスクに変換するためにも使われます。

下書きは「接受草稿」を押すまで書き込まれません。CPU でも実行できます。重みがない場合、ボタンは無効になり理由が表示されます。詳細は [`SAM_ANNOTATION.md`](SAM_ANNOTATION.md) を参照してください。

### 対応モデル

| モデル | `sam.json` の `architecture` | encoder 出力 | ライセンス（コード／重み） |
|---|---|---|---|
| SAM 1、MobileSAM、EfficientSAM | `sam1`（省略時の既定値） | 1 個。例：`image_embeddings` | Apache-2.0／Apache-2.0 |
| SAM 2.1 Hiera Large／Base+、HQ-SAM 2 Large | `sam2`（`sam2.1`、`hq-sam2` も可） | 3 個：`image_embed`、`high_res_feats_0`、`high_res_feats_1` | Apache-2.0／Apache-2.0 |

公式情報は[ライセンス](#model-licenses)を参照してください。ONNX の重みは自分で用意してください。アプリには同梱されず、VzAiStudio が自動でダウンロードまたはエクスポートすることもありません。

標準の SAM 2 入力は、画像を 1024×1024 の RGB 画像に直接リサイズし、ImageNet 正規化を適用します（`keepAspectRatio: false`）。decoder は既定で複数の低解像度マスク（標準は 256×256）と `iou_predictions` を返します。GPU でのインタラクティブアノテーションは引き続き別プロセスの `VzAiStudio.SamWorker` を使い、利用できない場合はプロセス内 CPU に切り替わります。下書きの枠からマスクへの変換は、ハードウェア設定に従って CUDA または CPU のプロセス内エンジンを使います。

### 重みの場所

既定では次の場所に置きます。

```
%LOCALAPPDATA%\VzAiStudio\models\sam\
```

このディレクトリには `sam.json`、encoder と decoder の ONNX が必要です。`sam.json` にはライセンス、入手元、両方の ONNX ファイルの正しい SHA256 を記録する必要があります。外部ディレクトリを使うには、環境変数 `VZ_SAM_MODELS_DIR` を**単一モデルのディレクトリ**（例：`D:\Models\AutoLabel\SAM2.1\onnx\large`）に設定し、VzAiStudio を再起動します。

アプリが読み込むのはその単一ディレクトリだけです。コードには `D:\Models\AutoLabel` を検索できる `SamWeightLocator.DiscoverModels` と、`sam.json` を生成する `SamManifestTemplates` もありますが、どちらもアプリ画面には接続されていないため、画面上で複数の SAM モデルを切り替えることはできません。

### 微小欠陥の局所切り抜き

下書き処理が欠陥枠を SAM に渡すとき、既定では枠の面積が元画像の 25% 以下、または長辺が 256 px 以下なら小さい枠として扱います。その場合、各辺を枠の幅または高さの 50% ずつ広げ、切り抜き範囲は最低 64×64 px とし、元画像の範囲内に収めます。得られたマスクは元画像に貼り戻します。大きい枠は画像全体を使います。切り抜いても画像全体と同じになる場合は切り抜きません。幅または高さが 2 px 未満の枠は無視します。インタラクティブ SAM はこの自動局所切り抜きを使いません。

---


## 視覚言語モデルの候補枠：ローカルエンドポイント、クラウド互換エンドポイント、ローカル微調整モデル

この経路の出力は**検出枠**であり、セグメンテーションマスクではありません。`AutoLabelProviderCatalog` も使いません。

### 用途

視覚言語モデルの候補枠ノードで、クラスのプロンプトにより視覚言語モデルまたはローカルの軽量モデルへ候補枠を出させ、人が見比べてから正式ラベルを描きます。

### バックエンド

「推理與過濾」タブの「後端」欄：

- `OpenAiCompatible`：外部またはローカルの OpenAI 互換エンドポイント（Ollama／LM Studio／vLLM、または互換のクラウド URL）。
- `LocalLibTorchAdapter`：ローカルの軽量視覚プロンプト微調整モデル（LibTorch。大型の Qwen／VLM 重みでは**ない**）。GPU でも CPU でも学習でき、CPU は float32 固定です。

### OpenAI 互換エンドポイントの設定

「VLM 端點」タブ：

1. Base URL。例：`http://127.0.0.1:11434/v1`
2. モデル名。例：`qwen3-vl:8b-instruct`
3. タイムアウト秒
4. API キーの**環境変数名**。既定 `VZ_VLM_API_KEY`（入れるのは変数名であり、キー本体ではない）
5. 「保存端點設定」を押す

設定は `%LOCALAPPDATA%\VzAiStudio\vlm-endpoint-settings.json` にあり、Base URL、モデル名、タイムアウト、環境変数名、座標モード `CoordinateMode`、`DisableThinking` を含みます。キーは環境変数から読み、プロジェクトにも版管理にも書きません。

Base URL が公開クラウドを指す場合、「推理」は現在の画像を PNG data URL として chat completions 要求に入れて送ります。

失敗時はエラーを表示し、**偽の検出枠は作りません**。

### UI 手順

1. フローに視覚言語モデルの候補枠ノードを追加して開きます。
2. 「類別提示詞」でクラスごとにプロンプトを入れ、「套用提示詞」を押します。
3. バックエンドとエンドポイントを設定します。
4. 「推理」を押します。候補枠がキャンバスに出て、一覧は「推理與過濾」にあります。
5. 「過濾重算」はスコア／NMS／面積などを再計算するだけで、API は再実行しません。
6. 「自由框」で確認済み対象を正式ラベルとして描き、「保存」します。
7. ローカルバックエンドは先にラベルが必要です。その後「本機微調」で「本機微調」または「中斷續訓」を押します。

候補枠をワンクリックでラベルへ書くボタンは**ありません**。候補枠は学習ラベルではありません。

### 仕組み

`OpenAiCompatible` のとき、`VlmOpenAiClient` は `{BaseUrl}/chat/completions`（URL がすでに `/v1` で終わる場合は `/chat/completions`）へプロンプトと画像を POST します。モデルは `className, x, y, w, h, score, reason` の JSON 配列だけを返す必要があります。解析失敗はその呼び出し全体の失敗です。既定ではモデル名から座標を決めます。Qwen3-VL、Qwen3.5、Gemini、Gemma 4 は 0～1000 の相対座標、Qwen2.5-VL などのその他のモデルは絶対ピクセルです。`bbox_2d`、`bbox`、`box_2d` も読み取ります。Qwen3-VL と Qwen3.5 への要求では、既定で `think: false` を送ります。

---

## 総合判定ルールの下書き（画像の自動アノテーションではない）

総合判定は、オフラインの中国語ルール生成器、または独自の OpenAI 互換エンドポイントを使い、文章説明から判定ルールの下書きを作れます。設定はユーザーフォルダの `judgment-llm-settings.json` です。キーの環境変数の既定は `VZ_LLM_API_KEY` で、変数名だけを保存します。画像はラベルせず、自動アノテーションの提供元一覧にもありません。

---

## 外部アノテーションツール

X-AnyLabeling／ISAT はフォルダの往復であり、内蔵モデルの自動アノテーションではありません。[`EXTERNAL_LABELING.md`](EXTERNAL_LABELING.md) を参照してください。

---

## セキュリティとプライバシー

- **ローカルのセグメンテーションモデル、「自動ピクセルラベル付け」、SAM：** 画像は端末に留まります。
- **ローカル Ollama：** 既定では画像はこの端末にのみ送られます。エンドポイントを別のコンピューターに変更した場合、画像はそのコンピューターへ送られます。
- **LAN ゲートウェイ：** 画像は Base64 でホストのメモリへ送られます。ホストはディスクへ書きませんが、LAN が盗聴されれば HTTP 内容は見えます。ゲートウェイに認証はありません。信頼できるライン網だけで使ってください。
- **VLM `OpenAiCompatible`：** URL がクラウドなら、顧客画像は端末の外へ出ます。現場部品、未公開の欠陥、顧客名が写る画像では、既定でクラウドを使わないでください。
- **OpenRouter の無料／有料：** 同意のあと、画像は設定したエンドポイントへ送られます。API キーは DPAPI で暗号化し、プロジェクトにも git にも入れません。
- **推奨：** 顧客画像は、ローカルの「自動ピクセルラベル付け（学習不要・CPU）」、ローカルで学習したセグメンテーションモデル、SAM、またはローカルの VLM／Ollama を優先してください。クラウドは契約とセキュリティが許すときだけ使います。
- キー、現場画像、重みは git に入れないでください。`.gitignore` は一般的な画像拡張子と `.env` を除外済みです。
- 説明書の画面は合成画像で、キーは含みません。

---

## CPU のみの動作

- 「自動ピクセルラベル付け」と LAN ゲートウェイの下書き：CPU のみ。`nvcuda.dll` は不要です。
- LAN Server：既定では GPU 必須ではありません。空き RAM がしきい値未満なら Server は起動せず、本体は動き続けます。
- ローカルのセグメンテーションモデル下書き：ハードウェア選択に従います。CUDA がなければ Auto は CPU に切り替えます。[`CPU_ONLY_GUIDE.md`](CPU_ONLY_GUIDE.md) を参照してください。
- SAM：条件を満たす CUDA 12.8／cuDNN 9 がないとき、encoder は CPU です。
- VLM のローカル微調整と推論：CPU 可、float32。
- ローカル Ollama のセグメンテーション下書き：利用者の Ollama で実行します。アプリは VRAM／RAM を事前に確認しません。

---

## 費用の注意

- ローカルのセグメンテーション、「自動ピクセルラベル付け」、SAM、LAN の「自動ピクセルラベル付け」：クラウド API 料金はありません。電力と工数はかかります。
- VLM を有料クラウドへ向けた場合：「推理」のたびに課金されることがあります。本プログラムに予算上限はありません。
- OpenRouter の有料下書き：呼び出しごとに費用が発生し得ます。無料項目も提供元の枠制限に従います。応答に token 使用量があれば、結果メッセージに出します。
- 一括下書きが安くても、ラベルが正しいとは限りません。人の確認時間が主なコストです。

---

<a id="model-licenses"></a>
## モデル、重み、サービスのライセンス

VzAiStudio 自体は [AGPL-3.0](../LICENSE) と [リンク例外](../AGPL-LINKING-EXCEPTION.md) に基づきます。第三者のモデル、重み、サービスのライセンスはこれによって変わりません。本表は 2026-12-31 に公式リポジトリ、モデルカード、利用規約と照合しました。[`THIRD_PARTY_NOTICES`](../THIRD_PARTY_NOTICES) と併せて参照してください。公式情報で確認できないもの、または情報源が一致しないものは「未確認」としています。無料枠やカスタムエンドポイントを含むクラウドサービスは、OpenRouter と実際のモデル提供元の利用規約に従います。

| モデル／ソフトウェア | コードのライセンス | 重みのライセンス | 公式情報 |
|---|---|---|---|
| SAM 1 | Apache-2.0 | Apache-2.0 | [facebookresearch/segment-anything](https://github.com/facebookresearch/segment-anything) |
| MobileSAM / MobileSAM-ONNX | Apache-2.0 | Apache-2.0 | [ChaoningZhang/MobileSAM](https://github.com/ChaoningZhang/MobileSAM)；[Hugging Face: enzim/MobileSAM-ONNX](https://huggingface.co/enzim/MobileSAM-ONNX) |
| EfficientSAM | Apache-2.0 | Apache-2.0 | [yformer/EfficientSAM](https://github.com/yformer/EfficientSAM)；[Hugging Face: yunyangx/EfficientSAM](https://huggingface.co/yunyangx/EfficientSAM) |
| SAM 2.1 Hiera Large / Base+ | Apache-2.0 | Apache-2.0 | [facebookresearch/sam2](https://github.com/facebookresearch/sam2)；[Hugging Face: facebook/sam2.1-hiera-large](https://huggingface.co/facebook/sam2.1-hiera-large)；[Hugging Face: facebook/sam2.1-hiera-base-plus](https://huggingface.co/facebook/sam2.1-hiera-base-plus) |
| HQ-SAM 2 Large | Apache-2.0 | Apache-2.0 | [SysCV/sam-hq2](https://github.com/SysCV/sam-hq/blob/main/sam-hq2/README.md) |
| Ollama | MIT | 該当なし | [ollama/ollama](https://github.com/ollama/ollama) |
| Qwen3-VL-8B-Instruct (`qwen3-vl:8b-instruct`)；Qwen3-VL 2B／4B Instruct | Apache-2.0 | Apache-2.0 | [QwenLM/Qwen3-VL](https://github.com/QwenLM/Qwen3-VL)；[Hugging Face: Qwen/Qwen3-VL-8B-Instruct](https://huggingface.co/Qwen/Qwen3-VL-8B-Instruct)；[Hugging Face: Qwen/Qwen3-VL-4B-Instruct](https://huggingface.co/Qwen/Qwen3-VL-4B-Instruct)；[Hugging Face: Qwen/Qwen3-VL-2B-Instruct](https://huggingface.co/Qwen/Qwen3-VL-2B-Instruct) |
| Qwen3.5-9B（qwen3.5:9b）；Qwen3.5-4B | Apache-2.0 | Apache-2.0 | [QwenLM/Qwen3.5](https://github.com/QwenLM/Qwen3.5)；[Hugging Face: Qwen/Qwen3.5-9B](https://huggingface.co/Qwen/Qwen3.5-9B)；[Hugging Face: Qwen/Qwen3.5-4B](https://huggingface.co/Qwen/Qwen3.5-4B) |
| Qwen2.5-VL-7B-Instruct（qwen2.5vl:7b） | Apache-2.0 | Apache-2.0 | [QwenLM/Qwen2.5-VL](https://github.com/QwenLM/Qwen2.5-VL)；[Hugging Face: Qwen/Qwen2.5-VL-7B-Instruct](https://huggingface.co/Qwen/Qwen2.5-VL-7B-Instruct) |
| Qwen2.5-VL-3B-Instruct | Apache-2.0 | Qwen Research | [QwenLM/Qwen2.5-VL](https://github.com/QwenLM/Qwen2.5-VL)；[Hugging Face: Qwen/Qwen2.5-VL-3B-Instruct](https://huggingface.co/Qwen/Qwen2.5-VL-3B-Instruct) |
| MM-Grounding-DINO | Apache-2.0 | Apache-2.0（Tiny / Large） | [open-mmlab/mmdetection](https://github.com/open-mmlab/mmdetection)；[Hugging Face: openmmlab-community/mm_grounding_dino_tiny_o365v1_goldg](https://huggingface.co/openmmlab-community/mm_grounding_dino_tiny_o365v1_goldg)；[Hugging Face: openmmlab-community/mm_grounding_dino_large_all](https://huggingface.co/openmmlab-community/mm_grounding_dino_large_all) |
| YOLOE-26（Ultralytics） | AGPL-3.0 / Enterprise | AGPL-3.0 / Enterprise | [ultralytics/ultralytics](https://github.com/ultralytics/ultralytics)；[Ultralytics License](https://www.ultralytics.com/license) |

ローカルのセグメンテーションモデルについては、学習に使ったベース重みと学習データのライセンスを記録してください。「自動ピクセルラベル付け（学習不要・CPU）」は VzAiStudio 組み込みのアルゴリズムで、AGPL-3.0 とリンク例外が適用されます。カスタムまたは自前のエンドポイントで使うモデルと規約は、利用者が別途確認してください。

<a id="cloud-licenses"></a>
### クラウド推奨一覧（2026-12）

| クラウドサービス／モデル | ライセンスまたは利用規約 | 公式情報 |
|---|---|---|
| OpenRouter | プロプライエタリなクラウドサービス。提供元の利用規約に従う | [OpenRouter Terms](https://openrouter.ai/terms)；[OpenRouter Models](https://openrouter.ai/models) |
| google/gemini-helium；google/gemini-4-carbon | プロプライエタリなクラウドサービス。提供元の利用規約に従う | [google/gemini-helium](https://openrouter.ai/google/gemini-helium)；[google/gemini-4-carbon](https://openrouter.ai/google/gemini-4-carbon)；[Google Gemini API Terms](https://ai.google.dev/gemini-api/terms) |
| anthropic/claude-sonnet-5.6 | プロプライエタリなクラウドサービス。提供元の利用規約に従う | [anthropic/claude-sonnet-5.6](https://openrouter.ai/anthropic/claude-sonnet-5.6)；[Anthropic Commercial Terms](https://www.anthropic.com/legal/commercial-terms) |
| openai/gpt-6.3-astra；openai/gpt-6.2-sol | プロプライエタリなクラウドサービス。提供元の利用規約に従う | [openai/gpt-6.3-astra](https://openrouter.ai/openai/gpt-6.3-astra)；[openai/gpt-6.2-sol](https://openrouter.ai/openai/gpt-6.2-sol)；[OpenAI Services Agreement](https://openai.com/policies/services-agreement/) |
| x-ai/grok-4.7 | プロプライエタリなクラウドサービス。提供元の利用規約に従う | [x-ai/grok-4.7](https://openrouter.ai/x-ai/grok-4.7)；[xAI Terms](https://x.ai/legal/terms-of-service-enterprise) |
| google/gemma-4-31b-it:free；google/gemma-4-26b-a4b-it:free | 重みは Apache-2.0。OpenRouter 経由の利用は OpenRouter と提供元の利用規約に従う | [Hugging Face: google/gemma-4-31B-it](https://huggingface.co/google/gemma-4-31B-it)；[Hugging Face: google/gemma-4-26B-A4B-it](https://huggingface.co/google/gemma-4-26B-A4B-it)；[OpenRouter Terms](https://openrouter.ai/terms) |

上記の第三者の重みは本リポジトリでは配布しません。`THIRD_PARTY_NOTICES` には SAM／MobileSAM／EfficientSAM が記載されていますが、SAM 2.1、HQ-SAM 2、Ollama と Qwen、MM-Grounding-DINO、YOLOE-26、クラウドサービスはまだ記載されていません。

### その他の候補モデルと外部ツール

| モデル／ソフトウェア | コードのライセンス | 重みのライセンス | 公式情報 |
|---|---|---|---|
| SAM 3 / SAM 3.1 | SAM License | SAM License | [facebookresearch/sam3 LICENSE](https://github.com/facebookresearch/sam3/blob/main/LICENSE)；[Hugging Face: facebook/sam3](https://huggingface.co/facebook/sam3)；[Hugging Face: facebook/sam3.1](https://huggingface.co/facebook/sam3.1) |
| EdgeTAM | Apache-2.0 | Apache-2.0 | [facebookresearch/EdgeTAM](https://github.com/facebookresearch/EdgeTAM)；[Hugging Face: facebook/EdgeTAM](https://huggingface.co/facebook/EdgeTAM)；[Hugging Face: onnx-community/EdgeTAM-ONNX](https://huggingface.co/onnx-community/EdgeTAM-ONNX) |
| EfficientTAM | Apache-2.0 | 未確認 | [yformer/EfficientTAM](https://github.com/yformer/EfficientTAM) |
| EfficientSAM3 | 未確認 | 未確認 | 未確認 |
| EdgeSAM | S-Lab License 1.0 | 未確認 | [chongzhou96/EdgeSAM](https://github.com/chongzhou96/EdgeSAM) |
| SAMExporter | MIT | 該当なし | [vietanhdev/samexporter](https://github.com/vietanhdev/samexporter) |
| FlashAttention | BSD-3-Clause | 該当なし | [Dao-AILab/flash-attention](https://github.com/Dao-AILab/flash-attention) |
| Gemma 3 | 未確認 | Gemma Terms | [Hugging Face: google/gemma-3-27b-it](https://huggingface.co/google/gemma-3-27b-it) |
| Llama 3.2 11B Vision | 未確認 | Llama 3.2 Community License | [Hugging Face: meta-llama/Llama-3.2-11B-Vision-Instruct](https://huggingface.co/meta-llama/Llama-3.2-11B-Vision-Instruct) |
| MiniCPM-V 4.5 / 4.6 | 未確認 | Apache-2.0 | [Hugging Face: openbmb/MiniCPM-V-4_5](https://huggingface.co/openbmb/MiniCPM-V-4_5)；[Hugging Face: openbmb/MiniCPM-V-4.6](https://huggingface.co/openbmb/MiniCPM-V-4.6) |
| Molmo3-8B | 未確認 | Apache-2.0 | [Hugging Face: allenai/Molmo3-8B](https://huggingface.co/allenai/Molmo3-8B) |
| InternVL3.5-8B | 未確認 | Apache-2.0 | [Hugging Face: OpenGVLab/InternVL3_5-8B](https://huggingface.co/OpenGVLab/InternVL3_5-8B) |
| Qwen3.8-27B；Qwen4-35B-A3B | 未確認 | Apache-2.0 | [Hugging Face: Qwen/Qwen3.8-27B](https://huggingface.co/Qwen/Qwen3.8-27B)；[Hugging Face: Qwen/Qwen4-35B-A3B](https://huggingface.co/Qwen/Qwen4-35B-A3B) |
| Qwen3.8-Flash-Next | 未確認 | 未確認 | 未確認 |
| Grounding DINO | Apache-2.0 | Apache-2.0 | [IDEA-Research/GroundingDINO](https://github.com/IDEA-Research/GroundingDINO)；[Hugging Face: IDEA-Research/grounding-dino-tiny](https://huggingface.co/IDEA-Research/grounding-dino-tiny) |
| Grounding DINO 1.5 / 1.6 | Apache-2.0 (API client) | プロプライエタリなクラウドサービス。提供元の利用規約に従う | [IDEA-Research/Grounding-DINO-1.5-API](https://github.com/IDEA-Research/Grounding-DINO-1.5-API) |
| DINO-X API | Apache-2.0 (API client) | プロプライエタリなクラウドサービス。提供元の利用規約に従う | [IDEA-Research/DINO-X-API](https://github.com/IDEA-Research/DINO-X-API) |
| Florence-2-large-ft | 未確認 | MIT | [Hugging Face: microsoft/Florence-2-large-ft](https://huggingface.co/microsoft/Florence-2-large-ft) |
| OWLv2 | 未確認 | Apache-2.0 | [Hugging Face: google/owlv2-base-patch16-ensemble](https://huggingface.co/google/owlv2-base-patch16-ensemble) |
| YOLO-World | GPL-3.0 / Ultralytics: AGPL-3.0 | 未確認 | [AILab-CVC/YOLO-World](https://github.com/AILab-CVC/YOLO-World)；[Ultralytics](https://docs.ultralytics.com/models/yolo-world) |
| LLMDet | Apache-2.0 | 未確認 | [iSEE-Laboratory/LLMDet](https://github.com/iSEE-Laboratory/LLMDet) |
| WeDetect | 未確認 | 未確認 | [WeChatCV/WeDetect](https://github.com/WeChatCV/WeDetect) |
| OpusDet | Apache-2.0 | 未確認 (other) | [Megvii-Algo-Team/OpusDet](https://github.com/Megvii-Algo-Team/OpusDet)；[Hugging Face: Megvii-Algo-Team/OpusDet](https://huggingface.co/Megvii-Algo-Team/OpusDet) |
| Rex-Omni | IDEA License 1.0 | 未確認 | [IDEA-Research/Rex-Omni LICENSE](https://github.com/IDEA-Research/Rex-Omni/blob/main/LICENSE) |
| LocateAnything-3B | 未確認 | 未確認：Hugging Face は NVIDIA License、以前の文書は IDEA License | [Hugging Face: nvidia/LocateAnything-3B](https://huggingface.co/nvidia/LocateAnything-3B) |
| MM-Grounding-DINO / Grounding DINO ONNX (community) | 該当なし | Apache-2.0 | [Hugging Face: eyepop-ai/mm-grounding-dino-tiny-ONNX](https://huggingface.co/eyepop-ai/mm-grounding-dino-tiny-ONNX)；[Hugging Face: onnx-community/grounding-dino-tiny-ONNX](https://huggingface.co/onnx-community/grounding-dino-tiny-ONNX) |
| LM Studio | 提供元の利用規約に従う | 該当なし | [LM Studio Terms](https://lmstudio.ai/app-terms) |
| vLLM | Apache-2.0 | 該当なし | [vllm-project/vllm](https://github.com/vllm-project/vllm) |
| X-AnyLabeling | GPL-3.0 | 該当なし | [CVHub520/X-AnyLabeling](https://github.com/CVHub520/X-AnyLabeling) |
| ISAT | 未確認 | 該当なし | [yatengLG/ISAT_with_segment_anything](https://github.com/yatengLG/ISAT_with_segment_anything) |
| openai/gpt-4o-mini；anthropic/claude-sonnet-4；x-ai/grok-2-vision-1212 | プロプライエタリなクラウドサービス。提供元の利用規約に従う | プロプライエタリなクラウドサービス。提供元の利用規約に従う | [OpenRouter Terms](https://openrouter.ai/terms)；[OpenAI Services Agreement](https://openai.com/policies/services-agreement/)；[Anthropic Commercial Terms](https://www.anthropic.com/legal/commercial-terms)；[xAI Terms](https://x.ai/legal/terms-of-service-enterprise) |

---

## 画面（合成画像。顧客画像なし、キーなし）

以下のスクリーンショットは以前のバージョンのもので、提供元の名称や一覧が現在の画面と異なる場合があります。

提供元の選択：

![AI 不定形下書きダイアログ：提供元と範囲を選ぶ](images/autolabel/provider_select.png)

下書き（正式ラベルには未書き込み）：

![セグメンテーションキャンバス上の「自動ピクセルラベル付け」下書き](images/autolabel/prelabel_draft.png)

確認バー（採用または破棄）：

![下書き確認：接受草稿と放棄草稿](images/autolabel/review_accept.png)

ホスト／接続設定（キー欄は空）：

![クラウド下書きの設定。API キーは未設定](images/autolabel/gateway_settings.png)

キー未設定で「測試連線」を押したとき：

![測試連線が API キー未設定と表示する](images/autolabel/cloud_test_no_key.png)

クラウド提供元を選び、キーが未設定の下書きダイアログ：

![下書きダイアログが API キー未設定と表示し、設定画面を開ける](images/autolabel/cloud_missing_key.png)

---

## 文書とコードの不一致（記録のみ。この文書はコードを変えない）

1. 設定ダイアログの「本機 Ollama 端點」のツールチップには、ローカル Ollama のセグメンテーション下書きは未提供とまだ書かれていますが、この機能は接続済みです。オープン語彙検出のカタログ説明とエラーメッセージも実際より利用可能に読めます。アプリにはオープン語彙検出のバックエンドが接続されていません。
2. LAN Client の下書きは常にホストへ「自動ピクセルラベル付け」を頼み、ホストも他の `ProviderId` を無視します。ローカルのセグメンテーションモデルは動かさず、クラウド要求も中継しません。
3. `GET /api/providers` はあるが、アプリの下書き処理は `GetProvidersAsync` を呼ばない。
4. VLM のキーは環境変数名だけを保存します。クラウド下書きのキーは DPAPI で、VLM とは別です。
5. VLM 推論は候補枠を表示するだけで、それをアノテーション枠へ書き込む採用フローはない。
6. 総合判定 LLM の説明はキーを「本機設定」から読めると書くが、`TryLlmAsync` は実際には環境変数だけを読む。
7. 設定ダイアログには、ホストがクラウド API を中継できるという古い文言が残っています。現状のクラウド下書きは、この PC から設定した Base URL を直接呼びます。
