# Auto labeling

Languages: [繁體中文](AUTO_LABELING.md) · [English](AUTO_LABELING.en.md) · [日本語](AUTO_LABELING.ja.md)

> Note (2026-12-31): SAM 2.1 / HQ-SAM 2, local Ollama segmentation pre-label, and the updated cloud recommendations are now integrated. Open-vocabulary detection has only catalog entries and an interface. For the full model survey, see **2026-12 自動標註模型選型與升級規劃** in the [Traditional Chinese document](AUTO_LABELING.md#2026-12-自動標註模型選型與升級規劃). Licenses are listed in [Licenses for models, weights, and services](#model-licenses).

This document describes the automatic and assisted labeling that VzAiStudio actually provides, checked against the code on 2026-12-31 (`d6cd112`). It distinguishes wired features, catalog-only entries or interfaces, and unavailable features. Read the [License](#model-licenses) information before use.

Auto labeling produces a **draft**. Segmentation pre-label does not overwrite official labels. A person must review the draft and click 「接受草稿」 (Accept draft) before it is written. Unreviewed drafts must not be used as training labels.

Related documents:

- SAM interactive labeling: [`SAM_ANNOTATION.md`](SAM_ANNOTATION.md)
- External labeling tools (X-AnyLabeling / ISAT): [`EXTERNAL_LABELING.md`](EXTERNAL_LABELING.md)
- CPU-only operation: [`CPU_ONLY_GUIDE.md`](CPU_ONLY_GUIDE.md)

## Overview

“Auto labeling” in this program is several separate paths. Do not treat them as one provider list.

| Path | Entry | Output | Written into official labels? |
|---|---|---|---|
| Segmentation AI irregular pre-label | Top 「AI 預標」 button (icon + text) in the segmentation workspace, or 「AI 預標」 on the left-list context menu | Pixel-level mask draft | Only after 「接受草稿」 |
| SAM interactive labeling | Left SAM button in the segmentation workspace | Mask draft from positive points, negative points, or a box | Only after 「接受草稿」 |
| Stroke-preview labeling / edge snap | Matching tools on the left | Preview mask | Only after applying the preview, or Enter |
| Vision-language model candidate boxes | 「推理」 in that workspace | Candidate boxes on the canvas and in the 「推理與過濾」 list | **Not** written into annotation boxes automatically; draw official boxes with 「自由框」 |
| External labeling round trip | Right-click export/import on a flow node | JSON in an exchange folder | Overwrites only after import confirmation |
| Judgment rule draft | Judgment workspace | Draft judgment rules | Unrelated to image labels |

### Segmentation pre-label providers (`AutoLabelProviderCatalog`)

Combo text is `[category] display name（不規則遮罩）` or `[category] display name（輔助／分類）`.

| Provider | Local or cloud | Paid? | Suitable tasks | Hardware | Network | Image leaves the PC? | Pre-label wired? |
|---|---|---|---|---|---|---|---|
| 本機分割模型預標（VzAiStudio） | Local | No (uses weights already trained in this project) | Segmentation pre-label | Same as segmentation inference; CPU if CUDA is missing | No | No | Yes. The node must already have a trained segmentation model |
| 自動像素標記（免訓練，CPU） (Auto pixel labeling (no training, CPU)) | Local | No | Segmentation pre-label (color / grayscale anomaly draft) | CPU only | No | No | Yes |
| 本機 Ollama 視覺模型（Qwen3-VL／Qwen3.5） | Local (Ollama installed separately) | No cloud API fee; see licenses below | Segmentation pre-label: returns defect boxes, converted by SAM or Auto pixel labeling | Must be able to run the chosen Ollama model | No internet by default | Default: only local `127.0.0.1:11434` | **Wired.** Start Ollama and download the model beforehand |
| 本機開放詞彙檢測：MM-Grounding-DINO | Local | Apache-2.0 (code / weights) | Text-prompted detection (catalog only) | Not wired | — | The app sends nothing | **Catalog and interface only.** Running it in the app fails |
| 本機開放詞彙／視覺提示檢測：YOLOE-26 | Local | AGPL-3.0 (code / weights) | Text-prompted detection (catalog only) | Not wired | — | The app sends nothing | **Catalog and interface only.** Running it in the app fails |
| 遠端我的主機（內網 AI 標註閘道） | LAN remote | No | Segmentation pre-label (the host currently runs only "Auto pixel labeling") | Client needs almost no GPU; Server does not require a GPU by default; free RAM default ≥ 1536 MB | LAN, not the public internet | Yes, into host memory; the host does not write the disk | Yes. The host actually runs only "Auto pixel labeling", not the segmentation model, and does not relay the cloud |
| OpenRouter（免費視覺／輔助模型） | Cloud | Free quota (still needs an API key) | Segmentation pre-label: the model returns defect boxes, then a mask draft is built | No special local GPU requirement | Yes | Yes, to the configured Base URL (OpenRouter by default) | **Provided.** If no key is set, the UI shows 「尚未設定 API 金鑰」 |
| OpenRouter（付費進階模型） | Cloud | Yes | Same path; calls may incur cost | No special local GPU requirement | Yes | Same as above | **Provided.** Free and paid differ only in the suggested model list; you type the actual model name |

SAM, VLM endpoints, and the local VLM fine-tune model are not in that catalog. See later sections.

The “boxes / classify / OCR” column:

- **Segmentation pre-label:** the local segmentation model, "Auto pixel labeling", local Ollama, the LAN gateway, and free and paid OpenRouter can produce mask drafts. Local Ollama and cloud vision models return boxes only; masks come from SAM or from "Auto pixel labeling" inside each box. The two open-vocabulary detection entries cannot run yet.
- **Boxes:** vision-language model candidate boxes can propose boxes, and those boxes are not written into annotation boxes automatically. Boxes from local Ollama segmentation pre-label and cloud pre-label are only an intermediate step toward a mask draft.
- **Classify:** the auto-label catalog has no path that writes classify results back into classify-module labels.
- **OCR:** the auto-label catalog has no OCR pre-label. The OCR module still trains a local model after characters are labeled by hand.

## Shared rule: drafts must be reviewed before training

1. After a draft is created, the canvas shows a preview. The official defect layer is unchanged.
2. Check each image for misses, overflow, background marked as defect, and defect marked as background.
3. Click 「接受草稿」 to write the current class, or 「放棄草稿」 if the draft is not usable.
4. After accept, still correct with the brush or eraser, then click 「保存」.
5. Train only on saved, reviewed labels. Do not train on unaccepted drafts or uncorrected coarse drafts.

Factory mode forbids labeling. Work in normal mode.

---

## Local segmentation-model pre-label (VzAiStudio)

**Id:** `local-segmentation-model`  
**Combo text:** `[本地可用] 本機分割模型預標（VzAiStudio）（不規則遮罩）`

### Purpose

Calls the **already trained** segmentation model of the current node and turns the inference mask into a binary draft of the same size (non-zero becomes foreground). Use it when a first model exists and later batches need assisted pre-label.

### When to use / not use

- Use: the node folder already has model weights and training metadata, and class definitions match the current labels.
- Do not use: the node is not trained yet. The app then asks you to choose 「自動像素標記（免訓練，CPU）」.
- Do not use: the defect type differs a lot from the training set. A model does not become correct just because the step is automatic.

### Setup

No API key and no network. Uses that node’s segmentation weights and thresholds (`LoadThresholdsOrDefault`). The device follows 「設定 → 硬體選擇」.

If the image already has an inference cache, the app recalculates from the current thresholds and does not rerun the model.

### UI steps

1. Open a project that has a segmentation node, select that node in the flow bar, then **工具 → 開啟分割標注工作區**.
2. Confirm the node is trained.
3. Click the top 「AI 不規則預標（支援批量選圖）」 icon.
4. Under 「一、選擇 AI 來源」, choose `[本地可用] 本機分割模型預標（VzAiStudio）（不規則遮罩）`.
5. Under 「二、選擇要預標的影像」, choose a range, then click 「開始產生不規則草稿」.
6. The canvas shows the draft summary plus 「接受草稿」 and 「放棄草稿」.

### How it works

1. If there is no prediction cache: load weights, send RGB or grayscale according to the model channel mode, call `SegmentationTrainingService.InferImage`, and write the probability cache.
2. `RecalcFromCache` builds the mask from the current thresholds.
3. Mask size must equal the current image width × height, otherwise the draft is rejected.
4. Pixels greater than 0 become draft value 1. Confidence is the highest region score, clamped to 0–1.
5. The draft is shown as an external preview mask. 「接受草稿」 writes it with `ApplyExternalPreviewMask` into the current class of the defect layer and saves. Ctrl+Z undoes it.

### FAQ

- **Model not trained:** train first, or use "Auto pixel labeling".
- **Inference finished with 0 pixels:** no defect pixels at the current threshold. Check thresholds, model, and image. Do not treat that as a labeled OK.
- **Mask size mismatch:** the app refuses to apply. Confirm the current view size matches inference.

---

## Auto pixel labeling (no training, CPU)

**Id:** `local-edge-feature-mask`  
**Combo text:** `[本地可用] 自動像素標記（免訓練，CPU）（不規則遮罩）`

### Purpose

No model, CPU only. Finds areas whose color or grayscale differs from their surroundings and outlines them along their edges as an irregular green mask draft, using local grayscale residual and warm-color (red / orange) anomalies. It can be used when the first batch has no model yet, or when suspected defects need to be listed first. The result still needs human review. Press 「接受草稿」 (Accept draft) to write it into annotations; you can then refine it with the brush.

### When to use / not use

- Use: rust spots on metal, obvious scratches, regions that differ strongly from the background.
- Do not use: low-contrast defects, textured good surfaces, or final labels that need exact class borders. This is not a trained segmentation network.
- Grayscale images have no warm-color cue; only luminance residual is used.

### Setup

No endpoint and no key. The LAN gateway Server `/api/prelabel` runs the same algorithm.

Same as the previous section, but choose "Auto pixel labeling (no training, CPU)". This is the most direct local option if you do not want to install another model; if Ollama is installed, you can also choose the local Ollama vision model.

Same as the previous section, but choose "Auto pixel labeling (no training, CPU)". When no model exists, this is the only catalog item that can reliably produce a local mask draft today.

### How it works

1. Compute luminance and warmth per pixel.
2. Score is the larger of “global luminance deviation + local residual” and “warmth”.
3. Threshold is `max(2.2, mean score + 2.1 × standard deviation)`.
4. Keep a foreground pixel only if at least 2 neighbors in the 3×3 window are also foreground.
5. The “suspected” score is estimated from the gap between the max score and the threshold. It is not a neural-network probability.

If random sampling has 「優先挑疑似有缺陷的圖」 checked and there is no model cache, ranking uses this feature score.

### FAQ

- **0 pixels:** the image is too flat or the anomaly is weak. Label by hand, or improve contrast and try again.
- **Noise across the frame:** review more carefully; discard and relabel if needed.
- **Highlights treated as defects:** common for this method. Look at the image before accept.

---

## Local Ollama vision model

**Id:** `local-ollama-vision`  
**Combo text:** `[本地可用] 本機 Ollama 視覺模型（Qwen3-VL／Qwen3.5）（不規則遮罩）`  
**Status: segmentation pre-label is wired** (install and start Ollama yourself, and download a model)

### Purpose

You do not need to train a segmentation model for this project first. The app sends the image and the current segmentation node's class names to Ollama. Ollama returns defect boxes only, and SAM converts them into a mask draft. If SAM weights are unavailable or SAM fails, "Auto pixel labeling" runs inside each box. The draft is written into labels only after 「接受草稿」.

- Default model: `qwen3-vl:8b-instruct` (code and weights: Apache-2.0).
- Alternatives: `qwen3.5:9b` (also 0–1000 relative coordinates) or `qwen2.5vl:7b` (absolute pixel coordinates). See [License](#model-licenses).
- The 0–1000 coordinates from Qwen3-VL and Qwen3.5 are converted to pixels of the original image. Requests for these models include `think: false`.
- This provider does not write classification or OCR labels.

### Setup

1. Start local Ollama and download the model beforehand, for example `ollama pull qwen3-vl:8b-instruct`. VzAiStudio does not download Ollama models.
2. Click 「AI 標註」 in the status bar and check 「本機 Ollama 端點：」. The default is `http://127.0.0.1:11434`. 「儲存並套用」 writes the settings to:

```
%LOCALAPPDATA%\VzAiStudio\ai-gateway-settings.json
```

This file is in the user profile, not in the project, and must not be committed to git. The settings page has no field for the Ollama model name. To change the model, close the app, edit `OllamaModel` in this file, and restart the app. An empty value uses the default model.

### UI steps

1. Open the segmentation workspace and click 「AI 不規則預標」.
2. Choose `[本地可用] 本機 Ollama 視覺模型（Qwen3-VL／Qwen3.5）（不規則遮罩）`.
3. Choose the image range and click 「開始產生不規則草稿」.
4. Review each image with 「接受草稿」 or 「放棄草稿」.

### Limits and FAQ

- The model searches for the given class names; if there are none, the prompt uses 「缺陷」. The default timeout is 90 seconds. Failed Ollama pre-label requests are not retried automatically.
- Pre-label does not check the VRAM / RAM required by Ollama. The hardware guard has a `forLocalLlm` flag, but the pre-label path does not use it. If memory is insufficient or the request times out, use a smaller model or increase the timeout.
- If the connection fails, check that Ollama is running, the endpoint is correct, and the model has been downloaded.
- With the default local endpoint, images stay on this PC, no API key is needed, and no cloud consent dialog appears. If you change the endpoint to another computer, images are sent there without a cloud consent dialog.
- For **detection candidate boxes** only, use the separate vision-language model candidate box workspace. The two features have separate settings.

---

## Open-vocabulary detection (MM-Grounding-DINO, YOLOE-26)

**Status: catalog entries and a bridge interface only; the app cannot run these providers.**

| Combo text | Id | Weights directory recorded in the catalog | License (code / weights) |
|---|---|---|---|
| `[本地可用] 本機開放詞彙檢測：MM-Grounding-DINO（不規則遮罩）` | `local-mm-grounding-dino` | `D:\Models\AutoLabel\MM-Grounding-DINO` | Apache-2.0 / Apache-2.0 |
| `[本地可用] 本機開放詞彙／視覺提示檢測：YOLOE-26（不規則遮罩）` | `local-yoloe-26` | `D:\Models\AutoLabel\YOLOE-26` | AGPL-3.0 / AGPL-3.0 (Ultralytics also offers an Enterprise license) |

See [License](#model-licenses) for official sources.

- Both items appear in the combo box, but the app creates `SegmentationPreLabelService` without an `IOpenVocabDetector`. The program contains no working open-vocabulary detection backend.
- Choosing either item fails with a message that no external open-vocabulary detector is attached. Adding weights or setting up an external Python environment does not enable it.
- If an implementation is attached in code later, pre-label sends it the current class names and converts the returned boxes into masks with SAM, or runs "Auto pixel labeling" inside the boxes.
- The YOLOE-26 catalog text mentions visual example prompts, but the UI has no way to provide a visual example, and masks produced by YOLOE itself are not used directly.

---


## Remote host of mine (LAN auto-label gateway)

**Id:** `remote-lan-gateway`  
**Combo text:** `[遠端我的主機] 遠端我的主機（內網 AI 標註閘道）（不規則遮罩）`

### Purpose

A line PC sends the image to another VzAiStudio instance on the LAN that is running as Server, and receives a mask draft. Use it when the line PC should not run pre-label locally, or local compute is weak.

### When to use / not use

- Use: LAN is reachable, the host has clicked 「立即啟動 Server」, and the client has filled the host address.
- Do not use: treating “borrow host compute” as “the host will run the segmentation model or relay OpenRouter”. **`/api/prelabel` always runs "Auto pixel labeling".** `ProviderId` in the request does not change the algorithm.
- Do not use: the network between host and line is untrusted. The gateway is HTTP with no password or token.

### Setup

Click the status-bar badge at the bottom of the main window (default text similar to `⚪ AI 標註：僅本機模式（未啟用 Server）`) to open 「AI 標註主機（Server）／連線（Client）與來源用途說明」.

**Host (Server):**

1. Optional: check 「啟動 VzAiStudio 時自動開啟內網 AI Server」.
2. 「監聽埠號」 defaults to `5890`.
3. Optional: 「強制要求可用 CUDA GPU 才啟動 Server」. Unchecked by default, so a CPU-only PC can start if memory is enough.
4. 「最低系統可用 RAM (MB)」 defaults to 1536; 「最低 GPU 剩餘 VRAM (MB)」 defaults to 2048 (checked only when GPU is required).
5. Click 「立即啟動 Server」 or 「停止 Server」.
6. When binding `0.0.0.0` for other machines, the app first tries `http://+:port/`. If permission is missing, it falls back to `127.0.0.1` and the status text asks an administrator to register an HTTP URLACL.

**Line client:**

1. Check 「啟用產線 Client 模式」.
2. 「遠端主機位址」, for example `http://192.168.1.100:5890`.
3. Click 「測試連線」. Success shows the address and machine name.
4. Click 「儲存並套用」.

Settings also go to `%LOCALAPPDATA%\VzAiStudio\ai-gateway-settings.json`. Hardware checks go to `%LOCALAPPDATA%\VzAiStudio\logs\ai-gateway-hardware.log`.

On pre-label, the client **always** sends `ProviderId = local-edge-feature-mask` and puts image pixels in JSON as Base64. Timeout is 15 seconds.

### UI steps

1. Start Server on the host. Confirm the badge becomes `🟢 AI 標註主機（Server）：執行中（address）`.
2. On the line PC, fill the remote address and test the connection.
3. Open segmentation labeling, open 「AI 不規則預標」, choose the LAN host.
4. After the draft appears, still click 「接受草稿」 or 「放棄草稿」.

If the remote address is empty, the app asks you to set the LAN host IP on the status bar first.

### How it works

The Server provides:

- `GET /api/health`
- `GET /api/providers` (catalog items except 「遠端我的主機」; **the client pre-label UI does not use this list to change the combo**)
- `POST /api/prelabel`

Requests are queued, one image at a time. The image is decoded in memory and released after compute; it is not written to the host disk. The mask returns as GZip + Base64.

The client checkbox text says the host can relay cloud APIs, but the Server has **no** code that calls OpenRouter or Ollama.

### FAQ

- **Test connection failed:** check IP, port, firewall, whether Server is running, and whether it bound only loopback.
- **Hardware guard skipped start:** the badge still shows local-only mode. The dialog 「硬體防呆檢查紀錄」 and the log contain the Traditional Chinese reason. The main app does not crash.
- **Expecting the host segmentation model:** that does not happen. The result is "Auto pixel labeling".

---

## OpenRouter (free vision / helper model)

**Id:** `openrouter-free`  
**Combo text:** `[上網免付費] OpenRouter（免費視覺／輔助模型）（不規則遮罩）`  
**Status: provided**

### Purpose

The app calls an OpenAI-compatible `chat/completions` endpoint with the image and asks the vision model to return defect boxes for the segmentation class names. The default endpoint is OpenRouter `https://openrouter.ai/api/v1`. You may set another Base URL, such as xAI, OpenAI, or a self-hosted service. Free and paid differ only in the suggested model list. Type the actual model name on the settings page.

The model returns boxes only. If SAM weights are present, each box is used as a SAM box prompt. Otherwise "Auto pixel labeling" runs inside the box. The result is a green draft. It is written into labels only after 「接受草稿」. For Qwen3-VL, Qwen3.5, Gemini, and Gemma 4, the app requests 0–1000 relative coordinates; for other models it requests pixel coordinates by default. All are converted back to the original image. Cloud pre-label uses boxes only and does not directly use segmentation polygons that a cloud model might output. See [License](#model-licenses) for service terms.

If SAM fails, the whole draft uses the same fallback. The fallback calculates color and grayscale anomalies over the full image and keeps only pixels inside the defect boxes.

### Setup

1. Open settings from the status-bar 「AI 標註」 badge.
2. Enter the API key. It is encrypted with Windows DPAPI (CurrentUser) and stored at `%LOCALAPPDATA%\VzAiStudio\cloud-vision-api-key.dpapi`. It is not written to the project, `ai-gateway-settings.json`, or `studio.log`.
3. Confirm the Base URL. The default is OpenRouter.
4. Fill in the free model name. The suggested list is only a hint.
5. Click 「測試連線」. If no key is set, both the settings page and the pre-label dialog show 「尚未設定 API 金鑰」 and can open the settings page.
6. Click 「儲存並套用」.

### UI steps

1. Open the segmentation labeling workspace and click 「AI 不規則預標」.
2. Choose this provider. If the key is missing, the dialog shows 「尚未設定 API 金鑰」 and 「開啟設定頁」.
3. Choose the current image, a numbered range, or a random sample, then click 「開始產生不規則草稿」.
4. Before the first image of a project is sent, a consent dialog names the endpoint and says the request may be limited by the provider quota. Consent is stored in `project.vzproj.json`. Changing the endpoint asks again.
5. A batch can be stopped and shows progress and ETA. Timeouts are retried. HTTP 401 and 429 show Traditional Chinese errors. If the response includes token usage, the result message lists it.
6. Review each image and click 「接受草稿」 or 「放棄草稿」.

### Limits

- The vision model does not output a pixel mask.
- Boxes that fail to parse or fall outside the original image are ignored and logged.
- Widths that are not a multiple of 4 are encoded at the real width, without BMP stride. Grayscale images are encoded as 1-channel PNG. Larger images are thumbnailed, and boxes are mapped back to the original size.
- Missing network or a missing key shows a message and does not crash the app.
- The LAN gateway does not relay this cloud request.

---

## OpenRouter (paid advanced model)

**Id:** `openrouter-paid`  
**Combo text:** `[上網付費] OpenRouter（付費進階模型）（不規則遮罩）`  
**Status: provided**

The flow matches the free item. Fill in the paid model name on the settings page. The consent dialog also says the call may incur cost, following the provider and the chosen model. The app has no usage cap or budget switch.

---

## Batch auto-label flow

Applies only to segmentation 「AI 不規則預標」.

1. Open the segmentation workspace.
2. Click the top 「AI 預標」 button, or multi-select in the left list and choose 「AI 預標」 from the context menu, to open 「AI 像素級不規則預標（支援批量選圖）」. The list supports Ctrl-toggle and Shift-range selection; a plain click still selects one image and shows it on the canvas. The context menu also has 「清除選中圖片的標註」: the confirmation states how many images will be cleared, and Cancel is the default button. After confirmation the node annotations are backed up to the project `backup` folder (same location as 「清空此節點全部標注」), then only the selected images are cleared. Ctrl+Z restores that clear from the backup.
3. Choose an AI source. The dialog shows whether the source supports a pixel-level irregular mask, plus the purpose text.
4. Choose an image range:
   - **1. 目前這張影像（單張即時產生不規則草稿）**
   - **清單中已選的 N 張** (N is the current list selection count). This mode is the default when the dialog is opened from the context menu. From the toolbar it is the default only when more than one image is selected.
   - **2. 指定哪幾張（1-based 編號或範圍）**  
     Example: `1-10, 15, 22`. Chinese commas, enumeration commas, and tildes are accepted. Numbering starts at 1 and matches gallery order. Out-of-range or bad format shows red text and does not start.
   - **3. 隨機抽 N 張**  
     「抽取張數」 must be greater than 0. Defaults check 「只從『未標註』影像中抽取」 and 「優先挑疑似有缺陷的圖（避免把時間浪費在良品圖上）」.
5. Click 「開始產生不規則草稿」. The long-operation bar shows 「AI 自動標註」 and can be stopped. Drafts already created are kept.
6. The app switches to the first successful image and shows the preview.
7. Review image by image in the left list. Switching to an image that still has a draft shows the preview again.
8. Click 「接受草稿」 or 「放棄草稿」 on each image. There is no “accept all”.
9. After accept, brush-correct, then 「保存」 or 「保存並下一張」.

“Unlabeled” is decided by whether the gallery item status text contains 「未標」.

Only one long operation can run at a time. If another is running, the app asks you to wait or click 「停止」.

After the dialog is confirmed, the chosen provider is written back to `SelectedProviderId` in `ai-gateway-settings.json` and becomes the next default.

---

## Review / accept / reject

When a draft appears, the blue bar above the canvas shows a summary such as source name, pixel count, and suspected score.

| Action | Button | Result |
|---|---|---|
| Accept | 「接受草稿」 | Writes the current class of the defect layer and saves. Brush edit or Ctrl+Z afterwards |
| Reject | 「放棄草稿」 | Clears the preview. Status text says official labels were not changed |
| Undecided | Switch away and back | An unaccepted, undiscarded draft stays in memory until accept, discard, or the workspace closes |

If the canvas is not loaded, or the view is protecting an old mask, accept reports that labels were not written.

SAM buttons are 「接受草稿」 and 「捨棄草稿」 (Esc). AI pre-label uses 「放棄草稿」. Do not mix the two bars.

---

## SAM interactive labeling (related, not in the auto-label catalog)

Interactive SAM drafts a mask from the user's positive points, negative points, or box. It does not run a model over the whole gallery. SAM also converts defect boxes from local Ollama and cloud pre-label into masks.

The draft is written only after 「接受草稿」. SAM can run on CPU. If weights are missing, the button is disabled and shows the reason. See [`SAM_ANNOTATION.md`](SAM_ANNOTATION.md) for details.

### Supported models

| Model | `architecture` in `sam.json` | Encoder outputs | License (code / weights) |
|---|---|---|---|
| SAM 1, MobileSAM, EfficientSAM | `sam1` (default when omitted) | 1, for example `image_embeddings` | Apache-2.0 / Apache-2.0 |
| SAM 2.1 Hiera Large / Base+, HQ-SAM 2 Large | `sam2` (`sam2.1` and `hq-sam2` are also accepted) | 3: `image_embed`, `high_res_feats_0`, `high_res_feats_1` | Apache-2.0 / Apache-2.0 |

See [License](#model-licenses) for official sources. Supply ONNX weights yourself. They are not distributed with the app, and VzAiStudio does not download or export them automatically.

The standard SAM 2 input resizes the image directly to a 1024×1024 RGB image and applies ImageNet normalization (`keepAspectRatio: false`). By default the decoder returns multiple low-resolution masks (256×256 in the standard configuration) and `iou_predictions`. Interactive labeling on GPU still uses the separate `VzAiStudio.SamWorker` and falls back to in-process CPU. Box-to-mask conversion for pre-label uses an in-process engine with CUDA or CPU, according to the hardware setting.

### Weights location

Place the weights here by default:

```
%LOCALAPPDATA%\VzAiStudio\models\sam\
```

The directory must contain `sam.json`, the encoder ONNX, and the decoder ONNX. `sam.json` must record the license, the source, and the correct SHA256 of both ONNX files. To use an external directory, set `VZ_SAM_MODELS_DIR` to **one model directory**, for example `D:\Models\AutoLabel\SAM2.1\onnx\large`, and restart VzAiStudio.

The app loads only that single directory. The code also contains `SamWeightLocator.DiscoverModels`, which can scan `D:\Models\AutoLabel`, and `SamManifestTemplates`, which generates `sam.json`; neither is connected to the app UI, so the UI cannot switch between multiple SAM models.

### Local cropping for small defects

When pre-label passes a defect box to SAM, the box is treated as small by default if its area is at most 25% of the image or its longer side is at most 256 px. Each side is then expanded by 50% of the box width or height. The crop is at least 64×64 px and stays within the image. The resulting mask is pasted back into the original image. Larger boxes use the full image. If the crop would still be the full image, no crop is made. Boxes whose width or height is less than 2 px are skipped. Interactive SAM labeling does not use this automatic local cropping.

---


## Vision-language model candidate boxes: local endpoint, cloud-compatible endpoint, local fine-tune model

This path produces **detection boxes**, not segmentation masks, and does not use `AutoLabelProviderCatalog`.

### Purpose

On a vision-language model candidate-box node, class prompts ask a vision-language model or a local light model for candidate boxes. A person compares them and then draws official labels.

### Backends

On the 「推理與過濾」 tab, the 「後端」 field is:

- `OpenAiCompatible`: an external or local OpenAI-compatible endpoint (Ollama / LM Studio / vLLM, or any compatible cloud URL).
- `LocalLibTorchAdapter`: a local light visual-prompt fine-tune model (LibTorch, **not** large Qwen / VLM weights). It can train on GPU or CPU; CPU forces float32.

### OpenAI-compatible endpoint setup

「VLM 端點」 tab:

1. Base URL, for example `http://127.0.0.1:11434/v1`
2. Model name, for example `qwen3-vl:8b-instruct`
3. Timeout seconds
4. API key **environment variable name**, default `VZ_VLM_API_KEY` (the field is the variable name, not the key)
5. Click 「保存端點設定」

Settings live in `%LOCALAPPDATA%\VzAiStudio\vlm-endpoint-settings.json` and contain Base URL, model name, timeout, the environment variable name, the coordinate mode `CoordinateMode`, and `DisableThinking`. The key is read from the environment, not written into the project or version control.

If Base URL points at a public cloud, 「推理」 sends the current image as a PNG data URL in the chat completions request.

On failure the app shows the error and **does not invent boxes**.

### UI steps

1. Add and open a vision-language model candidate-box node in the flow.
2. On 「類別提示詞」, fill a prompt per class and click 「套用提示詞」.
3. Set backend and endpoint.
4. Click 「推理」. Candidate boxes appear on the canvas; the list is on 「推理與過濾」.
5. 「過濾重算」 only recomputes score / NMS / area and does not rerun the API.
6. Use 「自由框」 to draw confirmed targets as official labels, then 「保存」.
7. The local backend needs labels first; then on 「本機微調」 click 「本機微調」 or 「中斷續訓」.

There is **no** button that writes candidate boxes into labels in one click. Candidate boxes are not training labels.

### How it works

For `OpenAiCompatible`, `VlmOpenAiClient` POSTs the prompt and image to `{BaseUrl}/chat/completions` (or `/chat/completions` if the URL already ends with `/v1`). The model must return a JSON array with `className, x, y, w, h, score, reason`. Parse failure fails the whole call. By default, the app chooses coordinates from the model name: Qwen3-VL, Qwen3.5, Gemini, and Gemma 4 use 0–1000 relative coordinates; Qwen2.5-VL and other models use absolute pixels. The parser also reads `bbox_2d`, `bbox`, and `box_2d`. Requests to Qwen3-VL and Qwen3.5 send `think: false` by default.

---

## Judgment rule draft (not image auto labeling)

Judgment can use an offline Chinese rule generator, or a custom OpenAI-compatible endpoint, to draft judgment rules from a text description. Settings live in the user folder `judgment-llm-settings.json`. The key environment variable defaults to `VZ_LLM_API_KEY`; only the variable name is stored. This does not label images and is not in the auto-label provider list.

---

## External labeling tools

X-AnyLabeling / ISAT are folder round trips, not built-in model auto labeling. See [`EXTERNAL_LABELING.md`](EXTERNAL_LABELING.md).

---

## Security and privacy

- **Local segmentation model, "Auto pixel labeling", SAM:** images stay on the PC.
- **Local Ollama:** by default, images go only to this PC. If you change the endpoint to another computer, images are sent there.
- **LAN gateway:** the image is sent as Base64 into host memory. The host does not write the disk, but HTTP content can be seen if the LAN is sniffed. The gateway has no authentication. Use it only on a trusted line network.
- **VLM `OpenAiCompatible`:** if the URL is a cloud endpoint, customer images leave the PC. Do not use cloud by default for shop-floor parts, unpublished defects, or images that show customer names.
- **OpenRouter free / paid:** after consent, images are sent to the configured endpoint. The API key is encrypted with DPAPI and is not stored in the project or in git.
- **Advice:** prefer local "Auto pixel labeling", a locally trained segmentation model, SAM, or local VLM / Ollama for customer images. Use cloud only when contract and security rules allow it.
- Do not commit keys, shop-floor images, or weights. `.gitignore` already excludes common image extensions and `.env`.
- Manual screenshots use synthetic images and contain no keys.

---

## CPU-only behavior

- "Auto pixel labeling (no training, CPU)" and LAN gateway pre-label: CPU only; `nvcuda.dll` is not required.
- LAN Server: GPU is not required by default. If free RAM is below the threshold, Server does not start and the main app keeps running.
- Local segmentation-model pre-label: follows hardware selection. Auto falls back to CPU when CUDA is missing. See [`CPU_ONLY_GUIDE.md`](CPU_ONLY_GUIDE.md).
- SAM: encoder uses CPU when CUDA 12.8 / cuDNN 9 are not available.
- VLM local fine-tune and inference: CPU is allowed, float32.
- Local Ollama segmentation pre-label: runs in the user's Ollama; the app does not precheck VRAM / RAM.

---

## Cost notes

- Local segmentation, "Auto pixel labeling", SAM, LAN "Auto pixel labeling": no cloud API fee. Power and labor still cost.
- VLM pointed at a paid cloud: each 「推理」 may be billed. The app has no budget cap.
- OpenRouter paid pre-label: each call may be billed. The free item is still subject to the provider quota. If the response includes token usage, the result message lists it.
- Cheap batch pre-label does not mean the labels are correct. Human review time is the main cost.

---

<a id="model-licenses"></a>
## Licenses for models, weights, and services

VzAiStudio is licensed under [AGPL-3.0](../LICENSE) with a [linking exception](../AGPL-LINKING-EXCEPTION.md); this does not change the licenses of third-party models, weights, or services. This table was checked on 2026-12-31 against official repositories, model cards, and service terms, and should be read with [`THIRD_PARTY_NOTICES`](../THIRD_PARTY_NOTICES). Entries that could not be confirmed from an official source, or for which sources disagree, are marked “Unverified”. Cloud services, including free tiers and custom endpoints, are subject to the terms of OpenRouter and the actual model provider.

| Model / software | Code license | Weights license | Official source |
|---|---|---|---|
| SAM 1 | Apache-2.0 | Apache-2.0 | [facebookresearch/segment-anything](https://github.com/facebookresearch/segment-anything) |
| MobileSAM / MobileSAM-ONNX | Apache-2.0 | Apache-2.0 | [ChaoningZhang/MobileSAM](https://github.com/ChaoningZhang/MobileSAM)；[Hugging Face: enzim/MobileSAM-ONNX](https://huggingface.co/enzim/MobileSAM-ONNX) |
| EfficientSAM | Apache-2.0 | Apache-2.0 | [yformer/EfficientSAM](https://github.com/yformer/EfficientSAM)；[Hugging Face: yunyangx/EfficientSAM](https://huggingface.co/yunyangx/EfficientSAM) |
| SAM 2.1 Hiera Large / Base+ | Apache-2.0 | Apache-2.0 | [facebookresearch/sam2](https://github.com/facebookresearch/sam2)；[Hugging Face: facebook/sam2.1-hiera-large](https://huggingface.co/facebook/sam2.1-hiera-large)；[Hugging Face: facebook/sam2.1-hiera-base-plus](https://huggingface.co/facebook/sam2.1-hiera-base-plus) |
| HQ-SAM 2 Large | Apache-2.0 | Apache-2.0 | [SysCV/sam-hq2](https://github.com/SysCV/sam-hq/blob/main/sam-hq2/README.md) |
| Ollama | MIT | Not applicable | [ollama/ollama](https://github.com/ollama/ollama) |
| Qwen3-VL-8B-Instruct (`qwen3-vl:8b-instruct`)；Qwen3-VL 2B／4B Instruct | Apache-2.0 | Apache-2.0 | [QwenLM/Qwen3-VL](https://github.com/QwenLM/Qwen3-VL)；[Hugging Face: Qwen/Qwen3-VL-8B-Instruct](https://huggingface.co/Qwen/Qwen3-VL-8B-Instruct)；[Hugging Face: Qwen/Qwen3-VL-4B-Instruct](https://huggingface.co/Qwen/Qwen3-VL-4B-Instruct)；[Hugging Face: Qwen/Qwen3-VL-2B-Instruct](https://huggingface.co/Qwen/Qwen3-VL-2B-Instruct) |
| Qwen3.5-9B（qwen3.5:9b）；Qwen3.5-4B | Apache-2.0 | Apache-2.0 | [QwenLM/Qwen3.5](https://github.com/QwenLM/Qwen3.5)；[Hugging Face: Qwen/Qwen3.5-9B](https://huggingface.co/Qwen/Qwen3.5-9B)；[Hugging Face: Qwen/Qwen3.5-4B](https://huggingface.co/Qwen/Qwen3.5-4B) |
| Qwen2.5-VL-7B-Instruct（qwen2.5vl:7b） | Apache-2.0 | Apache-2.0 | [QwenLM/Qwen2.5-VL](https://github.com/QwenLM/Qwen2.5-VL)；[Hugging Face: Qwen/Qwen2.5-VL-7B-Instruct](https://huggingface.co/Qwen/Qwen2.5-VL-7B-Instruct) |
| Qwen2.5-VL-3B-Instruct | Apache-2.0 | Qwen Research | [QwenLM/Qwen2.5-VL](https://github.com/QwenLM/Qwen2.5-VL)；[Hugging Face: Qwen/Qwen2.5-VL-3B-Instruct](https://huggingface.co/Qwen/Qwen2.5-VL-3B-Instruct) |
| MM-Grounding-DINO | Apache-2.0 | Apache-2.0（Tiny / Large） | [open-mmlab/mmdetection](https://github.com/open-mmlab/mmdetection)；[Hugging Face: openmmlab-community/mm_grounding_dino_tiny_o365v1_goldg](https://huggingface.co/openmmlab-community/mm_grounding_dino_tiny_o365v1_goldg)；[Hugging Face: openmmlab-community/mm_grounding_dino_large_all](https://huggingface.co/openmmlab-community/mm_grounding_dino_large_all) |
| YOLOE-26（Ultralytics） | AGPL-3.0 / Enterprise | AGPL-3.0 / Enterprise | [ultralytics/ultralytics](https://github.com/ultralytics/ultralytics)；[Ultralytics License](https://www.ultralytics.com/license) |

For a local segmentation model, record the licenses of its base weights and training data. "Auto pixel labeling (no training, CPU)" is a built-in VzAiStudio algorithm covered by AGPL-3.0 with the linking exception. Users must separately verify the models and terms used by custom or self-hosted endpoints.

<a id="cloud-licenses"></a>
### Cloud recommendations (2026-12)

| Cloud service / model | License or terms | Official source |
|---|---|---|
| OpenRouter | Proprietary cloud service; subject to provider terms | [OpenRouter Terms](https://openrouter.ai/terms)；[OpenRouter Models](https://openrouter.ai/models) |
| google/gemini-helium；google/gemini-4-carbon | Proprietary cloud service; subject to provider terms | [google/gemini-helium](https://openrouter.ai/google/gemini-helium)；[google/gemini-4-carbon](https://openrouter.ai/google/gemini-4-carbon)；[Google Gemini API Terms](https://ai.google.dev/gemini-api/terms) |
| anthropic/claude-sonnet-5.6 | Proprietary cloud service; subject to provider terms | [anthropic/claude-sonnet-5.6](https://openrouter.ai/anthropic/claude-sonnet-5.6)；[Anthropic Commercial Terms](https://www.anthropic.com/legal/commercial-terms) |
| openai/gpt-6.3-astra；openai/gpt-6.2-sol | Proprietary cloud service; subject to provider terms | [openai/gpt-6.3-astra](https://openrouter.ai/openai/gpt-6.3-astra)；[openai/gpt-6.2-sol](https://openrouter.ai/openai/gpt-6.2-sol)；[OpenAI Services Agreement](https://openai.com/policies/services-agreement/) |
| x-ai/grok-4.7 | Proprietary cloud service; subject to provider terms | [x-ai/grok-4.7](https://openrouter.ai/x-ai/grok-4.7)；[xAI Terms](https://x.ai/legal/terms-of-service-enterprise) |
| google/gemma-4-31b-it:free；google/gemma-4-26b-a4b-it:free | Weights: Apache-2.0; use through OpenRouter is subject to OpenRouter and provider terms | [Hugging Face: google/gemma-4-31B-it](https://huggingface.co/google/gemma-4-31B-it)；[Hugging Face: google/gemma-4-26B-A4B-it](https://huggingface.co/google/gemma-4-26B-A4B-it)；[OpenRouter Terms](https://openrouter.ai/terms) |

These third-party weights are not distributed with this repository. `THIRD_PARTY_NOTICES` records SAM / MobileSAM / EfficientSAM; it does not yet list SAM 2.1, HQ-SAM 2, Ollama and Qwen, MM-Grounding-DINO, YOLOE-26, or the cloud services.

### Other candidate models and external tools

| Model / software | Code license | Weights license | Official source |
|---|---|---|---|
| SAM 3 / SAM 3.1 | SAM License | SAM License | [facebookresearch/sam3 LICENSE](https://github.com/facebookresearch/sam3/blob/main/LICENSE)；[Hugging Face: facebook/sam3](https://huggingface.co/facebook/sam3)；[Hugging Face: facebook/sam3.1](https://huggingface.co/facebook/sam3.1) |
| EdgeTAM | Apache-2.0 | Apache-2.0 | [facebookresearch/EdgeTAM](https://github.com/facebookresearch/EdgeTAM)；[Hugging Face: facebook/EdgeTAM](https://huggingface.co/facebook/EdgeTAM)；[Hugging Face: onnx-community/EdgeTAM-ONNX](https://huggingface.co/onnx-community/EdgeTAM-ONNX) |
| EfficientTAM | Apache-2.0 | Unverified | [yformer/EfficientTAM](https://github.com/yformer/EfficientTAM) |
| EfficientSAM3 | Unverified | Unverified | Unverified |
| EdgeSAM | S-Lab License 1.0 | Unverified | [chongzhou96/EdgeSAM](https://github.com/chongzhou96/EdgeSAM) |
| SAMExporter | MIT | Not applicable | [vietanhdev/samexporter](https://github.com/vietanhdev/samexporter) |
| FlashAttention | BSD-3-Clause | Not applicable | [Dao-AILab/flash-attention](https://github.com/Dao-AILab/flash-attention) |
| Gemma 3 | Unverified | Gemma Terms | [Hugging Face: google/gemma-3-27b-it](https://huggingface.co/google/gemma-3-27b-it) |
| Llama 3.2 11B Vision | Unverified | Llama 3.2 Community License | [Hugging Face: meta-llama/Llama-3.2-11B-Vision-Instruct](https://huggingface.co/meta-llama/Llama-3.2-11B-Vision-Instruct) |
| MiniCPM-V 4.5 / 4.6 | Unverified | Apache-2.0 | [Hugging Face: openbmb/MiniCPM-V-4_5](https://huggingface.co/openbmb/MiniCPM-V-4_5)；[Hugging Face: openbmb/MiniCPM-V-4.6](https://huggingface.co/openbmb/MiniCPM-V-4.6) |
| Molmo3-8B | Unverified | Apache-2.0 | [Hugging Face: allenai/Molmo3-8B](https://huggingface.co/allenai/Molmo3-8B) |
| InternVL3.5-8B | Unverified | Apache-2.0 | [Hugging Face: OpenGVLab/InternVL3_5-8B](https://huggingface.co/OpenGVLab/InternVL3_5-8B) |
| Qwen3.8-27B；Qwen4-35B-A3B | Unverified | Apache-2.0 | [Hugging Face: Qwen/Qwen3.8-27B](https://huggingface.co/Qwen/Qwen3.8-27B)；[Hugging Face: Qwen/Qwen4-35B-A3B](https://huggingface.co/Qwen/Qwen4-35B-A3B) |
| Qwen3.8-Flash-Next | Unverified | Unverified | Unverified |
| Grounding DINO | Apache-2.0 | Apache-2.0 | [IDEA-Research/GroundingDINO](https://github.com/IDEA-Research/GroundingDINO)；[Hugging Face: IDEA-Research/grounding-dino-tiny](https://huggingface.co/IDEA-Research/grounding-dino-tiny) |
| Grounding DINO 1.5 / 1.6 | Apache-2.0 (API client) | Proprietary cloud service; subject to provider terms | [IDEA-Research/Grounding-DINO-1.5-API](https://github.com/IDEA-Research/Grounding-DINO-1.5-API) |
| DINO-X API | Apache-2.0 (API client) | Proprietary cloud service; subject to provider terms | [IDEA-Research/DINO-X-API](https://github.com/IDEA-Research/DINO-X-API) |
| Florence-2-large-ft | Unverified | MIT | [Hugging Face: microsoft/Florence-2-large-ft](https://huggingface.co/microsoft/Florence-2-large-ft) |
| OWLv2 | Unverified | Apache-2.0 | [Hugging Face: google/owlv2-base-patch16-ensemble](https://huggingface.co/google/owlv2-base-patch16-ensemble) |
| YOLO-World | GPL-3.0 / Ultralytics: AGPL-3.0 | Unverified | [AILab-CVC/YOLO-World](https://github.com/AILab-CVC/YOLO-World)；[Ultralytics](https://docs.ultralytics.com/models/yolo-world) |
| LLMDet | Apache-2.0 | Unverified | [iSEE-Laboratory/LLMDet](https://github.com/iSEE-Laboratory/LLMDet) |
| WeDetect | Unverified | Unverified | [WeChatCV/WeDetect](https://github.com/WeChatCV/WeDetect) |
| OpusDet | Apache-2.0 | Unverified (other) | [Megvii-Algo-Team/OpusDet](https://github.com/Megvii-Algo-Team/OpusDet)；[Hugging Face: Megvii-Algo-Team/OpusDet](https://huggingface.co/Megvii-Algo-Team/OpusDet) |
| Rex-Omni | IDEA License 1.0 | Unverified | [IDEA-Research/Rex-Omni LICENSE](https://github.com/IDEA-Research/Rex-Omni/blob/main/LICENSE) |
| LocateAnything-3B | Unverified | Unverified: Hugging Face lists NVIDIA License; the earlier document recorded IDEA License | [Hugging Face: nvidia/LocateAnything-3B](https://huggingface.co/nvidia/LocateAnything-3B) |
| MM-Grounding-DINO / Grounding DINO ONNX (community) | Not applicable | Apache-2.0 | [Hugging Face: eyepop-ai/mm-grounding-dino-tiny-ONNX](https://huggingface.co/eyepop-ai/mm-grounding-dino-tiny-ONNX)；[Hugging Face: onnx-community/grounding-dino-tiny-ONNX](https://huggingface.co/onnx-community/grounding-dino-tiny-ONNX) |
| LM Studio | Subject to provider terms | Not applicable | [LM Studio Terms](https://lmstudio.ai/app-terms) |
| vLLM | Apache-2.0 | Not applicable | [vllm-project/vllm](https://github.com/vllm-project/vllm) |
| X-AnyLabeling | GPL-3.0 | Not applicable | [CVHub520/X-AnyLabeling](https://github.com/CVHub520/X-AnyLabeling) |
| ISAT | Unverified | Not applicable | [yatengLG/ISAT_with_segment_anything](https://github.com/yatengLG/ISAT_with_segment_anything) |
| openai/gpt-4o-mini；anthropic/claude-sonnet-4；x-ai/grok-2-vision-1212 | Proprietary cloud service; subject to provider terms | Proprietary cloud service; subject to provider terms | [OpenRouter Terms](https://openrouter.ai/terms)；[OpenAI Services Agreement](https://openai.com/policies/services-agreement/)；[Anthropic Commercial Terms](https://www.anthropic.com/legal/commercial-terms)；[xAI Terms](https://x.ai/legal/terms-of-service-enterprise) |

---

## Screens (synthetic images, no customer photos, no keys)

These screenshots were taken in an earlier version; provider names and the list may differ from the current screen.

Provider selection:

![AI irregular pre-label dialog: choose a provider and a range](images/autolabel/provider_select.png)

Pre-label draft (not yet written into official labels):

![Auto pixel labeling draft on the segmentation canvas](images/autolabel/prelabel_draft.png)

Review bar (accept or discard):

![Draft review: accept draft and discard draft](images/autolabel/review_accept.png)

Host / connection settings (key field empty):

![Cloud pre-label settings, API key not set](images/autolabel/gateway_settings.png)

Connection test with no key:

![Test connection reports that the API key is not set](images/autolabel/cloud_test_no_key.png)

Pre-label dialog with a cloud provider and no key:

![Pre-label dialog shows that the API key is not set and offers the settings page](images/autolabel/cloud_missing_key.png)

---

## Document / code mismatches (recorded only; this document does not change code)

1. The tooltip for 「本機 Ollama 端點」 in the settings dialog still says local Ollama segmentation pre-label is not provided, but the feature is wired. The open-vocabulary catalog text and error message are also more optimistic than the actual state: the app has no open-vocabulary detection backend attached.
2. LAN client pre-label always asks the host to run "Auto pixel labeling"; the host also ignores other `ProviderId` values, does not run the local segmentation model, and does not relay cloud requests.
3. `GET /api/providers` exists, but the app pre-label flow never calls `GetProvidersAsync`.
4. VLM keys store only the environment variable name. The cloud pre-label key uses DPAPI and is separate from VLM.
5. VLM inference only shows candidate boxes; there is no accept flow that writes them into annotation boxes.
6. Judgment LLM text says the key can be read from “local settings”; `TryLlmAsync` actually reads only the environment variable.
7. The settings dialog still contains older wording that the host can relay cloud APIs. Cloud pre-label currently calls the configured Base URL from this PC.
