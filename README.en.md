# VzAiStudio

Version 0.1.0.0

Languages: [繁體中文](README.md) · [English](README.en.md) · [日本語](README.ja.md)

Auto labeling: current status and direction: [OVERVIEW.md](OVERVIEW.md) · [English](OVERVIEW.en.md) · [日本語](OVERVIEW.ja.md)

VzAiStudio is an independently developed Windows industrial-vision workstation for defect inspection, labeling, training, and inference on parts such as screws. The stack is C# WPF (`net10.0-windows`), C/C++ native DLLs, and LibTorch C++.

This program is an independently developed workstation. It has no external license dongle. Model and project formats belong to VzAiStudio and cannot be loaded by other software.

## Development

All code in this project was written by AI; there is no hand-written code. 仁杰 (congnarldria) is responsible for requirements, decisions, and testing on real hardware.

- Development tools: Cursor's Grok Build cloud agents and Grok Bot.
- Models: mainly Grok (grok-4.7 series), with a small amount of Claude (claude-opus-5-5). In the author's Cursor bill, only overage usage is broken down by model; by that measure, Grok accounts for about 97% (US$122.23) and Claude about 3% (US$3.38). Usage included in the plan is not broken down by model.
- Development of this project started on 2026-12-23, using the Cursor Ultra plan at US$200 per month.
- The author's Cursor bills from July to December 2026 total US$665.37, which includes other projects, not only this one.

## License

Copyright (C) 2026 仁杰 盧 (congnarldria)

This project is released under the **GNU Affero General Public License v3.0 (AGPL-3.0)**. Full text: [`LICENSE`](LICENSE). Copyright notice: [`NOTICE`](NOTICE).

You may copy, modify, and distribute this program under AGPL-3.0. If you modify the program and let users interact with it over a network, section 13 requires you to offer those users the corresponding source.

Additional permission to link, combine, and convey VzAiStudio with NVIDIA CUDA Toolkit redistributable runtime components, cuDNN, TensorRT (if used), and LibTorch / PyTorch C++ binaries (including CUDA builds) is described in [`AGPL-LINKING-EXCEPTION.md`](AGPL-LINKING-EXCEPTION.md). That exception applies only to code whose copyright is held by 仁杰 盧.

Third-party components and licenses: [`THIRD_PARTY_NOTICES`](THIRD_PARTY_NOTICES). Runtime dependencies such as LibTorch are not stored in this repository; install them yourself when building.

On a Windows cloud or GPU-less machine, use [`scripts/setup-windows.ps1`](scripts/setup-windows.ps1) to install the .NET 10 SDK, Visual Studio 2022 Build Tools (MSVC / Windows SDK), and CPU LibTorch 2.9.1, then run [`scripts/build-windows.ps1`](scripts/build-windows.ps1) to build the native DLL and the solution. The target framework remains `net10.0-windows`.

Do not commit shop-floor part images, datasets, model weights, or `.env` keys. Those extensions and folders are listed in [`.gitignore`](.gitignore).

## Auto labeling

Segmentation labeling can draft a pixel-level mask for the current image, a numbered range, or a random sample. The mask is written into labels only after a person clicks 「接受草稿」 (Accept draft). Wired local sources are a segmentation model already trained in this project, and "Auto pixel labeling (no training, CPU)". A line PC can also send images to a LAN auto-label gateway; the host currently runs only "Auto pixel labeling". OpenRouter free and paid pre-label is provided. The default endpoint is OpenRouter, and you may set another OpenAI-compatible Base URL. The vision model returns defect boxes only; the mask comes from SAM or from "Auto pixel labeling" inside each box. If no API key is set, the UI shows 「尚未設定 API 金鑰」 and points to the settings page. Each project asks for consent before the first image is sent. Local Ollama segmentation pre-label is wired (start Ollama and download a model yourself; default `qwen3-vl:8b-instruct`). MM-Grounding-DINO and YOLOE-26 are catalog entries and an interface only and cannot run yet. Vision-language model candidate boxes can use a local or user-filled OpenAI-compatible endpoint; those boxes are not written into annotation boxes automatically. Keep customer images on the local path when possible. Full purpose, setup, steps, and limits: [`docs/AUTO_LABELING.en.md`](docs/AUTO_LABELING.en.md).

## Documents

- Local help page: [`docs/help/index.html`](docs/help/index.html)
- Auto labeling: current status and direction: [`OVERVIEW.en.md`](OVERVIEW.en.md)
- Auto-labeling notes: [`docs/AUTO_LABELING.en.md`](docs/AUTO_LABELING.en.md)
- SAM interactive labeling: [`docs/SAM_ANNOTATION.md`](docs/SAM_ANNOTATION.md)
- External labeling tools (X-AnyLabeling / ISAT): [`docs/EXTERNAL_LABELING.md`](docs/EXTERNAL_LABELING.md)
- Project format: [`docs/project-format.md`](docs/project-format.md)
- CPU-only operation: [`docs/CPU_ONLY_GUIDE.md`](docs/CPU_ONLY_GUIDE.md)
- Multi-model CPU threads: see [`docs/CPU_ONLY_GUIDE.md`](docs/CPU_ONLY_GUIDE.md) and `samples/VzAiStudio.FlowCli`
- C# secondary development: [`docs/SECONDARY_DEVELOPMENT.md`](docs/SECONDARY_DEVELOPMENT.md)
- Native DLL: [`src/VzAiStudio.Native/README.md`](src/VzAiStudio.Native/README.md)
- YOLO11 detection and instance segmentation: [`docs/YOLO11.md`](docs/YOLO11.md)
- RT-DETR / D-FINE detection: [`docs/DETR_DETECTION.md`](docs/DETR_DETECTION.md)
- PatchCore: [`docs/PATCHCORE.md`](docs/PATCHCORE.md)
- EfficientAD: [`docs/EFFICIENTAD.md`](docs/EFFICIENTAD.md)
- Inference latency: [`docs/LATENCY.md`](docs/LATENCY.md)
- Test reports: [`docs/test-reports/README.en.md`](docs/test-reports/README.en.md)
- Changelog: [`CHANGELOG.en.md`](CHANGELOG.en.md)
- Guide for removing license-restricted assets: [`docs/授權受限資源移除指南.md`](docs/授權受限資源移除指南.md)
