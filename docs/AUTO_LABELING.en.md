# Auto labeling

Languages: [繁體中文](AUTO_LABELING.md) · [English](AUTO_LABELING.en.md) · [日本語](AUTO_LABELING.ja.md)

> Note (2026-12-30): For the updated license policy, candidate models, and recommended cloud models, see **2026-12 自動標註模型選型與升級規劃** in the [Traditional Chinese document](AUTO_LABELING.md#2026-12-自動標註模型選型與升級規劃). Those models are planned and not yet integrated.

This document describes the automatic and assisted labeling that the current VzAiStudio code actually provides. It follows the `stage5-latency` sources. If a provider appears in the catalog and can be selected, but the pre-label path is not wired, the document says **not provided yet**.

Auto labeling produces a **draft**. Segmentation pre-label does not overwrite official labels. A person must review the draft and click 「接受草稿」 (Accept draft) before it is written. Unreviewed drafts must not be used as training labels.

Related documents:

- SAM interactive labeling: [`SAM_ANNOTATION.md`](SAM_ANNOTATION.md)
- External labeling tools (X-AnyLabeling / ISAT): [`EXTERNAL_LABELING.md`](EXTERNAL_LABELING.md)
- CPU-only operation: [`CPU_ONLY_GUIDE.md`](CPU_ONLY_GUIDE.md)

## Overview

“Auto labeling” in this program is several separate paths. Do not treat them as one provider list.

| Path | Entry | Output | Written into official labels? |
|---|---|---|---|
| Segmentation AI irregular pre-label | Top 「AI 不規則預標」 icon in the segmentation workspace | Pixel-level mask draft | Only after 「接受草稿」 |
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
| 本機特徵貼邊預標（免訓練草稿） | Local | No | Segmentation pre-label (color / grayscale anomaly draft) | CPU only | No | No | Yes |
| 本機 Ollama 視覺模型 | Local (Ollama installed separately) | No (you supply the model) | Catalog text: classify / OCR / coarse screening | Catalog text: VRAM / RAM must meet a threshold | No (default `127.0.0.1:11434`) | Would go to local Ollama if wired | **Not provided yet.** Choosing it and clicking 「開始產生不規則草稿」 fails; Ollama is not called |
| 遠端我的主機（內網 AI 標註閘道） | LAN remote | No | Segmentation pre-label (the host currently runs only the feature-mask path) | Client needs almost no GPU; Server does not require a GPU by default; free RAM default ≥ 1536 MB | LAN, not the public internet | Yes, into host memory; the host does not write the disk | Yes. The host actually runs only the feature-mask path, not the segmentation model, and does not relay the cloud |
| OpenRouter（免費視覺／輔助模型） | Cloud | Free quota (still needs an API key) | Segmentation pre-label: the model returns defect boxes, then a mask draft is built | No special local GPU requirement | Yes | Yes, to the configured Base URL (OpenRouter by default) | **Provided.** If no key is set, the UI shows 「尚未設定 API 金鑰」 |
| OpenRouter（付費進階模型） | Cloud | Yes | Same path; calls may incur cost | No special local GPU requirement | Yes | Same as above | **Provided.** Free and paid differ only in the suggested model list; you type the actual model name |

SAM, VLM endpoints, and the local VLM fine-tune model are not in that catalog. See later sections.

The “boxes / classify / OCR” column:

- **Segmentation pre-label:** the first two rows and the LAN gateway can produce mask drafts.
- **Boxes:** vision-language model candidate boxes can propose boxes, and those boxes are not written into annotation boxes automatically. Cloud pre-label boxes are only an intermediate step toward a mask draft. Ollama segmentation pre-label is not provided yet.
- **Classify:** the auto-label catalog has no path that writes classify results back into classify-module labels.
- **OCR:** the auto-label catalog has no OCR pre-label. The OCR module still trains a local model after characters are labeled by hand. The Ollama purpose text mentions OCR, but that provider is not wired.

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
- Do not use: the node is not trained yet. The app then asks you to choose 「本機特徵貼邊預標（免訓練草稿）」.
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

- **Model not trained:** train first, or use the feature-mask path.
- **Inference finished with 0 pixels:** no defect pixels at the current threshold. Check thresholds, model, and image. Do not treat that as a labeled OK.
- **Mask size mismatch:** the app refuses to apply. Confirm the current view size matches inference.

---

## Local edge-feature pre-label (no-training draft)

**Id:** `local-edge-feature-mask`  
**Combo text:** `[本地可用] 本機特徵貼邊預標（免訓練草稿）（不規則遮罩）`

### Purpose

No model, CPU only. Builds an irregular mask draft from local grayscale residual and warm-color (red / orange) anomalies. It can be used when the first batch has no model yet, or when suspected defects need to be listed first. The result still needs human review.

### When to use / not use

- Use: rust spots on metal, obvious scratches, regions that differ strongly from the background.
- Do not use: low-contrast defects, textured good surfaces, or final labels that need exact class borders. This is not a trained segmentation network.
- Grayscale images have no warm-color cue; only luminance residual is used.

### Setup

No endpoint and no key. The LAN gateway Server `/api/prelabel` runs the same algorithm.

### UI steps

Same as the previous section, but choose the feature-mask source. When no model exists, this is the only catalog item that can reliably produce a local mask draft today.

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
**Combo text:** `[本地可用] 本機 Ollama 視覺模型（輔助／分類）`  
**Status: not provided yet** (catalog and settings fields exist; segmentation pre-label does not call it)

### Purpose (catalog text, not a wired capability)

Catalog text: suitable for image classify, OCR, and coarse screening; not for fine irregular segmentation; start only if host VRAM / RAM meet the threshold.

### Actual behavior

- The 「AI 像素級不規則預標」 dialog can select this item.
- After confirm, `SegmentationPreLabelService` fails and says this source is not connected to segmentation pre-label. It asks you to choose the local segmentation model, the feature mask, the LAN host, or cloud pre-label with a key already set.
- **No** code reads 「本機 Ollama 端點」 to send an image or fetch classify / OCR results.
- The hardware guard has a `forLocalLlm` flag, but startup never checks a local large model with that flag.

To propose **detection boxes** with local Ollama, use the **vision-language model candidate box** workspace and set Base URL to something like `http://127.0.0.1:11434/v1` and the model name to something like `qwen2.5vl:7b`. That is a different feature and does not appear in the auto-label provider combo.

### Setup (stored, unused by pre-label)

The 「AI 標註主機／連線」 dialog has 「本機 Ollama 端點：」, default `http://127.0.0.1:11434`. 「儲存並套用」 writes:

```
%LOCALAPPDATA%\VzAiStudio\ai-gateway-settings.json
```

That file lives in the user profile, not in the project, and must not be committed.

### UI steps

There is no working Ollama auto-label procedure today. Choosing this source only shows the failure text.

### FAQ

- **Selected it and it failed:** this is the current honest failure, not proof that Ollama is missing.
- **Endpoint filled in settings still does nothing:** pre-label does not read that field.

---

## Remote host of mine (LAN auto-label gateway)

**Id:** `remote-lan-gateway`  
**Combo text:** `[遠端我的主機] 遠端我的主機（內網 AI 標註閘道）（不規則遮罩）`

### Purpose

A line PC sends the image to another VzAiStudio instance on the LAN that is running as Server, and receives a mask draft. Use it when the line PC should not run pre-label locally, or local compute is weak.

### When to use / not use

- Use: LAN is reachable, the host has clicked 「立即啟動 Server」, and the client has filled the host address.
- Do not use: treating “borrow host compute” as “the host will run the segmentation model or relay OpenRouter”. **`/api/prelabel` always runs the feature-mask path.** `ProviderId` in the request does not change the algorithm.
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
- **Expecting the host segmentation model:** that does not happen. The result is the feature-mask path.

---

## OpenRouter (free vision / helper model)

**Id:** `openrouter-free`  
**Combo text:** `[上網免付費] OpenRouter（免費視覺／輔助模型）（不規則遮罩）`  
**Status: provided**

### Purpose

The app calls an OpenAI-compatible `chat/completions` endpoint with the image and asks the vision model to return defect boxes for the segmentation class names. The default endpoint is OpenRouter `https://openrouter.ai/api/v1`. You may set another Base URL, such as xAI, OpenAI, or a self-hosted service. Free and paid differ only in the suggested model list. Type the actual model name on the settings page.

The model returns boxes only. If SAM weights are present, each box is used as a SAM box prompt. Otherwise the existing edge-feature mask runs inside the box. The result is a green draft. It is written into labels only after 「接受草稿」.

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
2. Click the top AI irregular pre-label icon to open 「AI 像素級不規則預標（支援批量選圖）」.
3. Choose an AI source. The dialog shows whether the source supports a pixel-level irregular mask, plus the purpose text.
4. Choose an image range, one of:
   - **1. 目前這張影像（單張即時產生不規則草稿）**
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

SAM drafts a mask from the user’s positive points, negative points, or box. It does not run a model over the whole gallery. Weights must be placed by the user in `%LOCALAPPDATA%\VzAiStudio\models\sam\` and are not committed. Steps and devices: [`SAM_ANNOTATION.md`](SAM_ANNOTATION.md).

Key points: the draft is written only after 「接受草稿」; CPU can run it; if weights are missing the button is disabled and the reason is shown.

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
2. Model name, for example `qwen2.5vl:7b`
3. Timeout seconds
4. API key **environment variable name**, default `VZ_VLM_API_KEY` (the field is the variable name, not the key)
5. Click 「保存端點設定」

Settings live in `%LOCALAPPDATA%\VzAiStudio\vlm-endpoint-settings.json` and contain only Base URL, model name, timeout, and the environment variable name. The key is read from the environment, not written into the project or version control.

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

For `OpenAiCompatible`, `VlmOpenAiClient` POSTs the prompt and image to `{BaseUrl}/chat/completions` (or `/chat/completions` if the URL already ends with `/v1`). The model must return a JSON array with `className, x, y, w, h, score, reason`. Parse failure fails the whole call.

---

## Judgment rule draft (not image auto labeling)

Judgment can use an offline Chinese rule generator, or a custom OpenAI-compatible endpoint, to draft judgment rules from a text description. Settings live in the user folder `judgment-llm-settings.json`. The key environment variable defaults to `VZ_LLM_API_KEY`; only the variable name is stored. This does not label images and is not in the auto-label provider list.

---

## External labeling tools

X-AnyLabeling / ISAT are folder round trips, not built-in model auto labeling. See [`EXTERNAL_LABELING.md`](EXTERNAL_LABELING.md).

---

## Security and privacy

- **Local segmentation model, feature mask, SAM:** images stay on the PC.
- **LAN gateway:** the image is sent as Base64 into host memory. The host does not write the disk, but HTTP content can be seen if the LAN is sniffed. The gateway has no authentication. Use it only on a trusted line network.
- **VLM `OpenAiCompatible`:** if the URL is a cloud endpoint, customer images leave the PC. Do not use cloud by default for shop-floor parts, unpublished defects, or images that show customer names.
- **OpenRouter free / paid:** after consent, images are sent to the configured endpoint. The API key is encrypted with DPAPI and is not stored in the project or in git.
- **Advice:** prefer local feature mask, a locally trained segmentation model, SAM, or local VLM / Ollama for customer images. Use cloud only when contract and security rules allow it.
- Do not commit keys, shop-floor images, or weights. `.gitignore` already excludes common image extensions and `.env`.
- Manual screenshots use synthetic images and contain no keys.

---

## CPU-only behavior

- Feature-mask and LAN gateway pre-label: CPU only; `nvcuda.dll` is not required.
- LAN Server: GPU is not required by default. If free RAM is below the threshold, Server does not start and the main app keeps running.
- Local segmentation-model pre-label: follows hardware selection. Auto falls back to CPU when CUDA is missing. See [`CPU_ONLY_GUIDE.md`](CPU_ONLY_GUIDE.md).
- SAM: encoder uses CPU when CUDA 12.8 / cuDNN 9 are not available.
- VLM local fine-tune and inference: CPU is allowed, float32.
- The catalog Ollama item says start is allowed only if VRAM / RAM meet the threshold, but that check is not connected to the pre-label path.

---

## Cost notes

- Local segmentation, feature mask, SAM, LAN feature mask: no cloud API fee. Power and labor still cost.
- VLM pointed at a paid cloud: each 「推理」 may be billed. The app has no budget cap.
- OpenRouter paid pre-label: each call may be billed. The free item is still subject to the provider quota. If the response includes token usage, the result message lists it.
- Cheap batch pre-label does not mean the labels are correct. Human review time is the main cost.

---

## Screens (synthetic images, no customer photos, no keys)

Provider selection:

![AI irregular pre-label dialog: choose a provider and a range](images/autolabel/provider_select.png)

Pre-label draft (not yet written into official labels):

![Feature-mask pre-label draft on the segmentation canvas](images/autolabel/prelabel_draft.png)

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

1. Local Ollama segmentation pre-label is still not provided. Choosing it does not call Ollama.
2. LAN client pre-label always asks the host to run the feature-mask path; the host also ignores other `ProviderId` values, does not run the local segmentation model, and does not relay cloud requests.
3. `GET /api/providers` exists, but the app pre-label flow never calls `GetProvidersAsync`.
4. VLM keys store only the environment variable name. The cloud pre-label key uses DPAPI and is separate from VLM.
5. VLM inference only shows candidate boxes; there is no accept flow that writes them into annotation boxes.
6. Judgment LLM text says the key can be read from “local settings”; `TryLlmAsync` actually reads only the environment variable.
7. The settings dialog still contains older wording that the host can relay cloud APIs. Cloud pre-label currently calls the configured Base URL from this PC.
