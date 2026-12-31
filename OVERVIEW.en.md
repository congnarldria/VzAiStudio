# VzAiStudio auto labeling: current status and direction

Version 0.1.0.0

Languages: [繁體中文](OVERVIEW.md) · [English](OVERVIEW.en.md) · [日本語](OVERVIEW.ja.md)

Project notes: [README.en.md](README.en.md)

This note records what auto labeling currently does, what it cannot do yet, and which directions are only under study. It follows the code in this repository. Items that are only planned are marked as such and are not described as finished features.

## Motivation

Pixel-level labeling of industrial defects is expensive. Scratches, rust, and chipped threads have irregular boundaries, so a person traces the contour by hand. Defect samples are usually few, and the classes are unbalanced. Coarse labels are learned again when a segmentation model is trained.

What is needed is a draft that can be checked, not a label written in automatically. The draft must map back to the original image, and a person decides whether to keep it.

## Current method

In the segmentation workspace, 「AI 不規則預標」 (AI irregular pre-label) can draft a mask for the current image, a numbered range, or a random sample. The draft is shown on the canvas. The official defect layer does not change at that point. After review, the person clicks 「接受草稿」 (Accept draft) or 「放棄草稿」 (Discard draft). An accepted draft can still be corrected with the brush and then saved. Training should use only labels that have been reviewed and saved.

Local and cloud sources belong to the same pre-label flow. They differ in whether the image leaves the machine, who pays, and what the model actually returns.

| | Local | Cloud |
|---|---|---|
| Cost | No external billed API. Uses an on-machine algorithm, or weights already trained in this project. | You supply the API key. Charges follow the vendor and the chosen model. |
| Images | Stay on this computer. The LAN gateway sends the image into the host memory; the host does not write it to disk. | Sent to the configured Base URL. If that endpoint is on the public internet, the image leaves the machine. |
| Hardware and network | "Auto pixel labeling (no training, CPU)" can run on CPU. When CUDA is unavailable, Auto falls back to CPU. | The PC does not need a large GPU for the cloud model, but it does need a network. |
| Current output | Trained local segmentation model: a pixel-mask draft. Local "Auto pixel labeling (no training, CPU)": a mask draft from grayscale residual and warm-color difference. LAN gateway: the host currently runs only "Auto pixel labeling". SAM: a mask draft from points or a box, on a separate entry from pre-label. | OpenRouter free and paid pre-label are connected. The default endpoint is OpenRouter. Another OpenAI-compatible Base URL and model name may be set. The vision model returns defect boxes only. If SAM weights are present, each box is used as a SAM prompt. Otherwise, "Auto pixel labeling" runs inside the box. |

Cloud pre-label asks for consent before the first image of a project is sent, and stores that consent in the project file. The API key is encrypted with Windows DPAPI and kept in the local user directory. It is not written into the project. If no key is set, the UI shows 「尚未設定 API 金鑰」.

Local Ollama segmentation pre-label is wired; start Ollama and download a model yourself. Vision-language model candidate boxes are a separate workspace. That workspace can propose candidate boxes and does not write annotation boxes automatically.

The screenshots use synthetic images. They contain no customer photos and no API keys.

![Choose a pre-label source and a range](docs/images/autolabel/provider_select.png)

![Pre-label draft on the canvas, not yet written into official labels](docs/images/autolabel/prelabel_draft.png)

![Accept draft and discard draft](docs/images/autolabel/review_accept.png)

Setup and per-provider steps are in [`docs/AUTO_LABELING.en.md`](docs/AUTO_LABELING.en.md). Existing inference-time measurements are in [`docs/LATENCY.md`](docs/LATENCY.md).

## Known limits

- A draft is not a label. A result that was not accepted with 「接受草稿」 must not be used for training.
- "Auto pixel labeling (no training, CPU)" depends on contrast and color difference. Low-contrast scratches, or defects close to the background, may be missed, or texture may be marked as a defect.
- A local segmentation model can only repeat classes and appearances it was trained on. A defect absent from the training set does not become correct because pre-label was used.
- The cloud vision model currently returns boxes only. Box position, misses, and false boxes depend on the chosen model and the prompt. This program does not guarantee that a box is correct.
- Without SAM weights, the mask inside a box is still the result of "Auto pixel labeling", not a contour drawn by the vision model. If this machine has no SAM weights, that fallback path is used.
- The LAN gateway has no authentication, and the transport is HTTP. The host currently ignores other provider ids in the request and does not relay cloud calls.
- The cloud path sends images off the machine. Customer parts, unpublished defects, and customer names visible in the image need a contract and security check first.
- The program has no cloud usage cap. Charges for paid calls are billed to the user's account.
- Local open-vocabulary detection (MM-Grounding-DINO, YOLOE-26) has only catalog entries and an interface and cannot run yet.
- The welcome page and the manual open the built-in `docs/help/index.html`. Fuller operating notes remain in the Markdown documents.

## Research directions

Both items below are planned and not implemented. This note does not give a schedule, and these items are not part of the current operating steps.

1. Fine-tune a vision-language model on reviewed labels, so that it can find defects under this project's defect definitions and propose labels. A proposal would still need human review and would not become a training label by itself.
2. The longer-term aim is to run that kind of model locally for inspection or assisted judgment, without depending on the cloud. That requires the model, the weights, and the inference to stay on the shop-floor machine.

These directions run into at least the following problems:

- Line speed. The existing latency note treats a single inference over 1 second as a threshold that must be recorded. There is no such measurement yet for a vision-language model call, so it cannot be assumed to meet a line cycle.
- Explainability. If the model returns only a box or a sentence, the line still needs to know where it looked and why it labeled that way. The current draft flow relies on a person inspecting the mask. After the output becomes a model proposal, that procedure does not yet exist.
- Data volume. Reviewed defect samples are few. Fine-tuning can memorize a handful of images instead of finding the same defect class reliably.
- License. The base model used for fine-tuning, the way its weights may be redistributed, and this project's AGPL-3.0 have to be checked separately. Until that check is done, external weights cannot be placed in a distributable artifact.

Until those problems are recorded, local inspection and assisted judgment should stay with the current local segmentation model, "Auto pixel labeling", and human review.

## Documents

- Auto-labeling notes: [`docs/AUTO_LABELING.en.md`](docs/AUTO_LABELING.en.md)
- SAM interactive labeling: [`docs/SAM_ANNOTATION.md`](docs/SAM_ANNOTATION.md)
- Local help page: [`docs/help/index.html`](docs/help/index.html)
- Inference latency: [`docs/LATENCY.md`](docs/LATENCY.md)
- CPU-only operation: [`docs/CPU_ONLY_GUIDE.md`](docs/CPU_ONLY_GUIDE.md)
- Project README: [`README.en.md`](README.en.md)

Do not commit shop-floor images, weights, or API keys.

## License

Copyright (C) 2026 仁杰 盧 (congnarldria)

This project is released under the GNU Affero General Public License v3.0 (AGPL-3.0). Full text: [`LICENSE`](LICENSE). Third-party components: [`THIRD_PARTY_NOTICES`](THIRD_PARTY_NOTICES).
