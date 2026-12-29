# VzAiStudio auto labeling

Languages: [繁體中文](HIGHLIGHTS.md) · [English](HIGHLIGHTS.en.md) · [日本語](HIGHLIGHTS.ja.md)

Full project notes: [README.en.md](README.en.md)

The slow part of segmentation labeling is tracing every scratch, rust spot, and chipped thread by hand. VzAiStudio proposes a pixel-level mask draft first. A person reviews and edits it, which cuts a large share of that tracing time.

A draft is not a training label. Review it, click 「接受草稿」 (Accept draft), correct with the brush if needed, and save. Only then should it be used for training.

## Local models and paid cloud models

| | Local models | Paid cloud models |
|---|---|---|
| Cost | Free. Uses on-machine algorithms or weights already trained in this project. | You supply the API key. Charges follow the cloud vendor and the chosen model. |
| Images | Stay on this computer. | If the endpoint is on the public internet, images leave the machine. Check contracts and security rules before sending customer parts. |
| Hardware | CPU is enough. When CUDA is unavailable, Auto falls back to CPU. | The PC does not need a large GPU for the cloud model, but it does need network access. |
| What works today | **Wired:** local edge-feature pre-label (no training, CPU only), pre-label from a segmentation model already trained in this project, and the LAN gateway (the host currently runs only the feature-mask path). SAM can draft a mask from points or a box. | **OpenRouter paid auto-label for segmentation masks is not provided yet.** The item appears in the list, but the app does not call the cloud. VLM detection can use a user-filled OpenAI-compatible endpoint, including a paid cloud URL with your key, to propose **candidate boxes**. Those boxes are not written into annotation boxes automatically. |

Use the local path when customer images must stay on the line. Cloud vision models often cover a wider range of scenes, but this repository does not yet connect paid cloud models to segmentation-mask pre-label. Details: [`docs/AUTO_LABELING.en.md`](docs/AUTO_LABELING.en.md).

## From gallery to the line

1. **Import images** into the project gallery.
2. **Auto pre-label:** open the segmentation workspace and use 「AI 不規則預標」 (AI irregular pre-label) on the current image, a numbered range, or a random sample.
3. **Human review:** inspect each draft, click 「接受草稿」 or 「放棄草稿」 (Discard draft), then brush-correct and save.
4. **Train** a segmentation model on the reviewed labels. Later, the same local model can pre-label new images.
5. **Export one `.vzmodel`** that packs flow weights, view conversion, and judgment rules.
6. **Go live with the SDK:** line software loads that `.vzmodel` through `VzAiStudio.Runtime`. The runtime does not call Python.

Screenshots use synthetic images. They contain no customer photos and no API keys.

Choose a provider and a range:

![Choose an auto pre-label source](docs/images/autolabel/provider_select.png)

Pre-label draft (not yet written into official labels):

![Pre-label draft on the canvas](docs/images/autolabel/prelabel_draft.png)

Review: accept or discard the draft:

![Accept draft and discard draft](docs/images/autolabel/review_accept.png)

## Other capabilities

- C# WPF workstation; inference uses a native LibTorch library.
- The product runtime does not call Python.
- When 「設定 → 硬體選擇」 (Settings → Hardware) is Auto, a missing GPU falls back to CPU.
- Two-stage flow: locate the part, segment defects on the crop, then run judgment.

Inference speed quotes only measurements already written in [`docs/LATENCY.md`](docs/LATENCY.md):

- That document’s environment is Windows, CPU-only LibTorch, no GPU. Synthetic two-stage flow, training input 96×96, eight images with different widths and heights. Default path (no padding): first run on a new size averages **34.63 ms**, max **46.39 ms**; second run on the same size averages **32.79 ms**, max **45.67 ms**.
- FlowCli `bench --device cpu` in the same document: three images of different sizes, two runs each; warmup 26 times, 898.1 ms; overall max **55.56 ms**; count over 1000 ms is 0.
- The same document records an earlier RTX 2080 Ti run of two two-stage `.vzmodel` files together: average about 43 ms, but a single call once reached 1.15–1.27 seconds. Later defaults turn off cuDNN benchmark and JIT profiling. The machine used for that write-up had no RTX 2080 Ti; the CPU numbers do not replace an on-site GPU retest.

## Quick start

1. Install the .NET 10 SDK and provide LibTorch yourself (a CPU build is fine).
2. Build:

```bat
dotnet build src\VzAiStudio.App\VzAiStudio.App.csproj -c Release
```

3. Start `VzAiStudio.App`, create a project, and import images.
4. **工具 → 分割** (Tools → Segmentation), select the node, then **工具 → 開啟分割標注工作區** (Tools → Open segmentation labeling workspace).
5. Click the top 「AI 不規則預標」 icon. If no model exists yet, choose 「本機特徵貼邊預標（免訓練草稿）」.
6. Review drafts, then train and export `.vzmodel`.

CPU-only notes: [`docs/CPU_ONLY_GUIDE.md`](docs/CPU_ONLY_GUIDE.md).  
SDK: [`docs/SECONDARY_DEVELOPMENT.md`](docs/SECONDARY_DEVELOPMENT.md).

## Documents

- Full auto-labeling notes: [`docs/AUTO_LABELING.en.md`](docs/AUTO_LABELING.en.md)
- SAM assisted labeling: [`docs/SAM_ANNOTATION.md`](docs/SAM_ANNOTATION.md)
- Local help page: [`docs/help/index.html`](docs/help/index.html)
- Inference latency: [`docs/LATENCY.md`](docs/LATENCY.md)
- Project README: [`README.en.md`](README.en.md)

Do not commit shop-floor images, weights, or API keys.

## License

Copyright (C) 2026 仁杰 盧 (congnarldria)

This project is released under the **GNU Affero General Public License v3.0 (AGPL-3.0)**. Full text: [`LICENSE`](LICENSE). Third-party components: [`THIRD_PARTY_NOTICES`](THIRD_PARTY_NOTICES).
